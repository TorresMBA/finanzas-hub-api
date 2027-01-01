using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PersonalFinance.BuildingBlocks.Application.Messaging;
using PersonalFinance.BuildingBlocks.Application.Security;
using PersonalFinance.Infrastructure.Persistence;
using PersonalFinance.Infrastructure.Security;
using PersonalFinance.IntegrationTests.Support;
using PersonalFinance.Modules.Integrations.Application;
using PersonalFinance.Modules.Integrations.Domain;

namespace PersonalFinance.IntegrationTests;

/// <summary>Connecting a folder of Google Drive and keeping up with it in the background. Google and the copies are made here.</summary>
[Collection(ApiCollection.Name)]
public class BluecoinsDriveTests(ApiFixture api)
{
    private static readonly string[] Categories = ["8", "9"];

    private static string Url(TestAccount person, string path = "") => $"/api/v1/workspaces/{person.PersonalWorkspaceId}/bluecoins/connection{path}";

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static Task<JsonElement> StatusAsync(TestAccount person) => person.Client.GetFromJsonAsync<JsonElement>(Url(person));

    private static Task<HttpResponseMessage> ConnectAsync(TestAccount person, string folder) => person.Client.PutAsJsonAsync(Url(person), new { folder });

    private static Task<HttpResponseMessage> VerifyAsync(TestAccount person) => person.Client.PostAsync(Url(person, "/verify"), null);

    private static Task<HttpResponseMessage> AskAsync(TestAccount person, object answers) => person.Client.PostAsJsonAsync(Url(person, "/sync"), answers);

    private static async Task<List<string?>> NoticesAsync(TestAccount person) =>
        (await person.Client.GetFromJsonAsync<JsonElement>("/api/v1/me/notifications")).GetProperty("items").EnumerateArray().Select(notice => notice.GetProperty("title").GetString()).ToList();

    /// <summary>A minute of the Worker for one person: nothing when they are not due. Each step in its own scope, as the job does.</summary>
    private async Task<BluecoinsCheck?> TickAsync(TestAccount person, bool later = false)
    {
        if (later)
        {
            await api.ExecuteAsync(services => services.GetRequiredService<AppDbContext>().BluecoinsConnections.IgnoreQueryFilters()
                .Where(connection => connection.OwnerUserId == person.UserId && connection.NextCheckAt != null)
                .ExecuteUpdateAsync(setters => setters.SetProperty(connection => connection.NextCheckAt, DateTimeOffset.UtcNow.AddMinutes(-1))));
        }

        var people = await api.ExecuteAsync(services => services.GetRequiredService<IQueryHandler<ListBluecoinsPeopleQuery, IReadOnlyList<WorkspaceMembershipInfo>>>()
            .HandleAsync(new ListBluecoinsPeopleQuery(), CancellationToken.None));
        var membership = people.Value.Single(candidate => candidate.UserId == person.UserId);

        Task<T> ActAsync<T>(Func<IServiceProvider, Task<T>> action) => api.ExecuteAsync(services =>
        {
            var actor = services.GetRequiredService<IActorContextInitializer>();
            actor.ActAs(membership.UserId, ActorType.System, "Worker");
            actor.EnterWorkspace(membership);
            return action(services);
        });

        var fetched = await ActAsync(services => services.GetRequiredService<IQueryHandler<FetchBluecoinsCopyQuery, BluecoinsFetch?>>()
            .HandleAsync(new FetchBluecoinsCopyQuery(), CancellationToken.None));
        if (fetched.Value is not { } fetch)
        {
            return null;
        }

        var synced = fetch.Content is null ? null : await ActAsync(services => services.GetRequiredService<ICommandHandler<SyncBluecoinsCommand, BluecoinsSyncResponse>>()
            .HandleAsync(
                new SyncBluecoinsCommand(fetch.Content, fetch.Copy!.ModifiedAt, fetch.Matches, fetch.ConfirmedRemovals, Guid.NewGuid().ToString()), CancellationToken.None));
        return (await ActAsync(services => services.GetRequiredService<ICommandHandler<RecordBluecoinsCheckCommand, BluecoinsCheck>>().HandleAsync(
            new RecordBluecoinsCheckCommand(fetch, synced is { IsSuccess: true } ? synced.Value : null, synced is { IsFailure: true } ? synced.Error : null),
            CancellationToken.None))).Value;
    }

    /// <summary>Connects a folder shared with the reader, showing it is theirs.</summary>
    private async Task<string> ConnectOwnAsync(TestAccount person)
    {
        var folder = api.Drive.Share();
        var connected = await ReadAsync(await ConnectAsync(person, $"https://drive.google.com/drive/folders/{folder}?usp=sharing"));
        api.Drive.CreateFolder(folder, connected.GetProperty("code").GetString()!);
        Assert.True((await ReadAsync(await VerifyAsync(person))).GetProperty("isVerified").GetBoolean());
        return folder;
    }

    [Fact]
    public async Task A_folder_is_read_only_after_showing_it_is_theirs_and_only_if_they_turn_it_on()
    {
        var brian = await api.RegisterWithActiveWorkspaceAsync("Brian");
        var juan = await api.RegisterWithActiveWorkspaceAsync("Juan");
        var status = await StatusAsync(brian);
        Assert.Equal((true, FakeGoogleDrive.ReaderEmail, false), (status.GetProperty("isAvailable").GetBoolean(), status.GetProperty("readerEmail").GetString(), status.GetProperty("isEnabled").GetBoolean()));
        Assert.Equal("bluecoins.folder_invalid", await Accounts.CodeOfAsync(await ConnectAsync(brian, "https://example.com/folders/abcdefghijklmnop")));

        // Not shared with the reader yet: Google says it does not exist.
        await ReadAsync(await ConnectAsync(brian, "carpeta-sin-compartir"));
        Assert.Equal("bluecoins.folder_no_access", await Accounts.CodeOfAsync(await VerifyAsync(brian)));
        var folder = await ConnectOwnAsync(brian);
        api.Drive.Upload(folder, BluecoinsCopy.Of(new BluecoinsRow(1, 3, -10m)), DateTimeOffset.UtcNow.AddHours(-1));

        // Juan knows its address and the reader can open it, but he cannot create anything in it: it tells him nothing, and the code of Brian is not his.
        await ReadAsync(await ConnectAsync(juan, folder));
        Assert.Equal("bluecoins.code_not_found", await Accounts.CodeOfAsync(await VerifyAsync(juan)));
        Assert.Equal("bluecoins.not_connected", await Accounts.CodeOfAsync(await juan.Client.GetAsync(Url(juan, "/preview"))));
        Assert.Equal("bluecoins.not_connected", await Accounts.CodeOfAsync(await AskAsync(juan, new { })));

        // Brian sees what there is, opens what is missing and, until he says go, the background leaves it alone.
        Assert.Equal(1, (await ReadAsync(await brian.Client.GetAsync(Url(brian, "/preview")))).GetProperty("counts").GetProperty("pending").GetInt32());
        Assert.Equal("bluecoins.not_configured", await Accounts.CodeOfAsync(await AskAsync(brian, new { })));
        var mapped = await brian.Client.PutAsJsonAsync($"/api/v1/workspaces/{brian.PersonalWorkspaceId}/bluecoins/mappings", new
        {
            accounts = new[] { new { externalId = "1", create = new { name = "Banco de prueba", type = "bank", currency = "PEN" } } },
            categories = new[] { new { externalId = "8", isIncome = false, create = new { name = "Comida de prueba", group = "Grupo de prueba" } } }
        });
        Assert.Equal(HttpStatusCode.NoContent, mapped.StatusCode);
        Assert.Null(await TickAsync(brian, later: true));

        var asked = await AskAsync(brian, new { });
        Assert.Equal((HttpStatusCode.Accepted, true), (asked.StatusCode, (await ReadAsync(asked)).GetProperty("isRequested").GetBoolean()));
        Assert.Equal(BluecoinsCheck.Synced, await TickAsync(brian));
        var lunch = (await brian.TransactionsAsync()).GetProperty("items").EnumerateArray().Single();
        Assert.Equal((10m, await brian.CategoryIdAsync("Grupo de prueba/Comida de prueba")), (lunch.Money("amount"), lunch.GetProperty("category").GetProperty("id").GetGuid()));

        Assert.Equal((true, false), (lunch.GetProperty("isFromBluecoins").GetBoolean(), lunch.GetProperty("isEditable").GetBoolean()));

        // Off, it is not looked at, and what came stays. Another account of Google is another folder, to be shown again.
        await ReadAsync(await brian.Client.PatchAsJsonAsync(Url(brian), new { isEnabled = false }));
        Assert.Null(await TickAsync(brian, later: true));
        Assert.Equal("bluecoins.disabled", await Accounts.CodeOfAsync(await AskAsync(brian, new { })));
        Assert.Single((await brian.TransactionsAsync()).GetProperty("items").EnumerateArray());
        var moved = await ReadAsync(await ConnectAsync(brian, api.Drive.Share()));
        Assert.Equal((true, false, false), (moved.GetProperty("isEnabled").GetBoolean(), moved.GetProperty("isVerified").GetBoolean(), moved.GetProperty("isStarted").GetBoolean()));
    }

    [Fact]
    public async Task The_background_brings_each_new_copy_once_and_tells_what_needs_the_person()
    {
        var brian = await api.RegisterWithActiveWorkspaceAsync("Brian");
        var bank = (await brian.OpenAccountAsync("BCP")).Id();
        var folder = await ConnectOwnAsync(brian);
        var (food, salary) = (await brian.CategoryIdAsync("Supermercado"), await brian.CategoryIdAsync("Sueldo"));
        await brian.Client.PutAsJsonAsync($"/api/v1/workspaces/{brian.PersonalWorkspaceId}/bluecoins/mappings", new
        {
            accounts = new[] { new { externalId = "1", accountId = bank } },
            categories = Categories.Select(id => new { externalId = id, isIncome = id == "9", categoryId = id == "9" ? salary : food })
        });
        var now = DateTimeOffset.UtcNow;
        var today = now.AddHours(-5).ToString("yyyy-MM-dd");
        var rows = Enumerable.Range(1, 3).Select(id => new BluecoinsRow(id, 3, -900m, Day: today)).ToArray();
        Assert.Equal(BluecoinsCheck.NoCopy, await AskAndTickAsync(new { }));
        api.Drive.Upload(folder, BluecoinsCopy.Of(rows), now.AddHours(-3));

        // Three large expenses of today, but it is the first time: nothing is told of what was already there.
        Assert.Equal(BluecoinsCheck.Synced, await AskAndTickAsync(new { }));
        Assert.Equal(-2700m, await brian.BalanceAsync(bank));
        Assert.DoesNotContain(await NoticesAsync(brian), title => title!.StartsWith("Gasto de", StringComparison.Ordinal));
        Assert.False((await StatusAsync(brian)).GetProperty("isRequested").GetBoolean());

        // The same copy is not even downloaded. It is not due again until its time comes.
        Assert.Null(await TickAsync(brian));
        var downloads = api.Drive.Downloads;
        Assert.Equal((BluecoinsCheck.Unchanged, downloads), (await TickAsync(brian, later: true), api.Drive.Downloads));

        // A new one brings a large expense of today, which is told, and an old one, which is not.
        rows = [.. rows, new BluecoinsRow(4, 3, -901m, Day: today), new BluecoinsRow(5, 3, -902m, Day: "2026-01-02")];
        api.Drive.Upload(folder, BluecoinsCopy.Of(rows), now.AddHours(-2));
        Assert.Equal(BluecoinsCheck.Synced, await TickAsync(brian, later: true));
        Assert.Equal("Gasto de PEN 901.00", Assert.Single(await NoticesAsync(brian), title => title!.StartsWith("Gasto de", StringComparison.Ordinal)));

        // Google does not answer: nothing is lost, and it is tried again. What was asked for stays asked for.
        api.Drive.Outage(folder, true);
        Assert.Equal(BluecoinsCheck.Unavailable, await AskAndTickAsync(new { }));
        Assert.True((await StatusAsync(brian)).GetProperty("isRequested").GetBoolean());
        api.Drive.Outage(folder, false);
        Assert.Equal(BluecoinsCheck.Synced, await TickAsync(brian, later: true));

        // Too many deleted: it stops, says so once however many times it looks, and goes on with the number confirmed.
        api.Drive.Upload(folder, BluecoinsCopy.Of([.. rows.Select(row => row with { Deleted = row.Id < 4 })]), now.AddHours(-1));
        Assert.Equal(BluecoinsCheck.NeedsConfirmation, await TickAsync(brian, later: true));
        Assert.Equal(BluecoinsCheck.NeedsConfirmation, await TickAsync(brian, later: true));
        Assert.Single(await NoticesAsync(brian), title => title == "Bluecoins necesita que confirmes");
        Assert.Equal(-4503m, await brian.BalanceAsync(bank));
        Assert.Equal(BluecoinsCheck.Synced, await AskAndTickAsync(new { confirmedRemovals = 3 }));
        Assert.Equal(-1803m, await brian.BalanceAsync(bank));

        // Something that is not a copy, and a folder that is no longer shared: told, and the movements stay.
        api.Drive.Upload(folder, [1, 2, 3], now);
        Assert.Equal(BluecoinsCheck.InvalidCopy, await TickAsync(brian, later: true));
        api.Drive.Unshare(folder);
        Assert.Equal(BluecoinsCheck.NoAccess, await TickAsync(brian, later: true));
        Assert.Equal(-1803m, await brian.BalanceAsync(bank));
        var notices = await NoticesAsync(brian);
        Assert.Contains("No se pudo leer la copia de Bluecoins", notices);
        Assert.Contains("No se puede leer tu carpeta de Bluecoins", notices);

        async Task<BluecoinsCheck?> AskAndTickAsync(object answers)
        {
            Assert.Equal(HttpStatusCode.Accepted, (await AskAsync(brian, answers)).StatusCode);
            return await TickAsync(brian);
        }
    }

    [Fact]
    public async Task Two_days_without_a_copy_are_told_once()
    {
        var brian = await api.RegisterWithActiveWorkspaceAsync("Brian");
        var bank = (await brian.OpenAccountAsync("BCP")).Id();
        var folder = await ConnectOwnAsync(brian);
        await brian.Client.PutAsJsonAsync($"/api/v1/workspaces/{brian.PersonalWorkspaceId}/bluecoins/mappings", new { accounts = new[] { new { externalId = "1", accountId = bank } } });
        api.Drive.Upload(folder, BluecoinsCopy.Of(new BluecoinsRow(1, 2, 100m)), DateTimeOffset.UtcNow.AddHours(-49));
        await ReadAsync(await AskAsync(brian, new { }));
        Assert.Equal(BluecoinsCheck.Synced, await TickAsync(brian));
        Assert.Equal(BluecoinsCheck.Unchanged, await TickAsync(brian, later: true));
        Assert.Single(await NoticesAsync(brian), title => title == "Bluecoins no envía copias");
    }
}
