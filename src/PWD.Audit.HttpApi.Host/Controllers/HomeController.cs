using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Volo.Abp.AspNetCore.Mvc;

namespace PWD.Audit.Controllers
{
    public class HomeController : AbpController
    {
        private readonly IWebHostEnvironment _hostingEnvironment;

        public HomeController(IWebHostEnvironment hostingEnvironment)
        {
            _hostingEnvironment = hostingEnvironment;
        }

        public ActionResult Index()
        {
            if (_hostingEnvironment.IsDevelopment())
            {
                return Redirect("~/swagger");
            }

            return NotFound();
        }
    }
}
