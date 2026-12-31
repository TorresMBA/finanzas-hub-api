namespace PersonalFinance.Modules.Scheduling.Contracts;

/// <summary>Something the current person still has to pay: a scheduled expense or what a credit card owes.</summary>
/// <param name="Amount">Positive, in <paramref name="Currency"/>.</param>
/// <param name="IsCardPayment">A credit card falling due, not an expense: the expense was the purchase.</param>
public sealed record UpcomingPayment(DateOnly Date, string Description, decimal Amount, string Currency, bool IsCardPayment);

/// <summary>What other modules read from the schedule. Every answer is about the current person in the current workspace.</summary>
public interface IScheduleQueries
{
    /// <summary>The payments between two days that are not registered yet, the soonest first.</summary>
    Task<IReadOnlyList<UpcomingPayment>> GetUpcomingAsync(DateOnly from, DateOnly to, int count, CancellationToken cancellationToken);
}

public enum CalendarDateKind
{
    /// <summary>The day by which a goal should be reached; its amount is what is still missing.</summary>
    GoalTarget,

    /// <summary>The day a term deposit matures; its amount is what it will be worth.</summary>
    DepositMaturity
}

/// <summary>A day to keep in mind. It moves no money: it is never registered, skipped nor added to what is to be paid or received.</summary>
/// <param name="Id">Of what it is about, in its module.</param>
/// <param name="Amount">In <paramref name="Currency"/>; 0 when there is none to tell.</param>
/// <param name="Where">What tells it apart in a line, as the bank of a deposit. Empty when there is nothing to add.</param>
public sealed record CalendarDate(Guid Id, DateOnly Date, CalendarDateKind Kind, string Description, decimal Amount, string Currency, string Where);

/// <summary>
/// The dates another module puts on the calendar of the current person. Scheduling does not know what they are
/// about; each module answers only with what that person may see in the open workspace.
/// </summary>
public interface ICalendarDates
{
    Task<IReadOnlyList<CalendarDate>> GetAsync(DateOnly from, DateOnly to, CancellationToken cancellationToken);
}

/// <summary>
/// Something another module checks once a day for each person, in the cycle that runs their schedule: it acts as
/// that person, in their personal workspace. Scheduling does not know what the module does, only that it runs.
/// </summary>
public interface IScheduleCycleStep
{
    /// <returns>How many notices it published.</returns>
    Task<int> RunAsync(DateOnly today, CancellationToken cancellationToken);
}
