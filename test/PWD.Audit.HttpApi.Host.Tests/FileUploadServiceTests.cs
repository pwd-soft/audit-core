using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PWD.Audit.Security.Uploads;
using Xunit;

namespace PWD.Audit.HttpApi.Host.Tests
{
    public class FileUploadServiceTests : IDisposable
    {
        private readonly string contentRoot;
        private readonly FakeWebHostEnvironment environment;
        private readonly FakeMalwareScanner scanner;

        public FileUploadServiceTests()
        {
            contentRoot = Path.Combine(Path.GetTempPath(), "pwd-audit-upload-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(contentRoot);
            environment = new FakeWebHostEnvironment
            {
                ContentRootPath = contentRoot,
                WebRootPath = Path.Combine(contentRoot, "wwwroot")
            };
            scanner = new FakeMalwareScanner();
        }

        [Fact]
        public async Task PathTraversalFileName_IsSanitizedAndCleanFileIsPublished()
        {
            var service = CreateService();
            var file = CreateFile("..\\..\\report.pdf", PdfBytes());

            var result = await service.UploadAsync(new[] { file });

            Assert.False(result.ScannerUnavailable);
            Assert.Single(result.Files);
            Assert.Equal("report.pdf", result.Files[0].OriginalFileName);
            Assert.Equal(1, scanner.Calls);
            Assert.Single(Directory.GetFiles(Path.Combine(environment.WebRootPath, "Temp_Uploads")));
            AssertStagingIsEmpty();
        }

        [Fact]
        public async Task UnsupportedExtension_IsRejectedWithoutScanningOrPublishing()
        {
            var service = CreateService();
            var file = CreateFile("script.exe", Encoding.UTF8.GetBytes("MZ executable"));

            var result = await service.UploadAsync(new[] { file });

            Assert.Empty(result.Files);
            Assert.Single(result.RejectedFiles);
            Assert.Equal(UploadRejectionCodes.UnsupportedFileType, result.RejectedFiles[0].Code);
            Assert.Equal(0, scanner.Calls);
            AssertNoPublishedFiles();
            AssertStagingIsEmpty();
        }

        [Fact]
        public async Task ArchiveExtensions_AreRejectedWithoutScanningOrPublishing()
        {
            var service = CreateService();
            var files = new[]
            {
                CreateFile("archive.zip", new byte[] { 0x50, 0x4B, 0x03, 0x04 }),
                CreateFile("archive.rar", new byte[] { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00 }),
                CreateFile("archive.7zip", new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C })
            };

            var result = await service.UploadAsync(files);

            Assert.Empty(result.Files);
            Assert.Equal(3, result.RejectedFiles.Count);
            Assert.All(result.RejectedFiles, item => Assert.Equal(UploadRejectionCodes.UnsupportedFileType, item.Code));
            Assert.Equal(0, scanner.Calls);
            AssertNoPublishedFiles();
            AssertStagingIsEmpty();
        }

        [Fact]
        public async Task CsvContainingWebShellContent_IsRejectedWithoutScanning()
        {
            var service = CreateService();
            var file = CreateFile("payload.csv", Encoding.UTF8.GetBytes("<%@ Page Language=\"C#\" %>"));

            var result = await service.UploadAsync(new[] { file });

            Assert.Empty(result.Files);
            Assert.Single(result.RejectedFiles);
            Assert.Equal(UploadRejectionCodes.InvalidContent, result.RejectedFiles[0].Code);
            Assert.Equal(0, scanner.Calls);
            AssertNoPublishedFiles();
            AssertStagingIsEmpty();
        }

        [Fact]
        public async Task ExtensionContentMismatch_IsRejectedWithoutScanning()
        {
            var service = CreateService();
            var file = CreateFile("renamed.pdf", Encoding.UTF8.GetBytes("not a PDF"));

            var result = await service.UploadAsync(new[] { file });

            Assert.Empty(result.Files);
            Assert.Single(result.RejectedFiles);
            Assert.Equal(UploadRejectionCodes.InvalidContent, result.RejectedFiles[0].Code);
            Assert.Equal(0, scanner.Calls);
            AssertNoPublishedFiles();
        }

        [Fact]
        public async Task InfectedFile_IsRejectedAndDeleted()
        {
            scanner.Results.Enqueue(MalwareScanResult.Infected("test signature"));
            var service = CreateService();
            var file = CreateFile("infected.pdf", PdfBytes());

            var result = await service.UploadAsync(new[] { file });

            Assert.Empty(result.Files);
            Assert.Single(result.RejectedFiles);
            Assert.Equal(UploadRejectionCodes.MalwareDetected, result.RejectedFiles[0].Code);
            AssertNoPublishedFiles();
            AssertStagingIsEmpty();
        }

        [Fact]
        public async Task MixedBatch_PublishesOnlyCleanValidFiles()
        {
            scanner.Results.Enqueue(MalwareScanResult.Clean());
            scanner.Results.Enqueue(MalwareScanResult.Infected("test signature"));
            var service = CreateService();
            var unsupported = CreateFile("script.exe", Encoding.UTF8.GetBytes("MZ"));
            var clean = CreateFile("clean.pdf", PdfBytes());
            var infected = CreateFile("infected.pdf", PdfBytes());

            var result = await service.UploadAsync(new[] { unsupported, clean, infected });

            Assert.Single(result.Files);
            Assert.Equal("clean.pdf", result.Files[0].OriginalFileName);
            Assert.Equal(2, result.RejectedFiles.Count);
            Assert.Contains(result.RejectedFiles, item => item.Code == UploadRejectionCodes.UnsupportedFileType);
            Assert.Contains(result.RejectedFiles, item => item.Code == UploadRejectionCodes.MalwareDetected);
            Assert.Single(Directory.GetFiles(Path.Combine(environment.WebRootPath, "Temp_Uploads")));
            AssertStagingIsEmpty();
        }

        [Fact]
        public async Task ScannerUnavailable_AbortsBatchWithoutPublishingAnyFile()
        {
            scanner.Results.Enqueue(MalwareScanResult.Clean());
            scanner.Results.Enqueue(MalwareScanResult.Unavailable("scanner offline"));
            var service = CreateService();
            var first = CreateFile("first.pdf", PdfBytes());
            var second = CreateFile("second.pdf", PdfBytes());

            var result = await service.UploadAsync(new[] { first, second });

            Assert.True(result.ScannerUnavailable);
            Assert.Empty(result.Files);
            Assert.Equal(2, scanner.Calls);
            AssertNoPublishedFiles();
            AssertStagingIsEmpty();
        }

        [Fact]
        public async Task EmptyFile_IsRejectedBeforeScanning()
        {
            var service = CreateService();
            var file = CreateFile("empty.pdf", Array.Empty<byte>());

            var result = await service.UploadAsync(new[] { file });

            Assert.Empty(result.Files);
            Assert.Single(result.RejectedFiles);
            Assert.Equal(UploadRejectionCodes.EmptyFile, result.RejectedFiles[0].Code);
            Assert.Equal(0, scanner.Calls);
        }

        [Fact]
        public async Task TooManyFiles_IsRejectedAsAnInvalidRequest()
        {
            var service = CreateService(new FileUploadOptions
            {
                MaxFilesPerRequest = 1,
                MaxFileSizeBytes = 15 * 1024 * 1024,
                MaxBatchSizeBytes = 100 * 1024 * 1024
            });

            await Assert.ThrowsAsync<FileUploadRequestException>(() =>
                service.UploadAsync(new[]
                {
                    CreateFile("one.pdf", PdfBytes()),
                    CreateFile("two.pdf", PdfBytes())
                }));

            Assert.Equal(0, scanner.Calls);
            AssertStagingIsEmpty();
        }

        [Fact]
        public async Task OversizedFile_IsRejectedAsAFileAndNotScanned()
        {
            var service = CreateService(new FileUploadOptions
            {
                MaxFilesPerRequest = 10,
                MaxFileSizeBytes = 10,
                MaxBatchSizeBytes = 100 * 1024 * 1024
            });
            var file = CreateFile("large.pdf", PdfBytes());

            var result = await service.UploadAsync(new[] { file });

            Assert.Empty(result.Files);
            Assert.Single(result.RejectedFiles);
            Assert.Equal(UploadRejectionCodes.FileTooLarge, result.RejectedFiles[0].Code);
            Assert.Equal(0, scanner.Calls);
        }

        public void Dispose()
        {
            if (Directory.Exists(contentRoot))
            {
                Directory.Delete(contentRoot, true);
            }
        }

        private FileUploadService CreateService(FileUploadOptions options = null)
        {
            options = options ?? new FileUploadOptions();
            return new FileUploadService(
                environment,
                Options.Create(options),
                new FileContentValidator(Options.Create(options)),
                scanner,
                NullLogger<FileUploadService>.Instance);
        }

        private static IFormFile CreateFile(string fileName, byte[] content)
        {
            return new FormFile(new MemoryStream(content), 0, content.Length, "userfiles", fileName);
        }

        private static byte[] PdfBytes()
        {
            return Encoding.ASCII.GetBytes("%PDF-1.7\n1 0 obj\n<<>>\nendobj\n%%EOF\n");
        }

        private void AssertNoPublishedFiles()
        {
            var directory = Path.Combine(environment.WebRootPath, "Temp_Uploads");
            if (Directory.Exists(directory))
            {
                Assert.Empty(Directory.GetFiles(directory));
            }
        }

        private void AssertStagingIsEmpty()
        {
            var stagingRoot = Path.Combine(contentRoot, "App_Data", "UploadStaging");
            if (Directory.Exists(stagingRoot))
            {
                Assert.Empty(Directory.EnumerateFileSystemEntries(stagingRoot));
            }
        }

        private class FakeWebHostEnvironment : IWebHostEnvironment
        {
            public string ApplicationName { get; set; } = "Tests";
            public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
            public string WebRootPath { get; set; }
            public string ContentRootPath { get; set; }
            public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
            public string EnvironmentName { get; set; } = "Development";
        }

        private class FakeMalwareScanner : IMalwareScanner
        {
            public Queue<MalwareScanResult> Results { get; } = new Queue<MalwareScanResult>();

            public int Calls { get; private set; }

            public Task<MalwareScanResult> ScanAsync(string filePath, CancellationToken cancellationToken)
            {
                Calls++;
                var result = Results.Count > 0 ? Results.Dequeue() : MalwareScanResult.Clean();
                return Task.FromResult(result);
            }
        }
    }
}
