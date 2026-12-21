using System;
using System.Collections.Generic;
using System.Linq;

namespace PWD.Audit.Security.Uploads
{
    /// <summary>
    /// Server-side policy for files accepted by the public upload endpoint.
    /// Keep the allowlist and size limit aligned with the Angular uploader,
    /// remembering that these server values are the authoritative ones.
    /// </summary>
    public class FileUploadOptions
    {
        public const string SectionName = "FileUploadSecurity";

        public long MaxFileSizeBytes { get; set; } = 15 * 1024 * 1024;

        public int MaxFilesPerRequest { get; set; } = 10;

        public long MaxBatchSizeBytes { get; set; } = 100 * 1024 * 1024;

        public int MaxFileNameLength { get; set; } = 180;

        public int ArchiveMaxEntries { get; set; } = 2000;

        public long ArchiveMaxUncompressedBytes { get; set; } = 200 * 1024 * 1024;

        public double ArchiveMaxCompressionRatio { get; set; } = 100;

        public ClamAvOptions ClamAv { get; set; } = new ClamAvOptions();
    }

    public class ClamAvOptions
    {
        public string Host { get; set; } = "127.0.0.1";

        public int Port { get; set; } = 3310;

        public int FileTimeoutSeconds { get; set; } = 30;

        public int BatchTimeoutSeconds { get; set; } = 120;

        public int MaxConcurrentScans { get; set; } = 4;
    }

    public static class FileUploadPolicy
    {
        // Archive formats are deliberately excluded: they add both parsing
        // complexity and a common way to smuggle server-executable payloads.
        public static readonly IReadOnlyCollection<string> AllowedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg",
            ".jpeg",
            ".png",
            ".pdf",
            ".doc",
            ".docx",
            ".xls",
            ".xlsx",
            ".csv",
            ".dwg",
            ".psd"
        };

        public static bool IsAllowedExtension(string extension)
        {
            return !string.IsNullOrWhiteSpace(extension) && AllowedExtensions.Contains(extension);
        }
    }
}
