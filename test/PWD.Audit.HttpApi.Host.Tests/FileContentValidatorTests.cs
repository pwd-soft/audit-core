using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using PWD.Audit.Security.Uploads;
using Xunit;

namespace PWD.Audit.HttpApi.Host.Tests
{
    public class FileContentValidatorTests : IDisposable
    {
        private readonly string tempDirectory;
        private readonly FileContentValidator validator;

        public FileContentValidatorTests()
        {
            tempDirectory = Path.Combine(Path.GetTempPath(), "pwd-audit-validator-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDirectory);
            validator = new FileContentValidator(Options.Create(new FileUploadOptions()));
        }

        [Fact]
        public async Task JpegSignature_IsAccepted()
        {
            var file = WriteFile("image.jpg", new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 });

            var result = await validator.ValidateAsync(file, ".jpg");

            Assert.True(result.IsValid);
        }

        [Fact]
        public async Task RenamedTextFile_IsNotAcceptedAsJpeg()
        {
            var file = WriteFile("fake.jpg", Encoding.UTF8.GetBytes("this is not an image"));

            var result = await validator.ValidateAsync(file, ".jpg");

            Assert.False(result.IsValid);
        }

        [Fact]
        public async Task GenuineOpenXmlDocument_IsAccepted()
        {
            var file = Path.Combine(tempDirectory, "document.docx");
            using (var stream = new FileStream(file, FileMode.CreateNew))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                AddEntry(archive, "[Content_Types].xml",
                    "<Types><Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\" /></Types>");
                AddEntry(archive, "word/document.xml", "<w:document />");
            }

            var result = await validator.ValidateAsync(file, ".docx");

            Assert.True(result.IsValid);
        }

        [Fact]
        public async Task ArbitraryZipRenamedAsDocx_IsRejected()
        {
            var file = Path.Combine(tempDirectory, "fake.docx");
            using (var stream = new FileStream(file, FileMode.CreateNew))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                AddEntry(archive, "notes.txt", "not an OOXML package");
            }

            var result = await validator.ValidateAsync(file, ".docx");

            Assert.False(result.IsValid);
        }

        [Fact]
        public async Task CsvContainingNullBytes_IsRejected()
        {
            var file = WriteFile("data.csv", new byte[] { 0x41, 0x2C, 0x00, 0x42 });

            var result = await validator.ValidateAsync(file, ".csv");

            Assert.False(result.IsValid);
        }

        [Fact]
        public async Task CsvText_IsAccepted()
        {
            var file = WriteFile("data.csv", Encoding.UTF8.GetBytes("name,value\r\ntest,1\r\n"));

            var result = await validator.ValidateAsync(file, ".csv");

            Assert.True(result.IsValid);
        }

        [Fact]
        public async Task ArchiveExtensions_AreRejectedEvenWithValidSignatures()
        {
            var cases = new[]
            {
                (".zip", new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x14, 0x00 }),
                (".rar", new byte[] { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00 }),
                (".7zip", new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0x00, 0x04 })
            };

            foreach (var (extension, content) in cases)
            {
                var file = WriteFile("archive" + extension, content);

                var result = await validator.ValidateAsync(file, extension);

                Assert.False(result.IsValid);
            }
        }

        [Fact]
        public async Task OpenXmlPackage_WithDisallowedEntries_IsRejected()
        {
            var disallowedEntries = new[]
            {
                "shell/good.aspx",
                "shell/qa_shell.aspx",
                "web.config",
                "word/vbaProject.bin",
                "nested/archive.zip",
                "../escape.xml"
            };

            foreach (var entryName in disallowedEntries)
            {
                var file = CreateOpenXmlPackage((entryName, "payload"));

                var result = await validator.ValidateAsync(file, ".docx");

                Assert.False(result.IsValid);
            }
        }

        [Fact]
        public async Task CsvContainingServerSideMarkers_IsRejected()
        {
            var samples = new[]
            {
                "<%@ Page Language=\"C#\" %>",
                "\\u0041ssembly.Load(payload)",
                "System. /* comment */ Diagnostics.Process"
            };

            foreach (var sample in samples)
            {
                var file = WriteFile(
                    Guid.NewGuid().ToString("N") + ".csv",
                    Encoding.UTF8.GetBytes("name,value\r\n" + sample + "\r\n"));

                var result = await validator.ValidateAsync(file, ".csv");

                Assert.False(result.IsValid);
            }
        }

        [Fact]
        public async Task LegacyWordContent_RequiresOleSignatureAndWordStream()
        {
            var valid = new byte[2048];
            var ole = new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 };
            Buffer.BlockCopy(ole, 0, valid, 0, ole.Length);
            var streamName = Encoding.Unicode.GetBytes("WordDocument");
            Buffer.BlockCopy(streamName, 0, valid, 512, streamName.Length);
            var validFile = WriteFile("document.doc", valid);

            var invalidFile = WriteFile("invalid.doc", Encoding.UTF8.GetBytes("plain text"));

            Assert.True((await validator.ValidateAsync(validFile, ".doc")).IsValid);
            Assert.False((await validator.ValidateAsync(invalidFile, ".doc")).IsValid);
        }

        public void Dispose()
        {
            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, true);
            }
        }

        private string WriteFile(string fileName, byte[] content)
        {
            var path = Path.Combine(tempDirectory, fileName);
            File.WriteAllBytes(path, content);
            return path;
        }

        private static void AddEntry(ZipArchive archive, string entryName, string content)
        {
            var entry = archive.CreateEntry(entryName);
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write(content);
        }

        private string CreateOpenXmlPackage(params (string Name, string Content)[] extraEntries)
        {
            var file = Path.Combine(tempDirectory, Guid.NewGuid().ToString("N") + ".docx");
            using (var stream = new FileStream(file, FileMode.CreateNew))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                AddEntry(archive, "[Content_Types].xml",
                    "<Types><Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\" /></Types>");
                AddEntry(archive, "word/document.xml", "<w:document />");

                foreach (var extraEntry in extraEntries)
                {
                    AddEntry(archive, extraEntry.Name, extraEntry.Content);
                }
            }

            return file;
        }
    }
}
