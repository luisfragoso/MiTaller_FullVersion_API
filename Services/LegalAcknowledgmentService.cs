using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MiTaller.Data;
using MiTaller.Models.Auth;
using MiTaller.Models.Legal;
using MiTaller.Services.Localization;

namespace MiTaller.Services
{
    public record AckStatement(string Id, string Text);
    public record AckText(string Title, string Intro, List<AckStatement> Statements, string SignatureLabel, string Button);

    /// <summary>
    /// "Entiendo" screen: customers and workshop owners confirm MiTaller's role and accept the legal documents
    /// of the current version (Legal/acknowledgment.json). Each acceptance is stored as evidence and emailed.
    /// </summary>
    public class LegalAcknowledgmentService
    {
        private readonly DataContext _context;
        private readonly IWebHostEnvironment _environment;
        private readonly Microsoft.AspNetCore.Identity.UI.Services.IEmailSender _email;
        private readonly ILogger<LegalAcknowledgmentService> _logger;

        public LegalAcknowledgmentService(DataContext context, IWebHostEnvironment environment,
            Microsoft.AspNetCore.Identity.UI.Services.IEmailSender email, ILogger<LegalAcknowledgmentService> logger)
        {
            _context = context;
            _environment = environment;
            _email = email;
            _logger = logger;
        }

        private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

        private JsonDocument Load() =>
            JsonDocument.Parse(File.ReadAllText(Path.Combine(_environment.ContentRootPath, "Legal", "acknowledgment.json")));

        public string CurrentVersion()
        {
            using var doc = Load();
            return doc.RootElement.GetProperty("version").GetString()!;
        }

        /// <summary>Null for account types that don't accept (employees, admin).</summary>
        public static string? KindOf(UserType type) => type switch
        {
            UserType.Customer => "customer",
            UserType.Workshop => "workshop",
            _ => null,
        };

        public AckText TextFor(string kind, string lang)
        {
            using var doc = Load();
            var node = doc.RootElement.GetProperty(kind).GetProperty(lang == Lang.En ? "en" : "es");
            return node.Deserialize<AckText>(JsonOptions)!;
        }

        public async Task<bool> HasAcceptedAsync(Guid userId, string version) =>
            await _context.LegalAcceptances.AnyAsync(a => a.UserId == userId && a.Version == version);

        public async Task<LegalAcceptance> AcceptAsync(BaseIdentityUser user, string kind, string lang, string signedName,
            string? ip, string? userAgent, string? platform, string? appVersion)
        {
            var version = CurrentVersion();
            var text = TextFor(kind, lang);
            var acceptedText = JsonSerializer.Serialize(new { version, kind, lang, text.Title, text.Intro, text.Statements },
                new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            var acceptance = new LegalAcceptance
            {
                UserId = user.Id,
                UserType = user.UserType,
                Version = version,
                Language = lang,
                AcceptedText = acceptedText,
                TextHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(acceptedText))).ToLowerInvariant(),
                SignedName = signedName,
                AcceptedAtUtc = DateTime.UtcNow,
                IpAddress = Trim(ip, 64),
                UserAgent = Trim(userAgent, 512),
                Platform = Trim(platform, 20),
                AppVersion = Trim(appVersion, 40),
            };
            _context.LegalAcceptances.Add(acceptance);
            await _context.SaveChangesAsync();

            if (!string.IsNullOrWhiteSpace(user.Email))
            {
                try
                {
                    await _email.SendEmailAsync(user.Email, T.Get(lang, "legal.ack.subject"), CopyHtml(lang, kind, text, acceptance));
                    acceptance.EmailedTo = Trim(user.Email, 256);
                    await _context.SaveChangesAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Acceptance copy email to user {UserId} failed", user.Id);
                }
            }
            return acceptance;
        }

        private static string? Trim(string? s, int max) => s == null ? null : s.Length <= max ? s : s[..max];

        private static string CopyHtml(string lang, string kind, AckText text, LegalAcceptance a)
        {
            var e = EmailLayout.E;
            var when = DateTime.Now.ToString("dd/MM/yyyy HH:mm");
            var items = string.Concat(text.Statements.Select(s => $"<li style=\"margin-bottom:8px;\">&#10003; {e(s.Text)}</li>"));
            var docs = kind == "workshop" ? T.Get(lang, "legal.ack.docsWorkshop") : T.Get(lang, "legal.ack.docsCustomer");
            return EmailLayout.Shell(lang, $@"
    <h2 style=""margin-top:0;"">{e(T.Get(lang, "legal.ack.heading"))}</h2>
    <p>{e(T.Get(lang, "legal.ack.intro"))}</p>
    <ul style=""padding-left:18px;"">{items}</ul>
    <p><strong>{e(T.Get(lang, "legal.ack.signed"))}</strong> {e(a.SignedName)}<br>
    <strong>{e(T.Get(lang, "legal.ack.date"))}</strong> {e(when)}<br>
    <strong>{e(T.Get(lang, "legal.ack.version"))}</strong> {e(a.Version)} · {e(a.TextHash[..12])}<br>
    <strong>IP:</strong> {e(a.IpAddress)}</p>
    <p style=""color:#555;"">{e(docs)}</p>");
        }
    }
}
