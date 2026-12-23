namespace Gelato.Services;

/// <summary>
/// Pure admission decisions for playback downloads. Kept apart from the hosted service so both
/// authenticated accounts can be checked without touching the queue.
/// </summary>
internal static class PlaybackAdmission
{
    /// <summary>
    /// The playback session's primary user must be present and not disabled. Administrator
    /// status is deliberately irrelevant.
    /// </summary>
    internal static bool IsEligibleUser(
        Guid sessionUserId,
        IEnumerable<(Guid Id, bool IsDisabled)> users
    ) =>
        sessionUserId != Guid.Empty
        && users.Any(user => user.Id == sessionUserId && !user.IsDisabled);

    /// <summary>A stream row must be a cached Gelato stream owned by a Gelato playback item.</summary>
    internal static bool IsEligibleOwner(bool isStreamRow, bool isUncachedStream, bool isGelatoOwner) =>
        isStreamRow && !isUncachedStream && isGelatoOwner;

    /// <summary>Only a reached, unsubmitted, non-attempting source may start a queue attempt.</summary>
    internal static bool ShouldAttemptQueue(bool reached, bool submitted, bool queueing) =>
        reached && !submitted && !queueing;
}
