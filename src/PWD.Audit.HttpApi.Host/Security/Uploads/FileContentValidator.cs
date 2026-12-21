using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace PWD.Audit.Security.Uploads
{
    /// <summary>
    /// Checks that the actual file content is consistent with its allowed
    /// extension. This is a format check only; it is not a substitute for
    /// malware scanning. Open XML packages are inspected through metadata and
    /// bounded entry reads, never by extracting their contents. Regular
    /// archive formats are not accepted by the upload policy.
    /// </summary>
    public class FileContentValidator : IFileContentValidator
    {
        private const int HeaderLength = 512;
        private const int MaximumContentTypesLength = 1024 * 1024;

        private static readonly byte[] JpegSignature = { 0xFF, 0xD8, 0xFF };
        private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        private static readonly byte[] PsdSignature = { 0x38, 0x42, 0x50, 0x53 };
        private static readonly byte[] OleSignature = { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 };
        private static readonly byte[] PdfSignature = Encoding.ASCII.GetBytes("%PDF-");
        private static readonly byte[] DwgSignature = Encoding.ASCII.GetBytes("AC10");
        private static readonly byte[] WordDocumentStreamName = Encoding.Unicode.GetBytes("WordDocument");
        private static readonly byte[] WorkbookStreamName = Encoding.Unicode.GetBytes("Workbook");
        private static readonly byte[] BookStreamName = Encoding.Unicode.GetBytes("Book");

        private static readonly HashSet<string> ForbiddenPackageEntryExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            // Server-side executable, script, and configuration formats.
            ".aspx", ".asax", ".ascx", ".ashx", ".asmx", ".asp", ".asa", ".cer",
            ".config", ".cshtml", ".vbhtml", ".php", ".php3", ".php4", ".php5",
            ".phtml", ".pht", ".jsp", ".jspx", ".jspf", ".cfm", ".cfml", ".cgi",
            ".pl", ".py", ".rb", ".sh", ".bash", ".zsh", ".bat", ".cmd", ".ps1",
            ".psm1", ".vbs", ".vbe", ".wsf", ".wsh", ".exe", ".dll", ".com",
            ".scr", ".msi", ".msp", ".mst", ".cpl", ".hta", ".jar", ".war",
            ".ear", ".class", ".so", ".elf", ".lnk", ".reg", ".htaccess",
            ".htpasswd",
            // Nested archives are rejected rather than unpacked recursively.
            ".zip", ".rar", ".7z", ".7zip", ".tar", ".gz", ".tgz", ".bz2",
            ".xz", ".cab", ".iso", ".docx", ".xlsx", ".pptx", ".docm", ".xlsm",
            ".pptm"
        };

        private readonly FileUploadOptions options;

        public FileContentValidator(IOptions<FileUploadOptions> options)
        {
            this.options = options.Value ?? new FileUploadOptions();
        }

        public async Task<FileContentValidationResult> ValidateAsync(
            string filePath,
            string extension,
            CancellationToken cancellationToken = default)
        {
            var header = new byte[HeaderLength];
            int headerBytesRead;

            using (var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                headerBytesRead = await ReadUpToAsync(stream, header, 0, header.Length, cancellationToken);
            }

            extension = extension?.ToLowerInvariant();

            switch (extension)
            {
                case ".jpg":
                case ".jpeg":
                    return StartsWith(header, headerBytesRead, JpegSignature)
                        ? FileContentValidationResult.Valid()
                        : FileContentValidationResult.Invalid("JPEG signature was not found.");

                case ".png":
                    return StartsWith(header, headerBytesRead, PngSignature)
                        ? FileContentValidationResult.Valid()
                        : FileContentValidationResult.Invalid("PNG signature was not found.");

                case ".pdf":
                    return StartsWith(header, headerBytesRead, PdfSignature)
                        ? FileContentValidationResult.Valid()
                        : FileContentValidationResult.Invalid("PDF signature was not found.");

                case ".psd":
                    return StartsWith(header, headerBytesRead, PsdSignature)
                        ? FileContentValidationResult.Valid()
                        : FileContentValidationResult.Invalid("PSD signature was not found.");

                case ".dwg":
                    return StartsWith(header, headerBytesRead, DwgSignature)
                        ? FileContentValidationResult.Valid()
                        : FileContentValidationResult.Invalid("DWG signature was not found.");

                case ".docx":
                    return await ValidateOpenXmlAsync(filePath, "word/document.xml", "wordprocessingml.document.main+xml", cancellationToken);

                case ".xlsx":
                    return await ValidateOpenXmlAsync(filePath, "xl/workbook.xml", "spreadsheetml.sheet.main+xml", cancellationToken);

                case ".doc":
                    return await ValidateOleDocumentAsync(filePath, true, cancellationToken);

                case ".xls":
                    return await ValidateOleDocumentAsync(filePath, false, cancellationToken);

                case ".csv":
                    return await ValidateCsvAsync(filePath, header, headerBytesRead, cancellationToken);

                default:
                    return FileContentValidationResult.Invalid("The file extension is not supported.");
            }
        }

        private async Task<FileContentValidationResult> ValidateOpenXmlAsync(
            string filePath,
            string requiredEntry,
            string requiredContentType,
            CancellationToken cancellationToken)
        {
            try
            {
                using var stream = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    64 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);

                if (archive.Entries.Count == 0)
                {
                    return FileContentValidationResult.Invalid("The Open XML package is empty.");
                }

                if (archive.Entries.Count > options.ArchiveMaxEntries)
                {
                    return FileContentValidationResult.Invalid("The Open XML package contains too many entries.");
                }

                var seenRequiredEntry = false;
                long totalUncompressed = 0;
                long totalCompressed = 0;
                ZipArchiveEntry contentTypesEntry = null;

                foreach (var entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (IsUnsafePackageEntryName(entry.FullName))
                    {
                        return FileContentValidationResult.Invalid("The Open XML package contains a disallowed entry.");
                    }

                    totalUncompressed += entry.Length;
                    totalCompressed += entry.CompressedLength;

                    if (totalUncompressed > options.ArchiveMaxUncompressedBytes)
                    {
                        return FileContentValidationResult.Invalid("The Open XML package exceeds the expanded-size limit.");
                    }

                    if (string.Equals(entry.FullName, requiredEntry, StringComparison.OrdinalIgnoreCase))
                    {
                        seenRequiredEntry = true;
                    }

                    if (string.Equals(entry.FullName, "[Content_Types].xml", StringComparison.OrdinalIgnoreCase))
                    {
                        contentTypesEntry = entry;
                    }
                }

                if (totalCompressed > 0 && (double)totalUncompressed / totalCompressed > options.ArchiveMaxCompressionRatio)
                {
                    return FileContentValidationResult.Invalid("The Open XML package compression ratio is not allowed.");
                }

                if (!seenRequiredEntry || contentTypesEntry == null)
                {
                    return FileContentValidationResult.Invalid("Required Open XML package parts were not found.");
                }

                if (contentTypesEntry.Length > MaximumContentTypesLength)
                {
                    return FileContentValidationResult.Invalid("The Open XML content-types part is too large.");
                }

                var contentTypes = await ReadEntryTextAsync(contentTypesEntry, cancellationToken);
                if (contentTypes.IndexOf(requiredContentType, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    return FileContentValidationResult.Invalid("The Open XML package has an unexpected document type.");
                }

                return FileContentValidationResult.Valid();
            }
            catch (InvalidDataException)
            {
                return FileContentValidationResult.Invalid("The file is not a valid Open XML package.");
            }
            catch (IOException)
            {
                return FileContentValidationResult.Invalid("The Open XML package could not be read.");
            }
        }

        private static bool IsUnsafePackageEntryName(string fullName)
        {
            if (string.IsNullOrWhiteSpace(fullName) || fullName.Length > 1024)
            {
                return true;
            }

            if (fullName[0] == '/')
            {
                return true;
            }

            foreach (var character in fullName)
            {
                if (character < 0x20 || character == ':' || character == '\\')
                {
                    return true;
                }
            }

            var trimmed = fullName.EndsWith("/", StringComparison.Ordinal)
                ? fullName.Substring(0, fullName.Length - 1)
                : fullName;
            if (trimmed.Length == 0)
            {
                return true;
            }

            var segments = trimmed.Split('/');
            foreach (var segment in segments)
            {
                if (segment.Length == 0 ||
                    segment == "." ||
                    segment == ".." ||
                    segment.EndsWith(" ", StringComparison.Ordinal) ||
                    segment.EndsWith(".", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            var fileName = segments[segments.Length - 1];
            if (string.Equals(fileName, "vbaProject.bin", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var extension = Path.GetExtension(fileName);
            return !string.IsNullOrEmpty(extension) && ForbiddenPackageEntryExtensions.Contains(extension);
        }

        private static async Task<string> ReadEntryTextAsync(ZipArchiveEntry entry, CancellationToken cancellationToken)
        {
            using var entryStream = entry.Open();
            using var reader = new StreamReader(entryStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, 4096, leaveOpen: false);
            var buffer = new char[4096];
            var builder = new StringBuilder();
            int charsRead;

            while ((charsRead = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                builder.Append(buffer, 0, charsRead);
                if (builder.Length > MaximumContentTypesLength)
                {
                    break;
                }
            }

            return builder.ToString();
        }

        private static async Task<FileContentValidationResult> ValidateOleDocumentAsync(
            string filePath,
            bool wordDocument,
            CancellationToken cancellationToken)
        {
            var header = new byte[8];
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            var read = await ReadUpToAsync(stream, header, 0, header.Length, cancellationToken);
            if (!StartsWith(header, read, OleSignature))
            {
                return FileContentValidationResult.Invalid("The legacy Office signature was not found.");
            }

            var hasWordStream = await ContainsSequenceAsync(stream, WordDocumentStreamName, cancellationToken);
            if (wordDocument)
            {
                return hasWordStream
                    ? FileContentValidationResult.Valid()
                    : FileContentValidationResult.Invalid("The Word document stream was not found.");
            }

            var hasWorkbookStream = await ContainsSequenceAsync(stream, WorkbookStreamName, cancellationToken);
            var hasBookStream = !hasWorkbookStream && await ContainsSequenceAsync(stream, BookStreamName, cancellationToken);

            return hasWorkbookStream || hasBookStream
                ? FileContentValidationResult.Valid()
                : FileContentValidationResult.Invalid("The Excel workbook stream was not found.");
        }

        private static async Task<FileContentValidationResult> ValidateCsvAsync(
            string filePath,
            byte[] header,
            int headerLength,
            CancellationToken cancellationToken)
        {
            // UTF-16 CSV files legitimately contain NUL bytes. If a UTF-16 BOM
            // is present, accept the encoded text format and inspect the decoded
            // text with the content heuristics below.
            var hasUtf16Bom = headerLength >= 2 &&
                ((header[0] == 0xFF && header[1] == 0xFE) || (header[0] == 0xFE && header[1] == 0xFF));

            if (!hasUtf16Bom)
            {
                using var byteStream = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    64 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                var buffer = new byte[64 * 1024];
                int bytesRead;

                while ((bytesRead = await byteStream.ReadAsync(buffer, 0, buffer.Length, cancellationToken)) > 0)
                {
                    for (var i = 0; i < bytesRead; i++)
                    {
                        var value = buffer[i];
                        if (value == 0)
                        {
                            return FileContentValidationResult.Invalid("The CSV file contains binary data.");
                        }

                        if (value < 0x20 && value != 0x09 && value != 0x0A && value != 0x0D && value != 0x0C)
                        {
                            return FileContentValidationResult.Invalid("The CSV file contains binary control characters.");
                        }
                    }
                }
            }

            var text = new StringBuilder();
            using (var textStream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            using (var reader = new StreamReader(textStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, 4096, leaveOpen: false))
            {
                var chars = new char[4096];
                int charsRead;
                while ((charsRead = await reader.ReadAsync(chars, 0, chars.Length).ConfigureAwait(false)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    text.Append(chars, 0, charsRead);
                }
            }

            if (UploadContentHeuristics.ContainsSuspiciousServerSideContent(text.ToString()))
            {
                return FileContentValidationResult.Invalid("The CSV file contains potentially unsafe executable content.");
            }

            return FileContentValidationResult.Valid();
        }

        private static bool StartsWith(byte[] data, int dataLength, byte[] prefix)
        {
            if (dataLength < prefix.Length)
            {
                return false;
            }

            for (var i = 0; i < prefix.Length; i++)
            {
                if (data[i] != prefix[i])
                {
                    return false;
                }
            }

            return true;
        }

        private static async Task<int> ReadUpToAsync(
            Stream stream,
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken)
        {
            var total = 0;
            while (total < count)
            {
                var read = await stream.ReadAsync(buffer, offset + total, count - total, cancellationToken);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            return total;
        }

        private static async Task<bool> ContainsSequenceAsync(
            Stream stream,
            byte[] sequence,
            CancellationToken cancellationToken)
        {
            if (sequence.Length == 0)
            {
                return true;
            }

            stream.Position = 0;
            var buffer = new byte[64 * 1024 + sequence.Length - 1];
            var carried = 0;
            int bytesRead;

            while ((bytesRead = await stream.ReadAsync(
                       buffer,
                       carried,
                       buffer.Length - carried,
                       cancellationToken)) > 0)
            {
                var total = carried + bytesRead;
                var limit = total - sequence.Length;

                for (var i = 0; i <= limit; i++)
                {
                    if (SequenceEquals(buffer, i, sequence))
                    {
                        return true;
                    }
                }

                carried = Math.Min(sequence.Length - 1, total);
                if (carried > 0)
                {
                    Buffer.BlockCopy(buffer, total - carried, buffer, 0, carried);
                }
            }

            return false;
        }

        private static bool SequenceEquals(byte[] buffer, int offset, byte[] sequence)
        {
            for (var i = 0; i < sequence.Length; i++)
            {
                if (buffer[offset + i] != sequence[i])
                {
                    return false;
                }
            }

            return true;
        }
    }
}
