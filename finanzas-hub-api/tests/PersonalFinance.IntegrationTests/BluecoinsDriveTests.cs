using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PersonalFinance.BuildingBlocks.Application.Messaging;
using PersonalFinance.BuildingBlocks.Application.Security;
using PersonalFinance.BuildingBlocks.Domain;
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

    /// <summary>As the Worker acts for someone: as them and in their books.</summary>
    private Task<T> ActAsAsync<T>(TestAccount person, Func<IServiceProvider, Task<T>> action) => api.ExecuteAsync(async services =>
    {
        var membership = (await services.GetRequiredService<IWorkspaceAccess>().GetPersonalMembershipAsync(person.UserId, CancellationToken.None))!;
        var actor = services.GetRequiredService<IActorContextInitializer>();
        actor.ActAs(person.UserId, ActorType.System, "Worker");
        actor.EnterWorkspace(membership);
        return await action(services);
    });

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
        if (!people.Value.Any(candidate => candidate.UserId == person.UserId))
        {
            return null;
        }

        Task<T> ActAsync<T>(Func<IServiceProvider, Task<T>> action) => ActAsAsync(person, action);

        var fetched = await ActAsync(services => services.GetRequiredService<IQueryHandler<FetchBluecoinsCopyQuery, BluecoinsFetch?>>()
            .HandleAsync(new FetchBluecoinsCopyQuery(), CancellationToken.None));
        if (fetched.Value is not { } fetch)
        {
            return null;
        }

        var synced = fetch.Content is null ? null : await ActAsync(services => services.GetRequiredService<ICommandHandler<SyncBluecoinsCommand, BluecoinsSyncResponse>>()
            .HandleAsync(
                new SyncBluecoinsCommand(fetch.Content, fetch.Copy!.ModifiedAt, fetch.Matches, fetch.ConfirmedRemovals, Guid.NewGuid().ToString(), fetch.Copy.Hash), CancellationToken.None));
        return (await ActAsync(services => services.GetRequiredService<ICommandHandler<RecordBluecoinsCheckCommand, BluecoinsCheck>>().HandleAsync(
            new RecordBluecoinsCheckCommand(fetch, synced is { IsSuccess: true } ? synced.Value : null, synced is { IsFailure: true } ? synced.Error : null),
            CancellationToken.None))).Value;
    }

    /// <summary>The second half of that minute: writing in their Bluecoins. Nothing when there is nothing to send.</summary>
    /// <param name="before">What happens in the cloud just before the copy is left there.</param>
    private async Task<BluecoinsWrite?> WriteAsync(TestAccount person, Action? before = null)
    {
        Task<Result<TResponse>> AskAsync<TQuery, TResponse>(TQuery query) where TQuery : IQuery<TResponse> =>
            ActAsAsync(person, services => services.GetRequiredService<IQueryHandler<TQuery, TResponse>>().HandleAsync(query, CancellationToken.None));

        Task<Result<TResponse>> DoAsync<TCommand, TResponse>(TCommand command) where TCommand : ICommand<TResponse> =>
            ActAsAsync(person, services => services.GetRequiredService<ICommandHandler<TCommand, TResponse>>().HandleAsync(command, CancellationToken.None));

        var draft = await AskAsync<DraftBluecoinsCopyQuery, BluecoinsDraft?>(new DraftBluecoinsCopyQuery());
        if (draft is { IsSuccess: true, Value: null })
        {
            return null;
        }

        Result<BluecoinsParcel?> packed = draft.IsFailure ? draft.Error : await DoAsync<PackBluecoinsCopyCommand, BluecoinsParcel?>(new PackBluecoinsCopyCommand(draft.Value!));
        if (packed is { IsSuccess: true, Value: null })
        {
            return null;
        }

        before?.Invoke();
        Result<BluecoinsCopyInfo> left = packed.IsFailure ? packed.Error : await AskAsync<SendBluecoinsParcelQuery, BluecoinsCopyInfo>(new SendBluecoinsParcelQuery(packed.Value!));
        return (await DoAsync<RecordBluecoinsWriteCommand, BluecoinsWrite>(
            new RecordBluecoinsWriteCommand(packed.IsSuccess ? packed.Value : null, left.IsSuccess ? left.Value : null, left.IsFailure ? left.Error : null))).Value;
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

    /// <summary>When the phone was last changed, in the copies of these tests.</summary>
    private static readonly long Change = DateTimeOffset.UtcNow.AddHours(-10).ToUnixTimeMilliseconds();

    private static readonly string Today = DateTimeOffset.UtcNow.AddHours(-5).ToString("yyyy-MM-dd");

    private sealed record Writing(TestAccount Person, string Folder, Guid Bank, Guid Savings);

    private static async Task<HttpResponseMessage> TurnWritingAsync(TestAccount person, bool isEnabled) => await person.Client.PutAsJsonAsync(Url(person, "/writing"), new { isEnabled });

    /// <summary>What goes to the phone, like "Almuerzo Sent", in order.</summary>
    private static async Task<List<string>> OutgoingAsync(TestAccount person) => (await person.Client.GetFromJsonAsync<JsonElement>(Url(person, "/outgoing"))).EnumerateArray()
        .Select(item => $"{item.GetProperty("description").GetString()} {item.GetProperty("state").GetString()}").Order(StringComparer.Ordinal).ToList();

    private void UploadFromPhone(string folder, byte[] copy, long change, int hoursAgo) =>
        api.Drive.Upload(folder, copy, DateTimeOffset.UtcNow.AddHours(-hoursAgo), BluecoinsCopy.Tracker(change, 1, change + 5000));

    /// <summary>A person already synchronised with a copy of one expense, who writes in it what they register from now on.</summary>
    private async Task<Writing> StartWritingAsync()
    {
        var person = await api.RegisterWithActiveWorkspaceAsync("Brian");
        var (bank, savings) = ((await person.OpenAccountAsync("BCP")).Id(), (await person.OpenAccountAsync("Ahorro")).Id());
        var (food, salary) = (await person.CategoryIdAsync("Supermercado"), await person.CategoryIdAsync("Sueldo"));
        var folder = await ConnectOwnAsync(person);
        await person.Client.PutAsJsonAsync($"/api/v1/workspaces/{person.PersonalWorkspaceId}/bluecoins/mappings", new
        {
            accounts = new[] { new { externalId = "1", accountId = bank }, new { externalId = "2", accountId = savings } },
            categories = Categories.Select(id => new { externalId = id, isIncome = id == "9", categoryId = id == "9" ? salary : food })
        });
        UploadFromPhone(folder, BluecoinsCopy.FromPhone(Change, new BluecoinsRow(1, 3, -10m, Day: Today)), Change, 6);
        await ReadAsync(await AskAsync(person, new { }));
        Assert.Equal(BluecoinsCheck.Synced, await TickAsync(person));
        await person.SpendAsync(bank, 99m, description: "Antes de activarlo", occurredOn: Today);

        // Shared only to read, it says so at once instead of with the first expense that does not arrive.
        Assert.Equal("bluecoins.folder_read_only", await Accounts.CodeOfAsync(await TurnWritingAsync(person, true)));
        api.Drive.ShareToEdit(folder);
        Assert.True((await ReadAsync(await TurnWritingAsync(person, true))).GetProperty("isWriting").GetBoolean());
        Assert.Null(await WriteAsync(person));
        return new Writing(person, folder, bank, savings);
    }

    [Fact]
    public async Task What_is_registered_here_reaches_the_phone_as_if_it_had_been_registered_there_and_comes_back_once()
    {
        var (person, folder, bank, savings) = await StartWritingAsync();
        var stranger = await api.RegisterWithActiveWorkspaceAsync("Juan");
        await person.SpendAsync(bank, 12.5m, description: "Almuerzo", occurredOn: Today, tags: ["trabajo"], note: "con amigos");
        await person.EarnAsync(bank, 500m, description: "Sueldo de enero", occurredOn: Today);
        Assert.Equal(HttpStatusCode.Created, (await person.PostTransferAsync(bank, savings, 40m, occurredOn: Today, description: "Al ahorro")).StatusCode);
        await person.SpendAsync(bank, 7m, "Transporte", "Sin categoría allá", Today);
        Assert.Equal(["Al ahorro Waiting", "Almuerzo Waiting", "Sin categoría allá NeedsCategory", "Sueldo de enero Waiting"], await OutgoingAsync(person), StringComparer.OrdinalIgnoreCase);

        var original = api.Drive.Files(folder).Copy;
        Assert.Equal(BluecoinsWrite.Written, await WriteAsync(person));
        var (copy, tracker) = api.Drive.Files(folder);

        // As its app stores each kind, and dated a millisecond after the phone, never later.
        Assert.Equal(
            [
                $"Almuerzo|-12500000|3|8|1|1|con amigos|0|1|6|-|0|1|{Today}", $"Sueldo de enero|500000000|4|9|1|1||0|1|6|-|0|1|{Today}", $"Al ahorro|-40000000|5|3|1|2||0|1|6|0|0|0|{Today}",
                $"Al ahorro|40000000|5|3|2|1||0|2|6|-1|0|0|{Today}"
            ],
            BluecoinsCopy.Query(copy, """
                SELECT itemName, amount, transactionTypeID, categoryID, accountID, accountPairID, notes, status, accountReference, deletedTransaction, transferGroupID - transactionsTableID,
                    creditCardInstallment, uidPairID = transactionsTableID, substr(date, 1, 10)
                FROM TRANSACTIONSTABLE JOIN ITEMTABLE ON itemTableID = itemID WHERE transactionsTableID > 1 ORDER BY transactionsTableID
                """));
        Assert.Equal(["trabajo"], BluecoinsCopy.Query(copy, "SELECT labelName FROM LABELSTABLE"));
        Assert.Equal([$"{Change + 1}"], BluecoinsCopy.Query(copy, "SELECT defaultSettings FROM SETTINGSTABLE WHERE settingsTableID = 7"));
        Assert.Equal(BluecoinsCopy.Tracker(Change + 1, 5, Change + 5001), tracker);
        Assert.Equal(original[18..20], copy[18..20]);

        // Its own copy is not a new one, and there is nothing else to send.
        Assert.Equal(BluecoinsCheck.Unchanged, await TickAsync(person, later: true));
        Assert.Null(await WriteAsync(person));
        Assert.Equal(["Al ahorro Sent", "Almuerzo Sent", "Sin categoría allá NeedsCategory", "Sueldo de enero Sent"], await OutgoingAsync(person), StringComparer.OrdinalIgnoreCase);
        var balance = await person.BalanceAsync(bank);

        // The phone took it, corrected one and added another: what was sent is recognised, and nothing is registered twice.
        var change = Change + 60_000;
        UploadFromPhone(
            folder,
            BluecoinsCopy.Edit(
                copy, change,
                $"UPDATE TRANSACTIONSTABLE SET amount = -13500000 WHERE amount = -12500000; INSERT INTO TRANSACTIONSTABLE SELECT 2, itemID, 2, -2000000, transactionCurrency, 1, date, 3, 8, 1, '', 6, NULL, NULL, 1, 0, 1, NULL, 0 FROM TRANSACTIONSTABLE WHERE transactionsTableID = 1;"),
            change, 2);
        Assert.Equal(BluecoinsCheck.Synced, await TickAsync(person, later: true));
        Assert.Equal(["Sin categoría allá NeedsCategory"], await OutgoingAsync(person), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(balance - 3m, await person.BalanceAsync(bank));

        // The copy from before is kept for who it is of, and nobody else.
        var kept = (await person.Client.GetFromJsonAsync<JsonElement>(Url(person, "/originals"))).EnumerateArray().Single().Id();
        Assert.Equal(original, await person.Client.GetByteArrayAsync(Url(person, $"/originals/{kept}")));
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.Client.GetAsync(Url(stranger, $"/originals/{kept}"))).StatusCode);
        Assert.Empty(await OutgoingAsync(stranger));
        Assert.Equal("bluecoins.not_connected", await Accounts.CodeOfAsync(await TurnWritingAsync(stranger, true)));
    }

    [Fact]
    public async Task What_comes_in_the_template_goes_to_the_phone_only_when_asked_and_in_as_many_copies_as_it_takes()
    {
        var (person, folder, bank, _) = await StartWritingAsync();
        const string Header = "Fecha,Tipo,Nombre,Importe,Categoría,Cuenta,Cuenta destino,Nota,Etiquetas\n";
        var imports = $"/api/v1/workspaces/{person.PersonalWorkspaceId}/imports";

        async Task<JsonElement> UploadAsync(string content, string more = "") => await ReadAsync(await person.Client.PostAsync(
            $"{imports}?fileName=plantilla.csv{more}", new StringContent(content, System.Text.Encoding.UTF8, "text/csv")));

        Task<HttpResponseMessage> CommitAsync(JsonElement detail, bool send)
        {
            return PostAsync(detail, $"commit?sendToBluecoins={send}");
        }

        Task<HttpResponseMessage> PostAsync(JsonElement detail, string action)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"{imports}/{detail.GetProperty("import").Id()}/{action}");
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            return person.Client.SendAsync(request);
        }

        // Not asked for, it stays here. What comes from a bank cannot even be asked for.
        await ReadAsync(await CommitAsync(await UploadAsync($"{Header}{Today},Gasto,Solo aquí,1,Supermercado,BCP,,,"), send: false));
        var statement = await UploadAsync($"Fecha;Descripción;Monto\n{Today};Del banco;-2,00", $"&accountId={bank}");
        Assert.Equal(JsonValueKind.Null, statement.GetProperty("bluecoins").ValueKind);
        Assert.Equal("imports.sending_template_only", await Accounts.CodeOfAsync(await CommitAsync(statement, send: true)));
        Assert.Empty(await OutgoingAsync(person));
        Assert.Null(await WriteAsync(person));

        // Before confirming it says how many go, how many wait for their day and which ones do not, and why.
        var many = string.Concat(Enumerable.Range(1, 51).Select(number => $"{Today},Gasto,Compra {number},{number + 100},Supermercado,BCP,,,\n"));
        var later = DateOnly.Parse(Today, System.Globalization.CultureInfo.InvariantCulture).AddDays(5);
        var detail = await UploadAsync($"{Header}{many}{Today},Gasto,Bus,3,Transporte,BCP,,,\n{later:yyyy-MM-dd},Gasto,Futuro,4,Supermercado,BCP,,,");
        var sending = detail.GetProperty("bluecoins");
        var kept = sending.GetProperty("kept").EnumerateArray().Single();
        Assert.Equal((51, 1), (sending.GetProperty("sent").GetInt32(), sending.GetProperty("later").GetInt32()));
        Assert.Equal(("needsCategory", 1, 53), (kept.GetProperty("reason").GetString(), kept.GetProperty("count").GetInt32(), kept.GetProperty("lines")[0].GetInt32()));
        Assert.True((await ReadAsync(await CommitAsync(detail, send: true))).GetProperty("import").GetProperty("sendsToBluecoins").GetBoolean());

        // It is looked at now and not when it was due. A copy takes fifty: the rest goes minutes later, without waiting for the next round.
        Assert.Equal(BluecoinsCheck.Unchanged, await TickAsync(person));
        Assert.Equal(BluecoinsWrite.Written, await WriteAsync(person));
        Assert.Equal(["51"], BluecoinsCopy.Query(api.Drive.Files(folder).Copy, "SELECT COUNT(*) FROM TRANSACTIONSTABLE"));
        var next = await api.ExecuteAsync(services => services.GetRequiredService<AppDbContext>().BluecoinsConnections.IgnoreQueryFilters()
            .Where(connection => connection.OwnerUserId == person.UserId).Select(connection => connection.NextCheckAt).SingleAsync());
        Assert.InRange(next!.Value, DateTimeOffset.UtcNow.AddMinutes(1), DateTimeOffset.UtcNow.AddMinutes(4));

        api.Drive.Age(folder);
        Assert.Equal(BluecoinsCheck.Unchanged, await TickAsync(person, later: true));
        Assert.Equal(BluecoinsWrite.Written, await WriteAsync(person));
        Assert.Equal(["52"], BluecoinsCopy.Query(api.Drive.Files(folder).Copy, "SELECT COUNT(*) FROM TRANSACTIONSTABLE"));
        Assert.Null(await WriteAsync(person));
        Assert.DoesNotContain(await OutgoingAsync(person), line => line.StartsWith("Solo aquí", StringComparison.Ordinal));

        // What is there is corrected there: an import that went is not undone here.
        var sent = await person.Client.GetFromJsonAsync<JsonElement>($"{imports}/{detail.GetProperty("import").Id()}");
        Assert.Equal("inBluecoins", sent.GetProperty("undo").GetProperty("block").GetString());
        Assert.Equal("imports.undo_in_bluecoins", await Accounts.CodeOfAsync(await PostAsync(detail, "undo")));
        Assert.Equal("committed", (await person.Client.GetFromJsonAsync<JsonElement>($"{imports}/{detail.GetProperty("import").Id()}")).GetProperty("import").GetProperty("status").GetString());

        // With sending off it is neither offered nor taken.
        await ReadAsync(await TurnWritingAsync(person, false));
        var off = await UploadAsync($"{Header}{Today},Gasto,Otro,9,Supermercado,BCP,,,");
        Assert.Equal(JsonValueKind.Null, off.GetProperty("bluecoins").ValueKind);
        Assert.Equal("imports.sending_off", await Accounts.CodeOfAsync(await CommitAsync(off, send: true)));
    }

    [Fact]
    public async Task When_the_phone_wins_nothing_of_it_is_lost_and_what_was_sent_goes_again_with_the_same_id()
    {
        var (person, folder, bank, _) = await StartWritingAsync();
        await person.SpendAsync(bank, 12.5m, description: "Almuerzo", occurredOn: Today);
        var phone = api.Drive.Files(folder).Copy;

        // It changes just before writing: it is left as the phone put it.
        var (first, second) = (Change + 60_000, Change + 120_000);
        var offline = BluecoinsCopy.Edit(phone, first, "INSERT INTO TRANSACTIONSTABLE SELECT 2, itemID, 2, -4440000, transactionCurrency, 1, date, 3, 8, 1, '', 6, NULL, NULL, 1, 0, 1, NULL, 0 FROM TRANSACTIONSTABLE;");
        Assert.Equal(BluecoinsWrite.Postponed, await WriteAsync(person, before: () =>
        {
            UploadFromPhone(folder, offline, first, 5);
            api.Drive.ShareToEdit(folder);
        }));
        Assert.Equal(offline, api.Drive.Files(folder).Copy);
        Assert.Equal(BluecoinsCheck.Synced, await TickAsync(person, later: true));
        Assert.Equal(BluecoinsWrite.Written, await WriteAsync(person));
        var sent = Ids();

        // Without having seen it, the phone uploads its own over it.
        UploadFromPhone(folder, BluecoinsCopy.Edit(offline, second, "UPDATE TRANSACTIONSTABLE SET amount = -5000000 WHERE transactionsTableID = 2;"), second, 4);
        Assert.Equal(BluecoinsCheck.Synced, await TickAsync(person, later: true));
        Assert.Equal(["Almuerzo Waiting"], await OutgoingAsync(person), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(BluecoinsWrite.Written, await WriteAsync(person));
        Assert.Equal(sent, Ids());
        Assert.Equal(["-5000000"], BluecoinsCopy.Query(api.Drive.Files(folder).Copy, "SELECT amount FROM TRANSACTIONSTABLE WHERE transactionsTableID = 2"));
        Assert.Equal(-10m - 99m - 12.5m - 5m, await person.BalanceAsync(bank));

        IReadOnlyList<string> Ids() => BluecoinsCopy.Query(api.Drive.Files(folder).Copy, "SELECT transactionsTableID FROM TRANSACTIONSTABLE ORDER BY transactionsTableID");
    }

    [Fact]
    public async Task A_copy_that_is_not_known_is_not_touched_and_turning_it_off_gives_back_what_never_left()
    {
        var (person, folder, bank, _) = await StartWritingAsync();
        await person.SpendAsync(bank, 12.5m, description: "Cena", occurredOn: Today);

        // Something in the copy runs on its own: it can be read, but not written without knowing what it would do.
        var change = Change + 60_000;
        var odd = BluecoinsCopy.Edit(api.Drive.Files(folder).Copy, change, "CREATE TRIGGER extra AFTER INSERT ON ITEMTABLE BEGIN DELETE FROM LABELSTABLE; END;");
        UploadFromPhone(folder, odd, change, 5);
        api.Drive.ShareToEdit(folder);
        Assert.Equal(BluecoinsCheck.Synced, await TickAsync(person, later: true));
        Assert.Equal(BluecoinsWrite.Refused, await WriteAsync(person));
        Assert.Equal(odd, api.Drive.Files(folder).Copy);
        Assert.Contains("No pudimos enviar tus movimientos a Bluecoins", await NoticesAsync(person));

        // Taken to be sent and stopped halfway, it is not of the person until it is turned off.
        change += 60_000;
        UploadFromPhone(folder, BluecoinsCopy.Edit(odd, change, "DROP TRIGGER extra;"), change, 4);
        Assert.Equal(BluecoinsCheck.Synced, await TickAsync(person, later: true));
        Assert.Equal(BluecoinsWrite.Unavailable, await WriteAsync(person, before: () => api.Drive.Outage(folder, true)));
        Assert.False(await IsEditableAsync());
        api.Drive.Outage(folder, false);
        Assert.False((await ReadAsync(await TurnWritingAsync(person, false))).GetProperty("isWriting").GetBoolean());
        Assert.True(await IsEditableAsync());
        Assert.Null(await WriteAsync(person));

        async Task<bool> IsEditableAsync() => (await person.TransactionsAsync()).GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("description").GetString() == "Cena").GetProperty("isEditable").GetBoolean();
    }

    private static Task<HttpResponseMessage> EditAsync(Writing writing, Guid id, decimal amount, Guid category) => writing.Person.Client.PatchAsJsonAsync(
        $"{Books.TransactionsUrl(writing.Person.PersonalWorkspaceId)}/{id}",
        new { type = "expense", accountId = writing.Bank, amount, categoryId = category, occurredOn = Today, description = "Almuerzo" });

    private static IReadOnlyList<string> Amounts(byte[] copy) => BluecoinsCopy.Query(copy, "SELECT amount FROM TRANSACTIONSTABLE WHERE transactionsTableID > 1 ORDER BY 1");

    [Fact]
    public async Task What_is_edited_or_voided_while_the_copy_is_being_made_goes_as_it_ended_up()
    {
        var writing = await StartWritingAsync();
        var (person, folder, bank, savings) = writing;
        var food = await person.CategoryIdAsync("Supermercado");
        var lunch = (await person.SpendAsync(bank, 12.5m, description: "Almuerzo", occurredOn: Today)).Id();
        var phone = api.Drive.Files(folder).Copy;

        api.WhileWriting = async () => (await EditAsync(writing, lunch, 80m, food)).EnsureSuccessStatusCode();
        Assert.Equal(BluecoinsWrite.Postponed, await WriteAsync(person));
        Assert.Equal(phone, api.Drive.Files(folder).Copy);
        Assert.Equal(["Almuerzo waiting"], await OutgoingAsync(person));

        var second = (await person.SpendAsync(bank, 7m, description: "Anulado", occurredOn: Today)).Id();
        api.WhileWriting = async () => (await person.Client.PostAsJsonAsync($"{Books.TransactionsUrl(person.PersonalWorkspaceId)}/{second}/void", new { reason = "x" })).EnsureSuccessStatusCode();
        Assert.Equal(BluecoinsWrite.Postponed, await WriteAsync(person));

        // One more, whose fee was charged and then taken away: nothing holds it any more.
        var transfer = (await person.TransferAsync(bank, savings, 20m, occurredOn: Today)).Id();
        (await person.EditTransferAsync(transfer, bank, savings, 20m, fee: 2m, occurredOn: Today)).EnsureSuccessStatusCode();
        (await person.EditTransferAsync(transfer, bank, savings, 20m, occurredOn: Today)).EnsureSuccessStatusCode();

        Assert.Equal(BluecoinsWrite.Written, await WriteAsync(person));
        Assert.Equal(["-20000000", "-80000000", "20000000"], Amounts(api.Drive.Files(folder).Copy).Order(StringComparer.Ordinal));
        Assert.Equal(-10m - 99m - 80m - 20m, await person.BalanceAsync(bank));
        Assert.Equal("ledger.transaction.owned_by_module", await Accounts.CodeOfAsync(await EditAsync(writing, lunch, 90m, food)));
    }

    [Fact]
    public async Task A_send_that_fails_neither_takes_an_earlier_one_for_arrived_nor_pushes_out_the_copies_of_the_phone()
    {
        var (person, folder, bank, _) = await StartWritingAsync();
        var phone = api.Drive.Files(folder).Copy;
        await person.SpendAsync(bank, 12.5m, description: "Primero", occurredOn: Today);
        Assert.Equal(BluecoinsWrite.Written, await WriteAsync(person));
        await person.SpendAsync(bank, 20m, description: "Segundo", occurredOn: Today);
        api.Drive.Age(folder);
        for (var attempt = 0; attempt < 4; attempt++)
        {
            Assert.Equal(BluecoinsWrite.Unavailable, await WriteAsync(person, before: () => api.Drive.Outage(folder, true)));
            api.Drive.Outage(folder, false);
            await ReadAsync(await AskAsync(person, new { }));
            Assert.Equal(BluecoinsCheck.Synced, await TickAsync(person));
        }

        Assert.Equal(["Primero sent", "Segundo waiting"], await OutgoingAsync(person));
        var kept = Assert.Single((await person.Client.GetFromJsonAsync<JsonElement>(Url(person, "/originals"))).EnumerateArray());
        Assert.Equal(phone, await person.Client.GetByteArrayAsync(Url(person, $"/originals/{kept.Id()}")));

        // The phone never saw the first one and uploads its own: both end up there.
        UploadFromPhone(folder, BluecoinsCopy.Edit(phone, Change + 60_000, ""), Change + 60_000, 0);
        api.Drive.ShareToEdit(folder);
        Assert.Equal(BluecoinsCheck.Synced, await TickAsync(person, later: true));
        api.Drive.Age(folder);
        Assert.Equal(BluecoinsWrite.Written, await WriteAsync(person));
        Assert.Equal(["-12500000", "-20000000"], Amounts(api.Drive.Files(folder).Copy).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Only_those_whose_folder_is_due_are_visited()
    {
        var (due, resting) = ((await StartWritingAsync()).Person, (await StartWritingAsync()).Person);
        await ReadAsync(await AskAsync(due, new { }));

        var people = (await api.ExecuteAsync(services => services.GetRequiredService<IQueryHandler<ListBluecoinsPeopleQuery, IReadOnlyList<WorkspaceMembershipInfo>>>()
            .HandleAsync(new ListBluecoinsPeopleQuery(), CancellationToken.None))).Value;

        Assert.Equal(due.PersonalWorkspaceId, Assert.Single(people, person => person.UserId == due.UserId).WorkspaceId);
        Assert.DoesNotContain(people, person => person.UserId == resting.UserId);
    }
}
