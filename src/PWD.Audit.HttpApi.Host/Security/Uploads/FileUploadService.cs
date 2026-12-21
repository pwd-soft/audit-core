using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PWD.Audit.InputDtos;

namespace PWD.Audit.Security.Uploads
{
    public class FileUploadService : IFileUploadService
    {
        private const int CopyBufferSize = 64 * 1024;

        private readonly IWebHostEnvironment hostEnvironment;
        private readonly FileUploadOptions options;
        private readonly IFileContentValidator contentValidator;
        private readonly IMalwareScanner malwareScanner;
        private readonly ILogger<FileUploadService> logger;

        public FileUploadService(
            IWebHostEnvironment hostEnvironment,
            IOptions<FileUploadOptions> options,
            IFileContentValidator contentValidator,
            IMalwareScanner malwareScanner,
            ILogger<FileUploadService> logger)
        {
            this.hostEnvironment = hostEnvironment;
            this.options = options.Value ?? new FileUploadOptions();
            if (this.options.ClamAv == null)
            {
                this.options.ClamAv = new ClamAvOptions();
            }

            this.contentValidator = contentValidator;
            this.malwareScanner = malwareScanner;
            this.logger = logger;
        }

        public async Task<FileUploadBatchResult> UploadAsync(
            IReadOnlyList<IFormFile> files,
            CancellationToken cancellationToken = default)
        {
            ValidateRequest(files);

            var requestId = Guid.NewGuid().ToString("N");
            var stagingDirectory = Path.Combine(GetStagingRoot(), requestId);
            Directory.CreateDirectory(stagingDirectory);

            var result = new FileUploadBatchResult();
            var accepted = new List<StagedUpload>();
            using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var batchTimeoutSeconds = Math.Max(1, options.ClamAv.BatchTimeoutSeconds);
            batchCts.CancelAfter(TimeSpan.FromSeconds(batchTimeoutSeconds));

            try
            {
                foreach (var file in files)
                {
                    batchCts.Token.ThrowIfCancellationRequested();

                    var originalFileName = SanitizeFileName(file.FileName);
                    if (string.IsNullOrWhiteSpace(originalFileName))
                    {
                        Reject(result, requestId, file.FileName, UploadRejectionCodes.InvalidFileName,
                            "The file name is missing or invalid.");
                        continue;
                    }

                    var extension = GetValidatedExtension(originalFileName);
                    if (extension == null)
                    {
                        Reject(result, requestId, originalFileName, UploadRejectionCodes.UnsupportedFileType,
                            "This file type is not allowed.");
                        continue;
                    }

                    if (file.Length <= 0)
                    {
                        Reject(result, requestId, originalFileName, UploadRejectionCodes.EmptyFile,
                            "The file is empty.");
                        continue;
                    }

                    if (file.Length > options.MaxFileSizeBytes)
                    {
                        Reject(result, requestId, originalFileName, UploadRejectionCodes.FileTooLarge,
                            "The file exceeds the maximum allowed size.");
                        continue;
                    }

                    var stagingPath = Path.Combine(stagingDirectory, Guid.NewGuid().ToString("N") + ".upload");
                    var copiedBytes = await StageFileAsync(file, stagingPath, options.MaxFileSizeBytes, batchCts.Token);
                    if (copiedBytes == null)
                    {
                        DeleteFileQuietly(stagingPath);
                        Reject(result, requestId, originalFileName, UploadRejectionCodes.FileTooLarge,
                            "The file exceeds the maximum allowed size.");
                        continue;
                    }

                    FileContentValidationResult validation;
                    try
                    {
                        validation = await contentValidator.ValidateAsync(stagingPath, extension, batchCts.Token);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        return ScannerUnavailable(result, requestId, null, "The upload batch timed out during verification.");
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex,
                            "Upload verification error. RequestId={RequestId} OriginalFileName={OriginalFileName} GeneratedFileName={GeneratedFileName}",
                            requestId, originalFileName, Path.GetFileName(stagingPath));
                        DeleteFileQuietly(stagingPath);
                        Reject(result, requestId, originalFileName, UploadRejectionCodes.InvalidContent,
                            "The file could not be verified and was not uploaded.");
                        continue;
                    }

                    if (!validation.IsValid)
                    {
                        logger.LogInformation(
                            "Upload rejected by content validation. RequestId={RequestId} OriginalFileName={OriginalFileName} GeneratedFileName={GeneratedFileName} Outcome={Outcome} ReasonCode={ReasonCode} Detail={Detail}",
                            requestId, originalFileName, Path.GetFileName(stagingPath), "Rejected",
                            UploadRejectionCodes.InvalidContent, validation.Detail);
                        DeleteFileQuietly(stagingPath);
                        Reject(result, requestId, originalFileName, UploadRejectionCodes.InvalidContent,
                            "The file could not be verified and was not uploaded.");
                        continue;
                    }

                    MalwareScanResult scanResult;
                    try
                    {
                        scanResult = await malwareScanner.ScanAsync(stagingPath, batchCts.Token);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        return ScannerUnavailable(result, requestId, originalFileName, "The upload batch timed out while scanning.");
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex,
                            "Security scanner failure. RequestId={RequestId} OriginalFileName={OriginalFileName} GeneratedFileName={GeneratedFileName} Outcome={Outcome} ReasonCode={ReasonCode}",
                            requestId, originalFileName, Path.GetFileName(stagingPath), "Aborted",
                            UploadRejectionCodes.ScannerUnavailable);
                        return ScannerUnavailable(result, requestId, originalFileName, ex.GetType().Name);
                    }

                    switch (scanResult.Status)
                    {
                        case MalwareScanStatus.Clean:
                            accepted.Add(new StagedUpload
                            {
                                OriginalFileName = originalFileName,
                                StagingPath = stagingPath,
                                FileSize = copiedBytes.Value
                            });
                            logger.LogInformation(
                                "Upload file scanned clean. RequestId={RequestId} OriginalFileName={OriginalFileName} GeneratedFileName={GeneratedFileName} Outcome={Outcome} ReasonCode={ReasonCode}",
                                requestId, originalFileName, Path.GetFileName(stagingPath), "Clean", "None");
                            break;

                        case MalwareScanStatus.Infected:
                            DeleteFileQuietly(stagingPath);
                            logger.LogWarning(
                                "Upload rejected as malicious. RequestId={RequestId} OriginalFileName={OriginalFileName} GeneratedFileName={GeneratedFileName} Outcome={Outcome} ReasonCode={ReasonCode} Detail={Detail}",
                                requestId, originalFileName, Path.GetFileName(stagingPath), "Rejected",
                                UploadRejectionCodes.MalwareDetected, scanResult.Detail);
                            Reject(result, requestId, originalFileName, UploadRejectionCodes.MalwareDetected,
                                "The file did not pass the security scan and was not uploaded.");
                            break;

                        case MalwareScanStatus.Unscannable:
                            DeleteFileQuietly(stagingPath);
                            logger.LogWarning(
                                "Upload rejected because it could not be scanned. RequestId={RequestId} OriginalFileName={OriginalFileName} GeneratedFileName={GeneratedFileName} Outcome={Outcome} ReasonCode={ReasonCode} Detail={Detail}",
                                requestId, originalFileName, Path.GetFileName(stagingPath), "Rejected",
                                UploadRejectionCodes.Unscannable, scanResult.Detail);
                            Reject(result, requestId, originalFileName, UploadRejectionCodes.Unscannable,
                                "The file could not be scanned (for example, it may be encrypted or unsupported) and was not uploaded.");
                            break;

                        default:
                            logger.LogError(
                                "Security scanner unavailable. RequestId={RequestId} OriginalFileName={OriginalFileName} GeneratedFileName={GeneratedFileName} Outcome={Outcome} ReasonCode={ReasonCode} Detail={Detail}",
                                requestId, originalFileName, Path.GetFileName(stagingPath), "Aborted",
                                UploadRejectionCodes.ScannerUnavailable, scanResult.Detail);
                            return ScannerUnavailable(result, requestId, originalFileName, scanResult.Detail);
                    }
                }

                // Nothing is published until every file in the batch has been
                // processed without an infrastructure failure.
                PublishAcceptedFiles(accepted, result, requestId);
                return result;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return ScannerUnavailable(result, requestId, null, "The upload batch timed out.");
            }
            finally
            {
                foreach (var staged in accepted)
                {
                    if (staged.StagingPath != null)
                    {
                        DeleteFileQuietly(staged.StagingPath);
                    }
                }

                DeleteDirectoryQuietly(stagingDirectory);
            }
        }

        private void ValidateRequest(IReadOnlyList<IFormFile> files)
        {
            if (files == null || files.Count == 0)
            {
                throw new FileUploadRequestException("No files were provided.");
            }

            if (files.Count > options.MaxFilesPerRequest)
            {
                throw new FileUploadRequestException(
                    "A maximum of " + options.MaxFilesPerRequest + " files may be uploaded in one request.");
            }

            long totalSize = 0;
            foreach (var file in files)
            {
                if (file == null)
                {
                    throw new FileUploadRequestException("The request contains an invalid file.");
                }

                if (file.Length < 0 || file.Length > options.MaxBatchSizeBytes - totalSize)
                {
                    throw new FileUploadRequestException("The upload batch exceeds the maximum allowed size.");
                }

                totalSize += file.Length;
            }
        }

        private string GetStagingRoot()
        {
            var preferred = Path.GetFullPath(Path.Combine(
                hostEnvironment.ContentRootPath,
                "App_Data",
                "UploadStaging"));

            if (!string.IsNullOrWhiteSpace(hostEnvironment.WebRootPath))
            {
                var webRoot = Path.GetFullPath(hostEnvironment.WebRootPath);
                var comparison = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;

                if (string.Equals(
                        preferred.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        webRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        comparison) ||
                    IsPathInside(preferred, webRoot))
                {
                    // Never stage files inside the web root, even with an unusual configuration.
                    return Path.Combine(Path.GetTempPath(), "pwd-audit-upload-staging");
                }
            }

            return preferred;
        }

        private void PublishAcceptedFiles(
            List<StagedUpload> accepted,
            FileUploadBatchResult result,
            string requestId)
        {
            var tempUploadsDirectory = Path.GetFullPath(
                Path.Combine(hostEnvironment.WebRootPath, "Temp_Uploads"));
            Directory.CreateDirectory(tempUploadsDirectory);

            var publishedFiles = new List<string>();
            try
            {
                foreach (var staged in accepted)
                {
                    var uniqueFileName = Guid.NewGuid().ToString("N") + "_" + staged.OriginalFileName;
                    var destinationPath = Path.GetFullPath(Path.Combine(tempUploadsDirectory, uniqueFileName));
                    if (!IsPathInside(destinationPath, tempUploadsDirectory))
                    {
                        throw new IOException("The resolved upload destination is outside the upload directory.");
                    }

                    if (File.Exists(destinationPath))
                    {
                        throw new IOException("The resolved upload destination already exists.");
                    }

                    File.Move(staged.StagingPath, destinationPath);
                    staged.StagingPath = null;
                    publishedFiles.Add(destinationPath);

                    result.Files.Add(new FileInput
                    {
                        FileName = uniqueFileName,
                        OriginalFileName = staged.OriginalFileName,
                        Path = Path.Combine("Temp_Uploads", uniqueFileName),
                        FileSize = staged.FileSize,
                        IsFileUploaded = true
                    });

                    logger.LogInformation(
                        "Upload published to temporary storage. RequestId={RequestId} OriginalFileName={OriginalFileName} GeneratedFileName={GeneratedFileName} Outcome={Outcome} ReasonCode={ReasonCode}",
                        requestId, staged.OriginalFileName, uniqueFileName, "Published", "None");
                }
            }
            catch
            {
                // Avoid leaving a partially published batch behind.
                foreach (var publishedFile in publishedFiles)
                {
                    DeleteFileQuietly(publishedFile);
                }

                result.Files.Clear();
                throw;
            }
        }

        private FileUploadBatchResult ScannerUnavailable(
            FileUploadBatchResult result,
            string requestId,
            string originalFileName,
            string detail)
        {
            logger.LogError(
                "Upload batch aborted because the security scanner is unavailable. RequestId={RequestId} OriginalFileName={OriginalFileName} Outcome={Outcome} ReasonCode={ReasonCode} Detail={Detail}",
                requestId, originalFileName ?? string.Empty, "Aborted",
                UploadRejectionCodes.ScannerUnavailable, detail);

            result.Files.Clear();
            result.ScannerUnavailable = true;
            result.ErrorMessage = "Security scanning is temporarily unavailable. No files were uploaded.";
            return result;
        }

        private static void Reject(
            FileUploadBatchResult result,
            string requestId,
            string originalFileName,
            string code,
            string message)
        {
            result.RejectedFiles.Add(new RejectedUploadFile(originalFileName, code, message));
        }

        private static async Task<long?> StageFileAsync(
            IFormFile file,
            string stagingPath,
            long maxFileSizeBytes,
            CancellationToken cancellationToken)
        {
            using var input = file.OpenReadStream();
            using var output = new FileStream(
                stagingPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                CopyBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            var buffer = new byte[CopyBufferSize];
            long total = 0;
            int bytesRead;

            while ((bytesRead = await input.ReadAsync(buffer, 0, buffer.Length, cancellationToken)) > 0)
            {
                total += bytesRead;
                if (total > maxFileSizeBytes)
                {
                    return null;
                }

                await output.WriteAsync(buffer, 0, bytesRead, cancellationToken);
            }

            await output.FlushAsync(cancellationToken);
            return total;
        }

        private string SanitizeFileName(string rawFileName)
        {
            if (string.IsNullOrWhiteSpace(rawFileName))
            {
                return null;
            }

            // Browsers normally send a base name, but never rely on that.
            var lastSeparator = rawFileName.LastIndexOfAny(new[] { '/', '\\' });
            var baseName = lastSeparator >= 0 ? rawFileName.Substring(lastSeparator + 1) : rawFileName;
            baseName = baseName.Trim();

            var invalidCharacters = new HashSet<char>("<>:\"/\\|?*");
            var sanitized = new System.Text.StringBuilder(baseName.Length);
            foreach (var character in baseName)
            {
                if (character < 32 || invalidCharacters.Contains(character))
                {
                    sanitized.Append('_');
                }
                else
                {
                    sanitized.Append(character);
                }
            }

            var result = sanitized.ToString().TrimEnd(' ', '.');
            var dotIndex = result.LastIndexOf('.');
            if (dotIndex <= 0 || dotIndex == result.Length - 1)
            {
                return null;
            }

            var extension = result.Substring(dotIndex);
            var basePart = result.Substring(0, dotIndex);
            var maxLength = Math.Max(16, options.MaxFileNameLength);
            if (result.Length > maxLength)
            {
                var availableBaseLength = Math.Max(1, maxLength - extension.Length);
                basePart = basePart.Substring(0, Math.Min(basePart.Length, availableBaseLength));
                result = basePart + extension;
            }

            return string.IsNullOrWhiteSpace(basePart) ? null : result;
        }

        private static string GetValidatedExtension(string fileName)
        {
            var extension = Path.GetExtension(fileName);
            if (string.IsNullOrWhiteSpace(extension))
            {
                return null;
            }

            extension = extension.ToLowerInvariant();
            return FileUploadPolicy.IsAllowedExtension(extension) ? extension : null;
        }

        private static bool IsPathInside(string candidatePath, string directoryPath)
        {
            var directoryWithSeparator = directoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                                         Path.DirectorySeparatorChar;
            var comparison = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            return candidatePath.StartsWith(directoryWithSeparator, comparison);
        }

        private void DeleteFileQuietly(string filePath)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
                {
                    File.Delete(filePath);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to remove an upload staging or rejected file.");
            }
        }

        private void DeleteDirectoryQuietly(string directoryPath)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(directoryPath) && Directory.Exists(directoryPath))
                {
                    Directory.Delete(directoryPath, recursive: true);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to remove an upload staging directory.");
            }
        }

        private class StagedUpload
        {
            public string OriginalFileName { get; set; }

            public string StagingPath { get; set; }

            public long FileSize { get; set; }
        }
    }
}
