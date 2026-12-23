using System.Buffers;
using System.Diagnostics;
using System.Net;

namespace Gelato.Services;

internal enum StagingReason
{
    None,
    NoResponse,
    HttpStatus,
    UnknownSize,
    Oversize,
    EncodedResponse,
    UnsupportedVideo,
    StagingPermission,
    DiskReserve,
    IncompleteBody,
    Deadline,
}

internal static class StagingReasons
{
    internal static string Code(StagingReason reason) =>
        reason switch
        {
            StagingReason.NoResponse => "no_response",
            StagingReason.HttpStatus => "http_status",
            StagingReason.UnknownSize => "unknown_size",
            StagingReason.Oversize => "oversize",
            StagingReason.EncodedResponse => "encoded_response",
            StagingReason.UnsupportedVideo => "unsupported_video",
            StagingReason.StagingPermission => "staging_permission",
            StagingReason.DiskReserve => "disk_reserve",
            StagingReason.IncompleteBody => "incomplete_body",
            StagingReason.Deadline => "deadline",
            _ => "none",
        };
}

internal readonly record struct StagingResult(
    bool Staged,
    StagingReason Reason,
    long Bytes,
    int? Status,
    TimeSpan Elapsed
);

internal sealed record StagingRequest(
    string Folder,
    string RootStem,
    IReadOnlyList<string> Children,
    string Stem,
    Guid ItemId
);

internal sealed class StagingEnvironment
{
    internal Func<string, long?>? AvailableFreeSpace { get; init; }
    internal bool Pace { get; init; } = true;
    internal long DiskCheckIntervalBytes { get; init; } = StagingTransfer.DiskCheckIntervalBytes;
    internal static StagingEnvironment Default { get; } = new();
}

internal sealed class StagingException(
    StagingReason reason,
    int? status = null,
    long bytes = 0
) : Exception
{
    internal StagingReason Reason { get; } = reason;
    internal int? Status { get; } = status;
    internal long Bytes { get; } = bytes;
}

/// <summary>
/// Downloads one validated stream to an atomic staging file. Network validation happens before
/// any directory or file is created; failures carry fixed reason codes and only safe status/byte
/// counts. The download is paced at 80 Mbps (10,000,000 B/s) and checks the disk reserve at
/// 256 MiB write boundaries.
/// </summary>
internal static class StagingTransfer
{
    internal const long MaxFileBytes = 128L * 1024 * 1024 * 1024;
    internal const long DiskReserveBytes = 50L * 1024 * 1024 * 1024;
    internal const long DiskCheckIntervalBytes = 256L * 1024 * 1024;
    internal const int CopyBufferBytes = 64 * 1024;
    internal const long BytesPerSecond = 10_000_000;
    internal static readonly TimeSpan DefaultDeadline = TimeSpan.FromHours(6);

    private static bool IsCompleted(string path) =>
        !Path.GetExtension(path).Equals(".partial", StringComparison.OrdinalIgnoreCase);

    internal static StagingReason ValidateSize(long? contentLength, out long length)
    {
        length = 0;
        if (contentLength is not > 0)
            return StagingReason.UnknownSize;
        length = contentLength.Value;
        return length > MaxFileBytes ? StagingReason.Oversize : StagingReason.None;
    }

    internal static bool WithinFileLimit(long length) =>
        length > 0 && length <= MaxFileBytes;

    internal static bool HasReserve(long availableFreeSpace, long remainingBytes) =>
        availableFreeSpace >= remainingBytes
        && availableFreeSpace - remainingBytes >= DiskReserveBytes;

    internal static async Task<StagingResult> StageAsync(
        HttpClient client,
        Uri uri,
        StagingRequest request,
        CancellationToken ct,
        StagingEnvironment? environment = null
    )
    {
        var env = environment ?? StagingEnvironment.Default;
        var watch = Stopwatch.StartNew();
        try
        {
            var outcome = await StageCoreAsync(client, uri, request, env, ct)
                .ConfigureAwait(false);
            return outcome is { } staged
                ? new StagingResult(true, StagingReason.None, staged.Bytes, staged.Status, watch.Elapsed)
                : new StagingResult(false, StagingReason.None, 0, null, watch.Elapsed);
        }
        catch (StagingException ex)
        {
            return new StagingResult(false, ex.Reason, ex.Bytes, ex.Status, watch.Elapsed);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new StagingResult(false, StagingReason.Deadline, 0, null, watch.Elapsed);
        }
        catch (UnauthorizedAccessException)
        {
            return new StagingResult(false, StagingReason.StagingPermission, 0, null, watch.Elapsed);
        }
        catch (IOException ex) when (IsPermissionDenied(ex))
        {
            return new StagingResult(false, StagingReason.StagingPermission, 0, null, watch.Elapsed);
        }
    }

    private static bool IsPermissionDenied(IOException ex)
    {
        // Unix EACCES / EPERM can surface as IOException on some filesystems.
        var code = ex.HResult & 0xFFFF;
        return code is 1 or 13;
    }

    private readonly record struct StagedOutcome(long Bytes, int? Status);

    private static async Task<StagedOutcome?> StageCoreAsync(
        HttpClient client,
        Uri uri,
        StagingRequest request,
        StagingEnvironment env,
        CancellationToken ct
    )
    {
        if (
            Directory.EnumerateFiles(request.Folder, request.RootStem + ".*")
                .Any(IsCompleted)
        )
            return null;

        var directory = Path.GetFullPath(request.Folder);
        foreach (var child in request.Children)
        {
            directory = Path.Combine(directory, child);
            if (new DirectoryInfo(directory).LinkTarget is not null)
                throw new IOException("Staging subdirectory must not be a symbolic link.");
        }
        if (
            request.Children.Count > 0
            && Directory.Exists(directory)
            && Directory.EnumerateFiles(directory, $"* - {request.ItemId:N}.*")
                .Any(IsCompleted)
        )
            return null;

        using var response = await StreamLinks
            .TryGetAsync(client, uri, TimeSpan.FromSeconds(15), ct)
            .ConfigureAwait(false);
        if (response is null)
            throw new StagingException(StagingReason.NoResponse);

        var status = (int)response.StatusCode;
        if (response.StatusCode != HttpStatusCode.OK)
            throw new StagingException(StagingReason.HttpStatus, status);

        if (response.Content.Headers.ContentEncoding.Count != 0)
            throw new StagingException(StagingReason.EncodedResponse, status);

        var sizeReason = ValidateSize(response.Content.Headers.ContentLength, out var length);
        if (sizeReason != StagingReason.None)
            throw new StagingException(
                sizeReason,
                status,
                sizeReason == StagingReason.Oversize ? length : 0
            );

        var headers = response.Content.Headers;
        var filename =
            headers.ContentDisposition?.FileNameStar
            ?? headers.ContentDisposition?.FileName?.Trim('"');
        var extension = Path
            .GetExtension(
                filename
                    ?? response.RequestMessage?.RequestUri?.AbsolutePath
                    ?? uri.AbsolutePath
            )
            .ToLowerInvariant();
        var mediaType = headers.ContentType?.MediaType;
        if (
            extension
                is not (
                    ".mkv" or ".mp4" or ".webm" or ".avi" or ".m4v" or ".mov" or ".ts"
                )
            || mediaType is { } type
                && type != "application/octet-stream"
                && !type.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
        )
            throw new StagingException(StagingReason.UnsupportedVideo, status, length);

        if (!HasReserve(FreeSpace(env, directory), length))
            throw new StagingException(StagingReason.DiskReserve, status, length);

        if (request.Children.Count > 0)
        {
            var parent = Path.GetFullPath(request.Folder);
            foreach (var child in request.Children)
            {
                parent = Path.Combine(parent, child);
                if (new DirectoryInfo(parent).LinkTarget is not null)
                    throw new IOException("Staging subdirectory must not be a symbolic link.");
                Directory.CreateDirectory(parent);
            }
        }

        var target = Path.Combine(directory, request.Stem + extension);
        var partial = Path.Combine(directory, $".{Guid.NewGuid():N}.partial");
        var written = 0L;
        var nextDiskCheck = Math.Max(1, env.DiskCheckIntervalBytes);
        try
        {
            await using (
                var file = new FileStream(
                    partial,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    CopyBufferBytes,
                    FileOptions.Asynchronous
                )
            )
            {
                Stream body;
                try
                {
                    body = await response.Content
                        .ReadAsStreamAsync(ct)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException)
                {
                    throw new StagingException(StagingReason.IncompleteBody, status, written);
                }

                var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferBytes);
                try
                {
                    await using (body.ConfigureAwait(false))
                    {
                        var started = Stopwatch.GetTimestamp();
                        while (true)
                        {
                            int read;
                            try
                            {
                                read = await body
                                    .ReadAsync(buffer.AsMemory(0, CopyBufferBytes), ct)
                                    .ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (Exception ex) when (ex is IOException or HttpRequestException)
                            {
                                throw new StagingException(
                                    StagingReason.IncompleteBody,
                                    status,
                                    written
                                );
                            }
                            if (read == 0)
                                break;
                            if (read > length - written)
                                throw new StagingException(
                                    StagingReason.IncompleteBody,
                                    status,
                                    written
                                );
                            try
                            {
                                await file
                                    .WriteAsync(buffer.AsMemory(0, read), ct)
                                    .ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            written += read;

                            if (written >= nextDiskCheck)
                            {
                                var remaining = length - written;
                                if (!HasReserve(FreeSpace(env, directory), remaining))
                                    throw new StagingException(
                                        StagingReason.DiskReserve,
                                        status,
                                        written
                                    );
                                while (nextDiskCheck <= written)
                                    nextDiskCheck += Math.Max(1, env.DiskCheckIntervalBytes);
                            }

                            if (env.Pace)
                            {
                                var now = Stopwatch.GetTimestamp();
                                if (ShouldRebase(written, now - started))
                                    started = now - ScheduledStopwatchTicks(written);
                                var delay = PaceDelay(written, now - started);
                                if (delay > TimeSpan.Zero)
                                    await Task.Delay(delay, ct).ConfigureAwait(false);
                            }
                        }
                    }
                    if (written != length)
                        throw new StagingException(
                            StagingReason.IncompleteBody,
                            status,
                            written
                        );
                    if (ct.IsCancellationRequested)
                        throw new StagingException(
                            StagingReason.Deadline,
                            status,
                            written
                        );
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            File.Move(partial, target, overwrite: false);
            return new StagedOutcome(written, status);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new StagingException(StagingReason.Deadline, status, written);
        }
        finally
        {
            try
            {
                File.Delete(partial);
            }
            catch
            {
                // Best effort cleanup; the caller only publishes the final path.
            }
        }
    }

    internal static long ScheduledStopwatchTicks(long totalBytes) =>
        (long)((Int128)totalBytes * Stopwatch.Frequency / BytesPerSecond);

    internal static long BufferStopwatchTicks =>
        (long)((Int128)CopyBufferBytes * Stopwatch.Frequency / BytesPerSecond);

    internal static TimeSpan PaceDelay(long totalBytes, long elapsedStopwatchTicks)
    {
        var remaining = ScheduledStopwatchTicks(totalBytes) - elapsedStopwatchTicks;
        return remaining <= 0
            ? TimeSpan.Zero
            : TimeSpan.FromTicks(
                (long)((Int128)remaining * TimeSpan.TicksPerSecond / Stopwatch.Frequency)
            );
    }

    internal static bool ShouldRebase(long totalBytes, long elapsedStopwatchTicks) =>
        elapsedStopwatchTicks - ScheduledStopwatchTicks(totalBytes) > BufferStopwatchTicks;

    private static long FreeSpace(StagingEnvironment env, string directory)
    {
        if (env.AvailableFreeSpace is { } probe)
            return probe(directory) ?? -1;
        var volume = DriveInfo
            .GetDrives()
            .Where(d =>
            {
                var relative = Path.GetRelativePath(d.Name, directory);
                return relative != ".."
                    && !relative.StartsWith(
                        ".." + Path.DirectorySeparatorChar,
                        StringComparison.Ordinal
                    )
                    && !Path.IsPathRooted(relative);
            })
            .MaxBy(d => d.Name.Length);
        return volume?.AvailableFreeSpace ?? -1;
    }
}
