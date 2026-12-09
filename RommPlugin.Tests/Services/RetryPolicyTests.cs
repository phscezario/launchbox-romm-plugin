using System;
using System.IO;
using RommPlugin.Core.Constants;
using RommPlugin.Core.Decisions;
using Xunit;

namespace RommPlugin.Tests.Services
{
    public class RetryPolicyTests
    {
        [Theory]
        [InlineData(408, RetryDisposition.Transient)]
        [InlineData(429, RetryDisposition.Transient)]
        [InlineData(500, RetryDisposition.Transient)]
        [InlineData(502, RetryDisposition.Transient)]
        [InlineData(503, RetryDisposition.Transient)]
        [InlineData(400, RetryDisposition.Permanent)]
        [InlineData(403, RetryDisposition.Permanent)]
        [InlineData(404, RetryDisposition.Permanent)]
        public void ClassifyStatus_SplitsTransientAndPermanent(int code, RetryDisposition expected)
        {
            Assert.Equal(expected, RetryPolicy.ClassifyStatus(code));
        }

        [Fact]
        public void ClassifyException_UnderstandsHttpAndArchiveFailures()
        {
            Assert.Equal(
                RetryDisposition.Transient,
                RetryPolicy.ClassifyException(new RommHttpException(502, "bad gateway")));
            Assert.Equal(
                RetryDisposition.Permanent,
                RetryPolicy.ClassifyException(new RommHttpException(404, "not found")));
            Assert.Equal(
                RetryDisposition.CorruptArchive,
                RetryPolicy.ClassifyException(new InvalidDataException("bad zip")));
            Assert.Equal(
                RetryDisposition.Transient,
                RetryPolicy.ClassifyException(new TimeoutException()));
            Assert.Equal(
                RetryDisposition.Transient,
                RetryPolicy.ClassifyException(new IOException()));
            Assert.Equal(
                RetryDisposition.Permanent,
                RetryPolicy.ClassifyException(new RommPermanentException("no")));
        }

        [Fact]
        public void ClassifyError_RecognisesPersistedMarkers()
        {
            Assert.Equal(
                RetryDisposition.CorruptArchive,
                RetryPolicy.ClassifyError(RommConstants.CorruptArchiveMarker));
            Assert.Equal(
                RetryDisposition.ArchiveIncomplete,
                RetryPolicy.ClassifyError(RommConstants.ArchiveIncompleteMarker));
            Assert.Equal(
                RetryDisposition.NeedsConfig,
                RetryPolicy.ClassifyError(RommConstants.NeedsConfigMarker));
            Assert.Equal(
                RetryDisposition.Transient,
                RetryPolicy.ClassifyError("some random error"));
        }

        [Fact]
        public void ComputeDelay_GrowsAndRespectsCap()
        {
            var first = RetryPolicy.ComputeDelay(1, TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(10));
            var third = RetryPolicy.ComputeDelay(3, TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(10));
            var capped = RetryPolicy.ComputeDelay(50, TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(10));

            Assert.InRange(first.TotalSeconds, 8.0, 12.0);
            Assert.True(third > first);
            Assert.True(capped <= TimeSpan.FromMinutes(10));
        }

        [Fact]
        public void CanRetry_StopsTransientAfterCap_ButNotPermanent()
        {
            Assert.True(RetryPolicy.CanRetry(RetryDisposition.Transient, 1));
            Assert.True(RetryPolicy.CanRetry(RetryDisposition.Transient, RetryPolicy.DefaultMaxTransientAttempts - 1));
            Assert.False(RetryPolicy.CanRetry(RetryDisposition.Transient, RetryPolicy.DefaultMaxTransientAttempts));
            Assert.False(RetryPolicy.CanRetry(RetryDisposition.Permanent, 0));
            Assert.False(RetryPolicy.CanRetry(RetryDisposition.ArchiveIncomplete, 0));
            Assert.False(RetryPolicy.CanRetry(RetryDisposition.NeedsConfig, 0));
            Assert.True(RetryPolicy.CanRetry(RetryDisposition.CorruptArchive, 0));
        }
    }
}
