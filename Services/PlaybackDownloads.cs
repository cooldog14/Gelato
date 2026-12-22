using System.Collections.Concurrent;
using System.Net;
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
    private sealed record Source(Guid Row, Uri Uri);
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

        var key = Key(user, playSession, item.Id, sourceId);
        if (!cache.TryGet(Played, key, out bool queued) || !queued)
            cache.Set(Played, key, new Source(rowId, uri));
    }

    private void OnProgress(object? sender, PlaybackProgressEventArgs e)
    {
        var folder = GelatoPlugin.Instance?.Configuration.PlaybackDownloadPath;
        if (string.IsNullOrEmpty(folder) || !Path.IsPathFullyQualified(folder)
            || e.IsAutomated || e.IsPaused || e.PlaybackPositionTicks is not > 0
            || e.Item is not Video item || string.IsNullOrEmpty(e.PlaySessionId)
            || !Guid.TryParse(e.MediaSourceId, out var sourceId)
            || e.Session is not { } session
            || !e.Users.Any(u => u.Id == session.UserId && u.HasPermission(PermissionKind.IsAdministrator)))
            return;

        var key = Key(session.UserId, e.PlaySessionId, item.Id, sourceId);
        if (!cache.TryGet(Played, key, out Source? source) || source is null)
            return;

        // A progress report must not fail because a download could not be queued.
        try
        {
            var row = library.GetItemById(source.Row) as Video;
            if (row is null || !row.IsStreamRow() || row.IsUncachedStream())
                return;
            var owner = row.PrimaryVersionId is { } primary ? library.GetItemById(primary) as Video : item;
            if (owner is null || !owner.IsGelatoPlaybackItem() || !_pending.TryAdd(owner.Id, 0))
                return;
            if (!_jobs.Writer.TryWrite(new Job(owner, source.Uri, folder)))
            {
                _pending.TryRemove(owner.Id, out _);
                return;
            }
        }
        catch (Exception ex)
        {
            log.LogWarning("Could not queue the playback download for {ItemId}: {Error}", item.Id, ex.GetType().Name);
        }
        finally
        {
            cache.Set(Played, key, true);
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
                deadline.CancelAfter(TimeSpan.FromHours(4));
                if (await StageAsync(client, job.Uri, job.Folder, job.Item, deadline.Token).ConfigureAwait(false))
                    log.LogInformation("Staged playback download for {ItemId}", job.Item.Id);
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

    internal static async Task<bool> StageAsync(HttpClient client, Uri uri, string folder, Video item, CancellationToken ct)
    {
        static bool Completed(string path) => !Path.GetExtension(path).Equals(".partial", StringComparison.OrdinalIgnoreCase);
        var stem = FileStem(item);
        if (Directory.EnumerateFiles(folder, stem + ".*").Any(Completed))
            return false;

        var directory = Path.GetFullPath(folder);
        string[] children = [];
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

        foreach (var child in children)
        {
            directory = Path.Combine(directory, child);
            if (new DirectoryInfo(directory).LinkTarget is not null)
                throw new IOException("Staging subdirectory must not be a symbolic link.");
        }
        if (children.Length > 0 && Directory.Exists(directory)
            && Directory.EnumerateFiles(directory, $"* - {item.Id:N}.*").Any(Completed))
            return false;

        using var response = await StreamLinks.TryGetAsync(client, uri, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        if (response is not { StatusCode: HttpStatusCode.OK, Content.Headers.ContentLength: > 0 and <= 100L * 1024 * 1024 * 1024 } ok
            || ok.Content.Headers.ContentEncoding.Count != 0)
            throw new IOException("Expected a complete file response with a known size.");

        var headers = ok.Content.Headers;
        var filename = headers.ContentDisposition?.FileNameStar ?? headers.ContentDisposition?.FileName?.Trim('"');
        var extension = Path.GetExtension(filename ?? ok.RequestMessage?.RequestUri?.AbsolutePath ?? uri.AbsolutePath).ToLowerInvariant();
        if (extension is not (".mkv" or ".mp4" or ".webm" or ".avi" or ".m4v" or ".mov" or ".ts")
            || headers.ContentType?.MediaType is { } type && type != "application/octet-stream" && !type.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Expected a video file, not a playlist or page.");

        var volume = DriveInfo.GetDrives()
            .Where(d =>
            {
                var relative = Path.GetRelativePath(d.Name, directory);
                return relative != ".."
                    && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                    && !Path.IsPathRooted(relative);
            })
            .MaxBy(d => d.Name.Length);
        var length = headers.ContentLength!.Value;
        if (volume is null || volume.AvailableFreeSpace - length < 2L * 1024 * 1024 * 1024)
            throw new IOException("Insufficient space for playback download.");

        if (children.Length > 0)
        {
            var parent = Path.GetFullPath(folder);
            foreach (var child in children)
            {
                parent = Path.Combine(parent, child);
                if (new DirectoryInfo(parent).LinkTarget is not null)
                    throw new IOException("Staging subdirectory must not be a symbolic link.");
                Directory.CreateDirectory(parent);
            }
        }
        var target = Path.Combine(directory, stem + extension);
        var partial = Path.Combine(directory, $".{Guid.NewGuid():N}.partial");
        try
        {
            await using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous))
            {
                await using var body = await ok.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await body.CopyToAsync(file, ct).ConfigureAwait(false);
                if (file.Length != length)
                    throw new IOException("Incomplete playback download.");
            }
            ct.ThrowIfCancellationRequested();
            File.Move(partial, target);
            return true;
        }
        finally
        {
            File.Delete(partial);
        }
    }
}
