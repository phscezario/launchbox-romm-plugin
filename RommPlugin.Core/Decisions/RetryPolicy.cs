using System;
using System.IO;
using System.Net;
using System.Net.Http;

namespace RommPlugin.Core.Decisions
{
    /// <summary>
    /// What should happen after a failed download/install attempt.
    /// </summary>
    public enum RetryDisposition
    {
        /// <summary>A transient failure: retry later with backoff.</summary>
        Transient,

        /// <summary>A permanent failure (bad URL/auth/not found): do not retry.</summary>
        Permanent,

        /// <summary>The downloaded archive is corrupt/truncated: re-download (bounded).</summary>
        CorruptArchive,

        /// <summary>The server produced an incomplete archive: re-downloading won't help.</summary>
        ArchiveIncomplete,

        /// <summary>The game needs a <c>_launchbox.json</c> on the server before it can install.</summary>
        NeedsConfig,
    }

    /// <summary>
    /// Central retry classification and backoff. Kept UI/HTTP agnostic so it can
    /// be unit tested and reused by the download queue and the install pass.
    /// </summary>
    public static class RetryPolicy
    {
        /// <summary>Default cap for transient automatic retries.</summary>
        public const int DefaultMaxTransientAttempts = 5;

        /// <summary>Base delay for exponential backoff.</summary>
        public static readonly TimeSpan BaseDelay = TimeSpan.FromSeconds(10);

        /// <summary>Upper bound for a single backoff delay.</summary>
        public static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(10);

        /// <summary>
        /// Classifies an HTTP status code. 5xx/408/429 are transient; the rest of
        /// the 4xx family is permanent.
        /// </summary>
        public static RetryDisposition ClassifyStatus(int statusCode)
        {
            if (statusCode == 408 || statusCode == 429)
                return RetryDisposition.Transient;

            if (statusCode >= 500)
                return RetryDisposition.Transient;

            if (statusCode >= 400)
                return RetryDisposition.Permanent;

            return RetryDisposition.Transient;
        }

        /// <summary>
        /// Classifies an exception raised during a download.
        /// </summary>
        public static RetryDisposition ClassifyException(Exception ex)
        {
            if (ex == null) return RetryDisposition.Transient;

            if (ex is RommPermanentException)
                return RetryDisposition.Permanent;

            if (ex is RommHttpException http)
                return ClassifyStatus(http.StatusCode);

            if (ex is OperationCanceledException || ex is TimeoutException)
                return RetryDisposition.Transient;

            if (ex is IOException || ex is HttpRequestException)
                return RetryDisposition.Transient;

            if (ex is InvalidDataException)
                return RetryDisposition.CorruptArchive;

            return RetryDisposition.Transient;
        }

        /// <summary>
        /// Classifies a persisted item error string/marker.
        /// </summary>
        public static RetryDisposition ClassifyError(string error)
        {
            if (string.IsNullOrWhiteSpace(error))
                return RetryDisposition.Transient;

            if (error == Constants.RommConstants.CorruptArchiveMarker)
                return RetryDisposition.CorruptArchive;
            if (error == Constants.RommConstants.ArchiveIncompleteMarker)
                return RetryDisposition.ArchiveIncomplete;
            if (error == Constants.RommConstants.NeedsConfigMarker)
                return RetryDisposition.NeedsConfig;

            return RetryDisposition.Transient;
        }

        /// <summary>
        /// True when <paramref name="errorCode"/> is a server-side/terminal verdict
        /// that must only be cleared by an explicit user "force re-download".
        /// </summary>
        public static bool IsTerminalCode(string errorCode)
        {
            if (string.IsNullOrWhiteSpace(errorCode)) return false;
            return errorCode == Constants.RommConstants.CorruptArchiveMarker
                || errorCode == Constants.RommConstants.ArchiveIncompleteMarker
                || errorCode == Constants.RommConstants.NeedsConfigMarker;
        }

        /// <summary>
        /// True when the item carries a terminal, server-side failure verdict.
        /// Automatic retries, re-enqueueing, sync and repair must leave it alone.
        /// </summary>
        public static bool IsTerminalBlocked(Models.DownloadItem item)
        {
            if (item == null) return false;
            if (item.Status != Models.DownloadStatus.Failed) return false;
            return IsTerminalCode(item.ErrorCode) || IsTerminalCode(item.Error);
        }

        /// <summary>
        /// Exponential backoff with jitter, capped at <see cref="MaxDelay"/>.
        /// <paramref name="attempt"/> is 1-based.
        /// </summary>
        public static TimeSpan ComputeDelay(int attempt, TimeSpan? baseDelay = null, TimeSpan? maxDelay = null)
        {
            if (attempt < 1) attempt = 1;

            var baseSpan = baseDelay ?? BaseDelay;
            var cap = maxDelay ?? MaxDelay;

            var factor = Math.Pow(2, Math.Min(attempt - 1, 10));
            var ticks = baseSpan.Ticks * factor;
            if (ticks > cap.Ticks) ticks = cap.Ticks;

            // +/- 20% jitter so several rows don't hammer the server together.
            var jitter = 0.8 + (RandomProvider.NextDouble() * 0.4);
            var withJitter = (long)(ticks * jitter);
            if (withJitter > cap.Ticks) withJitter = cap.Ticks;
            if (withJitter < 0) withJitter = 0;

            return TimeSpan.FromTicks(withJitter);
        }

        /// <summary>
        /// True when an automatic retry is still allowed.
        /// </summary>
        public static bool CanRetry(RetryDisposition disposition, int attempts, int maxAttempts = DefaultMaxTransientAttempts)
        {
            if (disposition != RetryDisposition.Transient && disposition != RetryDisposition.CorruptArchive)
                return false;

            return attempts < maxAttempts;
        }
    }

    /// <summary>
    /// HTTP failure carrying the status code (net48's HttpRequestException has
    /// no StatusCode property).
    /// </summary>
    public class RommHttpException : Exception
    {
        /// <summary>HTTP status code returned by the server.</summary>
        public int StatusCode { get; }

        /// <summary>
        /// Server-provided delay (<c>Retry-After</c>), when present. Honoured by
        /// the download queue before scheduling the next attempt.
        /// </summary>
        public TimeSpan? RetryAfter { get; set; }

        /// <summary>Creates the exception.</summary>
        public RommHttpException(int statusCode, string message) : base(message)
        {
            StatusCode = statusCode;
        }
    }

    /// <summary>
    /// Marker for failures that must not be retried automatically.
    /// </summary>
    public class RommPermanentException : Exception
    {
        /// <summary>Creates the exception.</summary>
        public RommPermanentException(string message) : base(message)
        {
        }
    }

    /// <summary>
    /// A local/transient failure while reading or extracting a downloaded
    /// archive (timeout, 7-Zip fatal error, partial extraction). The archive is
    /// not proven defective, so the installer keeps it for retry and never marks
    /// the game as blocked on the server.
    /// </summary>
    public class ArchiveTransientException : Exception
    {
        /// <summary>Stable error code persisted on the queue item.</summary>
        public string ErrorCode { get; }

        /// <summary>Creates the exception.</summary>
        public ArchiveTransientException(string message, string errorCode = "ArchiveTransient")
            : base(message)
        {
            ErrorCode = string.IsNullOrWhiteSpace(errorCode) ? "ArchiveTransient" : errorCode;
        }
    }

    /// <summary>
    /// A downloaded archive is a valid archive but its contents are incomplete
    /// or invalid (e.g. the server generated a truncated Zip64 stream). Unlike a
    /// corrupt download, re-downloading the same bytes cannot fix it.
    /// </summary>
    public class ArchiveIncompleteException : Exception
    {
        /// <summary>Configured executable name missing from the archive, when known.</summary>
        public string MissingExecutable { get; }

        /// <summary>Creates the exception.</summary>
        public ArchiveIncompleteException(string message) : base(message)
        {
        }

        /// <summary>Creates the exception naming the missing executable.</summary>
        public ArchiveIncompleteException(string message, string missingExecutable) : base(message)
        {
            MissingExecutable = missingExecutable;
        }
    }

    public class ArchiveCorruptException : Exception
    {
        public ArchiveCorruptException(string message) : base(message)
        {
        }
    }

    internal static class RandomProvider
    {
        private static readonly Random Random = new Random();

        public static double NextDouble()
        {
            lock (Random)
            {
                return Random.NextDouble();
            }
        }
    }
}
