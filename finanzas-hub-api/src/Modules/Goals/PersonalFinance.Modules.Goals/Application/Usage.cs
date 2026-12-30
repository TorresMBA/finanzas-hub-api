using Microsoft.EntityFrameworkCore;
using PersonalFinance.BuildingBlocks.Application.Abstractions;
using PersonalFinance.BuildingBlocks.Domain;
using PersonalFinance.Modules.Goals.Application.Abstractions;
using PersonalFinance.Modules.Workspaces.Contracts;

namespace PersonalFinance.Modules.Goals.Application;

/// <summary>
/// Whether a workspace has goals, archived ones included, asked before deleting it (ADR-024), and whether someone
/// still has money in one of them, asked before they leave it (ADR-023).
/// </summary>
internal sealed class GoalsUsage(IGoalsDb db) : IWorkspaceContents, IMemberCommitments
{
    private static readonly Error MoneyInGoals =
        Error.BusinessRule("goals.leave_workspace.has_balance", "You still have money in a goal of this workspace. Withdraw it before leaving.");

    /// <summary>A closed goal counts too: what is left in its fund is only withdrawn from the goal.</summary>
    public async Task<Error?> FindPendingAsync(Guid workspaceId, Guid userId, CancellationToken cancellationToken)
    {
        var goals = await db.Goals.IgnoreQueryFilters().AsNoTracking()
            .Where(goal => goal.WorkspaceId == workspaceId && goal.Contributions.Any(contribution => contribution.UserId == userId))
            .ToListAsync(cancellationToken);
        return goals.Any(goal => goal.SavedBy(userId) > 0) ? MoneyInGoals : null;
    }

    public Task<bool> HasDataAsync(Guid workspaceId, CancellationToken cancellationToken) =>
        db.Goals.IgnoreQueryFilters().AnyAsync(goal => goal.WorkspaceId == workspaceId, cancellationToken);

    public Task RemoveLeftoversAsync(Guid workspaceId, CancellationToken cancellationToken) => Task.CompletedTask;
}
