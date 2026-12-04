using Microsoft.AspNetCore.Identity.UI.Services;
using MiTaller.Services.Localization;

namespace MiTaller.Services
{
    /// <summary>
    /// Welcome for customers a workshop registers. Doubles as the LFPDPPP art. 17 notice (data not collected from the
    /// person): carries the simplified privacy notice (art. 16-II) and the link to the full one.
    /// </summary>
    public class CustomerWelcomeMailer
    {
        private readonly IEmailSender _email;
        private readonly ContactSettingsService _contact;
        private readonly ILogger<CustomerWelcomeMailer> _logger;

        public CustomerWelcomeMailer(IEmailSender email, ContactSettingsService contact, ILogger<CustomerWelcomeMailer> logger)
        {
            _email = email;
            _contact = contact;
            _logger = logger;
        }

        public async Task SendAsync(string? to, string fullName, string workshopName, string lang)
        {
            if (string.IsNullOrWhiteSpace(to)) return;
            try
            {
                var e = EmailLayout.E;
                var info = await _contact.InfoEmailAsync();
                var body = EmailLayout.Shell(lang, $@"
    <div style=""text-align:center;"">
      <h2 style=""margin-top:0;"">{T.Get(lang, "email.hi")}</h2>
      <p style=""font-size:18px;"">{T.Get(lang, "welcome.customerHtml", e(fullName), e(workshopName))}</p>
      <p style=""font-size:18px;margin-top:20px;"">{e(T.Get(lang, "welcome.customerNext"))}</p>
    </div>
    <div style=""margin-top:28px;padding:16px;background:#f5f5f5;border-radius:8px;font-size:13px;color:#444;text-align:left;"">
      <p style=""margin:0 0 8px;""><strong>{e(T.Get(lang, "welcome.privacyTitle"))}</strong></p>
      <p style=""margin:0 0 8px;"">{e(T.Get(lang, "welcome.privacyBody", workshopName))}</p>
      <p style=""margin:0;"">{e(T.Get(lang, "welcome.privacyRights", info))}</p>
    </div>
    <p style=""margin-top:24px;text-align:center;"">{T.Get(lang, "email.thanks")}</p>");
                await _email.SendEmailAsync(to, T.Get(lang, "welcome.subject"), body);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Customer welcome email failed");
            }
        }
    }
}
