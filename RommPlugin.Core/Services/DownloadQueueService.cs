using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using RommPlugin.Core.Constants;
using RommPlugin.Core.Decisions;
using RommPlugin.Core.Helpers;
using RommPlugin.Core.Logging;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using RommPlugin.Core.Models;
using RommPlugin.Core.Models.Statics;

namespace RommPlugin.Core.Services
{
    /// <summary>
    /// Manages a queue of download items with support for concurrent downloads,
    /// progress tracking, resume capability, and persistent state.
    /// </summary>
    public class DownloadQueueService : IDownloadQueueService, IRuntimeSettingsConsumer
    {
        private readonly SemaphoreSlim _semaphore;
        private readonly object _httpLock = new object();
        private HttpClient _http;
        private readonly List<HttpClient> _retiredHttpClients = new List<HttpClient>();
        private string _baseUrl;
        private readonly List<DownloadItem> _items;
        private readonly string _stateFilePath;
        private string _romsPath;
        private readonly object _lock = new object();
        private readonly HashSet<int> _removedIds = new HashSet<int>();

        /// <summary>Serializes the read-merge-write sequence of <see cref="SaveState"/>.</summary>
        private readonly object _saveLock = new object();
        private CancellationTokenSource _cts;

        /// <summary>
        /// When false, transient transfer failures fail immediately instead of
        /// scheduling automatic backoff. Used by tests that need a deterministic
        /// terminal state without waiting for the retry timer.
        /// </summary>
        private readonly bool _autoRetryTransient;

        /// <summary>
        /// No data received for this long aborts the download as stalled.
        /// Applies per read chunk (sliding), so slow connections survive.
        /// </summary>
        private static readonly TimeSpan StallTimeout = TimeSpan.FromMinutes(5);

        /// <inheritdoc/>
        public event Action<DownloadItem> ItemStateChanged;

        /// <inheritdoc/>
        public event Action AllDownloadsCompleted;

        /// <inheritdoc/>
        public event Action<DownloadItem> ProgressChanged;

        /// <inheritdoc/>
        public IReadOnlyList<DownloadItem> Items
        {
            get { lock (_lock) return _items.ToList(); }
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="DownloadQueueService"/> class.
        /// </summary>
        /// <param name="stateFilePath">Path to the file used to persist queue state.</param>
        /// <param name="romsPath">Local directory where downloaded ROM files are stored.</param>
        /// <param name="rommBaseUrl">Base URL of the RomM server.</param>
        /// <param name="concurrentLimit">Maximum number of simultaneous downloads. Defaults to 5.</param>
        /// <param name="autoRetryTransient">
        /// When false, transient failures become terminal instead of scheduling an
        /// automatic backoff retry. Production callers keep the default (true).
        /// </param>
        public DownloadQueueService(string stateFilePath, string romsPath, string rommBaseUrl, int concurrentLimit = 5, bool autoRetryTransient = true)
        {
            _stateFilePath = stateFilePath;
            _romsPath = romsPath;
            _baseUrl = rommBaseUrl;
            _autoRetryTransient = autoRetryTransient;
            _semaphore = new SemaphoreSlim(concurrentLimit, concurrentLimit);
            _items = new List<DownloadItem>();
            _cts = new CancellationTokenSource();

            _http = new HttpClient
            {
                BaseAddress = new Uri(rommBaseUrl),
                Timeout = Timeout.InfiniteTimeSpan
            };
        }

        /// <inheritdoc/>
        public void SetAuthentication(string baseUrl, string token = null, string username = null, string password = null)
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
                baseUrl = string.IsNullOrWhiteSpace(_baseUrl) ? "http://localhost" : _baseUrl;
            baseUrl = baseUrl.Trim();

            var http = new HttpClient
            {
                BaseAddress = new Uri(baseUrl),
                Timeout = Timeout.InfiniteTimeSpan
            };
            AuthHeaderHelper.ApplyAuthentication(http, token, username, password);

            lock (_httpLock)
            {
                _baseUrl = baseUrl;
                // Keep the previous client alive for in-flight downloads; it is
                // disposed when the service itself is disposed. Disposing it
                // here would abort an active transfer just because the user
                // saved settings.
                if (_http != null)
                    _retiredHttpClients.Add(_http);
                _http = http;
            }
        }

        /// <inheritdoc/>
        public void ApplySettings(RommPluginSettings settings)
        {
            if (settings == null)
                return;

            lock (_lock)
            {
                _romsPath = settings.RomsPath ?? string.Empty;
            }

            var baseUrl = string.IsNullOrWhiteSpace(settings.RommBaseUrl)
                ? _baseUrl
                : settings.RommBaseUrl.Trim();
            if (string.IsNullOrWhiteSpace(baseUrl))
                baseUrl = "http://localhost";

            SetAuthentication(baseUrl, settings.ClientApiToken, settings.Username, settings.Password);
        }

        /// <inheritdoc/>
        public void Enqueue(int gameId, string gameName, string fsName, string fsPath)
        {
            DownloadItem item = null;
            lock (_lock)
            {
                // A game that was removed and is being queued again must not be
                // skipped by LoadState: the removal marker is only cleared after a
                // successful save of the removal itself, so a save that skipped
                // (unreadable file) left it behind and the fresh row vanished on
                // the next open.
                _removedIds.Remove(gameId);

                // A terminal verdict (server-side archive/config problem) is only
                // cleared by an explicit user force-retry: sync, repair and
                // startup re-enqueueing must never reset it into a fresh download.
                if (_items.Any(i => i.GameId == gameId && RetryPolicy.IsTerminalBlocked(i)))
                    return;

                // Same protection when the verdict lives only in the shared file.
                var diskItems = ReadStateItems();
                if (diskItems != null && diskItems.Any(i => i.GameId == gameId && RetryPolicy.IsTerminalBlocked(i)))
                    return;

                _items.RemoveAll(i => i.GameId == gameId &&
                    (i.Status == DownloadStatus.Failed ||
                     i.Status == DownloadStatus.Installed));

                if (_items.Any(i => i.GameId == gameId &&
                    (i.Status == DownloadStatus.Downloading ||
                     i.Status == DownloadStatus.Pending ||
                     i.Status == DownloadStatus.WaitingInstall ||
                     i.Status == DownloadStatus.Completed ||
                     i.Status == DownloadStatus.Cancelled)))
                {
                    return;
                }

                var localDir = Path.Combine(
                    _romsPath,
                    RommConstants.RomsSubfolder,
                    fsPath?.Replace("/", "\\") ?? "");

                Directory.CreateDirectory(localDir);

                var localFile = Path.Combine(localDir, fsName);

                item = new DownloadItem
                {
                    GameId = gameId,
                    GameName = gameName,
                    FsName = fsName,
                    FsPath = fsPath,
                    FilePath = localFile,
                    PartFilePath = localFile + ".part",
                    Status = DownloadStatus.Pending,
                    StatusUpdatedAt = DateTime.UtcNow,
                    AddedAt = DateTime.UtcNow,
                    Cts = new CancellationTokenSource()
                };

                _items.Add(item);
            }

            ItemStateChanged?.Invoke(item);
            StartNext();
        }

        /// <inheritdoc/>
        public void StartNext()
        {
            var toStart = new List<DownloadItem>();

            lock (_lock)
            {
                // Reserve each slot synchronously: two concurrent passes must
                // never hand the same Pending item to two workers, which ends in
                // a FileShare.None clash on the .part file (looks like "one at a
                // time" and a random Failed row).
                while (_semaphore.Wait(0))
                {
                    var now = DateTime.UtcNow;
                    var item = _items.FirstOrDefault(i =>
                        i.Status == DownloadStatus.Pending
                        && (!i.NextRetryAt.HasValue || i.NextRetryAt.Value <= now));
                    if (item == null)
                    {
                        _semaphore.Release();
                        break;
                    }

                    item.Status = DownloadStatus.Downloading;
                    toStart.Add(item);
                }
            }

            foreach (var item in toStart)
            {
                try
                {
                    StartDownload(item);
                }
                catch (Exception ex)
                {
                    // A reserved slot must never be stranded: without this the
                    // queue would stop starting downloads for the rest of the
                    // session. Task.Run failing is the only realistic trigger.
                    RommLogger.LogError($"[Download] Game {item.GameId} could not be started: {ex.Message}");
                    item.Status = DownloadStatus.Failed;
                    item.Error = ex.Message;
                    try { _semaphore.Release(); } catch { }
                    ItemStateChanged?.Invoke(item);
                    SaveState();
                }
            }
        }

        private void StartDownload(DownloadItem item)
        {
            // The concurrency slot was already reserved by StartNext; this task
            // owns it until it finishes and releases it exactly once.
            Task.Run(async () =>
            {
                try
                {
                    // The start notification lives inside the task, not in
                    // StartNext: a throwing subscriber must not stop the
                    // download from starting while its slot is already
                    // reserved, which would leak the slot and wedge the queue.
                    try { ItemStateChanged?.Invoke(item); }
                    catch (Exception notifyEx)
                    {
                        RommLogger.LogError($"[Download] State listener failed for game {item.GameId}: {notifyEx.Message}");
                    }

                    await DownloadWithResumeAsync(item, item.Cts.Token);
                }
                catch (OperationCanceledException)
                {
                    // User cancel deletes the .part; a stall timeout (fired from
                    // the linked token below) keeps it for resume and backs off.
                    bool userCancel = false;
                    try { userCancel = item.Cts?.IsCancellationRequested == true; } catch { }

                    if (item.PreservePartFile)
                    {
                        // The row was dropped from the queue while queued or in
                        // flight: leave the .part untouched so a later re-queue
                        // resumes instead of restarting from zero.
                        RommLogger.Log($"[Download] Game {item.GameId} '{item.GameName}': row dropped, keeping partial file for resume");
                    }
                    else if (userCancel)
                    {
                        try { if (File.Exists(item.PartFilePath)) File.Delete(item.PartFilePath); }
                        catch { }
                    }
                    else
                    {
                        // Stall timeout: transient. Keep the .part and back off.
                        ScheduleTransientRetry(
                            item,
                            "Download stalled (no data received)",
                            "Stall",
                            null);
                    }

                    SaveState();
                }
                catch (Exception ex)
                {
                    var disposition = RetryPolicy.ClassifyException(ex);
                    var code = ErrorCodeFor(ex);

                    if (disposition == RetryDisposition.Permanent)
                    {
                        // 4xx (except 408/429): retrying the same request cannot
                        // succeed. Keep the .part for a manual Retry.
                        item.Status = DownloadStatus.Failed;
                        item.Error = ex.Message;
                        item.ErrorCode = code;
                        item.NextRetryAt = null;
                        RommLogger.LogError(
                            $"[Download] Game {item.GameId} '{item.GameName}' phase=transfer code={code} path='{item.PartFilePath}' permanent failure: {ex.Message}");
                        ItemStateChanged?.Invoke(item);
                    }
                    else if (disposition == RetryDisposition.CorruptArchive)
                    {
                        HandleCorruptDownload(item, item.PartFilePath, code, ex.Message);
                    }
                    else
                    {
                        // Transient: exponential backoff with jitter, honouring
                        // the server's Retry-After when it sent one. The .part is
                        // kept so the retry resumes instead of restarting.
                        var retryAfter = (ex as RommHttpException)?.RetryAfter;
                        ScheduleTransientRetry(item, ex.Message, code, retryAfter);
                    }

                    SaveState();
                }
                finally
                {
                    _semaphore.Release();
                    StartNext();
                    CheckAllCompleted();
                }
            });
        }

        private async Task DownloadWithResumeAsync(DownloadItem item, CancellationToken ct)
        {
            var forceFresh = false;
            while (true)
            {
                var restart = await TransferAsync(item, forceFresh, ct);
                if (!restart)
                    break;
                if (forceFresh)
                    throw new IOException("server response changed while restarting the download");
                forceFresh = true;
            }

            FinishDownload(item);
        }

        private async Task<bool> TransferAsync(DownloadItem item, bool forceFresh, CancellationToken ct)
        {
            if (forceFresh)
                DeletePartForRestart(item);

            long existingBytes = 0;
            if (File.Exists(item.PartFilePath))
            {
                existingBytes = new FileInfo(item.PartFilePath).Length;
            }

            if (existingBytes == 0)
            {
                item.ResumedFromBytes = 0;
                item.ResumeValidator = null;
                item.TotalBytes = 0;
            }

            var overlap = ResumeOverlap.OverlapFor(existingBytes);
            var rangeStart = existingBytes - overlap;
            byte[] localTail = overlap > 0 ? ReadPartTail(item.PartFilePath, existingBytes, overlap) : null;
            if (overlap > 0 && localTail == null)
            {
                overlap = 0;
                rangeStart = 0;
                DeletePartForRestart(item);
                existingBytes = 0;
            }

            FileMode mode;
            long totalBytes;

            using (var request = new HttpRequestMessage(HttpMethod.Get,
                DownloadEndpoint.ForGame(item.GameId, item.FsName)))
            {
                request.Headers.Range = new RangeHeaderValue(rangeStart, null);
                if (existingBytes > 0)
                {
                    var ifRange = ResumeOverlap.ParseValidator(item.ResumeValidator);
                    if (ifRange != null)
                        request.Headers.IfRange = ifRange;
                }

                using (var response = await _http.SendAsync(request,
                    HttpCompletionOption.ResponseHeadersRead, ct))
                {
                    RommLogger.Log($"[Download] Game {item.GameId} '{item.GameName}': HTTP {(int)response.StatusCode} {response.StatusCode} (resuming from {existingBytes} bytes, overlap {overlap})");

                    if (!response.IsSuccessStatusCode)
                    {
                        var ex = new RommHttpException(
                            (int)response.StatusCode,
                            $"HTTP {(int)response.StatusCode} {response.StatusCode}");
                        try
                        {
                            var retryAfter = response.Headers.RetryAfter;
                            if (retryAfter != null)
                            {
                                ex.RetryAfter = retryAfter.Delta
                                    ?? (retryAfter.Date.HasValue
                                        ? retryAfter.Date.Value - DateTimeOffset.UtcNow
                                        : (TimeSpan?)null);
                            }
                        }
                        catch
                        {
                        }
                        throw ex;
                    }
                    var contentRange = response.Content.Headers.ContentRange;
                    if (existingBytes > 0 && response.StatusCode != HttpStatusCode.PartialContent)
                    {
                        RommLogger.Log($"[Download] Game {item.GameId} '{item.GameName}': server ignored Range (or If-Range failed), restarting from zero");
                    }
                    if (response.StatusCode == HttpStatusCode.PartialContent)
                    {
                        var rangeProblem = ResumeOverlap.CheckPartialResponse(
                            contentRange?.From,
                            contentRange?.Length,
                            rangeStart,
                            item.TotalBytes);
                        if (rangeProblem != null)
                        {
                            RommLogger.Log($"[Download] Game {item.GameId} '{item.GameName}': unsafe resume ({rangeProblem}), restarting from zero");
                            return true;
                        }

                        if (existingBytes > 0)
                        {
                            mode = FileMode.Append;
                        }
                        else
                        {
                            mode = FileMode.Create;
                            item.ResumeValidator = ResumeOverlap.ValidatorFrom(response.Headers.ETag);
                        }
                    }
                    else
                    {
                        mode = FileMode.Create;
                        existingBytes = 0;
                        overlap = 0;
                        item.ResumedFromBytes = 0;
                        item.ResumeValidator = ResumeOverlap.ValidatorFrom(response.Headers.ETag);
                    }

                    // Prefer the server's own total (Content-Range) — RomM may
                    // stream without Content-Length, which used to leave
                    // TotalBytes at 0 and the progress bar dead at 0%.
                    totalBytes = contentRange?.Length
                        ?? (existingBytes + Math.Max(0, (response.Content.Headers.ContentLength ?? 0) - overlap));

                    item.TotalBytes = totalBytes;
                    item.BytesReceived = existingBytes;
                    item._lastUpdateTime = DateTime.UtcNow;
                    item._lastBytesReceived = existingBytes;

                    using (var stream = await response.Content.ReadAsStreamAsync())
                    using (var stallCts = new CancellationTokenSource())
                    using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, stallCts.Token))
                    {
                        var buffer = new byte[RommConstants.HttpBufferSize];
                        int bytesRead;
                        var lastProgressUpdate = DateTime.UtcNow;
                        var lastStateSave = DateTime.UtcNow;

                        // Sliding stall timeout: a hung connection aborts even though
                        // the client has no overall timeout (large ROMs need it).
                        // Reset on every chunk; the .part file is kept for resume.
                        stallCts.CancelAfter(StallTimeout);

                        if (overlap > 0)
                        {
                            var remoteOverlap = new byte[overlap];
                            var filled = 0;
                            while (filled < overlap)
                            {
                                var n = await stream.ReadAsync(remoteOverlap, filled, (int)overlap - filled, linkedCts.Token);
                                if (n <= 0) break;
                                filled += n;
                                stallCts.CancelAfter(StallTimeout);
                            }

                            if (filled < overlap || !ResumeOverlap.BytesEqual(localTail, remoteOverlap, (int)overlap))
                            {
                                RommLogger.Log(
                                    $"[Download] Game {item.GameId} '{item.GameName}': resume overlap mismatch at {rangeStart} " +
                                    $"({filled}/{overlap} bytes compared); server archive changed, restarting from zero");
                                return true;
                            }

                            if (item.ResumedFromBytes <= 0)
                                item.ResumedFromBytes = existingBytes;
                            RommLogger.Log($"[Download] Game {item.GameId} '{item.GameName}': resume overlap verified ({overlap} bytes), appending from {existingBytes}");
                        }

                        using (var file = new FileStream(item.PartFilePath, mode, FileAccess.Write, FileShare.None))
                        while ((bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length, linkedCts.Token)) > 0)
                        {
                            stallCts.CancelAfter(StallTimeout);
                            await file.WriteAsync(buffer, 0, bytesRead, ct);
                            item.BytesReceived += bytesRead;

                            var now = DateTime.UtcNow;
                            if ((now - lastProgressUpdate).TotalMilliseconds > 500)
                            {
                                UpdateProgress(item);
                                ProgressChanged?.Invoke(item);
                                lastProgressUpdate = now;

                                // Persist periodically so download-state.json
                                // tracks the real byte count instead of freezing
                                // at the value from the last status change.
                                if ((now - lastStateSave).TotalSeconds >= 5)
                                {
                                    SaveState();
                                    lastStateSave = now;
                                }
                            }
                        }
                    }
                }
            }

            return false;
        }

        private static void DeletePartForRestart(DownloadItem item)
        {
            try
            {
                if (!string.IsNullOrEmpty(item.PartFilePath) && File.Exists(item.PartFilePath))
                    File.Delete(item.PartFilePath);
            }
            catch (Exception ex)
            {
                throw new IOException($"could not delete partial file '{item.PartFilePath}' to restart: {ex.Message}", ex);
            }

            item.ResumedFromBytes = 0;
            item.ResumeValidator = null;
            item.BytesReceived = 0;
        }

        private static byte[] ReadPartTail(string path, long length, long count)
        {
            try
            {
                var tail = new byte[count];
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    fs.Seek(length - count, SeekOrigin.Begin);
                    var filled = 0;
                    while (filled < count)
                    {
                        var n = fs.Read(tail, filled, (int)count - filled);
                        if (n <= 0) return null;
                        filled += n;
                    }
                }
                return tail;
            }
            catch (Exception ex)
            {
                RommLogger.LogError($"[Download] could not read tail of '{path}' for resume check: {ex.Message}");
                return null;
            }
        }

        private void FinishDownload(DownloadItem item)
        {
            if (item.Status == DownloadStatus.Cancelled)
            {
                try { if (File.Exists(item.PartFilePath)) File.Delete(item.PartFilePath); }
                catch { }
                return;
            }

            var finalPath = item.FilePath;
            var isZipContent = false;
            try
            {
                using (var fs = File.OpenRead(item.PartFilePath))
                {
                    var header = new byte[4];
                    if (fs.Read(header, 0, 4) == 4)
                    {
                        isZipContent = header[0] == 0x50 && header[1] == 0x4B &&
                                       header[2] == 0x03 && header[3] == 0x04;
                        var hasZipExtension = finalPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

                        if (isZipContent && !hasZipExtension)
                        {
                            finalPath = finalPath + ".zip";
                        }
                        else if (!isZipContent && hasZipExtension)
                        {
                            finalPath = finalPath.Substring(0, finalPath.Length - 4);
                        }
                    }
                }
            }
            catch { }

            if (File.Exists(finalPath))
            {
                try { File.Delete(finalPath); } catch { }
            }

            File.Move(item.PartFilePath, finalPath);
            item.FilePath = finalPath;

            // Integrity gate: a truncated/corrupt archive must never reach the
            // install pass as "Installing". Opening the central directory here
            // is cheap even for a multi-gigabyte ROM and catches the failure now
            // instead of minutes into an extraction. Failing with the corrupt
            // marker routes the item into the existing delete + re-download flow
            // (bounded by MaxCorruptArchiveRedownloads).
            var wasResumed = item.ResumedFromBytes > 0;
            if (wasResumed && isZipContent)
                RommLogger.Log($"[Download] Game {item.GameId} '{item.GameName}': zip was resumed from {item.ResumedFromBytes} bytes; running full integrity test");

            if (!DownloadArchiveDecider.IsReleasable(finalPath, isZipContent, wasResumed, out var integrityError))
            {
                HandleCorruptDownload(
                    item,
                    finalPath,
                    RommConstants.CorruptArchiveMarker,
                    string.IsNullOrWhiteSpace(integrityError)
                        ? "downloaded archive is unreadable (corrupt/truncated)"
                        : $"downloaded archive failed the integrity test: {integrityError}");
                SaveState();
                return;
            }

            // Legacy bulk-download wrappers are normalized right away so the
            // install pass and persisted state never point at an envelope.
            if (finalPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                var wrapper = WrapperArchiveRepair.Inspect(finalPath, item.FsName);
                if (wrapper.IsWrapper)
                {
                    var repair = WrapperArchiveRepair.Unwrap(finalPath, item.FsName);
                    if (repair.IsWrapper && repair.Success)
                    {
                        RommLogger.Log($"[Download] Game {item.GameId} '{item.GameName}': unwrapped legacy wrapper '{finalPath}' -> '{repair.FinalPath}'");
                        finalPath = repair.FinalPath;
                        item.FilePath = finalPath;
                    }
                    else if (repair.IsWrapper)
                    {
                        item.Status = DownloadStatus.Failed;
                        item.Error = $"Wrapper archive could not be unwrapped: {repair.Error}";
                        item.ErrorCode = "WrapperUnwrapFailed";
                        item.NextRetryAt = null;
                        item.CompletedAt = DateTime.UtcNow;
                        item.StatusUpdatedAt = DateTime.UtcNow;
                        SaveState();
                        ItemStateChanged?.Invoke(item);
                        return;
                    }
                }
            }

            item.Status = DownloadStatus.WaitingInstall;
            item.CompletedAt = DateTime.UtcNow;
            item.StatusUpdatedAt = DateTime.UtcNow;
            item.SpeedBytesPerSecond = 0;
            item.EstimatedTimeRemaining = TimeSpan.Zero;
            item.Error = null;
            item.ErrorCode = null;
            item.NextRetryAt = null;
            item.RetryCount = 0;
            SaveState();
            ItemStateChanged?.Invoke(item);
        }

        /// <summary>
        /// Handles an unreadable archive. A corrupt download is re-fetched a
        /// bounded number of times (the counter lives on the item, persisted in
        /// <c>download-state.json</c>); after the cap it becomes a permanent
        /// failure so the queue can never loop forever on a broken server file.
        /// </summary>
        private void HandleCorruptDownload(DownloadItem item, string path, string code, string message)
        {
            item.CorruptArchiveAttempts++;
            item.ResumedFromBytes = 0;
            item.ResumeValidator = null;
            item.BytesReceived = 0;
            item.Error = message;
            item.ErrorCode = code;
            item.SpeedBytesPerSecond = 0;
            item.EstimatedTimeRemaining = TimeSpan.Zero;

            if (!string.IsNullOrEmpty(path))
                RommArchiveHelper.DeleteFileWithRetry(path);

            if (item.CorruptArchiveAttempts < RommConstants.MaxCorruptArchiveRedownloads)
            {
                RommLogger.LogError(
                    $"[Download] Game {item.GameId} '{item.GameName}' phase=integrity code={code} path='{path}' {message}; " +
                    $"re-downloading {item.CorruptArchiveAttempts}/{RommConstants.MaxCorruptArchiveRedownloads}");
                var delay = RetryPolicy.ComputeDelay(item.CorruptArchiveAttempts, TimeSpan.FromSeconds(30));
                item.Status = DownloadStatus.Pending;
                item.NextRetryAt = DateTime.UtcNow + delay;
                ScheduleRetryTimer(item, delay);
                item.StatusUpdatedAt = DateTime.UtcNow;
                ItemStateChanged?.Invoke(item);
            }
            else
            {
                RommLogger.LogError(
                    $"[Download] Game {item.GameId} '{item.GameName}' phase=integrity code={code} path='{path}' " +
                    $"archive still unreadable after {RommConstants.MaxCorruptArchiveRedownloads} download(s); giving up");
                item.Status = DownloadStatus.Failed;
                item.NextRetryAt = null;
                item.StatusUpdatedAt = DateTime.UtcNow;
                item.CompletedAt = DateTime.UtcNow;
                ItemStateChanged?.Invoke(item);
            }
        }

        /// <summary>
        /// Schedules a transient retry with exponential backoff. When the item is
        /// already past <see cref="RetryPolicy.DefaultMaxTransientAttempts"/> the
        /// failure becomes permanent. <paramref name="retryAfter"/> (the server's
        /// Retry-After) wins over the computed delay when it is longer.
        /// </summary>
        private void ScheduleTransientRetry(DownloadItem item, string message, string code, TimeSpan? retryAfter)
        {
            item.Error = message;
            item.ErrorCode = code;
            item.SpeedBytesPerSecond = 0;
            item.EstimatedTimeRemaining = TimeSpan.Zero;
            item.RetryCount++;

            if (!_autoRetryTransient || !RetryPolicy.CanRetry(RetryDisposition.Transient, item.RetryCount))
            {
                item.Status = DownloadStatus.Failed;
                item.NextRetryAt = null;
                item.StatusUpdatedAt = DateTime.UtcNow;
                item.CompletedAt = DateTime.UtcNow;
                RommLogger.LogError(
                    $"[Download] Game {item.GameId} '{item.GameName}' phase=transfer code={code} path='{item.PartFilePath}' " +
                    $"{message}; giving up after {item.RetryCount} attempt(s)");
                ItemStateChanged?.Invoke(item);
                return;
            }

            var delay = RetryPolicy.ComputeDelay(item.RetryCount);
            if (retryAfter.HasValue && retryAfter.Value > delay)
                delay = retryAfter.Value;

            RommLogger.Log(
                $"[Download] Game {item.GameId} '{item.GameName}' phase=transfer code={code} path='{item.PartFilePath}' " +
                $"{message}; retry {item.RetryCount}/{RetryPolicy.DefaultMaxTransientAttempts} in {delay.TotalSeconds:F0}s");

            item.Status = DownloadStatus.Pending;
            item.NextRetryAt = DateTime.UtcNow + delay;
            item.StatusUpdatedAt = DateTime.UtcNow;
            ScheduleRetryTimer(item, delay);
            ItemStateChanged?.Invoke(item);
        }

        private void ScheduleRetryTimer(DownloadItem item, TimeSpan delay)
        {
            var wait = delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
            Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(wait);

                    for (var i = 0; i < 20; i++)
                    {
                        var next = item?.NextRetryAt;
                        if (item == null || item.Status != DownloadStatus.Pending || !next.HasValue)
                            break;
                        var remaining = next.Value - DateTime.UtcNow;
                        if (remaining <= TimeSpan.Zero)
                            break;
                        await Task.Delay(remaining + TimeSpan.FromMilliseconds(50));
                    }
                }
                catch
                {
                }

                try { StartNext(); } catch { }
            });
        }

        /// <summary>Stable machine-readable error code for a transfer failure.</summary>
        private static string ErrorCodeFor(Exception ex)
        {
            if (ex is RommHttpException http)
                return $"Http{http.StatusCode}";
            if (ex is OperationCanceledException || ex is TimeoutException)
                return "Timeout";
            if (ex is HttpRequestException)
                return "HttpRequest";
            if (ex is IOException)
                return "Io";
            if (ex is InvalidDataException)
                return RommConstants.CorruptArchiveMarker;
            return "TransferFailed";
        }

        private void UpdateProgress(DownloadItem item)
        {
            var now = DateTime.UtcNow;
            var elapsed = (now - item._lastUpdateTime).TotalSeconds;

            if (elapsed > 0)
            {
                var bytesThisInterval = item.BytesReceived - item._lastBytesReceived;
                item.SpeedBytesPerSecond = bytesThisInterval / elapsed;

                if (item.SpeedBytesPerSecond > 0)
                {
                    var remainingBytes = item.TotalBytes - item.BytesReceived;
                    item.EstimatedTimeRemaining = TimeSpan.FromSeconds(
                        remainingBytes / item.SpeedBytesPerSecond);
                }
            }

            item._lastUpdateTime = now;
            item._lastBytesReceived = item.BytesReceived;
        }

        /// <inheritdoc/>
        public void Cancel(int gameId)
        {
            lock (_lock)
            {
                var item = _items.FirstOrDefault(i => i.GameId == gameId);
                if (item == null) return;

                if (item.Status == DownloadStatus.WaitingInstall ||
                    item.Status == DownloadStatus.Completed)
                {
                    return;
                }

                item.Status = DownloadStatus.Cancelled;
                item.Error = null;
                item.BytesReceived = 0;
                item.TotalBytes = 0;
                item.SpeedBytesPerSecond = 0;
                item.EstimatedTimeRemaining = TimeSpan.Zero;

                try { item.Cts?.Cancel(); } catch { }

                if (File.Exists(item.PartFilePath))
                {
                    try { File.Delete(item.PartFilePath); }
                    catch { }
                }

                ItemStateChanged?.Invoke(item);
            }
            SaveState();
        }

        /// <inheritdoc/>
        public void Remove(int gameId)
        {
            DownloadItem removed = null;
            lock (_lock)
            {
                var item = _items.FirstOrDefault(i => i.GameId == gameId);
                if (item == null)
                {
                    // The row may exist only in the shared file (written by
                    // another instance, or by this one before a reload). Register
                    // the removal so the save below drops it: returning here left
                    // the row on disk and every open reprocessed the same request.
                    _removedIds.Add(gameId);
                }
                else
                {
                    // Only discard the partial file of a dead item. A queued or
                    // in-flight transfer keeps its .part (and is told to preserve
                    // it) so dropping the row never destroys a resumable download.
                    item.PreservePartFile = item.Status == DownloadStatus.Pending
                        || item.Status == DownloadStatus.Downloading;

                    try { item.Cts?.Cancel(); } catch { }
                    _items.Remove(item);
                    _removedIds.Add(gameId);
                    removed = item;
                }
            }

            if (removed != null
                && !removed.PreservePartFile
                && !string.IsNullOrEmpty(removed.PartFilePath)
                && File.Exists(removed.PartFilePath))
            {
                try { File.Delete(removed.PartFilePath); } catch { }
            }

            SaveState();
            ItemStateChanged?.Invoke(null);
        }

        /// <inheritdoc/>
        public void CancelAll()
        {
            List<int> ids;
            lock (_lock)
            {
                ids = _items.Select(i => i.GameId).ToList();
            }

            foreach (var id in ids)
            {
                Cancel(id);
            }
        }

        /// <inheritdoc/>
        public void ClearCompleted()
        {
            lock (_lock)
            {
                // Terminal-blocked rows keep their marker until the user explicitly
                // forces a re-download; clearing them would let the next sync or
                // repair silently re-queue a game the server cannot install.
                var toRemove = _items.Where(i =>
                    !RetryPolicy.IsTerminalBlocked(i) &&
                    (i.Status == DownloadStatus.Completed ||
                     i.Status == DownloadStatus.Installed ||
                     i.Status == DownloadStatus.Failed ||
                     i.Status == DownloadStatus.Cancelled)).ToList();

                foreach (var item in toRemove)
                {
                    _removedIds.Add(item.GameId);

                    if (!string.IsNullOrEmpty(item.PartFilePath) && File.Exists(item.PartFilePath))
                    {
                        try { File.Delete(item.PartFilePath); } catch { }
                    }
                }

                _items.RemoveAll(i =>
                    !RetryPolicy.IsTerminalBlocked(i) &&
                    (i.Status == DownloadStatus.Completed ||
                     i.Status == DownloadStatus.Installed ||
                     i.Status == DownloadStatus.Failed ||
                     i.Status == DownloadStatus.Cancelled));
            }

            SaveState();
            ItemStateChanged?.Invoke(null);
        }

        /// <inheritdoc/>
        public void InstallPending(int gameId)
        {
            lock (_lock)
            {
                var item = _items.FirstOrDefault(i => i.GameId == gameId && i.Status == DownloadStatus.WaitingInstall);
                if (item != null)
                {
                    item.Status = DownloadStatus.Installed;
                    item.CompletedAt = DateTime.UtcNow;
                    item.StatusUpdatedAt = DateTime.UtcNow;
                    // A row that succeeded must not keep the error of a previous
                    // attempt in the file (the UI showed a stale message).
                    item.Error = null;
                    item.ErrorCode = null;
                    item.NextRetryAt = null;
                    ItemStateChanged?.Invoke(item);
                }
            }
            SaveState();
        }

        /// <inheritdoc/>
        public void MarkInstallFailed(int gameId, string error)
        {
            // Callers that only have the textual error still preserve a terminal
            // marker when the string itself is one of the known markers.
            var code = RetryPolicy.IsTerminalCode(error) ? error : "InstallFailed";
            MarkInstallFailed(gameId, error, code);
        }

        /// <inheritdoc/>
        public void MarkInstallFailed(int gameId, string error, string errorCode)
        {
            lock (_lock)
            {
                var item = _items.FirstOrDefault(i => i.GameId == gameId && i.Status == DownloadStatus.WaitingInstall);
                if (item != null)
                {
                    item.Status = DownloadStatus.Failed;
                    item.StatusUpdatedAt = DateTime.UtcNow;

                    var existingTerminal = RetryPolicy.IsTerminalCode(item.ErrorCode)
                        ? item.ErrorCode
                        : (RetryPolicy.IsTerminalCode(item.Error) ? item.Error : null);
                    var incomingTerminal = RetryPolicy.IsTerminalCode(errorCode)
                        || (!string.IsNullOrWhiteSpace(errorCode) && RetryPolicy.IsTerminalCode(errorCode.Trim()));

                    if (existingTerminal == null)
                    {
                        item.Error = error;
                        if (incomingTerminal)
                            item.ErrorCode = errorCode;
                        else if (!string.IsNullOrWhiteSpace(errorCode))
                            item.ErrorCode = errorCode;
                        else
                            item.ErrorCode = "InstallFailed";
                    }
                    // When a terminal verdict already exists it is kept verbatim:
                    // a generic "Install failed (check log)" from the reconcile path
                    // must not erase the server-side diagnosis.

                    item.NextRetryAt = null;
                    // A failure is not a completion: leaving the old timestamp
                    // made the row look settled in the UI.
                    item.CompletedAt = null;
                    ItemStateChanged?.Invoke(item);
                }
            }
            SaveState();
        }

        public bool RequeueCorruptArchive(int gameId, string error)
        {
            DownloadItem item;
            lock (_lock)
            {
                item = _items.FirstOrDefault(i => i.GameId == gameId &&
                    (i.Status == DownloadStatus.WaitingInstall || i.Status == DownloadStatus.Failed));
                if (item == null) return false;

                if (!string.IsNullOrEmpty(item.PartFilePath))
                    RommArchiveHelper.DeleteFileWithRetry(item.PartFilePath);

                if (item.Cts == null || item.Cts.IsCancellationRequested)
                {
                    item.Cts?.Dispose();
                    item.Cts = new CancellationTokenSource();
                }
                item.RetryCount = 0;
                item.TotalBytes = 0;
                item.CompletedAt = null;

                HandleCorruptDownload(
                    item,
                    item.FilePath,
                    RommConstants.CorruptArchiveMarker,
                    string.IsNullOrWhiteSpace(error)
                        ? "archive failed to extract (corrupt)"
                        : $"archive failed to extract (corrupt): {error}");
            }

            SaveState();
            StartNext();
            return true;
        }

        /// <inheritdoc/>
        public void RetryInstall(int gameId)
        {
            DownloadItem retried = null;
            lock (_lock)
            {
                var item = _items.FirstOrDefault(i => i.GameId == gameId && (i.Status == DownloadStatus.Failed || i.Status == DownloadStatus.Cancelled));
                if (item != null
                    && !RetryPolicy.IsTerminalBlocked(item)
                    && !string.IsNullOrEmpty(item.FilePath) && File.Exists(item.FilePath))
                {
                    item.Status = DownloadStatus.WaitingInstall;
                    item.Error = null;
                    item.ErrorCode = null;
                    item.NextRetryAt = null;
                    item.RetryCount = 0;
                    // A user Retry must beat a Failed verdict already on disk;
                    // without this stamp the merge (and the UI reconcile) would
                    // revert it a couple of seconds later.
                    item.StatusUpdatedAt = DateTime.UtcNow;
                    retried = item;
                }
            }

            if (retried == null) return;

            // Persist before announcing: the install pass this event triggers
            // reads the shared file, and with the save still pending it found
            // nothing and only retried a delay later.
            SaveState();
            ItemStateChanged?.Invoke(retried);
        }

        /// <inheritdoc/>
        /// <inheritdoc/>
        public void Retry(int gameId)
        {
            lock (_lock)
            {
                var item = _items.FirstOrDefault(i => i.GameId == gameId && (i.Status == DownloadStatus.Failed || i.Status == DownloadStatus.Cancelled));
                if (item != null && !RetryPolicy.IsTerminalBlocked(item))
                {
                    ResetForRedownloadLocked(item);
                    ItemStateChanged?.Invoke(item);
                }
            }
            SaveState();
            StartNext();
        }

        /// <inheritdoc/>
        public void ForceRetry(int gameId)
        {
            DownloadItem item = null;
            lock (_lock)
            {
                item = _items.FirstOrDefault(i => i.GameId == gameId && (i.Status == DownloadStatus.Failed || i.Status == DownloadStatus.Cancelled));
                if (item != null)
                {
                    // Explicit user override: clear the terminal marker and all
                    // attempt counters so a fixed server archive gets a clean
                    // download.
                    item.CorruptArchiveAttempts = 0;
                    ResetForRedownloadLocked(item);
                }
            }

            if (item == null) return;
            SaveState();
            ItemStateChanged?.Invoke(item);
            StartNext();
        }

        private void ResetForRedownloadLocked(DownloadItem item)
        {
            // Keep any existing .part: resume continues where it stopped.
            // Re-derive the counters from that file instead of trusting
            // stale values from the previous attempt.
            item.Status = DownloadStatus.Pending;
            item.Error = null;
            item.ErrorCode = null;
            item.NextRetryAt = null;
            item.RetryCount = 0;
            item.StatusUpdatedAt = DateTime.UtcNow;
            item.BytesReceived = PartLength(item);
            item.TotalBytes = 0;
            item.SpeedBytesPerSecond = 0;
            item.EstimatedTimeRemaining = TimeSpan.Zero;
            item.Cts?.Dispose();
            item.Cts = new CancellationTokenSource();
        }

        /// <summary>
        /// Byte count already on disk for an item's partial file. This is the
        /// only trustworthy progress value while the queue is not transferring
        /// (the in-memory counters may be stale or from another attempt).
        /// </summary>
        private static long PartLength(DownloadItem item)
        {
            try
            {
                return !string.IsNullOrEmpty(item.PartFilePath) && File.Exists(item.PartFilePath)
                    ? new FileInfo(item.PartFilePath).Length
                    : 0;
            }
            catch
            {
                return 0;
            }
        }

        private void CheckAllCompleted()
        {
            lock (_lock)
            {
                if (_items.Count > 0 && _items.All(i =>
                    i.Status == DownloadStatus.Completed ||
                    i.Status == DownloadStatus.WaitingInstall ||
                    i.Status == DownloadStatus.Installed ||
                    i.Status == DownloadStatus.Failed))
                {
                    AllDownloadsCompleted?.Invoke();
                }
            }
        }

        /// <inheritdoc/>
        public void SaveState()
        {
            // Serialized: the 5 s auto-save and a UI action (Retry, Remove, ...)
            // used to interleave read -> merge -> write. The later write then
            // persisted a snapshot read before the earlier one, dropping the row
            // it had just added or re-asserting a status it had settled.
            lock (_saveLock)
            {
                SaveStateCore();
            }
        }

        private void SaveStateCore()
        {
            try
            {
                List<DownloadItem> local;
                List<int> removed;
                lock (_lock)
                {
                    local = _items.ToList();
                    removed = _removedIds.ToList();
                }

                // The state file is shared with every LaunchBox instance. Merge
                // instead of overwriting: an install verdict (Installed/Failed)
                // written by the other instance, or a download it started, must
                // not be erased by this process's snapshot.
                var onDisk = ReadStateItems();
                if (onDisk == null)
                {
                    // Unreadable right now (another writer replacing it). Keep the
                    // local state in memory and retry on the next save: writing a
                    // memory-only snapshot here would drop the other instance's
                    // rows and could resurrect or erase verdicts.
                    RommLogger.LogError("Download state file unreadable; skipping this save to preserve the rows written by the other instance.");
                    return;
                }

                var merged = DownloadStateMerger.MergeForQueueSave(local, onDisk, removed);

                var state = new DownloadState
                {
                    Items = merged,
                    LastUpdated = DateTime.UtcNow
                };

                var json = JsonConvert.SerializeObject(state, Formatting.Indented);
                SafeFileWriter.WriteAllText(_stateFilePath, json);

                lock (_lock)
                {
                    // Only the removals this snapshot carried: a Remove that ran
                    // while the file was being written must still be saved.
                    foreach (var id in removed)
                    {
                        _removedIds.Remove(id);
                    }
                }
            }
            catch (Exception ex)
            {
                RommLogger.LogError($"Failed to save download state: {ex.Message}");
            }
        }

        /// <summary>
        /// Reads the current items from the shared state file. A missing file
        /// counts as empty; an unreadable one returns <c>null</c> so the caller
        /// can skip the round instead of writing a memory-only state that erases
        /// every row the other instance owns.
        /// </summary>
        private List<DownloadItem> ReadStateItems()
        {
            var read = DownloadStateIO.Read(_stateFilePath);
            if (!read.Success) return null;
            if (read.Missing) return new List<DownloadItem>();
            return read.Items;
        }

        /// <inheritdoc/>
        public void LoadState()
        {
            try
            {
                var read = DownloadStateIO.Read(_stateFilePath);
                if (!read.Success)
                {
                    RommLogger.LogError($"Failed to load download state: {read.Error}");
                    return;
                }
                if (read.Missing)
                    return;

                var state = read.State;

                lock (_lock)
                {
                    // A download running in this process must survive a reload:
                    // clearing it orphans the live worker, and re-adding the same
                    // id as Pending starts a second worker on the same .part
                    // (FileShare.None -> instant Failed). Closing and reopening
                    // the manager during a download used to do exactly that.
                    var active = _items
                        .Where(i => i.Status == DownloadStatus.Downloading && i.Cts != null)
                        .ToList();
                    var activeIds = new HashSet<int>(active.Select(i => i.GameId));

                    _items.Clear();
                    // _removedIds is kept on purpose: a removal that has not been
                    // persisted yet must not be resurrected by this reload.
                    var seen = new Dictionary<int, DownloadItem>();

                    foreach (var live in active)
                    {
                        // Only indexed here: the loop below adds every entry of
                        // `seen` to `_items` exactly once.
                        seen[live.GameId] = live;
                    }

                    foreach (var item in state.Items)
                    {
                        if (item == null) continue;
                        if (activeIds.Contains(item.GameId)) continue;
                        // A removal whose save has not landed yet must not be
                        // resurrected by this reload.
                        if (_removedIds.Contains(item.GameId)) continue;

                        if (item.Status == DownloadStatus.Completed ||
                            item.Status == DownloadStatus.Installed ||
                            item.Status == DownloadStatus.Cancelled)
                        {
                            continue;
                        }

                        if (item.Status == DownloadStatus.Downloading ||
                            item.Status == DownloadStatus.Pending)
                        {
                            item.Status = DownloadStatus.Pending;
                            // Cts is [JsonIgnore]: a row restored from the file has
                            // no token, and StartNext dereferences item.Cts.Token.
                            // Without this the resumed download dies with an NRE and
                            // the row shows a random Failed.
                            if (item.Cts == null)
                                item.Cts = new CancellationTokenSource();
                            // Nothing is transferring yet: re-derive the counters
                            // from the .part on disk so a restart shows the real
                            // resume position instead of a frozen 0/0.
                            item.BytesReceived = PartLength(item);
                            item.TotalBytes = 0;
                            item.SpeedBytesPerSecond = 0;
                            item.EstimatedTimeRemaining = TimeSpan.Zero;
                        }

                        if (seen.TryGetValue(item.GameId, out var existing))
                        {
                            // Never let a stale Pending row replace a terminal
                            // server-side verdict already held in memory.
                            if (RetryPolicy.IsTerminalBlocked(existing))
                                continue;

                            if (item.Status == DownloadStatus.WaitingInstall ||
                                (item.Status == DownloadStatus.Pending &&
                                 existing.Status == DownloadStatus.Failed))
                            {
                                seen[item.GameId] = item;
                            }
                            continue;
                        }
                        seen[item.GameId] = item;
                    }

                    foreach (var item in seen.Values)
                    {
                        _items.Add(item);
                    }
                }
            }
            catch (Exception ex)
            {
                RommLogger.LogError($"Failed to load download state: {ex.Message}");
            }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            try { _cts?.Cancel(); } catch { }
            try { _cts?.Dispose(); } catch { }
            _cts = null;

            lock (_lock)
            {
                foreach (var item in _items)
                {
                    try { item.Cts?.Cancel(); } catch { }
                    try { item.Cts?.Dispose(); } catch { }
                }
            }

            lock (_httpLock)
            {
                _http?.Dispose();
                _http = null;
                foreach (var client in _retiredHttpClients)
                {
                    try { client.Dispose(); } catch { }
                }
                _retiredHttpClients.Clear();
            }
            _semaphore?.Dispose();
        }

    }
}
