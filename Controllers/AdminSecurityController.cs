using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MiTaller.DTO.Auth;
using MiTaller.Models.Auth;
using MiTaller.Services;

namespace MiTaller.Controllers
{
    /// <summary>Two-step login and authenticator-app setup for the platform admin (Portal Admin).</summary>
    [Route("api/admin/security")]
    [ApiController]
    [EnableCors("AdminPortal")]
    public class AdminSecurityController : ControllerBase
    {
        private readonly UserManager<BaseIdentityUser> _userManager;
        private readonly JwtService _jwtService;
        private readonly AdminTwoFactorService _twoFactor;

        public AdminSecurityController(UserManager<BaseIdentityUser> userManager, JwtService jwtService, AdminTwoFactorService twoFactor)
        {
            _userManager = userManager;
            _jwtService = jwtService;
            _twoFactor = twoFactor;
        }

        public record LoginCodeDto(string? MfaToken, string? Code);
        public record CodeDto(string? Code);
        public record DisableDto(string? Password, string? Code);

        [HttpPost("login-2fa")]
        [AllowAnonymous]
        [EnableRateLimiting(RateLimitPolicies.Auth)]
        public async Task<ActionResult<LoginResponseDto>> LoginWithCode([FromBody] LoginCodeDto body)
        {
            var user = await _twoFactor.ReadMfaTokenAsync(body.MfaToken);
            if (user == null) return Unauthorized("mfa-expired");
            if (await _userManager.IsLockedOutAsync(user)) return Unauthorized("locked-out");

            if (!await _twoFactor.VerifyCodeAsync(user, body.Code))
            {
                await _userManager.AccessFailedAsync(user);
                return Unauthorized(await _userManager.IsLockedOutAsync(user) ? "locked-out" : "wrong-code");
            }

            await _userManager.ResetAccessFailedCountAsync(user);
            user.LastLoginAt = DateTime.Now;
            await _userManager.UpdateAsync(user);
            return Ok(new LoginResponseDto
            {
                Id = user.Id,
                UserType = user.UserType,
                ShortId = user.Id.ToString()[..13],
                Token = _jwtService.GenerateToken(user),
                EmailConfirmed = user.EmailConfirmed,
            });
        }

        [HttpGet("status")]
        [Authorize(Policy = "PlatformAdmin")]
        public async Task<IActionResult> Status()
        {
            var user = await CurrentUserAsync();
            if (user == null) return Unauthorized();
            return Ok(new
            {
                enabled = user.TwoFactorEnabled,
                recoveryCodesLeft = user.TwoFactorEnabled ? await _userManager.CountRecoveryCodesAsync(user) : 0,
            });
        }

        /// <summary>New key for the QR; 2FA stays off until a code from the app is confirmed.</summary>
        [HttpPost("setup")]
        [Authorize(Policy = "PlatformAdmin")]
        public async Task<IActionResult> Setup()
        {
            var user = await CurrentUserAsync();
            if (user == null) return Unauthorized();
            if (user.TwoFactorEnabled) return BadRequest("already-enabled");
            var (key, uri) = await _twoFactor.NewSetupKeyAsync(user);
            // The new key rotated the security stamp: hand back a fresh session token
            return Ok(new { key, uri, token = _jwtService.GenerateToken(user) });
        }

        [HttpPost("enable")]
        [Authorize(Policy = "PlatformAdmin")]
        [EnableRateLimiting(RateLimitPolicies.Auth)]
        public async Task<IActionResult> Enable([FromBody] CodeDto body)
        {
            var user = await CurrentUserAsync();
            if (user == null) return Unauthorized();
            if (user.TwoFactorEnabled) return BadRequest("already-enabled");
            if (!await _twoFactor.VerifyCodeAsync(user, body.Code, allowRecoveryCode: false)) return BadRequest("wrong-code");

            await _userManager.SetTwoFactorEnabledAsync(user, true);
            var codes = await _twoFactor.NewRecoveryCodesAsync(user);
            // Other open sessions must log in again with the code
            await _userManager.UpdateSecurityStampAsync(user);
            return Ok(new { recoveryCodes = codes, token = _jwtService.GenerateToken(user) });
        }

        [HttpPost("recovery-codes")]
        [Authorize(Policy = "PlatformAdmin")]
        [EnableRateLimiting(RateLimitPolicies.Auth)]
        public async Task<IActionResult> NewRecoveryCodes([FromBody] CodeDto body)
        {
            var user = await CurrentUserAsync();
            if (user == null) return Unauthorized();
            if (!user.TwoFactorEnabled) return BadRequest("not-enabled");
            if (!await _twoFactor.VerifyCodeAsync(user, body.Code, allowRecoveryCode: false)) return BadRequest("wrong-code");
            return Ok(new { recoveryCodes = await _twoFactor.NewRecoveryCodesAsync(user) });
        }

        [HttpPost("disable")]
        [Authorize(Policy = "PlatformAdmin")]
        [EnableRateLimiting(RateLimitPolicies.Auth)]
        public async Task<IActionResult> Disable([FromBody] DisableDto body)
        {
            var user = await CurrentUserAsync();
            if (user == null) return Unauthorized();
            if (!user.TwoFactorEnabled) return BadRequest("not-enabled");
            if (!await _userManager.CheckPasswordAsync(user, body.Password ?? "")) return BadRequest("wrong-password");
            if (!await _twoFactor.VerifyCodeAsync(user, body.Code)) return BadRequest("wrong-code");

            await _twoFactor.DisableAsync(user);
            return Ok(new { token = _jwtService.GenerateToken(user) });
        }

        private async Task<BaseIdentityUser?> CurrentUserAsync()
        {
            var id = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            return id == null ? null : await _userManager.FindByIdAsync(id);
        }
    }
}
