using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Gelato.Services;

public sealed class PlaybackDownloads(
    Lazy<ISessionManager> sessions,
    ILibraryManager library,
    IItemRepository repository,
    GelatoCache cache,
    IHttpClientFactory clients,
    ILogger<PlaybackDownloads> log
) : BackgroundService
{
    private static readonly CacheRegion Played = GelatoCache.PlaybackDownloadSources;
    private readonly Channel<Job> _jobs = Channel.CreateBounded<Job>(4);
    private readonly ConcurrentDictionary<Guid, byte> _pending = new();
    private readonly object _gate = new();

    private sealed class Source(Guid row, Uri uri, long runtimeTicks)
    {
        public Guid Row { get; } = row;
        public Uri Uri { get; set; } = uri;
        public long RuntimeTicks { get; } = runtimeTicks;
        public PlaybackWatch Watch { get; } = new();
        public bool Submitted { get; set; }
        public bool Queueing { get; set; }
    }

    private sealed record Job(Video Item, Uri Uri, string Folder);

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        sessions.Value.PlaybackProgress += OnProgress;
        return base.StartAsync(cancellationToken);
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        sessions.Value.PlaybackProgress -= OnProgress;
        return base.StopAsync(cancellationToken);
    }

    internal void Remember(HttpContext? request, BaseItem item, IReadOnlyList<MediaSourceInfo> sources)
    {
        if (string.IsNullOrEmpty(GelatoPlugin.Instance?.Configuration.PlaybackDownloadPath)
            || request is null
            || request.GetActionName() is not ("GetVideoStream" or "GetVideoStreamByContainer"
                or "GetMasterHlsVideoPlaylist" or "GetVariantHlsVideoPlaylist" or "GetHlsVideoSegment")
            || !Guid.TryParse(request.User.Claims.FirstOrDefault(c => c.Type is "UserId" or "Jellyfin-UserId")?.Value, out var user)
            || user == Guid.Empty
            || request.Request.Query["PlaySessionId"].ToString() is not { Length: > 0 and <= 128 } playSession
            || sources is not [{ } source]
            || !Guid.TryParse(source.Id, out var sourceId)
            || !Guid.TryParse(source.ETag, out var rowId)
            || StreamLinks.AsHttpUri(source.Path) is not { } uri)
            return;

        var runtimeTicks = source.RunTimeTicks is > 0 ? source.RunTimeTicks.Value
            : item.RunTimeTicks is > 0 ? item.RunTimeTicks.Value
            : 0;
        var key = Key(user, playSession, item.Id, sourceId);
        lock (_gate)
        {
            if (cache.TryGet(Played, key, out Source? existing) && existing is not null)
            {
                if (existing.Row == rowId)
                {
                    // Same release: a fresh URL or segment request keeps the watch state.
                    if (existing.Uri != uri)
                        existing.Uri = uri;
                    return;
                }
            }

            // New source or a changed backing row behind the same primary alias.
            cache.Set(Played, key, new Source(rowId, uri, runtimeTicks));
        }
    }

    private void OnProgress(object? sender, PlaybackProgressEventArgs e)
    {
        var folder = GelatoPlugin.Instance?.Configuration.PlaybackDownloadPath;
        if (string.IsNullOrEmpty(folder) || !Path.IsPathFullyQualified(folder)
            || e.IsAutomated
            || e.Item is not (Movie or Episode) || e.Item is not Video item
            || e.PlaybackPositionTicks is not { } positionTicks
            || e.PlaySessionId is not { Length: > 0 and <= 128 } playSession
            || !Guid.TryParse(e.MediaSourceId, out var sourceId)
            || e.Session is not { } session
            || !PlaybackAdmission.IsEligibleUser(
                session.UserId,
                e.Users.Select(u => (u.Id, u.HasPermission(PermissionKind.IsDisabled)))))
            return;

        var key = Key(session.UserId, playSession, item.Id, sourceId);
        Source? source;
        bool reached;
        lock (_gate)
        {
            if (!cache.TryGet(Played, key, out source) || source is null)
                return;
            reached = source.Watch.Observe(Stopwatch.GetTimestamp(), positionTicks, e.IsPaused, source.RuntimeTicks);
            // A genuine progress report keeps the source state alive; segments do not write here.
            cache.Set(Played, key, source);
            if (!PlaybackAdmission.ShouldAttemptQueue(reached, source.Submitted, source.Queueing))
                return;
            source.Queueing = true;
        }

        // A progress report must not fail because a download could not be queued.
        try
        {
            // Resolve the backing row and owner outside the gate: library lookups touch storage.
            var row = library.GetItemById(source.Row) as Video;
            if (row is null)
                return;
            var owner = row.PrimaryVersionId is { } primary ? library.GetItemById(primary) as Video : item;
            if (
                owner is null
                || !PlaybackAdmission.IsEligibleOwner(
                    row.IsStreamRow(),
                    row.IsUncachedStream(),
                    owner.IsGelatoPlaybackItem()
                )
            )
                return;

            lock (_gate)
            {
                if (!cache.TryGet(Played, key, out Source? current) || !ReferenceEquals(current, source)
                    || source.Submitted || source.Row != row.Id)
                    return;
                if (!_pending.TryAdd(owner.Id, 0))
                    return;
                if (!_jobs.Writer.TryWrite(new Job(owner, source.Uri, folder)))
                {
                    _pending.TryRemove(owner.Id, out _);
                    return;
                }
                source.Submitted = true;
            }
        }
        catch (Exception ex)
        {
            log.LogWarning("Could not queue the playback download for {ItemId}: {Error}", item.Id, ex.GetType().Name);
        }
        finally
        {
            lock (_gate)
                source.Queueing = false;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var job in _jobs.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                if (GelatoPlugin.Instance?.Configuration.PlaybackDownloadPath != job.Folder
                    || HasLocalCopy(job.Item))
                    continue;
                using var client = clients.CreateClient(StreamHosts.ClientName);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                deadline.CancelAfter(StagingTransfer.DefaultDeadline);
                var result = await StageAsync(client, job.Uri, job.Folder, job.Item, deadline.Token)
                    .ConfigureAwait(false);
                if (result.Staged)
                {
                    log.LogInformation(
                        "Staged playback download for {ItemId}: status={Status} bytes={Bytes} elapsed={ElapsedSeconds:F1}s",
                        job.Item.Id,
                        result.Status,
                        result.Bytes,
                        result.Elapsed.TotalSeconds
                    );
                }
                else if (!stoppingToken.IsCancellationRequested && result.Reason != StagingReason.None)
                {
                    log.LogWarning(
                        "Playback download failed for {ItemId}: {Reason} status={Status} bytes={Bytes}",
                        job.Item.Id,
                        StagingReasons.Code(result.Reason),
                        result.Status,
                        result.Bytes
                    );
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // Provider URLs can contain credentials. Do not log exceptions or URLs.
                log.LogWarning("Playback download failed for {ItemId}: {Error}", job.Item.Id, ex.GetType().Name);
            }
            finally
            {
                _pending.TryRemove(job.Item.Id, out _);
            }
        }
    }

    private bool HasLocalCopy(Video item)
    {
        static bool Local(Video v) => !v.IsGelatoPlaybackItem() && File.Exists(v.Path);
        if (library.GetLinkedAlternateVersions(item).Any(Local))
            return true;

        var ids = item.ProviderIds.Where(p => p.Key is "Imdb" or "Tmdb" or "Tvdb" or "Stremio")
            .ToDictionary(p => p.Key, p => p.Value);
        return ids.Count > 0 && repository.GetItemList(new InternalItemsQuery
        {
            HasAnyProviderId = ids,
            IncludeItemTypes = [item.GetBaseItemKind()],
            IncludeOwnedItems = true,
            Recursive = true,
        }).OfType<Video>().Any(v => Local(v) && (item is not Episode episode
            || v is Episode other && other.ParentIndexNumber == episode.ParentIndexNumber
                && other.IndexNumber == episode.IndexNumber));
    }

    private static string Key(Guid user, string session, Guid item, Guid source) => $"{user:N}:{session}:{item:N}:{source:N}";

    private static string SafeTitle(string name, int limit) =>
        new string(name.Take(limit).Select(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '(' or ')' ? c : '_').ToArray()).Trim();

    private static string FileStem(Video item)
    {
        var name = item is Episode ep
            ? $"{ep.SeriesName} - S{ep.ParentIndexNumber:00}E{ep.IndexNumber:00}"
            : $"{item.Name} ({item.ProductionYear})";
        return $"{SafeTitle(name, 50)} - {item.Id:N}";
    }

    internal static Task<StagingResult> StageAsync(
        HttpClient client,
        Uri uri,
        string folder,
        Video item,
        CancellationToken ct
    )
    {
        var rootStem = FileStem(item);
        string[] children = [];
        var stem = rootStem;
        var title = SafeTitle((item is Episode episode ? episode.SeriesName : item.Name) ?? "", 80);
        if (title.Length > 0)
        {
            if (item is Episode { ParentIndexNumber: >= 0 and var season, IndexNumber: > 0 and var number })
            {
                children = ["TV", title, FormattableString.Invariant($"Season {season:00}")];
                stem = FormattableString.Invariant($"{title} - S{season:00}E{number:00} - {item.Id:N}");
            }
            else if (item is Movie && item.ProductionYear is >= 1000 and <= 9999 and var year)
            {
                var movie = FormattableString.Invariant($"{title} ({year})");
                children = ["Movies", movie];
                stem = $"{movie} - {item.Id:N}";
            }
        }

        return StagingTransfer.StageAsync(
            client,
            uri,
            new StagingRequest(folder, rootStem, children, stem, item.Id),
            ct
        );
    }
}
