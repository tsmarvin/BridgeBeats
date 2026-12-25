namespace BridgeBeats.Contracts.Enums;

/// <summary>
/// Outcome of an instance-fenced guard that must be acquired before a saga result is written to the
/// PDS: the finalize claim for a final result, or the write-generation advance for a partial one.
/// </summary>
/// <remarks>
/// <see cref="Rejected"/> is the default value on purpose, so an unset outcome never permits a write.
/// </remarks>
public enum SagaWriteGuardOutcome {
    /// <summary>
    /// The guard was not acquired: the saga is missing, its instance token no longer matches, or
    /// another caller already holds the claim or reached the requested generation.
    /// </summary>
    Rejected = 0,

    /// <summary>The guard was acquired, and this caller must perform the write.</summary>
    Acquired = 1,

    /// <summary>
    /// The guard was available but refused because the saga is about to expire. No other caller is
    /// doing the write: the saga is left to expire so the write cannot race its replacement.
    /// </summary>
    SkippedExpiring = 2
}
