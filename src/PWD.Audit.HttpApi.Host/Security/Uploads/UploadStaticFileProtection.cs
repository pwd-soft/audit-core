using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace PWD.Audit.Security.Uploads
{
    /// <summary>
    /// Adds a defense-in-depth gate in front of static file serving for the
    /// upload folders kept under wwwroot. Only extensions allowed by the upload
    /// policy can be served directly; server-side executable or configuration
    /// files are never exposed as static content.
    /// </summary>
    public static class UploadStaticFileProtectionExtensions
    {
        public static IApplicationBuilder UseUploadStaticFileProtection(this IApplicationBuilder app)
        {
            return app.Use(async (context, next) =>
            {
                var path = context.Request.Path.Value ?? string.Empty;
                if (IsUploadPath(path))
                {
                    var extension = Path.GetExtension(path);
                    if (!FileUploadPolicy.IsAllowedExtension(extension))
                    {
                        context.Response.StatusCode = StatusCodes.Status404NotFound;
                        return;
                    }

                    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
                }

                await next();
            });
        }

        private static bool IsUploadPath(string path)
        {
            return path.Equals("/Temp_Uploads", StringComparison.OrdinalIgnoreCase) ||
                   path.StartsWith("/Temp_Uploads/", StringComparison.OrdinalIgnoreCase) ||
                   path.Equals("/Uploaded_Documents", StringComparison.OrdinalIgnoreCase) ||
                   path.StartsWith("/Uploaded_Documents/", StringComparison.OrdinalIgnoreCase);
        }
    }
}
