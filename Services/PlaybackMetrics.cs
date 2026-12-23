using System.Diagnostics;
using System.Diagnostics.Metrics;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Hosting;

namespace Gelato.Services;

// Count only known stages. Never retain request URLs, headers, item IDs or user identities.
public sealed class PlaybackMetrics : IHostedService, IAsyncResourceFilter, IAsyncActionFilter
{
    private sealed class Counter
    {
        public long Requests;
        public long Failures;
        public long Milliseconds;

        public void Record(double milliseconds, bool failed)
        {
            Interlocked.Add(ref Milliseconds, (long)Math.Round(milliseconds));
            Interlocked.Increment(ref Requests);
            if (failed) Interlocked.Increment(ref Failures);
        }
    }

    private readonly Dictionary<string, Counter> _stages = new()
    {
        ["audio"] = new(), ["video"] = new(), ["hls"] = new(), ["playback_info"] = new(),
        ["aiostreams"] = new(), ["deezer"] = new(), ["itunes"] = new(), ["jellyfiesta"] = new(),
        ["client"] = new()
    };
    private readonly MeterListener _listener = new();

    public object Snapshot() => _stages.ToDictionary(p => p.Key, p => new Dictionary<string, long>
    {
        ["requests"] = Interlocked.Read(ref p.Value.Requests),
        ["failures"] = Interlocked.Read(ref p.Value.Failures),
        ["milliseconds"] = Interlocked.Read(ref p.Value.Milliseconds)
    });

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "System.Net.Http" && instrument.Name == "http.client.request.duration")
                listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<double>((_, seconds, tags, _) =>
        {
            string? stage = null;
            var failed = false;
            foreach (var tag in tags)
            {
                if (tag.Key == "error.type") failed = true;
                if (tag.Key == "server.address")
                    stage = tag.Value switch
                    {
                        "aiostreams" => "aiostreams", "api.deezer.com" => "deezer",
                        "itunes.apple.com" => "itunes", "jellyfiesta" => "jellyfiesta", _ => null
                    };
            }
            if (stage != null) _stages[stage].Record(seconds * 1000, failed);
        });
        _listener.Start();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _listener.Dispose();
        return Task.CompletedTask;
    }

    public Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (context.ActionArguments.TryGetValue("playbackStopInfo", out var value) && value is PlaybackStopInfo stop)
            _stages["client"].Record(0, stop.Failed);
        return next();
    }

    public Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var http = context.HttpContext;
        var action = http.GetActionName();
        var stage = action switch
        {
            "GetAudioStream" or "GetAudioStreamByContainer" or "GetUniversalAudioStream" => "audio",
            "GetVideoStream" or "GetVideoStreamByContainer" => "video",
            "GetHlsVideoSegment" or "GetHlsAudioSegment" or "GetMasterHlsVideoPlaylist" or "GetMasterHlsAudioPlaylist" or "GetVariantHlsVideoPlaylist" or "GetVariantHlsAudioPlaylist" => "hls",
            "GetPlaybackInfo" or "GetPostedPlaybackInfo" => "playback_info",
            _ => null
        };
        if (stage == null || http.Request.Method == "HEAD") return next();
        var counter = _stages[stage];
        var start = Stopwatch.GetTimestamp();
        var initial = stage == "hls" ? http.Request.RouteValues["segmentId"]?.ToString() == "0"
            : !http.Request.Headers.TryGetValue("Range", out var range) || range.ToString().StartsWith("bytes=0-", StringComparison.OrdinalIgnoreCase);
        http.Response.OnStarting(() =>
        {
            if (http.Response.StatusCode >= 400) Interlocked.Increment(ref counter.Failures);
            else if (initial && http.Response.StatusCode < 300)
                counter.Record(Stopwatch.GetElapsedTime(start).TotalMilliseconds, false);
            return Task.CompletedTask;
        });
        return next();
    }
}
