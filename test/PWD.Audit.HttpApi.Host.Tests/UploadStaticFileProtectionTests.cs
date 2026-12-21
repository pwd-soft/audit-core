using System.IO;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using PWD.Audit.Security.Uploads;
using Xunit;

namespace PWD.Audit.HttpApi.Host.Tests
{
    public class UploadStaticFileProtectionTests
    {
        [Fact]
        public async Task DisallowedExtensionUnderUploadFolder_IsBlocked()
        {
            var pipeline = BuildPipeline(out var nextCalled);
            var context = CreateContext("/Temp_Uploads/shell.aspx");

            await pipeline(context);

            Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
            Assert.False(nextCalled.Value);
        }

        [Fact]
        public async Task AllowedExtensionUnderUploadFolder_IsPassedThroughWithNoSniffHeader()
        {
            var pipeline = BuildPipeline(out var nextCalled);
            var context = CreateContext("/Uploaded_Documents/1/report.pdf");

            await pipeline(context);

            Assert.True(nextCalled.Value);
            Assert.Equal("nosniff", context.Response.Headers["X-Content-Type-Options"].ToString());
        }

        [Fact]
        public async Task NonUploadPath_IsNotAffected()
        {
            var pipeline = BuildPipeline(out var nextCalled);
            var context = CreateContext("/index.html");

            await pipeline(context);

            Assert.True(nextCalled.Value);
            Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        }

        private static RequestDelegate BuildPipeline(out NextCallState nextCalled)
        {
            var state = new NextCallState();
            nextCalled = state;
            var app = new ApplicationBuilder(new ServiceCollection().BuildServiceProvider());
            app.UseUploadStaticFileProtection();
            app.Run(context =>
            {
                state.Value = true;
                return Task.CompletedTask;
            });
            return app.Build();
        }

        private static DefaultHttpContext CreateContext(string path)
        {
            var context = new DefaultHttpContext();
            context.Request.Path = path;
            context.Response.Body = new MemoryStream();
            return context;
        }

        private sealed class NextCallState
        {
            public bool Value { get; set; }
        }
    }
}
