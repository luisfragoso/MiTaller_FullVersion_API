using Microsoft.AspNetCore.Mvc;

namespace MiTaller.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class TermAndPoliciesController : ControllerBase
    {
        private readonly MiTaller.Services.ContactSettingsService _contact;
        private readonly IConfiguration _configuration;
        private readonly IWebHostEnvironment _environment;

        public TermAndPoliciesController(MiTaller.Services.ContactSettingsService contact,
            IConfiguration configuration, IWebHostEnvironment environment)
        {
            _contact = contact;
            _configuration = configuration;
            _environment = environment;
        }

        // Texts live in Legal/<name>.<lang>.json (same files the website renders); English stays off until approved (Legal:EnglishEnabled).
        private async Task<IActionResult> DocumentAsync(string name)
        {
            var english = _configuration.GetValue<bool>("Legal:EnglishEnabled")
                && MiTaller.Services.Localization.Lang.FromRequest(Request) == MiTaller.Services.Localization.Lang.En;
            var path = Path.Combine(_environment.ContentRootPath, "Legal", $"{name}.{(english ? "en" : "es")}.json");
            if (!System.IO.File.Exists(path)) path = Path.Combine(_environment.ContentRootPath, "Legal", $"{name}.es.json");
            if (!System.IO.File.Exists(path)) return BadRequest("unknown-error");
            var json = (await System.IO.File.ReadAllTextAsync(path)).Replace("{info}", await _contact.InfoEmailAsync());
            return Content(json, "application/json; charset=utf-8");
        }

        [HttpGet("Terms")]
        public Task<IActionResult> GetTerms() => DocumentAsync("terms");

        [HttpGet("Privacy")]
        public Task<IActionResult> GetPrivacyPolicy() => DocumentAsync("privacy");

        [HttpGet("DataProcessingAgreement")]
        public Task<IActionResult> GetDataProcessingAgreement() => DocumentAsync("dpa");
    }
}
