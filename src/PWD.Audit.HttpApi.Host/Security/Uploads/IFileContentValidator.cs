using System.Threading;
using System.Threading.Tasks;

namespace PWD.Audit.Security.Uploads
{
    public class FileContentValidationResult
    {
        private FileContentValidationResult(bool isValid, string detail)
        {
            IsValid = isValid;
            Detail = detail;
        }

        public bool IsValid { get; }

        public string Detail { get; }

        public static FileContentValidationResult Valid() => new FileContentValidationResult(true, string.Empty);

        public static FileContentValidationResult Invalid(string detail) => new FileContentValidationResult(false, detail);
    }

    public interface IFileContentValidator
    {
        Task<FileContentValidationResult> ValidateAsync(
            string filePath,
            string extension,
            CancellationToken cancellationToken = default);
    }
}
