using System.Diagnostics;

namespace Gelato.Services;

/// <summary>
/// Counts actual viewing time from one play session's progress reports. A later report earns
/// credit only when it follows an unpaused report closely enough that the position movement is
/// consistent with normal playback. Pauses, seeks, jumps and long gaps reseed the baseline with
/// no credit; the already earned watching time stays.
/// </summary>
internal sealed class PlaybackWatch
{
    private const long MaxGapSeconds = 30;
    private static readonly long JitterToleranceTicks = TimeSpan.FromSeconds(2).Ticks;
    private static readonly long MaxGapStopwatchTicks =
        Stopwatch.Frequency > long.MaxValue / MaxGapSeconds
            ? long.MaxValue
            : Stopwatch.Frequency * MaxGapSeconds;

    private bool _hasBaseline;
    private bool _lastPaused;
    private long _lastTimestamp;
    private long _lastPositionTicks;
    private long _lastRuntimeTicks;
    private long _watchedTicks;

    internal long WatchedTicks => _watchedTicks;

    internal static long RequiredTicks(long runtimeTicks) => runtimeTicks - runtimeTicks / 2;

    internal static long ToMediaTicks(long stopwatchTicks) =>
        (long)((Int128)stopwatchTicks * TimeSpan.TicksPerSecond / Stopwatch.Frequency);

    /// <summary>
    /// Feeds one report. <paramref name="timestamp"/> is a monotonic <see cref="Stopwatch"/>
    /// timestamp and <paramref name="positionTicks"/> is Jellyfin's reported playback position.
    /// Returns whether the watched threshold has been reached.
    /// </summary>
    internal bool Observe(long timestamp, long positionTicks, bool paused, long runtimeTicks)
    {
        if (runtimeTicks <= 0)
        {
            _hasBaseline = false;
            _watchedTicks = 0;
            return false;
        }

        if (!_hasBaseline || runtimeTicks != _lastRuntimeTicks)
        {
            Seed(timestamp, positionTicks, paused, runtimeTicks);
            return false;
        }

        var elapsedRaw = timestamp > _lastTimestamp ? timestamp - _lastTimestamp : 0;
        var elapsedMedia =
            elapsedRaw > 0 && elapsedRaw <= MaxGapStopwatchTicks
                ? ToMediaTicks(elapsedRaw)
                : 0;
        var positionDelta = positionTicks - _lastPositionTicks;
        var valid =
            !paused
            && !_lastPaused
            && elapsedMedia > 0
            && positionTicks >= 0
            && positionTicks <= runtimeTicks
            && _lastPositionTicks >= 0
            && _lastPositionTicks <= runtimeTicks
            && positionDelta > 0
            && positionDelta <= elapsedMedia + JitterToleranceTicks;
        if (valid)
        {
            var required = RequiredTicks(runtimeTicks);
            var credit = Math.Min(positionDelta, elapsedMedia);
            _watchedTicks =
                _watchedTicks >= required - Math.Min(credit, required)
                    ? required
                    : _watchedTicks + credit;
        }

        Seed(timestamp, positionTicks, paused, runtimeTicks);
        return _watchedTicks >= RequiredTicks(runtimeTicks);
    }

    private void Seed(long timestamp, long positionTicks, bool paused, long runtimeTicks)
    {
        _lastTimestamp = timestamp;
        _lastPositionTicks = positionTicks;
        _lastPaused = paused;
        _lastRuntimeTicks = runtimeTicks;
        _hasBaseline = true;
    }
}
