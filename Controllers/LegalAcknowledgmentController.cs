using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MiTaller.Data;
using MiTaller.Services;
using MiTaller.Services.Localization;

namespace MiTaller.Controllers
{
    public class PostAcknowledgmentDto
    {
        public string Version { get; set; } = "";
        public List<string> StatementIds { get; set; } = new();
        public string SignedName { get; set; } = "";
        public string? Platform { get; set; }
        public string? AppVersion { get; set; }
    }

    /// The apps call GET after login; when required, they block on the "Entiendo" screen until POST succeeds.
    [Route("api/legal/acknowledgment")]
    [ApiController]
    [Authorize]
    public class LegalAcknowledgmentController : ControllerBase
    {
        private readonly DataContext _context;
        private readonly LegalAcknowledgmentService _ack;

        public LegalAcknowledgmentController(DataContext context, LegalAcknowledgmentService ack)
        {
            _context = context;
            _ack = ack;
        }

        [HttpGet]
        public async Task<IActionResult> Get()
        {
            if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)) return Unauthorized();
            var user = await _context.Users.FirstOrDefaultAsync(u => u.Id == userId && !u.IsDeleted);
            if (user == null) return NotFound("not-found");
            var kind = LegalAcknowledgmentService.KindOf(user.UserType);
            var version = _ack.CurrentVersion();
            if (kind == null || await _ack.HasAcceptedAsync(userId, version))
                return Ok(new { required = false, version });
            var text = _ack.TextFor(kind, Lang.FromRequest(Request));
            return Ok(new
            {
                required = true,
                version,
                kind,
                text.Title,
                text.Intro,
                text.Statements,
                text.SignatureLabel,
                text.Button,
            });
        }

        [HttpPost]
        public async Task<IActionResult> Post([FromBody] PostAcknowledgmentDto model)
        {
            if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)) return Unauthorized();
            var user = await _context.Users.FirstOrDefaultAsync(u => u.Id == userId && !u.IsDeleted);
            if (user == null) return NotFound("not-found");
            var kind = LegalAcknowledgmentService.KindOf(user.UserType);
            if (kind == null) return BadRequest("not-required");

            var version = _ack.CurrentVersion();
            if (model.Version != version) return Conflict("version-changed");
            if (await _ack.HasAcceptedAsync(userId, version)) return Ok(new { accepted = true });

            var lang = Lang.FromRequest(Request);
            var required = _ack.TextFor(kind, lang).Statements.Select(s => s.Id);
            if (required.Except(model.StatementIds ?? new()).Any()) return BadRequest("statements-missing");
            var name = (model.SignedName ?? "").Trim();
            if (name.Length < 5 || name.Length > 200 || !name.Contains(' ')) return BadRequest("invalid-signature");

            var acceptance = await _ack.AcceptAsync(user, kind, lang, name,
                HttpContext.Connection.RemoteIpAddress?.ToString(), Request.Headers.UserAgent.ToString(),
                model.Platform, model.AppVersion);
            return Ok(new { accepted = true, acceptance.AcceptedAtUtc, emailed = acceptance.EmailedTo != null });
        }
    }
}
