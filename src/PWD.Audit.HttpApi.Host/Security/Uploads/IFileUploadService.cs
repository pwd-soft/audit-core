using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace PWD.Audit.Security.Uploads
{
    public interface IFileUploadService
    {
        Task<FileUploadBatchResult> UploadAsync(
            System.Collections.Generic.IReadOnlyList<IFormFile> files,
            CancellationToken cancellationToken = default);
    }
}
