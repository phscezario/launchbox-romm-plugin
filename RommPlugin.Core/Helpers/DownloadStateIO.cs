using System;
using System.IO;
using System.Threading;
using Newtonsoft.Json;
using RommPlugin.Core.Models;

namespace RommPlugin.Core.Helpers
{
    /// <summary>
    /// Result of reading the shared <c>download-state.json</c> file.
    /// Distinguishes "missing" and "valid but empty" from "currently unreadable"
    /// so callers never mistake a transient lock/partial file for an empty queue.
    /// </summary>
    public sealed class DownloadStateReadResult
    {
        /// <summary>True when the file does not exist.</summary>
        public bool Missing { get; set; }

        /// <summary>True when the file was read and parsed (missing counts as success with an empty state).</summary>
        public bool Success { get; set; }

        /// <summary>Parsed state (non-null when <see cref="Success"/> is true).</summary>
        public DownloadState State { get; set; }

        /// <summary>Last read/parse error when <see cref="Success"/> is false.</summary>
        public string Error { get; set; }

        /// <summary>Items list (never null when <see cref="Success"/> is true).</summary>
        public System.Collections.Generic.List<DownloadItem> Items =>
            State?.Items ?? new System.Collections.Generic.List<DownloadItem>();
    }

    /// <summary>
    /// Concurrent-safe reader for the shared <c>download-state.json</c>.
    /// LaunchBox instances and background services replace this file while others
    /// read it; a transient lock or half-visible file used to be swallowed as
    /// "no items", which silently dropped pending installs. Reads are retried
    /// with a short backoff (5 attempts, 25 -> 200 ms) before reporting failure.
    /// </summary>
    public static class DownloadStateIO
    {
        /// <summary>Number of read attempts.</summary>
        public const int MaxAttempts = 5;

        /// <summary>Delay before attempts 2..5 (milliseconds).</summary>
        public static readonly int[] RetryDelaysMs = { 25, 50, 100, 200 };

        /// <summary>
        /// Reads and parses <paramref name="path"/> with retry/backoff.
        /// A missing file is a successful, empty result (<see cref="DownloadStateReadResult.Missing"/>).
        /// </summary>
        public static DownloadStateReadResult Read(string path)
        {
            var result = new DownloadStateReadResult();

            if (string.IsNullOrWhiteSpace(path))
            {
                result.Missing = true;
                result.Success = true;
                result.State = new DownloadState();
                return result;
            }

            for (var attempt = 0; attempt < MaxAttempts; attempt++)
            {
                try
                {
                    if (!File.Exists(path))
                    {
                        result.Missing = true;
                        result.Success = true;
                        result.State = new DownloadState();
                        result.Error = null;
                        return result;
                    }

                    var json = File.ReadAllText(path);
                    var state = JsonConvert.DeserializeObject<DownloadState>(json);
                    if (state == null)
                        throw new InvalidDataException("download-state.json parsed as null");

                    if (state.Items == null)
                        state.Items = new System.Collections.Generic.List<DownloadItem>();

                    result.Missing = false;
                    result.Success = true;
                    result.State = state;
                    result.Error = null;
                    return result;
                }
                catch (Exception ex)
                {
                    result.Error = ex.Message;
                    result.Success = false;

                    if (attempt < MaxAttempts - 1)
                    {
                        var delay = RetryDelaysMs[Math.Min(attempt, RetryDelaysMs.Length - 1)];
                        try { Thread.Sleep(delay); } catch { }
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// Convenience wrapper: returns the parsed state on success or <c>null</c>
        /// when the file exists but could not be parsed after retries (or when
        /// <paramref name="nullWhenMissing"/> is true and the file is missing).
        /// </summary>
        public static DownloadState ReadOrNull(string path, bool nullWhenMissing = true)
        {
            var result = Read(path);
            if (!result.Success) return null;
            if (result.Missing && nullWhenMissing) return null;
            return result.State;
        }
    }
}
