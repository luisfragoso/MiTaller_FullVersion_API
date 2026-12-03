using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using MiTaller.Models.Auth;

namespace MiTaller.Services
{
    /// <summary>
    /// Second factor (authenticator app, TOTP) for the platform admin account. The step between password and
    /// code is a short data-protection token, never a JWT, so it can't be used as a bearer token.
    /// </summary>
    public class AdminTwoFactorService
    {
        public const int RecoveryCodeCount = 10;
        private const string Issuer = "MiTaller Admin";
        private const string LastCodeLoginProvider = "MiTaller";
        private const string LastCodeName = "LastAuthenticatorCode";

        private readonly UserManager<BaseIdentityUser> _userManager;
        private readonly ITimeLimitedDataProtector _protector;

        public AdminTwoFactorService(UserManager<BaseIdentityUser> userManager, IDataProtectionProvider dataProtection)
        {
            _userManager = userManager;
            _protector = dataProtection.CreateProtector("AdminMfaStep").ToTimeLimitedDataProtector();
        }

        public string CreateMfaToken(BaseIdentityUser user) =>
            _protector.Protect($"{user.Id}|{user.SecurityStamp}", TimeSpan.FromMinutes(5));

        public async Task<BaseIdentityUser?> ReadMfaTokenAsync(string? token)
        {
            if (string.IsNullOrWhiteSpace(token)) return null;
            string payload;
            try { payload = _protector.Unprotect(token); }
            catch { return null; }
            var parts = payload.Split('|');
            if (parts.Length != 2) return null;
            var user = await _userManager.FindByIdAsync(parts[0]);
            return user != null && user.SecurityStamp == parts[1] && !user.IsDeleted ? user : null;
        }

        /// <summary>6 digits = app code (each one works once); anything else = one-time recovery code.</summary>
        public async Task<bool> VerifyCodeAsync(BaseIdentityUser user, string? code, bool allowRecoveryCode = true)
        {
            var clean = (code ?? "").Replace(" ", "").Replace("-", "").Trim();
            if (clean.Length == 0) return false;

            if (clean.Length == 6 && clean.All(char.IsDigit))
            {
                var ok = await _userManager.VerifyTwoFactorTokenAsync(
                    user, _userManager.Options.Tokens.AuthenticatorTokenProvider, clean);
                if (!ok) return false;
                var last = await _userManager.GetAuthenticationTokenAsync(user, LastCodeLoginProvider, LastCodeName);
                if (last == clean) return false; // already used within its 90 s window
                await _userManager.SetAuthenticationTokenAsync(user, LastCodeLoginProvider, LastCodeName, clean);
                return true;
            }

            // Identity stores recovery codes as XXXXX-XXXXX
            var recovery = clean.ToUpperInvariant();
            if (recovery.Length == 10) recovery = $"{recovery[..5]}-{recovery[5..]}";
            return allowRecoveryCode && (await _userManager.RedeemTwoFactorRecoveryCodeAsync(user, recovery)).Succeeded;
        }

        public async Task<(string key, string uri)> NewSetupKeyAsync(BaseIdentityUser user)
        {
            await _userManager.ResetAuthenticatorKeyAsync(user);
            var key = (await _userManager.GetAuthenticatorKeyAsync(user))!;
            var label = Uri.EscapeDataString($"{Issuer}:{user.Email}");
            var uri = $"otpauth://totp/{label}?secret={key}&issuer={Uri.EscapeDataString(Issuer)}&digits=6";
            return (key, uri);
        }

        public async Task<List<string>> NewRecoveryCodesAsync(BaseIdentityUser user) =>
            (await _userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, RecoveryCodeCount))!.ToList();

        /// <summary>Turns 2FA off and forgets the key; used by the portal and by the server command.</summary>
        public async Task DisableAsync(BaseIdentityUser user)
        {
            await _userManager.SetTwoFactorEnabledAsync(user, false);
            await _userManager.ResetAuthenticatorKeyAsync(user);
            await _userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, 0);
            await _userManager.UpdateSecurityStampAsync(user);
        }
    }
}
