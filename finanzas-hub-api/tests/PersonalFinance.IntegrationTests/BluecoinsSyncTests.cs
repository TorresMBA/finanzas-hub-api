using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using PersonalFinance.Api.Controllers;
using PersonalFinance.IntegrationTests.Support;

namespace PersonalFinance.IntegrationTests;

/// <summary>Keeping the books of a person as their Bluecoins says. The copies are made here, with invented data.</summary>
[Collection(ApiCollection.Name)]
public class BluecoinsSyncTests(ApiFixture api)
{
    private sealed record Setup(TestAccount Person, Guid Bank, Guid Savings, Guid Dollars);

    private static string Url(TestAccount person, string path) => $"/api/v1/workspaces/{person.PersonalWorkspaceId}/bluecoins/{path}";

    private static Task<HttpResponseMessage> SendAsync(TestAccount person, string path, byte[] copy, string? key = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Url(person, path)) { Content = new ByteArrayContent(copy) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.Add(ApiControllerBase.IdempotencyKeyHeader, key ?? Guid.NewGuid().ToString());
        return person.Client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> TrySyncAsync(TestAccount person, byte[] copy, int hour, string more = "") =>
        SendAsync(person, $"sync?copiedAt=2026-10-10T{hour:00}:00:00Z{more}", copy);

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<JsonElement> SyncAsync(TestAccount person, byte[] copy, int hour, string more = "") => await ReadAsync(await TrySyncAsync(person, copy, hour, more));

    private static async Task<JsonElement> PreviewAsync(TestAccount person, byte[] copy) => await ReadAsync(await SendAsync(person, "preview", copy));

    /// <summary>The counts that are not zero, like "new 2, pending 1".</summary>
    private static string Counts(JsonElement response) => string.Join(", ", response.GetProperty("counts").EnumerateObject()
        .Where(count => count.Name is "new" or "edited" or "voided" or "restored" or "matched" or "pending" or "missing" or "unchanged" && count.Value.GetInt32() > 0)
        .Select(count => $"{count.Name} {count.Value.GetInt32()}"));

    private static List<string?> Reasons(JsonElement response, string list = "waiting") =>
        response.GetProperty(list).EnumerateArray().Where(change => change.GetProperty("reason").ValueKind != JsonValueKind.Null).Select(change => change.GetProperty("reason").GetString()).ToList();

    private static async Task MapAsync(TestAccount person, object mappings) =>
        Assert.Equal(HttpStatusCode.NoContent, (await person.Client.PutAsJsonAsync(Url(person, "mappings"), mappings)).StatusCode);

    /// <summary>A person whose accounts and categories are already those of the invented Bluecoins.</summary>
    private async Task<Setup> StartAsync()
    {
        var person = await api.RegisterWithActiveWorkspaceAsync("Brian");
        var (bank, savings, dollars) = ((await person.OpenAccountAsync("BCP")).Id(), (await person.OpenAccountAsync("Ahorro")).Id(), (await person.OpenAccountAsync("Dólares", currency: "USD")).Id());
        await MapAsync(person, new
        {
            accounts = new[] { new { externalId = "1", accountId = bank }, new { externalId = "2", accountId = savings }, new { externalId = "3", accountId = dollars } },
            categories = new[]
            {
                new { externalId = "8", isIncome = false, categoryId = await person.CategoryIdAsync("Supermercado") },
                new { externalId = "9", isIncome = true, categoryId = await person.CategoryIdAsync("Sueldo") }
            }
        });
        return new Setup(person, bank, savings, dollars);
    }

    private static async Task<(decimal Bank, decimal Savings, decimal Dollars)> BalancesAsync(Setup setup) =>
        (await setup.Person.BalanceAsync(setup.Bank), await setup.Person.BalanceAsync(setup.Savings), await setup.Person.BalanceAsync(setup.Dollars));

    /// <summary>The two places agree on every account, but for what is listed as waiting.</summary>
    private static async Task AssertExplainedAsync(TestAccount person, byte[] copy, decimal notSynced = 0, decimal onlyHere = 0)
    {
        var balances = (await PreviewAsync(person, copy)).GetProperty("balances").EnumerateArray().ToList();
        Assert.All(balances, account => Assert.Equal(0m, account.Money("unexplained")));
        Assert.All(balances, account => Assert.Equal(account.Money("bluecoins") - account.Money("finanzasHub"), account.Money("notSynced") - account.Money("onlyHere")));
        Assert.Equal((notSynced, onlyHere), (balances.Sum(account => account.Money("notSynced")), balances.Sum(account => account.Money("onlyHere"))));
    }

    [Fact]
    public async Task What_is_new_is_registered_once_and_what_has_no_account_or_category_waits_without_stopping_the_rest()
    {
        var person = await api.RegisterWithActiveWorkspaceAsync("Brian");
        var stranger = await api.RegisterWithActiveWorkspaceAsync("Juan");
        var (bank, savings) = ((await person.OpenAccountAsync("Banco de prueba")).Id(), (await person.OpenAccountAsync("Ahorro")).Id());
        var copy = BluecoinsCopy.Of(
            new BluecoinsRow(1, 2, 1000m, Day: "2026-09-01"), new BluecoinsRow(2, 3, -13.499999m) { Label = "con amigos" }, new BluecoinsRow(3, 4, 500m, Category: 9, Item: "Sueldo"),
            new BluecoinsRow(4, 5, -200m, Pair: 5) { Label = "ahorro" }, new BluecoinsRow(5, 5, 200m, Account: 2, Pair: 4),
            new BluecoinsRow(6, 3, -34m, Account: 3, Currency: "USD", Rate: 0.25m), new BluecoinsRow(7, 3, -99m) { Deleted = true });

        // Seen before choosing anything: everything waits, the account of the same name is suggested and nothing was written.
        var first = await PreviewAsync(person, copy);
        Assert.Equal("pending 5", Counts(first));
        var accounts = first.GetProperty("accounts").EnumerateArray().ToDictionary(account => account.GetProperty("externalId").GetString()!);
        Assert.Equal((bank.ToString(), JsonValueKind.Null), (accounts["1"].GetProperty("suggestedAccountId").GetString(), accounts["1"].GetProperty("accountId").ValueKind));
        Assert.Equal("bluecoins.not_configured", await Accounts.CodeOfAsync(await TrySyncAsync(person, copy, 1)));

        // An account of someone else does not exist, and one account is not two of Bluecoins.
        object Choose(params (string External, Guid Own)[] chosen) => new { accounts = chosen.Select(choice => new { externalId = choice.External, accountId = choice.Own }) };
        var theirs = (await stranger.OpenAccountAsync("Suya")).Id();
        Assert.Equal("imports.account_not_found", await Accounts.CodeOfAsync(await person.Client.PutAsJsonAsync(Url(person, "mappings"), Choose(("1", theirs)))));
        Assert.Equal("bluecoins.account_taken", await Accounts.CodeOfAsync(await person.Client.PutAsJsonAsync(Url(person, "mappings"), Choose(("1", bank), ("2", bank)))));
        await MapAsync(person, Choose(("1", bank), ("2", savings)));
        await MapAsync(person, new { categories = new[] { new { externalId = "8", isIncome = false, categoryId = await person.CategoryIdAsync("Supermercado") } } });

        // The salary has no category and the dollars no account: they wait.
        var synced = await SyncAsync(person, copy, 1);
        Assert.Equal("new 3, pending 2", Counts(synced));
        Assert.Equal(["needsAccount", "needsCategory"], Reasons(synced).Order());
        Assert.Equal((786.50m, 200m), (await person.BalanceAsync(bank), await person.BalanceAsync(savings)));

        // An account in soles is not the one in dollars.
        var soles = (await person.OpenAccountAsync("Otra")).Id();
        await MapAsync(person, Choose(("3", soles)));
        Assert.Equal(["currencyMismatch", "needsCategory"], Reasons(await PreviewAsync(person, copy), "changes").Order());

        // Choosing what was missing brings them, with the same copy. Then there is nothing left to do.
        var dollars = (await person.OpenAccountAsync("Dólares", currency: "USD")).Id();
        await MapAsync(person, Choose(("3", dollars)));
        await MapAsync(person, new { categories = new[] { new { externalId = "9", isIncome = true, categoryId = await person.CategoryIdAsync("Sueldo") } } });
        Assert.Equal("new 2, unchanged 3", Counts(await SyncAsync(person, copy, 1)));
        Assert.Equal("unchanged 5", Counts(await SyncAsync(person, copy, 2)));
        Assert.Equal((1286.50m, 200m, -8.50m), (await person.BalanceAsync(bank), await person.BalanceAsync(savings), await person.BalanceAsync(dollars)));
        await AssertExplainedAsync(person, copy);

        // It belongs to Bluecoins: here it is neither edited nor voided, and nobody else has it.
        var lunch = (await person.TransactionsAsync("?search=Almuerzo&type=expense")).GetProperty("items").EnumerateArray().First(item => item.Money("amount") == 13.50m);
        var voided = await person.Client.PostAsJsonAsync($"{Books.TransactionsUrl(person.PersonalWorkspaceId)}/{lunch.Id()}/void", new { reason = "no" });
        Assert.Equal("ledger.transaction.owned_by_module", await Accounts.CodeOfAsync(voided));
        Assert.Equal("pending 5", Counts(await PreviewAsync(stranger, copy)));
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.Client.PutAsJsonAsync(Url(person, "mappings"), Choose(("1", theirs)))).StatusCode);
    }

    [Fact]
    public async Task An_edit_changes_the_same_movement_a_deletion_voids_it_and_it_can_come_back()
    {
        var setup = await StartAsync();
        BluecoinsRow lunch = new(1, 3, -10m), gift = new(2, 3, -20m, Item: "Regalo"), outgoing = new(3, 5, -100m, Pair: 4), incoming = new(4, 5, 100m, Account: 2, Pair: 3), salary = new(5, 4, 500m, Category: 9);
        await SyncAsync(setup.Person, BluecoinsCopy.Of(lunch, gift, outgoing, incoming, salary), 1);
        Assert.Equal((370m, 100m, 0m), await BalancesAsync(setup));
        async Task<List<Guid>> IdsAsync() => (await setup.Person.TransactionsAsync()).GetProperty("items").EnumerateArray().Select(item => item.Id()).Order().ToList();
        var ids = await IdsAsync();

        // The amount, the account and the day of one, and the transfer turned around: the same operations, with the new values.
        var edited = BluecoinsCopy.Of(
            lunch with { Soles = -15m, Account = 2, Day = "2026-10-06", Item = "Cena" }, gift, outgoing with { Soles = 40m }, incoming with { Soles = -40m }, salary);
        Assert.Equal("edited 2, unchanged 2", Counts(await SyncAsync(setup.Person, edited, 2)));
        Assert.Equal((520m, -55m, 0m), await BalancesAsync(setup));
        Assert.Equal(ids, await IdsAsync());

        // Deleted: voided, not erased. Back again: the same one, in force.
        var deleted = BluecoinsCopy.Of(lunch with { Deleted = true }, gift, outgoing with { Deleted = true }, incoming with { Deleted = true }, salary);
        Assert.Equal("voided 2, unchanged 2", Counts(await SyncAsync(setup.Person, deleted, 3, "&confirmedRemovals=2")));
        Assert.Equal((480m, 0m, 0m), await BalancesAsync(setup));
        Assert.Equal("unchanged 4", Counts(await SyncAsync(setup.Person, deleted, 4)));
        Assert.Equal("restored 2, unchanged 2", Counts(await SyncAsync(setup.Person, BluecoinsCopy.Of(lunch, gift, outgoing, incoming, salary), 5)));
        Assert.Equal((370m, 100m, 0m), await BalancesAsync(setup));
        Assert.Equal(ids, await IdsAsync());

        // An expense that becomes a transfer is another operation; the one before stays voided.
        var changed = BluecoinsCopy.Of(lunch, gift with { Type = 5, Pair = 6 }, new BluecoinsRow(6, 5, 20m, Account: 2, Pair: 2), outgoing, incoming, salary);
        Assert.Equal("edited 1, unchanged 3", Counts(await SyncAsync(setup.Person, changed, 6)));
        Assert.Equal((370m, 120m, 0m), await BalancesAsync(setup));
        await AssertExplainedAsync(setup.Person, changed);

        // One that the copy no longer brings is not voided by itself: it waits, and is told every time.
        var without = BluecoinsCopy.Of(gift with { Type = 5, Pair = 6 }, new BluecoinsRow(6, 5, 20m, Account: 2, Pair: 2), outgoing, incoming, salary);
        Assert.Equal("missing 1, unchanged 3", Counts(await SyncAsync(setup.Person, without, 7, "&confirmedRemovals=1")));
        Assert.Equal("missing 1, unchanged 3", Counts(await SyncAsync(setup.Person, without, 8)));
        Assert.Equal((370m, 120m, 0m), await BalancesAsync(setup));
        await AssertExplainedAsync(setup.Person, without, notSynced: 10m);

        // Half a transfer deleted is not understood: the movement stays as it was.
        var half = BluecoinsCopy.Of(lunch, gift with { Type = 5, Pair = 6 }, new BluecoinsRow(6, 5, 20m, Account: 2, Pair: 2), outgoing, incoming with { Deleted = true }, salary);
        var broken = await SyncAsync(setup.Person, half, 9);
        Assert.Equal(("pending 1, unchanged 3", "unreadable"), (Counts(broken), Assert.Single(Reasons(broken))));
        Assert.Equal("brokenTransfer", broken.GetProperty("waiting")[0].GetProperty("issue").GetString());
        Assert.Equal((370m, 120m, 0m), await BalancesAsync(setup));
    }

    [Fact]
    public async Task What_was_already_registered_is_linked_only_when_the_person_says_so_and_two_equal_ones_are_still_two()
    {
        var setup = await StartAsync();
        var person = setup.Person;
        var typed = (await person.SpendAsync(setup.Bank, 25m, category: "Vivienda", description: "Lo que escribí", occurredOn: "2026-10-05")).Id();
        await person.TransferAsync(setup.Bank, setup.Savings, 50m, occurredOn: "2026-10-05");
        var copy = BluecoinsCopy.Of(
            new BluecoinsRow(1, 3, -25m), new BluecoinsRow(2, 3, -25m), new BluecoinsRow(3, 5, -50m, Pair: 4), new BluecoinsRow(4, 5, 50m, Account: 2, Pair: 3));

        // Nobody said whether they are the same: they wait, and only the one that has no match goes in.
        Assert.Equal("new 1, matched 2", Counts(await PreviewAsync(person, copy)));
        Assert.Equal("new 1, matched 2", Counts(await SyncAsync(person, copy, 1)));
        Assert.Equal((-100m, 50m, 0m), await BalancesAsync(setup));
        Assert.Equal("matched 2, unchanged 1", Counts(await SyncAsync(person, copy, 1, "&matches=link")));
        Assert.Equal("unchanged 3", Counts(await SyncAsync(person, copy, 1)));
        Assert.Equal((-100m, 50m, 0m), await BalancesAsync(setup));
        await AssertExplainedAsync(person, copy);

        // The one that was linked keeps what the person wrote until Bluecoins changes it.
        async Task<string?> DescriptionAsync() => (await person.Client.GetFromJsonAsync<JsonElement>($"{Books.TransactionsUrl(person.PersonalWorkspaceId)}/{typed}")).GetProperty("description").GetString();
        Assert.Equal("Lo que escribí", await DescriptionAsync());

        // What a shared expense depends on is not taken over, nor registered twice.
        var juan = await api.RegisterAsync("Juan", invitationToken: await api.InviteAsync(person, person.PersonalWorkspaceId, "juan-bluecoins@example.com"), email: "juan-bluecoins@example.com");
        var groups = $"/api/v1/workspaces/{person.PersonalWorkspaceId}/shared-groups";
        var group = await ReadAsync(await person.Client.PostAsJsonAsync(groups, new { name = "Depa", memberUserIds = new[] { juan.UserId } }));
        await ReadAsync(await person.Client.PostWithKeyAsync($"{groups}/{group.GetProperty("group").Id()}/expenses", new
        {
            description = "Gas", totalAmount = 30m, paidByUserId = person.UserId, splitType = "equal", occurredOn = "2026-10-05", accountId = setup.Bank,
            categoryId = await person.CategoryIdAsync("Supermercado"), participants = new[] { new { userId = person.UserId }, new { userId = juan.UserId } }
        }));
        var shared = await PreviewAsync(person, BluecoinsCopy.Of(new BluecoinsRow(8, 3, -30m)));
        Assert.Equal("usedElsewhere", Assert.Single(Reasons(shared, "changes")));

        // An account that started with money here does not get a second opening balance.
        var opened = (await person.OpenAccountAsync("Con saldo", 300m)).Id();
        await MapAsync(person, new { accounts = new[] { new { externalId = "1", accountId = (Guid?)null }, new { externalId = "2", accountId = (Guid?)opened } } });
        await MapAsync(person, new { accounts = new[] { new { externalId = "1", accountId = setup.Bank } } });
        var opening = await SyncAsync(person, BluecoinsCopy.Of(new BluecoinsRow(1, 3, -25m), new BluecoinsRow(2, 3, -25m), new BluecoinsRow(9, 2, 280m, Account: 2, Day: "2026-09-01")), 2, "&confirmedRemovals=1");
        Assert.Equal(("pending 1, missing 1, unchanged 2", "openingBalanceExists"), (Counts(opening), Assert.Single(Reasons(opening))));
        Assert.Equal(300m, await person.BalanceAsync(opened));
    }

    [Fact]
    public async Task An_older_copy_too_many_deletions_and_two_at_once_do_no_harm()
    {
        var setup = await StartAsync();
        var rows = Enumerable.Range(1, 30).Select(id => new BluecoinsRow(id, 3, -1m, Item: $"Café {id}")).ToArray();

        // Two at once on the same copy: one waits for the other, and each movement is registered once.
        var responses = await Task.WhenAll(TrySyncAsync(setup.Person, BluecoinsCopy.Of(rows), 5), TrySyncAsync(setup.Person, BluecoinsCopy.Of(rows), 5));
        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        Assert.Equal((-30m, 0m, 0m), await BalancesAsync(setup));

        Assert.Equal("bluecoins.copy_older", await Accounts.CodeOfAsync(await TrySyncAsync(setup.Person, BluecoinsCopy.Of(rows[..1]), 4)));
        Assert.Equal("bluecoins.copy_date_invalid", await Accounts.CodeOfAsync(await SendAsync(setup.Person, "sync?copiedAt=2099-01-01T00:00:00Z", BluecoinsCopy.Of(rows))));
        Assert.Equal("bluecoins.not_a_backup", await Accounts.CodeOfAsync(await TrySyncAsync(setup.Person, [1, 2, 3], 6)));

        // One of thirty is less than 5 %; two deleted and one gone are more, and the number has to be the one that was seen.
        rows[0] = rows[0] with { Deleted = true };
        Assert.Equal("voided 1, unchanged 29", Counts(await SyncAsync(setup.Person, BluecoinsCopy.Of(rows), 6)));
        (rows[1], rows[2]) = (rows[1] with { Deleted = true }, rows[2] with { Deleted = true });
        var copy = BluecoinsCopy.Of(rows[..29]);
        var counts = (await PreviewAsync(setup.Person, copy)).GetProperty("counts");
        Assert.Equal((3, true), (counts.GetProperty("removals").GetInt32(), counts.GetProperty("needsConfirmation").GetBoolean()));
        Assert.Equal("bluecoins.too_many_removals", await Accounts.CodeOfAsync(await TrySyncAsync(setup.Person, copy, 7)));
        Assert.Equal("bluecoins.too_many_removals", await Accounts.CodeOfAsync(await TrySyncAsync(setup.Person, copy, 7, "&confirmedRemovals=2")));
        Assert.Equal((-29m, 0m, 0m), await BalancesAsync(setup));
        Assert.Equal("voided 2, missing 1, unchanged 27", Counts(await SyncAsync(setup.Person, copy, 7, "&confirmedRemovals=3")));
        Assert.Equal((-27m, 0m, 0m), await BalancesAsync(setup));
    }
}
