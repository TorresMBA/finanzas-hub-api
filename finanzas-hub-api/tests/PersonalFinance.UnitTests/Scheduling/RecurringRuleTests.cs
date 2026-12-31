using PersonalFinance.BuildingBlocks.Domain;
using PersonalFinance.Modules.Scheduling.Domain;

namespace PersonalFinance.UnitTests.Scheduling;

public class RecurringRuleTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 13, 15, 0, 0, TimeSpan.Zero);

    private static RecurringRule Rule(RuleFrequency frequency, DateOnly startsOn, DateOnly? endsOn = null) =>
        RecurringRule.Create(
            Guid.NewGuid(), Guid.NewGuid(), RuleType.Expense, Guid.NewGuid(), "PEN", Guid.NewGuid(), 300m, "Alquiler", frequency, startsOn, endsOn,
            PostingMode.Automatic, 1, Now).Value;

    [Fact]
    public void A_monthly_rule_keeps_its_day_and_takes_the_last_one_of_a_shorter_month()
    {
        var rule = Rule(RuleFrequency.Monthly, new DateOnly(2026, 12, 31), new DateOnly(2027, 4, 15));

        Assert.Equal(
            [new DateOnly(2026, 12, 31), new DateOnly(2027, 1, 31), new DateOnly(2027, 2, 28), new DateOnly(2027, 3, 31)],
            rule.DatesBetween(new DateOnly(2026, 1, 1), new DateOnly(2027, 12, 31)));
        Assert.Equal([new DateOnly(2027, 2, 28)], rule.DatesBetween(new DateOnly(2027, 2, 1), new DateOnly(2027, 2, 28)));
        Assert.False(rule.IsScheduledOn(new DateOnly(2027, 4, 30)));
    }

    [Fact]
    public void A_weekly_rule_keeps_its_weekday_and_a_semi_monthly_one_falls_on_the_15th_and_the_last_day()
    {
        var weekly = Rule(RuleFrequency.Weekly, new DateOnly(2026, 12, 25));
        Assert.Equal([new DateOnly(2027, 1, 1), new DateOnly(2027, 1, 8)], weekly.DatesBetween(new DateOnly(2026, 12, 26), new DateOnly(2027, 1, 14)));

        // Asked for the 20th, it starts at the end of that month.
        var salary = Rule(RuleFrequency.SemiMonthly, new DateOnly(2026, 12, 20));
        Assert.Equal(new DateOnly(2026, 12, 31), salary.StartsOn);
        Assert.Equal(
            [new DateOnly(2026, 12, 31), new DateOnly(2027, 1, 15), new DateOnly(2027, 1, 31), new DateOnly(2027, 2, 15), new DateOnly(2027, 2, 28)],
            salary.DatesBetween(new DateOnly(2026, 1, 1), new DateOnly(2027, 3, 14)));
        Assert.Equal(
            [new DateOnly(2028, 2, 15), new DateOnly(2028, 2, 29), new DateOnly(2028, 3, 15)],
            Rule(RuleFrequency.SemiMonthly, new DateOnly(2028, 2, 3)).DatesBetween(new DateOnly(2028, 2, 1), new DateOnly(2028, 3, 30)));

        // A monthly rule becomes semi-monthly from the first of those dates on.
        var today = new DateOnly(2026, 10, 13);
        var rent = Rule(RuleFrequency.Monthly, new DateOnly(2026, 10, 20));
        Assert.True(rent.Edit(rent.AccountId, "PEN", rent.CategoryId, 300m, "Alquiler", RuleFrequency.SemiMonthly, today, null, PostingMode.Automatic, null, today).IsSuccess);
        Assert.Equal([new DateOnly(2026, 10, 15), new DateOnly(2026, 10, 31)], rent.DatesBetween(today, new DateOnly(2026, 11, 14)));
    }

    [Fact]
    public void A_yearly_rule_falls_once_a_year_and_a_single_one_only_on_its_day()
    {
        var yearly = Rule(RuleFrequency.Yearly, new DateOnly(2028, 2, 29));
        Assert.Equal([new DateOnly(2028, 2, 29), new DateOnly(2029, 2, 28)], yearly.DatesBetween(new DateOnly(2028, 1, 1), new DateOnly(2029, 12, 31)));

        var once = Rule(RuleFrequency.Once, new DateOnly(2026, 10, 20));
        Assert.Equal([new DateOnly(2026, 10, 20)], once.DatesBetween(new DateOnly(2026, 1, 1), new DateOnly(2030, 1, 1)));
        Assert.Equal(new DateOnly(2026, 10, 20), once.EndsOn);
    }

    [Fact]
    public void A_date_is_settled_once_and_ending_a_rule_takes_away_what_was_still_to_come()
    {
        var rule = Rule(RuleFrequency.Monthly, new DateOnly(2026, 10, 5));
        var october = new DateOnly(2026, 10, 5);

        Assert.True(rule.Record(october, OccurrenceStatus.Posted, Guid.NewGuid(), 300m, Now).IsSuccess);
        Assert.Equal("scheduling.occurrence.already_recorded", rule.Record(october, OccurrenceStatus.Skipped, null, 0m, Now).Error.Code);
        Assert.Equal("scheduling.occurrence.not_found", rule.Record(new DateOnly(2026, 10, 6), OccurrenceStatus.Skipped, null, 0m, Now).Error.Code);
        Assert.Equal(new DateOnly(2026, 11, 5), rule.NextPendingFrom(october));

        Assert.True(rule.End(new DateOnly(2026, 10, 13), Now).IsSuccess);
        Assert.Equal((RuleStatus.Ended, new DateOnly(2026, 10, 13)), (rule.Status, rule.EndsOn));
        Assert.Empty(rule.DatesBetween(new DateOnly(2026, 10, 14), new DateOnly(2027, 12, 31)));
        Assert.Single(rule.Occurrences);

        // Ended before it started, its first day never comes due.
        var early = Rule(RuleFrequency.Monthly, october);
        Assert.True(early.End(new DateOnly(2026, 10, 1), Now).IsSuccess);
        Assert.Equal((october, OccurrenceStatus.Skipped, true), (early.EndsOn, early.OccurrenceOn(october)?.Status, early.IsUnused));

        // A single payment is over the moment it is settled.
        var once = Rule(RuleFrequency.Once, october);
        once.Record(october, OccurrenceStatus.Skipped, null, 0m, Now);
        Assert.Equal(RuleStatus.Ended, once.Status);
    }

    [Fact]
    public void Editing_keeps_what_was_settled_and_moves_the_dates_only_from_today_on_with_nothing_overdue()
    {
        var today = new DateOnly(2026, 10, 13);
        var (account, category) = (Guid.NewGuid(), Guid.NewGuid());
        Result Edit(RecurringRule edited, decimal amount, RuleFrequency frequency, DateOnly? startsOn = null, DateOnly? endsOn = null) =>
            edited.Edit(account, "USD", category, amount, " Alquiler nuevo ", frequency, startsOn, endsOn, PostingMode.Confirm, null, today);

        var rule = Rule(RuleFrequency.Monthly, new DateOnly(2026, 8, 31));
        rule.Record(new DateOnly(2026, 8, 31), OccurrenceStatus.Posted, Guid.NewGuid(), 300m, Now);

        // New terms, same dates: the 31st stays, although September is overdue.
        Assert.True(Edit(rule, 350m, RuleFrequency.Monthly).IsSuccess);
        Assert.Equal((350m, "USD", "Alquiler nuevo", new DateOnly(2026, 10, 31)), (rule.Amount, rule.Currency, rule.Description, rule.NextPendingFrom(today)));
        Assert.Equal(300m, Assert.Single(rule.Occurrences).Amount);

        // September would vanish: it is settled first.
        Assert.Equal("scheduling.rule.has_overdue", Edit(rule, 350m, RuleFrequency.Monthly, today.AddDays(2)).Error.Code);
        rule.Record(new DateOnly(2026, 9, 30), OccurrenceStatus.Skipped, null, 0m, Now);
        Assert.Equal("scheduling.starts_in_past", Edit(rule, 350m, RuleFrequency.Yearly).Error.Code);
        Assert.Equal("scheduling.period_invalid", Edit(rule, 350m, RuleFrequency.Monthly, endsOn: today.AddDays(-1)).Error.Code);
        Assert.True(Edit(rule, 350m, RuleFrequency.Yearly, today.AddDays(2)).IsSuccess);
        Assert.Equal([today.AddDays(2), today.AddDays(2).AddYears(1)], rule.DatesBetween(new DateOnly(2026, 1, 1), new DateOnly(2027, 12, 31)));
        Assert.Equal(2, rule.Occurrences.Count);

        // An overdue single payment is put off, and an ended rule is history.
        var once = Rule(RuleFrequency.Once, today.AddDays(-3));
        Assert.True(Edit(once, 80m, RuleFrequency.Once, today.AddDays(5)).IsSuccess);
        Assert.Equal((today.AddDays(5), today.AddDays(5)), (once.StartsOn, once.EndsOn));
        once.End(today, Now);
        Assert.Equal("scheduling.rule.ended", Edit(once, 80m, RuleFrequency.Once).Error.Code);
    }
}
