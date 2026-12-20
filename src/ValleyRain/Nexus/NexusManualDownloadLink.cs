using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ValleyRain
{
    /// <summary>
    /// Port of FireSVM's Nexus manual-download helpers: recognizes signed CDN links
    /// (<c>md5/expires/user_id</c>), compressed archive URLs and the retryable
    /// "Something went wrong." download page error.
    /// </summary>
    internal static class NexusManualDownloadLink
    {
        private static readonly HashSet<string> CompressedFileExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".zip", ".tar", ".tar.gz", ".tgz", ".tar.bz2", ".tar.xz", ".7z", ".rar", ".ace", ".alz",
            ".lzh", ".cab", ".gz", ".bz2", ".iso", ".dmg", ".xz", ".z", ".split", ".jar",
            ".zipx"
        };

        private static readonly string[] RequiredSignedQueryKeys = { "md5", "expires", "user_id" };

        internal const string RetryableErrorTitle = "Something went wrong.";
        internal const string RetryableErrorDetail = "The download link for the file could not be retrieved. Please try again later";

        internal static bool IsCompressedDownloadUrl(string? url)
        {
            if (!TryCreateUri(url, out Uri? uri))
                return false;
            string extension = Path.GetExtension(uri!.AbsolutePath);
            return CompressedFileExtensions.Contains(extension);
        }

        internal static bool IsCompressedFileName(string? fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
                return false;
            string extension = Path.GetExtension(fileName);
            return CompressedFileExtensions.Contains(extension);
        }

        internal static bool LooksLikeSignedDownloadUrl(string? url)
        {
            if (!TryCreateUri(url, out Uri? uri))
                return false;
            Dictionary<string, string> query = ParseQuery(uri!.Query);
            return RequiredSignedQueryKeys.All(query.ContainsKey);
        }

        internal static bool IsRetryableDownloadError(string? pageText)
        {
            if (string.IsNullOrWhiteSpace(pageText))
                return false;
            if (pageText.Contains(RetryableErrorTitle, StringComparison.Ordinal))
                return pageText.Contains(RetryableErrorDetail, StringComparison.Ordinal);
            return false;
        }

        internal static bool ShouldCaptureBuiltInDownload(string? uri, string? resultFilePath)
        {
            if (string.IsNullOrWhiteSpace(uri))
                return false;
            if (!IsCompressedDownloadUrl(uri) && !LooksLikeSignedDownloadUrl(uri))
                return IsCompressedFileName(resultFilePath);
            return true;
        }

        /// <summary>Uses the archive file name from a signed URL when possible, else the managed name.</summary>
        internal static string ResolveDownloadFileName(string? downloadUrl, string? managedFileName)
        {
            string urlFileName = GetDownloadUrlFileName(downloadUrl);
            if (IsCompressedFileName(urlFileName))
                return SanitizeFileNameSegment(urlFileName, null) ?? "NexusFile.zip";
            string? managed = SanitizeFileNameSegment(Path.GetFileName(managedFileName ?? ""), null);
            if (!string.IsNullOrWhiteSpace(managed))
                return managed!;
            return SanitizeFileNameSegment(urlFileName, null) ?? "NexusFile.zip";
        }

        private static string GetDownloadUrlFileName(string? downloadUrl)
        {
            if (!string.IsNullOrWhiteSpace(downloadUrl) &&
                Uri.TryCreate(downloadUrl, UriKind.Absolute, out Uri? uri))
            {
                string segment = Uri.UnescapeDataString(uri.Segments.LastOrDefault()?.TrimEnd('/') ?? "");
                return SanitizeFileNameSegment(segment, null) ?? "";
            }
            return SanitizeFileNameSegment(Path.GetFileName(downloadUrl ?? ""), null) ?? "";
        }

        private static string? SanitizeFileNameSegment(string? value, string? fallback)
        {
            if (string.IsNullOrWhiteSpace(value))
                return fallback;
            HashSet<char> invalid = Path.GetInvalidFileNameChars().ToHashSet();
            string text = new string(value.Trim().Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim().TrimEnd('.');
            return text.Length > 0 ? text : fallback;
        }

        private static bool TryCreateUri(string? url, out Uri? uri)
        {
            uri = null;
            if (string.IsNullOrWhiteSpace(url))
                return false;
            return Uri.TryCreate(url.Trim(), UriKind.Absolute, out uri);
        }

        private static Dictionary<string, string> ParseQuery(string? query)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string text = query?.TrimStart('?') ?? "";
            if (text.Length == 0)
                return result;
            foreach (string pair in text.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] parts = pair.Split('=', 2);
                string name = Uri.UnescapeDataString(parts[0]);
                string value = parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : "";
                if (name.Length > 0)
                    result[name] = value;
            }
            return result;
        }
    }
}
