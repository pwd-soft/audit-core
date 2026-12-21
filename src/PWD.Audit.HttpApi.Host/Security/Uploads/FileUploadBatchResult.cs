using System;
using System.Collections.Generic;
using PWD.Audit.InputDtos;

namespace PWD.Audit.Security.Uploads
{
    public class FileUploadBatchResult
    {
        public List<FileInput> Files { get; set; } = new List<FileInput>();

        public List<RejectedUploadFile> RejectedFiles { get; set; } = new List<RejectedUploadFile>();

        public bool ScannerUnavailable { get; set; }

        public string ErrorMessage { get; set; }
    }

    public class RejectedUploadFile
    {
        public RejectedUploadFile()
        {
        }

        public RejectedUploadFile(string originalFileName, string code, string message)
        {
            OriginalFileName = originalFileName;
            Code = code;
            Message = message;
        }

        public string OriginalFileName { get; set; }

        public string Code { get; set; }

        public string Message { get; set; }
    }

    public static class UploadRejectionCodes
    {
        public const string UnsupportedFileType = "UnsupportedFileType";
        public const string EmptyFile = "EmptyFile";
        public const string FileTooLarge = "FileTooLarge";
        public const string InvalidFileName = "InvalidFileName";
        public const string InvalidContent = "InvalidContent";
        public const string MalwareDetected = "MalwareDetected";
        public const string Unscannable = "Unscannable";
        public const string ScannerUnavailable = "ScannerUnavailable";
    }

    public class FileUploadRequestException : Exception
    {
        public FileUploadRequestException(string message) : base(message)
        {
        }
    }
}
