using System;
using System.Net.Http.Headers;

namespace RommPlugin.Core.Decisions
{
    public static class ResumeOverlap
    {
        public const int DefaultOverlapBytes = 4 * 1024 * 1024;

        public static long OverlapFor(long existingBytes, int overlapBytes = DefaultOverlapBytes)
        {
            if (existingBytes <= 0 || overlapBytes <= 0) return 0;
            return Math.Min(overlapBytes, existingBytes);
        }

        public static string CheckPartialResponse(long? rangeFrom, long? rangeTotal, long requestedFrom, long knownTotal)
        {
            if (!rangeFrom.HasValue)
                return "206 without Content-Range";

            if (rangeFrom.Value != requestedFrom)
                return $"Content-Range starts at {rangeFrom.Value}, expected {requestedFrom}";

            if (knownTotal > 0 && rangeTotal.HasValue && rangeTotal.Value != knownTotal)
                return $"total size changed from {knownTotal} to {rangeTotal.Value}";

            return null;
        }

        public static bool BytesEqual(byte[] a, byte[] b, int count)
        {
            if (a == null || b == null) return false;
            if (a.Length < count || b.Length < count) return false;

            for (var i = 0; i < count; i++)
            {
                if (a[i] != b[i]) return false;
            }

            return true;
        }

        public static string ValidatorFrom(EntityTagHeaderValue etag)
        {
            if (etag != null && !etag.IsWeak && !string.IsNullOrWhiteSpace(etag.Tag))
                return etag.Tag;

            return null;
        }

        public static RangeConditionHeaderValue ParseValidator(string validator)
        {
            if (string.IsNullOrWhiteSpace(validator)) return null;

            try
            {
                if (validator.StartsWith("\"", StringComparison.Ordinal))
                    return new RangeConditionHeaderValue(new EntityTagHeaderValue(validator));

            }
            catch (FormatException)
            {
            }

            return null;
        }
    }
}
