using PersonalFinance.Modules.Integrations.Domain;

namespace PersonalFinance.UnitTests.Integrations;

/// <summary>What the rows of a Bluecoins backup mean. Every value here is made up.</summary>
public class BluecoinsBackupTests
{
    private const long Bank = 1, Dollars = 2, Card = 3, Food = 10;

    private static BluecoinsTransactionRow Row(
        long id, long type, long micros, long account = Bank, long pair = 0, long state = 6, long? reminder = null, string currency = "PEN", decimal rate = 1, long? split = null,
        string date = "2026-03-31 23:30:00") =>
        new(id, 100, pair == 0 ? id : pair, micros, currency, rate, date, type, type is 3 or 4 ? Food : 0, account, " nota ", state, reminder, split);

    private static BluecoinsBackup Read(params BluecoinsTransactionRow[] rows) => BluecoinsBackup.From(Tables(rows)).Value;

    private static BluecoinsTables Tables(BluecoinsTransactionRow[] rows, decimal bankRate = 1) => new(
        [
            new BluecoinsAccountRow(Bank, "Banco ", 4, "Banco", "PEN", bankRate, false), new BluecoinsAccountRow(Dollars, "Dólares", 4, "Banco", "USD", 0.25m, true),
            new BluecoinsAccountRow(Card, "Tarjeta", 8, "Tarjeta de crédito", "PEN", bankRate, false)
        ],
        [new BluecoinsCategory(Food, "Menú", "Comida")], rows, new Dictionary<long, string> { [100] = "Almuerzo" },
        new[] { (Id: 1L, Name: "trabajo") }.ToLookup(label => label.Id, label => label.Name));

    [Fact]
    public void Amounts_are_exact_in_the_currency_of_the_account_and_the_date_is_the_one_of_the_phone()
    {
        var backup = Read(
            Row(1, 3, -13_499_999), Row(2, 3, -34_000_000, Dollars, currency: "USD", rate: 0.25m), Row(3, 3, -34_000_000, currency: "USD", rate: 0.25m),
            Row(4, 4, 1_500_000_000), Row(5, 2, -250_000_000, Card), Row(6, 2, 0));

        // Stored in soles also when paid in dollars: the account in dollars gets dollars, and the one in soles, soles.
        Assert.Equal(
            [(ImportKind.Expense, 13.50m), (ImportKind.Expense, 8.50m), (ImportKind.Expense, 34m), (ImportKind.Income, 1500m), (ImportKind.OpeningBalance, -250m)],
            backup.Movements.Select(movement => (movement.Kind, movement.Amount)));
        Assert.All(backup.Movements, movement => Assert.Null(movement.Issue));

        var lunch = backup.Movements[0];
        Assert.Equal((new DateOnly(2026, 3, 31), "Almuerzo", "nota", Food), (lunch.OccurredOn, lunch.Description, lunch.Note, lunch.CategoryId));
        Assert.Equal(["trabajo"], lunch.Labels);
        Assert.Equal(("PEN", "Banco", true, true), (backup.BaseCurrency, backup.Accounts[0].Name, backup.Accounts[1].IsHidden, backup.Accounts[2].IsCreditCard));
    }

    [Fact]
    public void Reminders_are_left_out_a_deleted_movement_is_told_and_each_part_of_a_split_is_its_own()
    {
        var backup = Read(Row(1, 3, -10_000_000, reminder: 9, date: "2043-01-01 08:00:00"), Row(2, 3, 0, state: 5), Row(3, 3, -6_000_000, split: 77), Row(4, 3, -4_000_000, split: 77));

        Assert.Equal(1, backup.Reminders);
        Assert.All(backup.Movements, movement => Assert.Null(movement.Issue));
        Assert.Equal([(2L, true, null), (3L, false, 77L), (4L, false, 77L)], backup.Movements.Select(movement => (movement.Id, movement.IsDeleted, movement.SplitId)));
    }

    [Fact]
    public void The_two_rows_of_a_transfer_are_one_movement_and_one_whose_other_half_was_deleted_waits_for_the_person()
    {
        var backup = Read(
            Row(1, 5, 40_000_000, Dollars, pair: 2, currency: "USD", rate: 0.25m), Row(2, 5, -40_000_000, pair: 1),
            Row(3, 5, -7_000_000, pair: 4), Row(4, 5, 7_000_000, Card, pair: 3, state: 5),
            Row(5, 5, -9_000_000, pair: 6, state: 5), Row(6, 5, 9_000_000, Card, pair: 5, state: 5),
            Row(7, 5, -3_000_000, pair: 99));

        Assert.Equal(
            [
                (2L, (long?)1L, false, 40m, (long?)Dollars, (decimal?)10m, (BluecoinsIssue?)null), (3L, null, false, 7m, null, null, BluecoinsIssue.BrokenTransfer),
                (5L, 6L, true, 9m, Card, null, null), (7L, null, false, 3m, null, null, BluecoinsIssue.BrokenTransfer)
            ],
            backup.Movements.Select(movement =>
                (movement.Id, movement.CounterId, movement.IsDeleted, movement.Amount, movement.CounterAccountId, movement.CounterAmount, movement.Issue)));
    }

    [Fact]
    public void What_is_not_known_is_marked_and_a_backup_without_a_clear_base_currency_is_not_read()
    {
        var backup = Read(
            Row(1, 8, -1_000_000), Row(2, 3, -1_000_000, state: 7), Row(3, 3, -1_000_000, reminder: 4), Row(4, 3, -1_000_000, Dollars), Row(5, 3, -1_000_000, currency: "??"),
            Row(6, 3, -1_000_000, account: 50), Row(7, 3, -1_000_000, date: "31/03/2026"), Row(8, 3, 0), Row(9, 3, 1_000_000));

        Assert.Equal(
            [
                BluecoinsIssue.UnknownType, BluecoinsIssue.UnknownState, BluecoinsIssue.UnknownState, BluecoinsIssue.UnknownCurrency, BluecoinsIssue.UnknownCurrency,
                BluecoinsIssue.MissingReference, BluecoinsIssue.InvalidDate, BluecoinsIssue.ZeroAmount, BluecoinsIssue.UnexpectedSign
            ],
            backup.Movements.Select(movement => movement.Issue!.Value));

        Assert.Equal(BluecoinsErrors.UnknownFormat, BluecoinsBackup.From(Tables([], bankRate: 0.5m)).Error);
        Assert.Equal(BluecoinsErrors.UnknownFormat, BluecoinsBackup.From(Tables([Row(1, 3, -1), Row(1, 3, -1)])).Error);
    }
}
