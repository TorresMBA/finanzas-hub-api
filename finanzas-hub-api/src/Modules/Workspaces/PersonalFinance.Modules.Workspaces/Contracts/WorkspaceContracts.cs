using PersonalFinance.BuildingBlocks.Domain;

namespace PersonalFinance.Modules.Workspaces.Contracts;

/// <summary>A person who belongs to a workspace in use, with what is needed to act as them there.</summary>
/// <param name="HasOwnBooks">
/// Whether this person keeps books in this workspace: it is their personal one, or a business or another set of
/// books of theirs.
/// </param>
public sealed record ActiveMembership(
    Guid WorkspaceId, Guid UserId, WorkspaceRole Role, string? BaseCurrency, string TimeZone, bool HasOwnBooks, WorkspaceKind Kind);

/// <summary>Someone who belongs to a workspace, as another member may know them: who they are, nothing about their money.</summary>
public sealed record WorkspaceMember(Guid UserId, string DisplayName);

/// <summary>
/// What someone still has open with the others in a workspace, asked before they leave it or are taken out (ADR-023):
/// once out they could no longer reach it. Every module where members share money implements it.
/// </summary>
public interface IMemberCommitments
{
    /// <summary>What the person has to sort out first, told to themselves; null when nothing keeps them.</summary>
    Task<Error?> FindPendingAsync(Guid workspaceId, Guid userId, CancellationToken cancellationToken);
}

/// <summary>Who belongs where. It says nothing about anybody's money.</summary>
public interface IWorkspaceDirectory
{
    /// <summary>The active members of one workspace, by name.</summary>
    Task<IReadOnlyList<WorkspaceMember>> ListMembersAsync(Guid workspaceId, CancellationToken cancellationToken);

    /// <summary>Every active membership of every workspace in use, for background work that has to act as each person in turn.</summary>
    Task<IReadOnlyList<ActiveMembership>> ListActiveMembershipsAsync(CancellationToken cancellationToken);
}
