using Microsoft.EntityFrameworkCore;
using PersonalFinance.BuildingBlocks.Application.Abstractions;
using PersonalFinance.BuildingBlocks.Application.Security;
using PersonalFinance.BuildingBlocks.Domain;
using PersonalFinance.Modules.Ledger.Contracts;
using PersonalFinance.Modules.SharedExpenses.Application.Abstractions;
using PersonalFinance.Modules.Workspaces.Contracts;

namespace PersonalFinance.Modules.SharedExpenses.Application;

/// <summary>
/// Whether a workspace has shared groups, archived ones included, asked before deleting it (ADR-024), and whether
/// someone still owes or is owed in one of them, asked before they leave it (ADR-023). It also tells the movements of a
/// person that follow a shared expense or a payment.
/// </summary>
internal sealed class SharedExpensesUsage(ISharedExpensesDb db, ICurrentUser currentUser) : IWorkspaceContents, IMemberCommitments, IOperationUsage
{
    private static readonly Error UnsettledExpenses =
        Error.BusinessRule("shared.leave_workspace.has_balance", "You still owe or are owed in a shared group of this workspace. Settle it before leaving.");

    public async Task<Error?> FindPendingAsync(Guid workspaceId, Guid userId, CancellationToken cancellationToken)
    {
        var groups = await db.SharedGroups.IgnoreQueryFilters().AsNoTracking()
            .Where(group => group.WorkspaceId == workspaceId && group.Members.Any(member => member.UserId == userId))
            .ToListAsync(cancellationToken);
        return groups.Any(group => group.HasUnsettled(userId)) ? UnsettledExpenses : null;
    }

    /// <summary>In any workspace: the movements are in the books of the person, and the groups in the workspace they are shared in.</summary>
    public async Task<IReadOnlySet<Guid>> OperationsInUseAsync(CancellationToken cancellationToken)
    {
        var me = currentUser.UserId ?? Guid.Empty;
        var groups = await db.SharedGroups.IgnoreQueryFilters().AsNoTracking().Where(group => group.Members.Any(member => member.UserId == me)).ToListAsync(cancellationToken);
        return groups.SelectMany(group => group.Expenses.Where(expense => expense.PaidByUserId == me).Select(expense => expense.PayerOperationId)
                .Concat(group.Settlements.Where(settlement => settlement.FromUserId == me).Select(settlement => settlement.FromOperationId))
                .Concat(group.Settlements.Where(settlement => settlement.ToUserId == me).Select(settlement => settlement.ToOperationId)))
            .OfType<Guid>().ToHashSet();
    }

    public Task<bool> HasDataAsync(Guid workspaceId, CancellationToken cancellationToken) =>
        db.SharedGroups.IgnoreQueryFilters().AnyAsync(group => group.WorkspaceId == workspaceId, cancellationToken);

    public Task RemoveLeftoversAsync(Guid workspaceId, CancellationToken cancellationToken) => Task.CompletedTask;
}
