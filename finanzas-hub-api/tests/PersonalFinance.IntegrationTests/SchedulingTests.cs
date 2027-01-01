using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PersonalFinance.BuildingBlocks.Application.Messaging;
using PersonalFinance.BuildingBlocks.Application.Security;
using PersonalFinance.Infrastructure.Security;
using PersonalFinance.IntegrationTests.Support;
using PersonalFinance.Modules.Scheduling.Application;

namespace PersonalFinance.IntegrationTests;

/// <summary>Scheduled and recurring movements: what the calendar shows, what the cycle registers and who sees it.</summary>
[Collection(ApiCollection.Name)]
public class SchedulingTests(ApiFixture api)
{
    private static string Url(Guid workspaceId, string path) => $"/api/v1/workspaces/{workspaceId}/{path}";

    private static async Task<JsonElement> CalendarAsync(TestAccount person, DateOnly from, DateOnly to, Guid? workspaceId = null) =>
        await person.Client.GetFromJsonAsync<JsonElement>(Url(workspaceId ?? person.PersonalWorkspaceId, $"calendar?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}"));

    private static JsonElement? Item(JsonElement calendar, string description) =>
        calendar.GetProperty("items").EnumerateArray().Cast<JsonElement?>().SingleOrDefault(item => item!.Value.GetProperty("description").GetString() == description);

    private static async Task<JsonElement> ScheduleAsync(
        TestAccount person, Guid accountId, string description, decimal amount, string frequency, DateOnly startsOn, string postingMode, int? reminderDaysBefore = null)
    {
        var response = await person.Client.PostAsJsonAsync(Url(person.PersonalWorkspaceId, "recurring-rules"), new
        {
            type = "expense", accountId, categoryId = await person.CategoryIdAsync("Vivienda"), amount, description, frequency,
            startsOn = startsOn.ToString("yyyy-MM-dd"), postingMode, reminderDaysBefore
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    /// <summary>What the Worker does for one person: finds them among the owners, acts as them and runs what is due.</summary>
    private Task<RunScheduleResponse> RunCycleAsync(TestAccount person) => api.ExecuteAsync(async services =>
    {
        var owners = await services.GetRequiredService<IQueryHandler<ListScheduleOwnersQuery, IReadOnlyList<ScheduleOwner>>>()
            .HandleAsync(new ListScheduleOwnersQuery(), CancellationToken.None);
        var owner = owners.Value.Single(candidate => candidate.UserId == person.UserId && candidate.WorkspaceId == person.PersonalWorkspaceId);
        var actor = services.GetRequiredService<IActorContextInitializer>();
        actor.ActAs(owner.UserId, ActorType.System, "Worker");
        actor.EnterWorkspace(new WorkspaceMembershipInfo(owner.WorkspaceId, owner.UserId, owner.Role, owner.BaseCurrency, owner.TimeZone));
        var result = await services.GetRequiredService<ICommandHandler<RunScheduleCommand, RunScheduleResponse>>()
            .HandleAsync(new RunScheduleCommand(), CancellationToken.None);
        return result.Value;
    });

    [Fact]
    public async Task A_monthly_rule_shows_in_the_months_to_come_is_registered_once_on_its_day_and_reminds_the_day_before()
    {
        var brian = await api.RegisterWithActiveWorkspaceAsync("Brian");
        var workspaceId = brian.PersonalWorkspaceId;
        var juanEmail = Accounts.NewEmail("juan");
        var juan = await api.RegisterAsync("Juan", invitationToken: await api.InviteAsync(brian, workspaceId, juanEmail), email: juanEmail);
        var bcp = await brian.OpenAccountAsync("BCP", 1000m);

        // The day it is for the workspace, which is not always the day it is in UTC.
        var utcToday = DateOnly.FromDateTime(DateTime.UtcNow);
        var today = (await CalendarAsync(brian, utcToday.AddDays(-1), utcToday.AddDays(1))).GetProperty("today").GetDateTime() is var date
            ? DateOnly.FromDateTime(date)
            : utcToday;

        var rent = await ScheduleAsync(brian, bcp.Id(), "Alquiler", 300m, "monthly", today, "automatic");
        var gym = await ScheduleAsync(brian, bcp.Id(), "Gimnasio", 50m, "once", today.AddDays(1), "confirm", reminderDaysBefore: 1);
        var insurance = await ScheduleAsync(brian, bcp.Id(), "Seguro", 80m, "once", today.AddDays(-3), "automatic");

        var nextMonth = Item(await CalendarAsync(brian, today.AddMonths(1).AddDays(-1), today.AddMonths(1).AddDays(1)), "Alquiler");
        Assert.Equal(("scheduled", true, 300m), (
            nextMonth!.Value.GetProperty("status").GetString(), nextMonth.Value.GetProperty("isRecurring").GetBoolean(), nextMonth.Value.Money("amount")));

        // The cycle runs twice, as when two processes overlap: the rent is registered once and the reminder said once.
        Assert.Equal(new RunScheduleResponse(1, 0, 1), await RunCycleAsync(brian));
        Assert.Equal(new RunScheduleResponse(0, 0, 0), await RunCycleAsync(brian));
        Assert.Equal(700m, await brian.BalanceAsync(bcp.Id()));
        Assert.Equal(["Alquiler"], (await brian.TransactionsAsync("?type=expense")).Descriptions());
        var notices = (await brian.Client.GetFromJsonAsync<JsonElement>("/api/v1/me/notifications")).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(("bills", "Pago programado: Gimnasio"), (Assert.Single(notices).GetProperty("category").GetString(), notices[0].GetProperty("title").GetString()));

        // What was due before today is not made up for: it waits for Brian, and counts in what is still to be paid.
        var calendar = await CalendarAsync(brian, today.AddDays(-3), today.AddDays(1));
        Assert.Equal(("confirmed", "pending", "scheduled"), (
            Item(calendar, "Alquiler")!.Value.GetProperty("status").GetString(), Item(calendar, "Seguro")!.Value.GetProperty("status").GetString(),
            Item(calendar, "Gimnasio")!.Value.GetProperty("status").GetString()));
        Assert.Equal((130m, 570m), (calendar.Money("pendingExpenses"), calendar.Money("projectedBalance")));
        Assert.Contains((await brian.DashboardAsync(today.ToString("yyyy-MM"))).GetProperty("upcoming").EnumerateArray(), payment => payment.GetProperty("description").GetString() == "Gimnasio");

        // Confirming registers it with the real amount; asking again registers nothing more.
        var confirmUrl = Url(workspaceId, $"recurring-rules/{insurance.Id()}/occurrences/{today.AddDays(-3):yyyy-MM-dd}/confirm");
        Assert.Equal(HttpStatusCode.NoContent, (await brian.Client.PostAsJsonAsync(confirmUrl, new { amount = 85m })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await brian.Client.PostAsJsonAsync(confirmUrl, new { amount = 85m })).StatusCode);
        Assert.Equal(615m, await brian.BalanceAsync(bcp.Id()));

        var gymUrl = Url(workspaceId, $"recurring-rules/{gym.Id()}/occurrences/{today.AddDays(1):yyyy-MM-dd}");
        Assert.Equal("scheduling.occurrence.in_future", await Accounts.CodeOfAsync(await brian.Client.PostAsJsonAsync($"{gymUrl}/confirm", new { })));
        Assert.Equal(HttpStatusCode.NoContent, (await brian.Client.PostAsync($"{gymUrl}/skip", null)).StatusCode);
        Assert.Null(Item(await CalendarAsync(brian, today, today.AddDays(1)), "Gimnasio"));

        // Another member of the workspace sees none of it and cannot touch it.
        Assert.Empty((await juan.Client.GetFromJsonAsync<JsonElement>(Url(workspaceId, "recurring-rules"))).EnumerateArray());
        Assert.Empty((await CalendarAsync(juan, today.AddDays(-3), today.AddMonths(1), workspaceId)).GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await juan.Client.PostAsync(Url(workspaceId, $"recurring-rules/{rent.Id()}/end"), null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await juan.Client.PostAsync(Url(workspaceId, $"recurring-rules/{rent.Id()}/occurrences/{today.AddMonths(1):yyyy-MM-dd}/skip"), null)).StatusCode);
        Assert.Equal(new RunScheduleResponse(0, 0, 0), await api.ExecuteAsync(async services =>
        {
            // The cycle runs once per person, in their personal workspace. Juan's finds nothing of Brian's to run.
            var owners = await services.GetRequiredService<IQueryHandler<ListScheduleOwnersQuery, IReadOnlyList<ScheduleOwner>>>().HandleAsync(new ListScheduleOwnersQuery(), CancellationToken.None);
            var owner = owners.Value.Single(candidate => candidate.UserId == juan.UserId && candidate.WorkspaceId == juan.PersonalWorkspaceId);
            var actor = services.GetRequiredService<IActorContextInitializer>();
            actor.ActAs(owner.UserId, ActorType.System, "Worker");
            actor.EnterWorkspace(new WorkspaceMembershipInfo(owner.WorkspaceId, owner.UserId, owner.Role, owner.BaseCurrency, owner.TimeZone));
            return (await services.GetRequiredService<ICommandHandler<RunScheduleCommand, RunScheduleResponse>>().HandleAsync(new RunScheduleCommand(), CancellationToken.None)).Value;
        }));
    }

    [Fact]
    public async Task Editing_a_rule_changes_what_is_to_come_and_not_what_it_registered_and_nobody_else_can()
    {
        var brian = await api.RegisterWithActiveWorkspaceAsync("Brian");
        var juan = await api.RegisterWithActiveWorkspaceAsync("Juan");
        var bcp = await brian.OpenAccountAsync("BCP", 1000m);
        var yape = await brian.OpenAccountAsync("Yape", 500m);
        var juans = await juan.OpenAccountAsync("Interbank", 100m);
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(-5));
        var rent = await ScheduleAsync(brian, bcp.Id(), "Alquiler", 300m, "monthly", today, "automatic");
        Assert.Equal(1, (await RunCycleAsync(brian)).Posted);

        var category = await brian.CategoryIdAsync("Vivienda");
        var url = Url(brian.PersonalWorkspaceId, $"recurring-rules/{rent.Id()}");
        object Terms(Guid accountId, DateOnly? startsOn = null) => new
        {
            accountId, categoryId = category, amount = 350m, description = "Alquiler nuevo", frequency = "monthly", startsOn = startsOn?.ToString("yyyy-MM-dd"), postingMode = "confirm"
        };

        // An account of someone else does not exist for Brian, nor does the rule for Juan, not even from his own workspace.
        Assert.Equal("scheduling.account_not_found", await Accounts.CodeOfAsync(await brian.Client.PatchAsJsonAsync(url, Terms(juans.Id()))));
        Assert.Equal(HttpStatusCode.NotFound, (await juan.Client.PatchAsJsonAsync(url, Terms(juans.Id()))).StatusCode);
        Assert.Equal("scheduling.rule.not_found", await Accounts.CodeOfAsync(
            await juan.Client.PatchAsJsonAsync(Url(juan.PersonalWorkspaceId, $"recurring-rules/{rent.Id()}"), Terms(juans.Id()))));

        // It moves to the day after tomorrow, to another account. What was registered today stays where it was.
        var edited = await brian.Client.PatchAsJsonAsync(url, Terms(yape.Id(), today.AddDays(2)));
        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        Assert.Equal(today.AddDays(2).ToString("yyyy-MM-dd"), (await edited.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("nextDate").GetString());
        Assert.Equal((700m, 500m), (await brian.BalanceAsync(bcp.Id()), await brian.BalanceAsync(yape.Id())));
        var calendar = await CalendarAsync(brian, today, today.AddDays(2));
        Assert.Equal(("confirmed", 300m), (Item(calendar, "Alquiler")!.Value.GetProperty("status").GetString(), Item(calendar, "Alquiler")!.Value.Money("amount")));
        Assert.Equal(("scheduled", 350m, "Yape"), (
            Item(calendar, "Alquiler nuevo")!.Value.GetProperty("status").GetString(), Item(calendar, "Alquiler nuevo")!.Value.Money("amount"),
            Item(calendar, "Alquiler nuevo")!.Value.GetProperty("accountName").GetString()));
        Assert.Equal(new RunScheduleResponse(0, 0, 0), await RunCycleAsync(brian));
    }

    [Fact]
    public async Task A_weekly_and_a_semi_monthly_rule_are_stored_and_show_every_date_of_a_month()
    {
        var brian = await api.RegisterWithActiveWorkspaceAsync("Brian");
        var bcp = await brian.OpenAccountAsync("BCP", 1000m);
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(-5));
        var month = new DateOnly(today.Year, today.Month, 1).AddMonths(1);
        await ScheduleAsync(brian, bcp.Id(), "Mercado", 50m, "weekly", month, "confirm");
        await ScheduleAsync(brian, bcp.Id(), "Quincena", 20m, "semiMonthly", month, "confirm");

        var items = (await CalendarAsync(brian, month, month.AddDays(27))).GetProperty("items").EnumerateArray().ToLookup(
            item => item.GetProperty("description").GetString(), item => item.GetProperty("date").GetString());
        Assert.Equal(Enumerable.Range(0, 4).Select(week => month.AddDays(7 * week).ToString("yyyy-MM-dd")), items["Mercado"]);
        Assert.Contains(month.AddDays(14).ToString("yyyy-MM-dd"), items["Quincena"]);
        var last = month.AddMonths(1).AddDays(-1);
        Assert.NotNull(Item(await CalendarAsync(brian, last, last), "Quincena"));
    }

    [Fact]
    public async Task The_calendar_shows_every_closing_and_payment_day_of_the_cards_and_only_the_next_payment_carries_the_debt()
    {
        var brian = await api.RegisterWithActiveWorkspaceAsync("Brian");
        var visa = await brian.Client.PostWithKeyAsync(Books.AccountsUrl(brian.PersonalWorkspaceId), new
        {
            name = "Visa", type = "creditCard", currency = "PEN", openingBalance = -300m, creditCard = new { creditLimit = 5000m, paymentDay = 5, closingDay = 25 }
        });
        Assert.Equal(HttpStatusCode.Created, visa.StatusCode);
        await brian.OpenCardAsync("Amex", 3000m, paymentDay: 15);
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(-5));

        // A month gone by still shows the cycle, as dates: nothing is owed on a past day.
        var past = new DateOnly(today.Year, today.Month, 1).AddMonths(-2);
        var before = await CalendarAsync(brian, past, past.AddMonths(1).AddDays(-1));
        Assert.Equal((0m, "confirmed"), (Item(before, "Pago de Visa")!.Value.Money("amount"), Item(before, "Pago de Visa")!.Value.GetProperty("status").GetString()));
        Assert.Equal("cardClosing", Item(before, "Corte de Visa")!.Value.GetProperty("kind").GetString());
        Assert.NotNull(Item(before, "Pago de Amex"));

        // From today on: the next payment of the Visa carries its debt and is the only one that counts as to be paid.
        var coming = await CalendarAsync(brian, today, today.AddDays(40));
        var payments = coming.GetProperty("items").EnumerateArray().Where(item => item.GetProperty("description").GetString() == "Pago de Visa").ToList();
        Assert.Equal(300m, payments.First().Money("amount"));
        Assert.All(payments.Skip(1), item => Assert.Equal(0m, item.Money("amount")));
        Assert.Equal(300m, coming.Money("pendingExpenses"));
    }

    [Fact]
    public async Task The_calendar_shows_when_a_goal_and_a_deposit_are_due_only_to_whom_they_belong_and_adds_them_to_nothing()
    {
        var brian = await api.RegisterWithActiveWorkspaceAsync("Brian");
        var workspaceId = brian.PersonalWorkspaceId;
        var (juanEmail, pedroEmail) = (Accounts.NewEmail("juan"), Accounts.NewEmail("pedro"));
        var juan = await api.RegisterAsync("Juan", invitationToken: await api.InviteAsync(brian, workspaceId, juanEmail), email: juanEmail);
        var pedro = await api.RegisterAsync("Pedro", invitationToken: await api.InviteAsync(brian, workspaceId, pedroEmail), email: pedroEmail);
        var bcp = await brian.OpenAccountAsync("BCP", 2000m);
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(-5));

        var goal = await brian.Client.PostAsJsonAsync($"/api/v1/workspaces/{workspaceId}/goals", new
        {
            name = "Viaje", targetAmount = 900m, targetDate = today.AddDays(20).ToString("yyyy-MM-dd"), participantUserIds = new[] { juan.UserId }
        });
        Assert.Equal(HttpStatusCode.Created, goal.StatusCode);
        var goalId = (await goal.Content.ReadFromJsonAsync<JsonElement>()).Id();
        Assert.Equal(HttpStatusCode.Created, (await brian.Client.PostWithKeyAsync(
            $"/api/v1/workspaces/{workspaceId}/goals/{goalId}/contributions", new { amount = 200m, accountId = bcp.Id() })).StatusCode);
        var deposit = await brian.Client.PostWithKeyAsync(Url(workspaceId, "holdings"), new
        {
            type = "termDeposit", name = "Plazo fijo", institution = "Caja Cusco", amount = 1000m, openedOn = today.ToString("yyyy-MM-dd"), fromAccountId = bcp.Id(),
            annualRate = 6m, termDays = 30
        });
        Assert.Equal(HttpStatusCode.Created, deposit.StatusCode);

        var mine = await CalendarAsync(brian, today, today.AddDays(40));
        var trip = Item(mine, "Meta: Viaje")!.Value;
        Assert.Equal(("goalTarget", "scheduled", 700m, today.AddDays(20).ToString("yyyy-MM-dd")), (
            trip.GetProperty("kind").GetString(), trip.GetProperty("status").GetString(), trip.Money("amount"), trip.GetProperty("date").GetString()));
        var matures = Item(mine, "Vence Plazo fijo")!.Value;
        Assert.Equal(("depositMaturity", "Caja Cusco", today.AddDays(30).ToString("yyyy-MM-dd")), (
            matures.GetProperty("kind").GetString(), matures.GetProperty("accountName").GetString(), matures.GetProperty("date").GetString()));
        Assert.True(matures.Money("amount") > 1000m);
        Assert.Equal((0m, 0m), (mine.Money("pendingIncome"), mine.Money("pendingExpenses")));

        // Juan takes part in the goal, not in the deposit. Pedro is only a member of the workspace: he sees neither.
        async Task<JsonElement> OfAsync(TestAccount person) =>
            await person.Client.GetFromJsonAsync<JsonElement>(Url(workspaceId, $"calendar?from={today:yyyy-MM-dd}&to={today.AddDays(40):yyyy-MM-dd}"));
        var juans = await OfAsync(juan);
        Assert.Equal((true, false), (Item(juans, "Meta: Viaje") is not null, Item(juans, "Vence Plazo fijo") is not null));
        Assert.Empty((await OfAsync(pedro)).GetProperty("items").EnumerateArray());

        // An archived goal is no longer expected on any day.
        Assert.True((await brian.Client.PostAsJsonAsync($"/api/v1/workspaces/{workspaceId}/goals/{goalId}/archive", new { })).IsSuccessStatusCode);
        Assert.Null(Item(await CalendarAsync(brian, today, today.AddDays(40)), "Meta: Viaje"));
    }
}
