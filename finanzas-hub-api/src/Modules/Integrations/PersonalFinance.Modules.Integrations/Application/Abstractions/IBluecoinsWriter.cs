using PersonalFinance.BuildingBlocks.Domain;
using PersonalFinance.Modules.Integrations.Domain;

namespace PersonalFinance.Modules.Integrations.Application.Abstractions;

/// <summary>A movement to add to a copy of Bluecoins, already in its terms. Its accounts are in the base currency.</summary>
/// <param name="CounterId">The id of the other half of a transfer.</param>
/// <param name="Amount">Positive.</param>
/// <param name="CategoryId">Null for a transfer.</param>
public sealed record BluecoinsAddition(
    long Id, long? CounterId, ImportKind Kind, DateTime OccurredAt, long AccountId, long? CounterAccountId, decimal Amount, string Currency, long? CategoryId, string Description,
    string? Note, IReadOnlyList<string> Labels);

/// <param name="Tracker">The small file next to the copy. The app only looks at the copy when this one says it is newer.</param>
/// <param name="LastChange">What the copy says now of when it was last changed.</param>
public sealed record BluecoinsNewCopy(byte[] Content, byte[] Tracker, long LastChange);

/// <summary>
/// Adds movements to a copy of Bluecoins (ADR-026). It gives back another copy: whoever asks decides what to do with it.
/// </summary>
public interface IBluecoinsWriter
{
    /// <summary>
    /// The same copy with those movements and nothing else changed, dated right after the last change of the phone
    /// and never with the time of now: that way anything the phone registered since then is newer and is not lost.
    /// </summary>
    Result<BluecoinsNewCopy> Add(byte[] copy, byte[] tracker, IReadOnlyList<BluecoinsAddition> additions);
}
