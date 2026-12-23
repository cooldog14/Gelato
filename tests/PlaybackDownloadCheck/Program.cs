using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Gelato.Services;

static class Program
{
    private static int _checks;
    private const long Runtime = 100 * TimeSpan.TicksPerSecond;
    private const long Second = TimeSpan.TicksPerSecond;
    private static readonly Guid ItemId = Guid.Parse("0123456789abcdef0123456789abcdef");
    private static readonly Uri VideoUri = new("https://provider.test/video.mkv");

    private static void Check(bool condition, string name)
    {
        _checks++;
        if (!condition)
            throw new InvalidOperationException("Failed: " + name);
    }

    private static long Seconds(double seconds) => (long)Math.Round(seconds * Stopwatch.Frequency);

    private static int Main()
    {
        try
        {
            Watch();
            Admission();
            Staging().GetAwaiter().GetResult();
            Pace();
            Console.WriteLine($"PlaybackDownloadCheck passed ({_checks} checks)");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static void Watch()
    {
        var watch = new PlaybackWatch();
        Check(!watch.Observe(0, 0, false, Runtime), "first report seeds only");
        Check(watch.WatchedTicks == 0, "first report earns nothing");

        var t = 0L;
        var pos = 0L;
        for (var i = 0; i < 4; i++)
        {
            t += Seconds(10);
            pos += 10 * Second;
            Check(!watch.Observe(t, pos, false, Runtime), "below half does not queue");
        }
        t += Seconds(9);
        pos += 9 * Second;
        Check(!watch.Observe(t, pos, false, Runtime), "49% does not queue");
        t += Seconds(1);
        pos += Second;
        Check(watch.Observe(t, pos, false, Runtime), "50% queues");
        Check(watch.WatchedTicks == Runtime - Runtime / 2, "threshold is saturated");

        var startedLate = new PlaybackWatch();
        Check(!startedLate.Observe(0, Runtime * 80 / 100, false, Runtime), "80% start earns nothing");
        Check(!startedLate.Observe(Seconds(10), Runtime * 80 / 100 + 10 * Second, false, Runtime),
            "80% start plus ten seconds is still below half");
        Check(startedLate.WatchedTicks == 10 * Second, "only elapsed viewing counts");

        var seek = new PlaybackWatch();
        Check(!seek.Observe(0, 0, false, Runtime), "seek baseline");
        Check(!seek.Observe(Seconds(10), Runtime * 90 / 100, false, Runtime), "jump to 90% earns nothing");
        Check(seek.WatchedTicks == 0, "jump earns zero");

        var paused = new PlaybackWatch();
        Check(!paused.Observe(0, 0, false, Runtime), "pause baseline");
        Check(!paused.Observe(Seconds(10), 10 * Second, false, Runtime), "normal progress earns 10s");
        Check(!paused.Observe(Seconds(20), 10 * Second, true, Runtime), "paused report earns nothing");
        Check(!paused.Observe(Seconds(30), 10 * Second, false, Runtime), "resume report earns nothing");
        Check(!paused.Observe(Seconds(40), 20 * Second, false, Runtime), "after resume earns 10s");
        Check(paused.WatchedTicks == 20 * Second, "paused interval is not counted");

        var backward = new PlaybackWatch();
        Check(!backward.Observe(0, 0, false, Runtime), "backward baseline");
        Check(!backward.Observe(Seconds(10), 10 * Second, false, Runtime), "earn 10s");
        Check(!backward.Observe(Seconds(20), 20 * Second, false, Runtime), "earn 20s");
        Check(!backward.Observe(Seconds(30), 30 * Second, false, Runtime), "earn 30s");
        Check(!backward.Observe(Seconds(40), 10 * Second, false, Runtime), "backward seek earns nothing");
        Check(!backward.Observe(Seconds(50), 20 * Second, false, Runtime), "progress after seek earns 10s");
        Check(backward.WatchedTicks == 40 * Second, "earned time survives backward seek");

        var idle = new PlaybackWatch();
        Check(!idle.Observe(0, 0, false, Runtime), "idle baseline");
        Check(!idle.Observe(Seconds(31), 31 * Second, false, Runtime), "31s gap earns nothing");
        Check(idle.WatchedTicks == 0, "idle gap earns zero");

        var missing = new PlaybackWatch();
        Check(!missing.Observe(0, 0, false, 0), "missing runtime baseline");
        Check(!missing.Observe(Seconds(10), 10 * Second, false, 0), "missing runtime no queue");
        Check(missing.WatchedTicks == 0, "missing runtime earns zero");

        var jitter = new PlaybackWatch();
        Check(!jitter.Observe(0, 0, false, Runtime), "jitter baseline");
        Check(!jitter.Observe(Seconds(10), 12 * Second, false, Runtime), "2s ahead jitter accepted");
        Check(jitter.WatchedTicks == 10 * Second, "jitter credits elapsed only");
        Check(!jitter.Observe(Seconds(20), 25 * Second, false, Runtime), "3s ahead jump rejected");
        Check(jitter.WatchedTicks == 10 * Second, "rejected jump earns nothing");

        var reset = new PlaybackWatch();
        Check(!reset.Observe(0, Runtime * 40 / 100, false, Runtime), "reset baseline");
        Check(reset.WatchedTicks == 0, "new source starts at zero");

        var unknown = new PlaybackWatch();
        Check(!unknown.Observe(0, 0, false, Runtime), "known baseline");
        Check(!unknown.Observe(Seconds(10), 10 * Second, false, Runtime), "known credit");
        Check(!unknown.Observe(Seconds(20), 10 * Second, false, 0), "runtime disappears");
        Check(unknown.WatchedTicks == 0, "unknown runtime resets watch");
        Check(!unknown.Observe(Seconds(30), 10 * Second, false, Runtime), "known runtime seeds again");

        Check(PlaybackWatch.ToMediaTicks(Stopwatch.Frequency) == Second,
            "one stopwatch second is one media second");
    }

    private static void Admission()
    {
        var user = Guid.NewGuid();
        var other = Guid.NewGuid();

        Check(PlaybackAdmission.IsEligibleUser(user, [(user, false)]),
            "matching non-admin account is eligible");
        Check(PlaybackAdmission.IsEligibleUser(user, [(user, false), (other, false)]),
            "matching account among several is eligible");
        Check(!PlaybackAdmission.IsEligibleUser(Guid.Empty, [(user, false)]),
            "anonymous session is rejected");
        Check(!PlaybackAdmission.IsEligibleUser(user, [(other, false)]),
            "unrelated user is rejected");
        Check(!PlaybackAdmission.IsEligibleUser(user, [(user, true)]),
            "disabled matching account is rejected");
        Check(!PlaybackAdmission.IsEligibleUser(user, [(other, false), (user, true)]),
            "disabled account is rejected even with others present");

        Check(PlaybackAdmission.IsEligibleOwner(true, false, true), "cached Gelato stream row is eligible");
        Check(!PlaybackAdmission.IsEligibleOwner(false, false, true), "unrelated item row is rejected");
        Check(!PlaybackAdmission.IsEligibleOwner(true, true, true), "uncached stream row is rejected");
        Check(!PlaybackAdmission.IsEligibleOwner(true, false, false), "non-Gelato owner is rejected");

        Check(!PlaybackAdmission.ShouldAttemptQueue(false, false, false), "below threshold does not queue");
        Check(PlaybackAdmission.ShouldAttemptQueue(true, false, false), "threshold starts one attempt");
        Check(!PlaybackAdmission.ShouldAttemptQueue(true, true, false), "submitted source does not retry");
        Check(!PlaybackAdmission.ShouldAttemptQueue(true, false, true), "concurrent attempt is not duplicated");
    }

    private static StagingRequest Request(string folder) =>
        new(
            folder,
            $"Movie (2020) - {ItemId:N}",
            ["Movies", "Movie (2020)"],
            $"Movie (2020) - {ItemId:N}",
            ItemId
        );

    private static StagingEnvironment Fast(long? free = null, long interval = StagingTransfer.DiskCheckIntervalBytes) =>
        new()
        {
            Pace = false,
            AvailableFreeSpace = _ => free ?? StagingTransfer.DiskReserveBytes + 500_000_000,
            DiskCheckIntervalBytes = interval,
        };

    private static HttpResponseMessage Response(
        byte[] body,
        long? declaredLength,
        string contentType = "video/x-matroska",
        HttpStatusCode status = HttpStatusCode.OK,
        string? contentEncoding = null
    )
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        content.Headers.ContentLength = declaredLength;
        if (contentEncoding is not null)
            content.Headers.ContentEncoding.Add(contentEncoding);
        return new HttpResponseMessage(status)
        {
            Content = content,
            RequestMessage = new HttpRequestMessage(HttpMethod.Get, VideoUri),
        };
    }

    private sealed class Handler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send
    ) : HttpMessageHandler
    {
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Interlocked.Increment(ref Calls);
            return send(request, cancellationToken);
        }
    }

    private static Handler Ok(byte[] body, long? declaredLength = null) =>
        new((_, _) => Task.FromResult(Response(body, declaredLength ?? body.Length)));

    private static async Task<StagingResult> Run(
        Handler handler,
        string folder,
        StagingEnvironment? env = null,
        CancellationToken ct = default
    )
    {
        using var client = new HttpClient(handler);
        return await StagingTransfer
            .StageAsync(client, VideoUri, Request(folder), ct, env ?? Fast())
            .ConfigureAwait(false);
    }

    private static IEnumerable<string> Partials(string folder) =>
        Directory
            .EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".partial", StringComparison.Ordinal));

    private static async Task Staging()
    {
        // Header and validation guards never create files or directories.
        var guards = new (string Name, Handler Handler, StagingReason Expected, int? Status)[]
        {
            (
                "no_response",
                new Handler((_, _) => throw new HttpRequestException("unreachable")),
                StagingReason.NoResponse,
                null
            ),
            (
                "http_status",
                new Handler((_, _) => Task.FromResult(Response([], 10, status: HttpStatusCode.ServiceUnavailable))),
                StagingReason.HttpStatus,
                503
            ),
            (
                "unknown_size",
                new Handler((_, _) => Task.FromResult(Response([1, 2, 3], null))),
                StagingReason.UnknownSize,
                200
            ),
            (
                "oversize",
                new Handler((_, _) => Task.FromResult(Response([], StagingTransfer.MaxFileBytes + 1))),
                StagingReason.Oversize,
                200
            ),
            (
                "encoded_response",
                new Handler((_, _) => Task.FromResult(Response([1], 1, contentEncoding: "gzip"))),
                StagingReason.EncodedResponse,
                200
            ),
            (
                "unsupported_video",
                new Handler((_, _) => Task.FromResult(Response([1], 1, contentType: "text/html"))),
                StagingReason.UnsupportedVideo,
                200
            ),
        };
        foreach (var (name, handler, expected, status) in guards)
        {
            var folder = Directory.CreateTempSubdirectory("gelato-stage-").FullName;
            try
            {
                var result = await Run(handler, folder).ConfigureAwait(false);
                Check(!result.Staged && result.Reason == expected, $"{name} reason");
                Check(result.Status == status, $"{name} safe status");
                Check(handler.Calls == 1, $"{name} request made once");
                Check(Directory.GetFileSystemEntries(folder).Length == 0, $"{name} writes nothing");
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        // Disk reserve is checked after headers before any directory or file is created.
        {
            var folder = Directory.CreateTempSubdirectory("gelato-stage-").FullName;
            try
            {
                var body = new byte[1000];
                var free = body.Length + StagingTransfer.DiskReserveBytes - 1;
                var result = await Run(Ok(body), folder, Fast(free)).ConfigureAwait(false);
                Check(!result.Staged && result.Reason == StagingReason.DiskReserve, "disk reserve reason");
                Check(Directory.GetFileSystemEntries(folder).Length == 0, "disk reserve writes nothing");
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        // A short body and an overlong body fail safely and leave no partial behind.
        foreach (var (name, body, declared) in new (string, byte[], long)[]
        {
            ("short body", new byte[100], 1000),
            ("overlong body", new byte[2000], 1000),
        })
        {
            var folder = Directory.CreateTempSubdirectory("gelato-stage-").FullName;
            try
            {
                var result = await Run(Ok(body, declared), folder).ConfigureAwait(false);
                Check(!result.Staged && result.Reason == StagingReason.IncompleteBody, $"{name} reason");
                Check(!Partials(folder).Any(), $"{name} removes partial");
                Check(
                    !File.Exists(Path.Combine(folder, "Movies", "Movie (2020)", $"Movie (2020) - {ItemId:N}.mkv")),
                    $"{name} publishes nothing"
                );
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        // A valid transfer finalizes atomically; a second attempt is a staged duplicate.
        {
            var folder = Directory.CreateTempSubdirectory("gelato-stage-").FullName;
            try
            {
                var body = new byte[200_000];
                Random.Shared.NextBytes(body);
                var handler = Ok(body);
                var result = await Run(handler, folder).ConfigureAwait(false);
                var target = Path.Combine(folder, "Movies", "Movie (2020)", $"Movie (2020) - {ItemId:N}.mkv");
                Check(result.Staged && result.Reason == StagingReason.None, "valid transfer stages");
                Check(result.Bytes == body.Length && result.Status == 200, "success byte and status fields");
                Check(File.Exists(target) && new FileInfo(target).Length == body.Length, "final file exact length");
                Check(body.AsSpan().SequenceEqual(File.ReadAllBytes(target)), "final file content");
                Check(!Partials(folder).Any(), "valid transfer leaves no partial");

                var duplicateHandler = Ok(body);
                var duplicate = await Run(duplicateHandler, folder).ConfigureAwait(false);
                Check(!duplicate.Staged && duplicate.Reason == StagingReason.None, "duplicate is not restaged");
                Check(duplicateHandler.Calls == 0, "duplicate skips the network");
                Check(
                    Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Count() == 1,
                    "duplicate leaves one staged file"
                );
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        // Disk recheck at a write boundary cancels and removes the partial.
        {
            var folder = Directory.CreateTempSubdirectory("gelato-stage-").FullName;
            try
            {
                var body = new byte[4096];
                var calls = 0;
                long? Free(string _) =>
                    Interlocked.Increment(ref calls) == 1
                        ? StagingTransfer.DiskReserveBytes + 100_000
                        : StagingTransfer.DiskReserveBytes;
                var env = new StagingEnvironment
                {
                    Pace = false,
                    AvailableFreeSpace = Free,
                    DiskCheckIntervalBytes = 1024,
                };
                var handler = new Handler(
                    (_, _) =>
                    {
                        var content = new StreamContent(new ChunkedStream(body, 1024));
                        content.Headers.ContentType = new MediaTypeHeaderValue("video/x-matroska");
                        content.Headers.ContentLength = body.Length;
                        return Task.FromResult(
                            new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = content,
                                RequestMessage = new HttpRequestMessage(HttpMethod.Get, VideoUri),
                            }
                        );
                    }
                );
                var result = await Run(handler, folder, env).ConfigureAwait(false);
                Check(!result.Staged && result.Reason == StagingReason.DiskReserve, "boundary disk reason");
                Check(result.Bytes == 1024, "boundary disk reports safe bytes");
                Check(calls >= 2, "boundary disk guard rechecked");
                Check(!Partials(folder).Any(), "boundary disk removes partial");
                Check(
                    !File.Exists(Path.Combine(folder, "Movies", "Movie (2020)", $"Movie (2020) - {ItemId:N}.mkv")),
                    "boundary disk publishes nothing"
                );
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        // Cancellation during the body reports a deadline and removes the partial.
        {
            var folder = Directory.CreateTempSubdirectory("gelato-stage-").FullName;
            try
            {
                using var cts = new CancellationTokenSource();
                var handler = new Handler(
                    (_, _) =>
                    {
                        var content = new StreamContent(new CancellingStream(cts));
                        content.Headers.ContentType = new MediaTypeHeaderValue("video/x-matroska");
                        content.Headers.ContentLength = 1000;
                        return Task.FromResult(
                            new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = content,
                                RequestMessage = new HttpRequestMessage(HttpMethod.Get, VideoUri),
                            }
                        );
                    }
                );
                var result = await Run(handler, folder, ct: cts.Token).ConfigureAwait(false);
                Check(!result.Staged && result.Reason == StagingReason.Deadline, "cancellation reason");
                Check(result.Bytes == 100, "cancellation reports safe bytes");
                Check(!Partials(folder).Any(), "cancellation removes partial");
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        // Size admission for the observed ~115 GiB source and the 128 GiB ceiling.
        const long observed = 123_467_974_735;
        Check(StagingTransfer.WithinFileLimit(observed), "observed source admitted");
        Check(StagingTransfer.ValidateSize(observed, out var admitted) == StagingReason.None, "observed size valid");
        Check(admitted == observed, "observed length preserved");
        Check(
            StagingTransfer.HasReserve(observed + StagingTransfer.DiskReserveBytes, observed),
            "observed source with exact reserve admitted"
        );
        Check(
            !StagingTransfer.HasReserve(observed + StagingTransfer.DiskReserveBytes - 1, observed),
            "reserve below 50 GiB rejected"
        );
        var ceiling = 128L * 1024 * 1024 * 1024;
        Check(StagingTransfer.ValidateSize(ceiling, out _) == StagingReason.None, "128 GiB ceiling admitted");
        Check(
            StagingTransfer.ValidateSize(ceiling + 1, out _) == StagingReason.Oversize,
            "above 128 GiB rejected"
        );
        Check(!StagingTransfer.WithinFileLimit(0), "zero length rejected");
        Check(StagingTransfer.DefaultDeadline == TimeSpan.FromHours(6), "transfer deadline is six hours");
    }

    private sealed class ChunkedStream(byte[] data, int chunk) : Stream
    {
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position
        {
            get => _offset;
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            var take = Math.Min(Math.Min(chunk, buffer.Length), data.Length - _offset);
            if (take == 0)
                return ValueTask.FromResult(0);
            data.AsMemory(_offset, take).CopyTo(buffer);
            _offset += take;
            return ValueTask.FromResult(take);
        }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    private sealed class CancellingStream(CancellationTokenSource cts) : Stream
    {
        private int _reads;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            if (_reads++ > 0)
            {
                cts.Cancel();
                return ValueTask.FromException<int>(new OperationCanceledException(cts.Token));
            }
            buffer.Span[..100].Fill(0x5A);
            return ValueTask.FromResult(100);
        }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    private static void Pace()
    {
        var sixtyFourK = StagingTransfer.PaceDelay(64 * 1024, 0);
        var oneMebibyte = StagingTransfer.PaceDelay(1024 * 1024, 0);
        Check(Math.Abs(sixtyFourK.Ticks - 65_536) <= 2, "64 KiB paced at 64 KiB / 10 MB/s");
        Check(Math.Abs(oneMebibyte.Ticks - 1_048_576) <= 2, "1 MiB paced at 1 MiB / 10 MB/s");

        var scheduled = StagingTransfer.ScheduledStopwatchTicks(64 * 1024);
        Check(StagingTransfer.PaceDelay(64 * 1024, scheduled) == TimeSpan.Zero, "on-schedule delay is zero");
        Check(StagingTransfer.PaceDelay(64 * 1024, scheduled + 1) == TimeSpan.Zero, "late delay is zero");
        Check(
            StagingTransfer.ShouldRebase(64 * 1024, scheduled + StagingTransfer.BufferStopwatchTicks + 1),
            "delayed more than one buffer rebases"
        );
        Check(
            !StagingTransfer.ShouldRebase(64 * 1024, scheduled + StagingTransfer.BufferStopwatchTicks),
            "delay within one buffer keeps the schedule"
        );

        // Cumulative scheduling does not accumulate per-buffer rounding loss.
        var once = StagingTransfer.ScheduledStopwatchTicks(16 * 64 * 1024);
        var sum = 16 * StagingTransfer.ScheduledStopwatchTicks(64 * 1024);
        Check(Math.Abs(once - sum) <= 16, "cumulative schedule holds rounding");
    }
}
