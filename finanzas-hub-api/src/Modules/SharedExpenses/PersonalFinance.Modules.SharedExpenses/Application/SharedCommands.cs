using System.Globalization;
using PersonalFinance.BuildingBlocks.Application.Abstractions;
using PersonalFinance.BuildingBlocks.Application.Messaging;
using PersonalFinance.BuildingBlocks.Application.Security;
using PersonalFinance.BuildingBlocks.Domain;
using PersonalFinance.Modules.Ledger.Contracts;
using PersonalFinance.Modules.Notifications.Contracts;
using PersonalFinance.Modules.SharedExpenses.Application.Abstractions;
using PersonalFinance.Modules.SharedExpenses.Domain;

namespace PersonalFinance.Modules.SharedExpenses.Application;

/// <summary>
/// Tells the other members of a group that it changed: a signal so their open pages reload, and a notice to
/// whom it concerns. Nobody outside the group hears anything.
/// </summary>
internal sealed class SharedNotifier(INotificationPublisher notifications, IRealtimeNotifier realtime)
{
    /// <summary>The name the browsers listen to on the hub. Only "this group changed" travels; the page asks again over HTTP.</summary>
    public const string ChangedEvent = "resource.changed";

    public void Signal(SharedGroup group, Guid exceptUserId)
    {
        foreach (var member in group.Members.Where(member => member.IsActive && member.UserId != exceptUserId))
        {
            realtime.ToUser(member.UserId, ChangedEvent, new { Resource = "shared-group", group.Id });
        }
    }

    public Task NotifyAsync(SharedGroup group, Guid userId, string title, string body, string? key, CancellationToken cancellationToken) =>
        notifications.PublishAsync(
            new NotificationRequest(userId, group.WorkspaceId, NotificationCategory.Shared, NotificationSeverity.Info, title, body, "/shared", key), cancellationToken);

    public static string Money(decimal amount, string currency) => $"{currency} {amount.ToString("N2", CultureInfo.InvariantCulture)}";
}

/// <param name="Currency">That of the workspace when left out.</param>
/// <param name="MemberUserIds">Other members of the workspace to split with. The creator is always in.</param>
public sealed record CreateSharedGroupCommand(string Name, string? Currency, IReadOnlyList<Guid>? MemberUserIds, string? Icon = null) : ICommand<SharedGroupDetailResponse>;

internal sealed class CreateSharedGroupHandler(
    ISharedExpensesDb db, SharedGroupReader reader, SharedNotifier notifier, IWorkspaceContext workspace, IAuditLog audit, IClock clock)
    : ICommandHandler<CreateSharedGroupCommand, SharedGroupDetailResponse>
{
    public async Task<Result<SharedGroupDetailResponse>> HandleAsync(CreateSharedGroupCommand command, CancellationToken cancellationToken)
    {
        if (reader.UserId is not { } userId || reader.WorkspaceId is not { } workspaceId)
        {
            return SharedErrors.NotFound;
        }

        var collaborative = workspace.RequireCollaboration();
        if (collaborative.IsFailure)
        {
            return collaborative.Error;
        }

        var currency = (command.Currency ?? reader.BaseCurrency)?.Trim().ToUpperInvariant();
        if (BuildingBlocks.Domain.Currency.From(currency).IsFailure)
        {
            return Error.Validation("shared.group.currency_invalid", "State the currency of the group with its three-letter code.");
        }

        var created = SharedGroup.Create(workspaceId, userId, command.Name, currency!, clock.UtcNow, command.Icon);
        if (created.IsFailure)
        {
            return created.Error;
        }

        var group = created.Value;
        var names = await reader.MemberNamesAsync(cancellationToken);
        var others = (command.MemberUserIds ?? []).Where(id => id != userId).Distinct().ToList();
        foreach (var other in others)
        {
            // Only someone who belongs to the workspace can be brought into one of its groups.
            if (!names.ContainsKey(other))
            {
                return Error.BusinessRule("shared.member.not_a_workspace_member", "Only members of the workspace can be in a group.");
            }

            group.AddMember(userId, other, clock.UtcNow);
        }

        db.SharedGroups.Add(group);
        audit.Record(new AuditEntry("shared-expenses", "shared.group.created", "shared_group", group.Id)
        {
            ScopeType = "shared-group", ScopeId = group.Id, After = new { group.Name, group.Currency, Members = others }
        });
        foreach (var other in others)
        {
            await notifier.NotifyAsync(
                group, other, $"Te sumaron al grupo «{group.Name}»", $"{SharedGroupReader.NameOf(names, userId)} te añadió para dividir gastos.",
                $"shared-joined:{group.Id}", cancellationToken);
        }

        return await reader.DescribeAsync(group, cancellationToken);
    }
}

public enum GroupMembershipChange
{
    Add,
    Remove
}

/// <summary>Brings a member of the workspace into the group, or takes someone out: who created it removes, anyone else leaves by naming themselves.</summary>
public sealed record ChangeSharedGroupMemberCommand(Guid GroupId, Guid UserId, GroupMembershipChange Change) : ICommand<SharedGroupDetailResponse>;

internal sealed class ChangeSharedGroupMemberHandler(SharedGroupReader reader, SharedNotifier notifier, IAuditLog audit, IClock clock)
    : ICommandHandler<ChangeSharedGroupMemberCommand, SharedGroupDetailResponse>
{
    public async Task<Result<SharedGroupDetailResponse>> HandleAsync(ChangeSharedGroupMemberCommand command, CancellationToken cancellationToken)
    {
        if (reader.UserId is not { } userId || await reader.FindAsync(command.GroupId, cancellationToken) is not { } group)
        {
            return SharedErrors.NotFound;
        }

        var names = await reader.MemberNamesAsync(cancellationToken);
        if (command.Change == GroupMembershipChange.Add && !names.ContainsKey(command.UserId))
        {
            return Error.BusinessRule("shared.member.not_a_workspace_member", "Only members of the workspace can be in a group.");
        }

        var changed = command.Change == GroupMembershipChange.Add
            ? group.AddMember(userId, command.UserId, clock.UtcNow)
            : group.RemoveMember(userId, command.UserId);
        if (changed.IsFailure)
        {
            return changed.Error;
        }

        audit.Record(new AuditEntry("shared-expenses", $"shared.member.{(command.Change == GroupMembershipChange.Add ? "added" : "removed")}", "shared_group", group.Id)
        {
            ScopeType = "shared-group", ScopeId = group.Id, After = new { command.UserId }
        });
        notifier.Signal(group, userId);
        if (command.Change == GroupMembershipChange.Add)
        {
            await notifier.NotifyAsync(
                group, command.UserId, $"Te sumaron al grupo «{group.Name}»", $"{SharedGroupReader.NameOf(names, userId)} te añadió para dividir gastos.", null,
                cancellationToken);
        }

        return await reader.DescribeAsync(group, cancellationToken);
    }
}

/// <summary>Only who created the group changes how it looks to everyone in it.</summary>
public sealed record ChangeSharedGroupIconCommand(Guid GroupId, string Icon) : ICommand<SharedGroupDetailResponse>;

internal sealed class ChangeSharedGroupIconHandler(SharedGroupReader reader, SharedNotifier notifier)
    : ICommandHandler<ChangeSharedGroupIconCommand, SharedGroupDetailResponse>
{
    public async Task<Result<SharedGroupDetailResponse>> HandleAsync(ChangeSharedGroupIconCommand command, CancellationToken cancellationToken)
    {
        if (reader.UserId is not { } userId || await reader.FindAsync(command.GroupId, cancellationToken) is not { } group)
        {
            return SharedErrors.NotFound;
        }

        var changed = group.ChangeIcon(userId, command.Icon);
        if (changed.IsFailure)
        {
            return changed.Error;
        }

        notifier.Signal(group, userId);
        return await reader.DescribeAsync(group, cancellationToken);
    }
}

public sealed record ArchiveSharedGroupCommand(Guid GroupId) : ICommand<SharedGroupDetailResponse>;

internal sealed class ArchiveSharedGroupHandler(SharedGroupReader reader, SharedNotifier notifier, IAuditLog audit)
    : ICommandHandler<ArchiveSharedGroupCommand, SharedGroupDetailResponse>
{
    public async Task<Result<SharedGroupDetailResponse>> HandleAsync(ArchiveSharedGroupCommand command, CancellationToken cancellationToken)
    {
        if (reader.UserId is not { } userId || await reader.FindAsync(command.GroupId, cancellationToken) is not { } group)
        {
            return SharedErrors.NotFound;
        }

        var archived = group.Archive(userId);
        if (archived.IsFailure)
        {
            return archived.Error;
        }

        audit.Record(new AuditEntry("shared-expenses", "shared.group.archived", "shared_group", group.Id) { ScopeType = "shared-group", ScopeId = group.Id });
        notifier.Signal(group, userId);
        return await reader.DescribeAsync(group, cancellationToken);
    }
}

/// <summary>Deletes a group where nothing was ever registered (ADR-024). One with history is archived instead.</summary>
public sealed record DeleteSharedGroupCommand(Guid GroupId) : ICommand<Unit>;

internal sealed class DeleteSharedGroupHandler(ISharedExpensesDb db, SharedGroupReader reader, SharedNotifier notifier, IRowLock rows, IAuditLog audit)
    : ICommandHandler<DeleteSharedGroupCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(DeleteSharedGroupCommand command, CancellationToken cancellationToken)
    {
        // Locked before reading, so an expense registered meanwhile is either seen here or refused afterwards.
        await rows.LockAsync<SharedGroup>(command.GroupId, cancellationToken);
        if (reader.UserId is not { } userId || await reader.FindAsync(command.GroupId, cancellationToken) is not { } group)
        {
            return SharedErrors.NotFound;
        }

        var allowed = group.CanDelete(userId);
        if (allowed.IsFailure)
        {
            return allowed.Error;
        }

        db.SharedGroups.Remove(group);
        audit.Record(new AuditEntry("shared-expenses", "shared.group.deleted", "shared_group", group.Id)
        {
            ScopeType = "shared-group", ScopeId = group.Id, Before = new { group.Name, group.Currency }
        });
        notifier.Signal(group, userId);
        return Unit.Value;
    }
}

/// <summary>
/// Registers what one member paid for several. When who registers it is who paid and says from which account
/// and under which category, the whole expense also goes into their own ledger, in the same transaction.
/// </summary>
/// <param name="OccurredOn">Today when left out.</param>
/// <param name="AccountId">An account of who paid. Only they can give it.</param>
public sealed record CreateSharedExpenseCommand(
    Guid GroupId, string Description, decimal TotalAmount, Guid PaidByUserId, DateOnly? OccurredOn, SplitType SplitType, IReadOnlyList<SplitInput> Participants,
    Guid? AccountId, Guid? CategoryId, string IdempotencyKey) : ICommand<SharedGroupDetailResponse>, IIdempotentCommand;

internal sealed class CreateSharedExpenseHandler(SharedGroupReader reader, ILedgerPosting ledger, SharedNotifier notifier, IAuditLog audit, IClock clock)
    : ICommandHandler<CreateSharedExpenseCommand, SharedGroupDetailResponse>
{
    public async Task<Result<SharedGroupDetailResponse>> HandleAsync(CreateSharedExpenseCommand command, CancellationToken cancellationToken)
    {
        if (reader.UserId is not { } userId || await reader.FindAsync(command.GroupId, cancellationToken) is not { } group)
        {
            return SharedErrors.NotFound;
        }

        var occurredOn = command.OccurredOn ?? reader.Today();
        var added = group.AddExpense(
            userId, command.Description, command.TotalAmount, command.PaidByUserId, occurredOn, command.SplitType, command.Participants, clock.UtcNow);
        if (added.IsFailure)
        {
            return added.Error;
        }

        var expense = added.Value;
        var names = await reader.MemberNamesAsync(cancellationToken);
        if (!names.ContainsKey(expense.PaidByUserId) || expense.Shares.Any(share => !names.ContainsKey(share.UserId)))
        {
            return SharedErrors.SomeoneLeft;
        }

        if (command.AccountId is { } accountId)
        {
            // Nobody writes in the ledger of someone else: the account can only be given by who paid.
            if (command.PaidByUserId != userId || command.CategoryId is not { } categoryId)
            {
                return Error.BusinessRule(
                    "shared.expense.account_of_payer_only", "Only who paid can register the expense in one of their accounts, and it needs a category.");
            }

            var posted = await ledger.PostTransactionAsync(
                new LedgerTransactionRequest(true, accountId, expense.TotalAmount, categoryId, occurredOn, expense.Description, $"shared:expense:{expense.Id}",
                    Currency: group.Currency),
                cancellationToken);
            if (posted.IsFailure)
            {
                return posted.Error;
            }

            group.LinkPayerOperation(expense, posted.Value, categoryId);
        }

        audit.Record(new AuditEntry("shared-expenses", "shared.expense.created", "shared_group", group.Id)
        {
            ScopeType = "shared-group",
            ScopeId = group.Id,
            After = new
            {
                ExpenseId = expense.Id, expense.Description, expense.TotalAmount, group.Currency, expense.PaidByUserId, SplitType = expense.SplitType.ToString(),
                Shares = expense.Shares.Select(share => new { share.UserId, share.Amount })
            }
        });

        notifier.Signal(group, userId);
        foreach (var share in expense.Shares.Where(share => share.UserId != userId && share.UserId != expense.PaidByUserId))
        {
            await notifier.NotifyAsync(
                group, share.UserId, $"{SharedGroupReader.NameOf(names, expense.PaidByUserId)} pagó «{expense.Description}»",
                $"Tu parte es {SharedNotifier.Money(share.Amount, group.Currency)} de {SharedNotifier.Money(expense.TotalAmount, group.Currency)} en «{group.Name}».",
                null, cancellationToken);
        }

        return await reader.DescribeAsync(group, cancellationToken);
    }
}

/// <summary>
/// Who paid an expense puts it in one of their accounts later, when they did not when registering it. The whole
/// expense goes in, on its own date; what the others repay then takes away from it as refunds.
/// </summary>
public sealed record LinkSharedExpenseAccountCommand(Guid GroupId, Guid ExpenseId, Guid AccountId, Guid CategoryId, string IdempotencyKey)
    : ICommand<SharedGroupDetailResponse>, IIdempotentCommand;

internal sealed class LinkSharedExpenseAccountHandler(SharedGroupReader reader, ILedgerPosting ledger, IRowLock rows, IAuditLog audit)
    : ICommandHandler<LinkSharedExpenseAccountCommand, SharedGroupDetailResponse>
{
    public async Task<Result<SharedGroupDetailResponse>> HandleAsync(LinkSharedExpenseAccountCommand command, CancellationToken cancellationToken)
    {
        // Locked before reading: two at once would each settle or register the same debt.
        await rows.LockAsync<SharedGroup>(command.GroupId, cancellationToken);
        if (reader.UserId is not { } userId || await reader.FindAsync(command.GroupId, cancellationToken) is not { } group)
        {
            return SharedErrors.NotFound;
        }

        var found = group.ExpenseToLink(userId, command.ExpenseId);
        if (found.IsFailure)
        {
            return found.Error;
        }

        var expense = found.Value;
        var posted = await ledger.PostTransactionAsync(
            new LedgerTransactionRequest(true, command.AccountId, expense.TotalAmount, command.CategoryId, expense.OccurredOn, expense.Description, $"shared:expense:{expense.Id}",
                Currency: group.Currency),
            cancellationToken);
        if (posted.IsFailure)
        {
            return posted.Error;
        }

        group.LinkPayerOperation(expense, posted.Value, command.CategoryId);
        audit.Record(new AuditEntry("shared-expenses", "shared.expense.linked", "shared_group", group.Id)
        {
            ScopeType = "shared-group", ScopeId = group.Id, After = new { command.ExpenseId }
        });
        return await reader.DescribeAsync(group, cancellationToken);
    }
}

/// <summary>
/// Replaces what an expense says while nobody has repaid any of it, by who registered it or who paid. What who paid
/// put in one of their accounts changes with it, in the same transaction, whoever makes the change.
/// </summary>
public sealed record EditSharedExpenseCommand(
    Guid GroupId, Guid ExpenseId, string Description, decimal TotalAmount, Guid PaidByUserId, DateOnly OccurredOn, SplitType SplitType,
    IReadOnlyList<SplitInput> Participants) : ICommand<SharedGroupDetailResponse>;

internal sealed class EditSharedExpenseHandler(SharedGroupReader reader, ILedgerPosting ledger, SharedNotifier notifier, IRowLock rows, IAuditLog audit)
    : ICommandHandler<EditSharedExpenseCommand, SharedGroupDetailResponse>
{
    /// <summary>What the expense said before, to tell what changed for whom.</summary>
    private sealed record Version(string Description, decimal TotalAmount, Guid PaidByUserId, DateOnly OccurredOn, SplitType SplitType, IReadOnlyDictionary<Guid, decimal> Parts)
    {
        public static Version Of(SharedExpense expense) =>
            new(expense.Description, expense.TotalAmount, expense.PaidByUserId, expense.OccurredOn, expense.SplitType,
                expense.Shares.ToDictionary(share => share.UserId, share => share.Amount));

        public LinkedMovement Movement => new(TotalAmount, OccurredOn, Description);

        public object Snapshot(Guid expenseId) => new
        {
            ExpenseId = expenseId, Description, TotalAmount, PaidByUserId, OccurredOn, SplitType = SplitType.ToString(),
            Shares = Parts.Select(part => new { UserId = part.Key, Amount = part.Value })
        };
    }

    /// <summary>What happened to the movement who paid had put in one of their accounts.</summary>
    private enum MovementOutcome
    {
        None,
        Changed,
        Voided,

        /// <summary>It could not follow: its owner is told to look at it. The one who edits is not, for it is not theirs to know.</summary>
        LeftBehind
    }

    public async Task<Result<SharedGroupDetailResponse>> HandleAsync(EditSharedExpenseCommand command, CancellationToken cancellationToken)
    {
        // Locked before reading: a payment registered meanwhile is either seen here or covers the expense as it ends up.
        await rows.LockAsync<SharedGroup>(command.GroupId, cancellationToken);
        if (reader.UserId is not { } userId || await reader.FindAsync(command.GroupId, cancellationToken) is not { } group)
        {
            return SharedErrors.NotFound;
        }

        var before = group.Expenses.FirstOrDefault(candidate => candidate.Id == command.ExpenseId) is { } current ? Version.Of(current) : null;
        var edited = group.EditExpense(
            userId, command.ExpenseId, command.Description, command.TotalAmount, command.PaidByUserId, command.OccurredOn, command.SplitType, command.Participants);
        if (edited.IsFailure || before is null)
        {
            return edited.Error;
        }

        var expense = edited.Value;
        var names = await reader.MemberNamesAsync(cancellationToken);
        if (!names.ContainsKey(expense.PaidByUserId) || expense.Shares.Any(share => !names.ContainsKey(share.UserId)))
        {
            return SharedErrors.SomeoneLeft;
        }

        var after = Version.Of(expense);
        var moved = await MoveLedgerAsync(group, expense, before, after, userId, cancellationToken);
        if (moved.IsFailure)
        {
            return moved.Error;
        }

        audit.Record(new AuditEntry("shared-expenses", "shared.expense.edited", "shared_group", group.Id)
        {
            ScopeType = "shared-group", ScopeId = group.Id, Before = before.Snapshot(expense.Id), After = after.Snapshot(expense.Id)
        });
        notifier.Signal(group, userId);
        await NotifyAsync(group, before, after, moved.Value, userId, names, cancellationToken);
        return await reader.DescribeAsync(group, cancellationToken);
    }

    private async Task<Result<MovementOutcome>> MoveLedgerAsync(
        SharedGroup group, SharedExpense expense, Version before, Version after, Guid userId, CancellationToken cancellationToken)
    {
        if (expense.PayerOperationId is not { } operationId)
        {
            return MovementOutcome.None;
        }

        if (before.PaidByUserId != after.PaidByUserId)
        {
            // Someone else paid: the previous one spent nothing. The new one puts it in an account of theirs when they want.
            var reason = $"Lo pagó otra persona de {group.Name}";
            var voided = before.PaidByUserId == userId
                ? await ledger.VoidAsync(operationId, reason, cancellationToken)
                : await ledger.VoidLinkedAsync(operationId, before.PaidByUserId, reason, cancellationToken);
            if (voided.IsFailure)
            {
                return voided.Error;
            }

            SharedGroup.UnlinkPayerOperation(expense);
            return MovementOutcome.Voided;
        }

        var changed = await ledger.EditLinkedAsync(operationId, after.PaidByUserId, before.Movement, after.Movement, group.Currency, cancellationToken);
        if (changed.IsFailure)
        {
            return after.PaidByUserId == userId ? changed.Error : MovementOutcome.LeftBehind;
        }

        return changed.Value ? MovementOutcome.Changed : MovementOutcome.None;
    }

    /// <summary>Tells each of the others only what changed for them. A new description or date alone is nobody's news but of whose account moved.</summary>
    private async Task NotifyAsync(
        SharedGroup group, Version before, Version after, MovementOutcome movement, Guid userId, IReadOnlyDictionary<Guid, string> names, CancellationToken cancellationToken)
    {
        var title = $"{SharedGroupReader.NameOf(names, userId)} cambió «{after.Description}»";
        foreach (var person in before.Parts.Keys.Union(after.Parts.Keys).Append(before.PaidByUserId).Append(after.PaidByUserId).Distinct().Where(person => person != userId))
        {
            var body = person == after.PaidByUserId ? NewsForPayer(group, before, after, movement) : NewsForOther(group, before, after, movement, person, names);
            if (body is not null)
            {
                await notifier.NotifyAsync(group, person, title, body, null, cancellationToken);
            }
        }
    }

    private static string? NewsForPayer(SharedGroup group, Version before, Version after, MovementOutcome movement)
    {
        var movementChanged = movement is MovementOutcome.Changed or MovementOutcome.LeftBehind;
        if (before.PaidByUserId == after.PaidByUserId && before.TotalAmount == after.TotalAmount && !movementChanged)
        {
            return null;
        }

        var aboutMovement = movement switch
        {
            MovementOutcome.Changed => " Lo habías registrado en una de tus cuentas: ese movimiento también cambió.",
            MovementOutcome.LeftBehind => " El movimiento que registraste en tu cuenta no se pudo cambiar: revísalo en Transacciones.",
            _ => string.Empty
        };
        return $"Figuras como quien lo pagó: {SharedNotifier.Money(after.TotalAmount, group.Currency)} en «{group.Name}».{aboutMovement}";
    }

    private static string? NewsForOther(
        SharedGroup group, Version before, Version after, MovementOutcome movement, Guid person, IReadOnlyDictionary<Guid, string> names)
    {
        var part = after.Parts.GetValueOrDefault(person);
        if (before.PaidByUserId == after.PaidByUserId && part == before.Parts.GetValueOrDefault(person))
        {
            return null;
        }

        var aboutPart = part > 0
            ? $"Lo pagó {SharedGroupReader.NameOf(names, after.PaidByUserId)}. Tu parte es {SharedNotifier.Money(part, group.Currency)} de {SharedNotifier.Money(after.TotalAmount, group.Currency)} en «{group.Name}»."
            : $"Ya no tienes parte en ese gasto de «{group.Name}».";
        return person == before.PaidByUserId && movement == MovementOutcome.Voided
            ? aboutPart + " Lo habías registrado en una de tus cuentas: ese movimiento se anuló."
            : aboutPart;
    }
}

public sealed record CancelSharedExpenseCommand(Guid GroupId, Guid ExpenseId) : ICommand<SharedGroupDetailResponse>;

internal sealed class CancelSharedExpenseHandler(SharedGroupReader reader, ILedgerPosting ledger, SharedNotifier notifier, IRowLock rows, IAuditLog audit, IClock clock)
    : ICommandHandler<CancelSharedExpenseCommand, SharedGroupDetailResponse>
{
    public async Task<Result<SharedGroupDetailResponse>> HandleAsync(CancelSharedExpenseCommand command, CancellationToken cancellationToken)
    {
        // Locked before reading: two at once would each settle or register the same debt.
        await rows.LockAsync<SharedGroup>(command.GroupId, cancellationToken);
        if (reader.UserId is not { } userId || await reader.FindAsync(command.GroupId, cancellationToken) is not { } group)
        {
            return SharedErrors.NotFound;
        }

        var cancelled = group.CancelExpense(userId, command.ExpenseId, clock.UtcNow);
        if (cancelled.IsFailure)
        {
            return cancelled.Error;
        }

        // The expense of who paid is in their own ledger, and goes with the expense whoever cancels it: left there, it
        // would keep money out of their account for something that no longer exists. Who paid is told when it was not them.
        var expense = cancelled.Value;
        if (expense.PayerOperationId is { } operationId)
        {
            var reason = $"Gasto compartido cancelado en {group.Name}";
            var voided = expense.PaidByUserId == userId
                ? await ledger.VoidAsync(operationId, reason, cancellationToken)
                : await ledger.VoidLinkedAsync(operationId, expense.PaidByUserId, reason, cancellationToken);
            if (voided.IsFailure)
            {
                return voided.Error;
            }

            if (expense.PaidByUserId != userId)
            {
                await notifier.NotifyAsync(
                    group, expense.PaidByUserId, $"Se canceló «{expense.Description}»",
                    "Lo habías registrado en una de tus cuentas: ese movimiento también se anuló.", null, cancellationToken);
            }
        }

        audit.Record(new AuditEntry("shared-expenses", "shared.expense.cancelled", "shared_group", group.Id)
        {
            ScopeType = "shared-group", ScopeId = group.Id, After = new { command.ExpenseId }
        });
        notifier.Signal(group, userId);
        return await reader.DescribeAsync(group, cancellationToken);
    }
}

/// <summary>
/// One member repays another. Either of the two registers it. With an account of their own, it also goes into
/// their ledger: an expense for who pays, a refund for who is paid, so being repaid is never an income.
/// </summary>
/// <param name="FromUserId">Who pays: the one who owed.</param>
/// <param name="CategoryId">For who pays, the category of their expense. For who is paid, left out to use the one the expense was registered under.</param>
/// <param name="ExpenseId">The one expense the payment is for. Left out, it covers the oldest expenses first.</param>
public sealed record RecordSettlementCommand(
    Guid GroupId, Guid FromUserId, Guid ToUserId, decimal Amount, DateOnly? OccurredOn, Guid? AccountId, Guid? CategoryId, string IdempotencyKey,
    Guid? ExpenseId = null)
    : ICommand<SharedGroupDetailResponse>, IIdempotentCommand;

internal sealed class RecordSettlementHandler(
    SharedGroupReader reader, SettlementLedger settlementLedger, SharedNotifier notifier, IRowLock rows, IAuditLog audit, IClock clock)
    : ICommandHandler<RecordSettlementCommand, SharedGroupDetailResponse>
{
    public async Task<Result<SharedGroupDetailResponse>> HandleAsync(RecordSettlementCommand command, CancellationToken cancellationToken)
    {
        // Locked before reading: two at once would each settle or register the same debt.
        await rows.LockAsync<SharedGroup>(command.GroupId, cancellationToken);
        if (reader.UserId is not { } userId || await reader.FindAsync(command.GroupId, cancellationToken) is not { } group)
        {
            return SharedErrors.NotFound;
        }

        var recorded = group.RecordSettlement(
            userId, command.FromUserId, command.ToUserId, command.Amount, command.OccurredOn ?? reader.Today(), clock.UtcNow, command.ExpenseId);
        if (recorded.IsFailure)
        {
            return recorded.Error;
        }

        var settlement = recorded.Value;
        if (command.AccountId is { } accountId)
        {
            var linked = await settlementLedger.PostAsync(group, settlement, userId, accountId, command.CategoryId, cancellationToken);
            if (linked.IsFailure)
            {
                return linked.Error;
            }
        }

        audit.Record(new AuditEntry("shared-expenses", "shared.settlement.recorded", "shared_group", group.Id)
        {
            ScopeType = "shared-group",
            ScopeId = group.Id,
            After = new { SettlementId = settlement.Id, settlement.FromUserId, settlement.ToUserId, settlement.Amount, group.Currency, settlement.OccurredOn }
        });

        var names = await reader.MemberNamesAsync(cancellationToken);
        var other = userId == settlement.FromUserId ? settlement.ToUserId : settlement.FromUserId;
        notifier.Signal(group, userId);
        await notifier.NotifyAsync(
            group, other,
            userId == settlement.FromUserId
                ? $"{SharedGroupReader.NameOf(names, userId)} te pagó {SharedNotifier.Money(settlement.Amount, group.Currency)}"
                : $"{SharedGroupReader.NameOf(names, userId)} registró tu pago de {SharedNotifier.Money(settlement.Amount, group.Currency)}",
            $"En «{group.Name}». Puedes registrarlo también en una de tus cuentas.", null, cancellationToken);
        return await reader.DescribeAsync(group, cancellationToken);
    }
}

/// <summary>
/// Puts a payment in the ledger of one of its two sides, the current person. Who pays registers an expense;
/// who is paid, a refund against the category the expense was registered under. Each side does it once.
/// </summary>
internal sealed class SettlementLedger(ILedgerPosting ledger)
{
    public async Task<Result> PostAsync(SharedGroup group, Settlement settlement, Guid userId, Guid accountId, Guid? categoryId, CancellationToken cancellationToken)
    {
        // A payment that went to one expense says which in the ledger: «Pago de «Cena» en Depa».
        var what = settlement.Allocations.Count == 1
                   && group.Expenses.FirstOrDefault(expense => expense.Id == settlement.Allocations.First().ExpenseId) is { } expense
            ? $" de «{expense.Description}»"
            : string.Empty;
        Result<Guid> posted;
        if (userId == settlement.FromUserId)
        {
            if (categoryId is not { } expenseCategory)
            {
                return Error.Validation("shared.settlement.category_required", "Choose the category of this expense.");
            }

            posted = await ledger.PostTransactionAsync(
                new LedgerTransactionRequest(
                    true, accountId, settlement.Amount, expenseCategory, settlement.OccurredOn, $"Pago{what} en {group.Name}", $"shared:settlement:{settlement.Id}:from",
                    Currency: group.Currency),
                cancellationToken);
        }
        else
        {
            if ((categoryId ?? group.CategoryRepaidBy(settlement)) is not { } refundCategory)
            {
                return Error.Validation("shared.settlement.category_required", "Choose the category the expense was registered under.");
            }

            posted = await ledger.PostRefundAsync(
                accountId, settlement.Amount, group.Currency, refundCategory, settlement.OccurredOn, $"Reembolso{what} en {group.Name}", cancellationToken);
        }

        if (posted.IsFailure)
        {
            return posted.Error;
        }

        group.LinkOperation(settlement, userId, posted.Value);
        return Result.Success();
    }
}

/// <summary>The other side of a payment, or the same one later, registers it in one of their accounts.</summary>
public sealed record LinkSettlementAccountCommand(Guid GroupId, Guid SettlementId, Guid AccountId, Guid? CategoryId, string IdempotencyKey)
    : ICommand<SharedGroupDetailResponse>, IIdempotentCommand;

internal sealed class LinkSettlementAccountHandler(SharedGroupReader reader, SettlementLedger settlementLedger, IRowLock rows, IAuditLog audit)
    : ICommandHandler<LinkSettlementAccountCommand, SharedGroupDetailResponse>
{
    public async Task<Result<SharedGroupDetailResponse>> HandleAsync(LinkSettlementAccountCommand command, CancellationToken cancellationToken)
    {
        // Locked before reading: two at once would each settle or register the same debt.
        await rows.LockAsync<SharedGroup>(command.GroupId, cancellationToken);
        if (reader.UserId is not { } userId || await reader.FindAsync(command.GroupId, cancellationToken) is not { } group)
        {
            return SharedErrors.NotFound;
        }

        var settlement = group.SettlementToLink(userId, command.SettlementId);
        if (settlement.IsFailure)
        {
            return settlement.Error;
        }

        var linked = await settlementLedger.PostAsync(group, settlement.Value, userId, command.AccountId, command.CategoryId, cancellationToken);
        if (linked.IsFailure)
        {
            return linked.Error;
        }

        audit.Record(new AuditEntry("shared-expenses", "shared.settlement.linked", "shared_group", group.Id)
        {
            ScopeType = "shared-group", ScopeId = group.Id, After = new { command.SettlementId }
        });
        return await reader.DescribeAsync(group, cancellationToken);
    }
}

public sealed record VoidSettlementCommand(Guid GroupId, Guid SettlementId) : ICommand<SharedGroupDetailResponse>;

internal sealed class VoidSettlementHandler(SharedGroupReader reader, ILedgerPosting ledger, SharedNotifier notifier, IRowLock rows, IAuditLog audit, IClock clock)
    : ICommandHandler<VoidSettlementCommand, SharedGroupDetailResponse>
{
    public async Task<Result<SharedGroupDetailResponse>> HandleAsync(VoidSettlementCommand command, CancellationToken cancellationToken)
    {
        // Locked before reading: two at once would each settle or register the same debt.
        await rows.LockAsync<SharedGroup>(command.GroupId, cancellationToken);
        if (reader.UserId is not { } userId || await reader.FindAsync(command.GroupId, cancellationToken) is not { } group)
        {
            return SharedErrors.NotFound;
        }

        var voided = group.VoidSettlement(userId, command.SettlementId, clock.UtcNow);
        if (voided.IsFailure)
        {
            return voided.Error;
        }

        // The movements both sides put in their accounts for this payment go with it: the money never moved, so the
        // one left behind would be money that is not there. The other side is told.
        var settlement = voided.Value;
        var reason = $"Pago anulado en {group.Name}";
        var (mine, theirs, other) = userId == settlement.FromUserId
            ? (settlement.FromOperationId, settlement.ToOperationId, settlement.ToUserId)
            : (settlement.ToOperationId, settlement.FromOperationId, settlement.FromUserId);

        // Voiding brings the debt back, and who left the workspace could neither see it nor pay it.
        var names = await reader.MemberNamesAsync(cancellationToken);
        if (!names.ContainsKey(other))
        {
            return SharedErrors.SomeoneLeft;
        }

        if (mine is { } operationId)
        {
            var undone = await ledger.VoidAsync(operationId, reason, cancellationToken);
            if (undone.IsFailure)
            {
                return undone.Error;
            }
        }

        if (theirs is { } theirOperationId)
        {
            var undone = await ledger.VoidLinkedAsync(theirOperationId, other, reason, cancellationToken);
            if (undone.IsFailure)
            {
                return undone.Error;
            }
        }

        await notifier.NotifyAsync(
            group, other, $"{SharedGroupReader.NameOf(names, userId)} anuló un pago de {SharedNotifier.Money(settlement.Amount, group.Currency)}",
            theirs is null
                ? $"En «{group.Name}». Lo que cubría se vuelve a deber."
                : $"En «{group.Name}». Lo habías registrado en una de tus cuentas: ese movimiento también se anuló.",
            null, cancellationToken);

        audit.Record(new AuditEntry("shared-expenses", "shared.settlement.voided", "shared_group", group.Id)
        {
            ScopeType = "shared-group", ScopeId = group.Id, After = new { command.SettlementId }
        });
        notifier.Signal(group, userId);
        return await reader.DescribeAsync(group, cancellationToken);
    }
}

/// <summary>Who is owed reminds who owes. Once a day per pair, however many times it is asked.</summary>
public sealed record RemindSharedMemberCommand(Guid GroupId, Guid UserId) : ICommand<Unit>;

internal sealed class RemindSharedMemberHandler(SharedGroupReader reader, SharedNotifier notifier) : ICommandHandler<RemindSharedMemberCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(RemindSharedMemberCommand command, CancellationToken cancellationToken)
    {
        if (reader.UserId is not { } userId || await reader.FindAsync(command.GroupId, cancellationToken) is not { } group)
        {
            return SharedErrors.NotFound;
        }

        var owed = group.Owed(command.UserId, userId);
        if (owed <= 0)
        {
            return Error.BusinessRule("shared.reminder.nothing_owed", "That person owes you nothing in this group.");
        }

        var names = await reader.MemberNamesAsync(cancellationToken);
        await notifier.NotifyAsync(
            group, command.UserId, $"{SharedGroupReader.NameOf(names, userId)} te recuerda un pago",
            $"Le debes {SharedNotifier.Money(owed, group.Currency)} en «{group.Name}».",
            $"shared-reminder:{group.Id}:{userId}:{command.UserId}:{reader.Today():yyyy-MM-dd}", cancellationToken);
        return Unit.Value;
    }
}
