using Imperial2030.Server.Configuration;
using Imperial2030.Server.Data;
using Imperial2030.Server.Models;
using Imperial2030.Server.Services;
using Imperial2030.Shared.Auth;
using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;

namespace Imperial2030.Server.Controllers;

[Route("api/[controller]")]
[ApiController]
// Covers login (password guessing), register (account-creation spam) and guest-login (unbounded token
// minting) in one place. Account lockout alone only protects a single known account; this caps the whole
// auth surface per caller. See RateLimitPolicies.
[EnableRateLimiting(RateLimitPolicies.Auth)]
public class AuthController : ControllerBase
{
    private const int MaxGeneratedUserNameAttempts = 100;
    private const string DefaultGoogleUserNamePrefix = "Player";
    private const int MaxResetAccountsPerEmail = 5;
    private const string PublicBaseUrlConfigKey = "PublicBaseUrl";

    private readonly UserManager<ApplicationUser> _userManager;
    private readonly SignInManager<ApplicationUser> _signInManager;
    private readonly JwtOptions _jwtOptions;
    private readonly ApplicationDbContext _context;
    private readonly IGoogleTokenValidator _googleTokenValidator;
    private readonly INotificationService _notificationService;
    private readonly IConfiguration? _configuration;
    private readonly GameSnapshotCache? _snapshotCache;
    private readonly RankingsService? _rankingsService;

    // Takes the JwtOptions singleton resolved and validated at startup rather than re-reading
    // configuration here. This class previously carried its own copy of the signing-key fallback, plus
    // its own issuer/audience/expiry literals — so a key configured for validation in Program.cs but not
    // here (or vice versa) produced tokens that the server itself would reject.
    public AuthController(
        UserManager<ApplicationUser> userManager,
        SignInManager<ApplicationUser> signInManager,
        JwtOptions jwtOptions,
        ApplicationDbContext context,
        IGoogleTokenValidator googleTokenValidator,
        INotificationService? notificationService = null,
        IConfiguration? configuration = null,
        GameSnapshotCache? snapshotCache = null,
        RankingsService? rankingsService = null)
    {
        _userManager = userManager;
        _signInManager = signInManager;
        _jwtOptions = jwtOptions;
        _context = context;
        _googleTokenValidator = googleTokenValidator;
        _notificationService = notificationService ?? new NoOpNotificationService();
        _configuration = configuration;
        _snapshotCache = snapshotCache;
        _rankingsService = rankingsService;
    }

    [HttpGet("providers")]
    [AllowAnonymous]
    public ActionResult<AuthProvidersDto> GetProviders()
    {
        return Ok(new AuthProvidersDto
        {
            GoogleClientId = _googleTokenValidator.ClientId
        });
    }

    [HttpPost("register")]
    public async Task<IActionResult> Register([FromBody] RegisterRequest request)
    {
        var user = new ApplicationUser { UserName = request.UserName, Email = request.Email };
        var result = await _userManager.CreateAsync(user, request.Password);

        if (result.Succeeded)
        {
            return Ok(new LoginResult { Successful = true });
        }

        return BadRequest(new LoginResult { Successful = false, Error = string.Join(", ", result.Errors.Select(e => e.Description)) });
    }

    [HttpPost("login")]
    public async Task<IActionResult> Login([FromBody] LoginRequest request)
    {
        // lockoutOnFailure: true is the whole point — it was previously false, which registered Identity's
        // lockout machinery without ever engaging it, leaving password guessing unbounded. A successful
        // sign-in resets the counter automatically, so ordinary mistyping never accumulates towards a lock.
        var result = await _signInManager.PasswordSignInAsync(
            request.UserName, request.Password, isPersistent: false, lockoutOnFailure: true);

        if (result.Succeeded)
        {
            var user = await _userManager.FindByNameAsync(request.UserName);
            if (user == null) return Unauthorized();

            var token = GenerateJwtToken(user);
            return Ok(new LoginResult { Successful = true, Token = token });
        }

        if (result.IsLockedOut)
        {
            // Naming the lockout is a deliberate trade-off. It confirms the account exists, but
            // registration already rejects a taken username by name, so this discloses nothing new — and
            // a locked-out user who is only told "invalid login" will keep retrying and keep the lock
            // alive. Every other failure (wrong password, unknown user) stays on the single generic
            // message below so login itself never becomes an enumeration oracle.
            return BadRequest(new LoginResult
            {
                Successful = false,
                Error = $"This account is temporarily locked after {AuthSecurity.MaxFailedAccessAttempts} " +
                        $"failed sign-in attempts. Try again in {AuthSecurity.LockoutDuration.TotalMinutes:0} minutes."
            });
        }

        return BadRequest(new LoginResult { Successful = false, Error = "Invalid login attempt." });
    }

    [HttpPost("google-login")]
    [AllowAnonymous]
    public async Task<IActionResult> GoogleLogin([FromBody] GoogleLoginRequest request, CancellationToken cancellationToken = default)
    {
        if (!_googleTokenValidator.IsConfigured)
        {
            return BadRequest(new LoginResult { Successful = false, Error = "Google sign-in is not configured on this server." });
        }

        var payload = await _googleTokenValidator.ValidateAsync(request.IdToken, cancellationToken);
        if (payload == null)
        {
            return BadRequest(new LoginResult { Successful = false, Error = "Invalid or unverified Google sign-in token." });
        }

        var user = await _userManager.FindByLoginAsync(GameConstants.GoogleLoginProvider, payload.Subject);
        if (user == null)
        {
            // Do not silently merge into an unlinked password account by email: Register does not verify
            // emails, so an unverified account could have been pre-registered by someone else. Existing
            // users can sign in with their password and explicitly link Google on the Account page.
            var existingByEmail = await _userManager.FindByEmailAsync(payload.Email);
            if (existingByEmail != null)
            {
                return BadRequest(new LoginResult
                {
                    Successful = false,
                    Error = "An account with this email already exists. Sign in with your username and password, then link Google from your Account page."
                });
            }

            var generatedUserName = await GenerateUniqueUserNameAsync(payload);
            user = new ApplicationUser
            {
                UserName = generatedUserName,
                Email = payload.Email,
                EmailConfirmed = true
            };

            var createResult = await _userManager.CreateAsync(user);
            if (!createResult.Succeeded)
            {
                return BadRequest(new LoginResult
                {
                    Successful = false,
                    Error = string.Join(", ", createResult.Errors.Select(e => e.Description))
                });
            }

            var addLoginResult = await _userManager.AddLoginAsync(
                user,
                new UserLoginInfo(GameConstants.GoogleLoginProvider, payload.Subject, GameConstants.GoogleLoginProvider));
            if (!addLoginResult.Succeeded)
            {
                await _userManager.DeleteAsync(user);
                return BadRequest(new LoginResult
                {
                    Successful = false,
                    Error = string.Join(", ", addLoginResult.Errors.Select(e => e.Description))
                });
            }
        }

        if (await _userManager.IsLockedOutAsync(user))
        {
            return BadRequest(new LoginResult
            {
                Successful = false,
                Error = $"This account is temporarily locked. Try again in {AuthSecurity.LockoutDuration.TotalMinutes:0} minutes."
            });
        }

        return Ok(new LoginResult { Successful = true, Token = GenerateJwtToken(user) });
    }

    [HttpPost("forgot-password")]
    [AllowAnonymous]
    public async Task<ActionResult<AccountActionResult>> ForgotPassword(
        [FromBody] ForgotPasswordRequest request,
        CancellationToken cancellationToken = default)
    {
        var email = request.Email?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(email))
        {
            var normalizedEmail = _userManager.NormalizeEmail(email);
            // Query by NormalizedEmail rather than FindByEmailAsync so legacy duplicate emails never throw.
            var matchingUsers = await _userManager.Users
                .Where(u => u.NormalizedEmail == normalizedEmail)
                .OrderBy(u => u.Id)
                .Take(MaxResetAccountsPerEmail)
                .ToListAsync(cancellationToken);

            if (matchingUsers.Count > 0)
            {
                var baseUrl = ResolvePublicBaseUrl();
                foreach (var user in matchingUsers)
                {
                    if (string.IsNullOrWhiteSpace(user.Email)) continue;
                    var rawToken = await _userManager.GeneratePasswordResetTokenAsync(user);
                    var encodedToken = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(rawToken));
                    var resetUrl = $"{baseUrl}/reset-password?userId={Uri.EscapeDataString(user.Id)}&token={Uri.EscapeDataString(encodedToken)}";
                    await _notificationService.SendPasswordResetEmailAsync(user.Email, user.UserName ?? string.Empty, resetUrl);
                }
            }
        }

        // Always return generic success to avoid disclosing whether an email address is registered.
        return Ok(new AccountActionResult { Successful = true });
    }

    [HttpPost("reset-password")]
    [AllowAnonymous]
    public async Task<ActionResult<AccountActionResult>> ResetPassword([FromBody] ResetPasswordRequest request)
    {
        var user = await _userManager.FindByIdAsync(request.UserId);
        if (user == null)
        {
            return BadRequest(new AccountActionResult
            {
                Successful = false,
                Error = "Invalid or expired password reset link."
            });
        }

        string rawToken;
        try
        {
            rawToken = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(request.Token));
        }
        catch (FormatException)
        {
            return BadRequest(new AccountActionResult
            {
                Successful = false,
                Error = "Invalid or expired password reset link."
            });
        }

        var resetResult = await _userManager.ResetPasswordAsync(user, rawToken, request.NewPassword);
        if (!resetResult.Succeeded)
        {
            return BadRequest(new AccountActionResult
            {
                Successful = false,
                Error = string.Join(", ", resetResult.Errors.Select(e => e.Description))
            });
        }

        // Clear any active lockout so a locked-out user who reset their password can sign in right away.
        await _userManager.SetLockoutEndDateAsync(user, null);
        await _userManager.ResetAccessFailedCountAsync(user);

        return Ok(new AccountActionResult { Successful = true });
    }

    /// <summary>
    /// Confirms the caller's token is still ACCEPTED, not merely unexpired.
    ///
    /// The client can only check `exp` itself — it cannot verify a signature — so after the signing key
    /// is rotated a stale token leaves a user permanently half-logged-in: the header greets them by name
    /// while the server treats them as anonymous. Normal browsing never reveals it, because the lobby
    /// list is [AllowAnonymous] and answers 200 with the caller silently unauthenticated, which shows up
    /// only indirectly as their own games offering "Watch" instead of "Resume" and "My Games Only"
    /// coming back empty. This endpoint is deliberately [Authorize] so that a token the server no longer
    /// honours produces a 401, which CustomAuthorizationMessageHandler turns into a clean sign-out.
    /// </summary>
    [HttpGet("me")]
    [Authorize]
    public IActionResult Me()
    {
        return Ok(new CurrentUserDto
        {
            UserId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty,
            UserName = User.Identity?.Name ?? string.Empty,
            IsGuest = User.IsInRole(GameConstants.GuestRole)
        });
    }

    [HttpGet("account")]
    [Authorize(Policy = GameConstants.NotGuestPolicy)]
    public async Task<ActionResult<AccountInfoDto>> GetAccount()
    {
        var user = await FindCurrentUserAsync();
        if (user == null) return Unauthorized();

        var logins = await _userManager.GetLoginsAsync(user);
        return Ok(new AccountInfoDto
        {
            UserId = user.Id,
            UserName = user.UserName ?? string.Empty,
            Email = user.Email ?? string.Empty,
            HasPassword = await _userManager.HasPasswordAsync(user),
            HasGoogleLinked = logins.Any(l => l.LoginProvider == GameConstants.GoogleLoginProvider),
            GoogleLoginEnabled = _googleTokenValidator.IsConfigured
        });
    }

    [HttpPut("account/username")]
    [Authorize(Policy = GameConstants.NotGuestPolicy)]
    public async Task<ActionResult<UpdateUserNameResult>> UpdateUserName(
        [FromBody] UpdateUserNameRequest request,
        CancellationToken cancellationToken = default)
    {
        var user = await FindCurrentUserAsync();
        if (user == null) return Unauthorized();

        var trimmed = request.UserName?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > GameConstants.MaxUserNameLength)
        {
            return BadRequest(new UpdateUserNameResult
            {
                Successful = false,
                Error = $"Username must be between 1 and {GameConstants.MaxUserNameLength} characters."
            });
        }

        var oldUserName = user.UserName ?? string.Empty;
        if (string.Equals(oldUserName, trimmed, StringComparison.Ordinal))
        {
            return Ok(new UpdateUserNameResult
            {
                Successful = true,
                UserName = user.UserName,
                Token = GenerateJwtToken(user)
            });
        }

        var updateResult = await _userManager.SetUserNameAsync(user, trimmed);
        if (!updateResult.Succeeded)
        {
            return BadRequest(new UpdateUserNameResult
            {
                Successful = false,
                Error = string.Join(", ", updateResult.Errors.Select(e => e.Description))
            });
        }

        // Keep WinnerName on finished games this user won in sync with their new display name
        // without altering historical GameAction audit logs.
        if (!string.IsNullOrEmpty(oldUserName))
        {
            var wonGames = await _context.Games
                .Where(g => g.Status == GameStatus.Finished
                            && g.WinnerName == oldUserName
                            && g.Players.Any(p => !p.IsBot && p.UserId == user.Id))
                .ToListAsync(cancellationToken);

            if (wonGames.Count > 0)
            {
                foreach (var game in wonGames)
                {
                    game.WinnerName = trimmed;
                }
                await _context.SaveChangesAsync(cancellationToken);
            }
        }

        if (_snapshotCache != null)
        {
            var activeGameIds = await _context.Players.AsNoTracking()
                .Where(p => !p.IsBot && p.UserId == user.Id && p.Game!.Status != GameStatus.Finished)
                .Select(p => p.GameId)
                .Distinct()
                .ToListAsync(cancellationToken);

            foreach (var gameId in activeGameIds)
            {
                _snapshotCache.Invalidate(gameId);
            }
        }

        if (_rankingsService != null)
        {
            await _rankingsService.UpdatePlayerDisplayNameAsync(_context, user.Id, trimmed, cancellationToken);
        }

        return Ok(new UpdateUserNameResult
        {
            Successful = true,
            UserName = user.UserName,
            Token = GenerateJwtToken(user)
        });
    }

    [HttpPut("account/password")]
    [Authorize(Policy = GameConstants.NotGuestPolicy)]
    public async Task<ActionResult<AccountActionResult>> ChangePassword([FromBody] ChangePasswordRequest request)
    {
        var user = await FindCurrentUserAsync();
        if (user == null) return Unauthorized();

        bool hasPassword = await _userManager.HasPasswordAsync(user);
        IdentityResult result;
        if (hasPassword)
        {
            if (string.IsNullOrEmpty(request.CurrentPassword))
            {
                return BadRequest(new AccountActionResult
                {
                    Successful = false,
                    Error = "Current password is required."
                });
            }
            result = await _userManager.ChangePasswordAsync(user, request.CurrentPassword, request.NewPassword);
        }
        else
        {
            result = await _userManager.AddPasswordAsync(user, request.NewPassword);
        }

        if (!result.Succeeded)
        {
            return BadRequest(new AccountActionResult
            {
                Successful = false,
                Error = string.Join(", ", result.Errors.Select(e => e.Description))
            });
        }

        return Ok(new AccountActionResult { Successful = true });
    }

    [HttpPost("account/link-google")]
    [Authorize(Policy = GameConstants.NotGuestPolicy)]
    public async Task<ActionResult<AccountActionResult>> LinkGoogle(
        [FromBody] GoogleLoginRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!_googleTokenValidator.IsConfigured)
        {
            return BadRequest(new AccountActionResult { Successful = false, Error = "Google sign-in is not configured on this server." });
        }

        var user = await FindCurrentUserAsync();
        if (user == null) return Unauthorized();

        var payload = await _googleTokenValidator.ValidateAsync(request.IdToken, cancellationToken);
        if (payload == null)
        {
            return BadRequest(new AccountActionResult { Successful = false, Error = "Invalid or unverified Google sign-in token." });
        }

        var existingOwner = await _userManager.FindByLoginAsync(GameConstants.GoogleLoginProvider, payload.Subject);
        if (existingOwner != null)
        {
            if (existingOwner.Id == user.Id)
            {
                return Ok(new AccountActionResult { Successful = true });
            }

            return BadRequest(new AccountActionResult
            {
                Successful = false,
                Error = "This Google account is already linked to another user."
            });
        }

        var addResult = await _userManager.AddLoginAsync(
            user,
            new UserLoginInfo(GameConstants.GoogleLoginProvider, payload.Subject, GameConstants.GoogleLoginProvider));
        if (!addResult.Succeeded)
        {
            return BadRequest(new AccountActionResult
            {
                Successful = false,
                Error = string.Join(", ", addResult.Errors.Select(e => e.Description))
            });
        }

        if (!user.EmailConfirmed && string.Equals(user.Email, payload.Email, StringComparison.OrdinalIgnoreCase))
        {
            user.EmailConfirmed = true;
            await _userManager.UpdateAsync(user);
        }

        return Ok(new AccountActionResult { Successful = true });
    }

    [HttpDelete("account/link-google")]
    [Authorize(Policy = GameConstants.NotGuestPolicy)]
    public async Task<ActionResult<AccountActionResult>> UnlinkGoogle()
    {
        var user = await FindCurrentUserAsync();
        if (user == null) return Unauthorized();

        if (!await _userManager.HasPasswordAsync(user))
        {
            return BadRequest(new AccountActionResult
            {
                Successful = false,
                Error = "Set a password before unlinking Google so you don't lose access to your account."
            });
        }

        var logins = await _userManager.GetLoginsAsync(user);
        var googleLogin = logins.FirstOrDefault(l => l.LoginProvider == GameConstants.GoogleLoginProvider);
        if (googleLogin == null)
        {
            return Ok(new AccountActionResult { Successful = true });
        }

        var removeResult = await _userManager.RemoveLoginAsync(user, googleLogin.LoginProvider, googleLogin.ProviderKey);
        if (!removeResult.Succeeded)
        {
            return BadRequest(new AccountActionResult
            {
                Successful = false,
                Error = string.Join(", ", removeResult.Errors.Select(e => e.Description))
            });
        }

        return Ok(new AccountActionResult { Successful = true });
    }

    [HttpPost("guest-login")]
    public IActionResult GuestLogin()
    {
        var guestId = Guid.NewGuid().ToString();
        var guestName = "Guest_" + guestId.Substring(0, 6);

        // The Guest role is what lets Program.cs's OnTokenValidated skip its user-store existence check
        // for this token: a guest is a throwaway identity with no ApplicationUser row to find. It is also
        // what GamesController's write endpoints refuse. Same constant on both sides, deliberately.
        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, guestId),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            new Claim(ClaimTypes.NameIdentifier, guestId),
            new Claim(ClaimTypes.Name, guestName),
            new Claim(ClaimTypes.Role, GameConstants.GuestRole)
        };

        return Ok(new LoginResult { Successful = true, Token = WriteToken(claims) });
    }

    private async Task<ApplicationUser?> FindCurrentUserAsync()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        return string.IsNullOrEmpty(userId) ? null : await _userManager.FindByIdAsync(userId);
    }

    private string ResolvePublicBaseUrl()
    {
        var configured = _configuration?[PublicBaseUrlConfigKey]?.Trim().TrimEnd('/');
        if (!string.IsNullOrEmpty(configured))
        {
            return configured;
        }

        var forwardedProto = Request.Headers["X-Forwarded-Proto"].FirstOrDefault();
        var scheme = string.Equals(forwardedProto, "https", StringComparison.OrdinalIgnoreCase)
            ? "https"
            : Request.Scheme;
        return $"{scheme}://{Request.Host}".TrimEnd('/');
    }

    private async Task<string> GenerateUniqueUserNameAsync(GoogleTokenPayload payload)
    {
        var allowed = _userManager.Options.User.AllowedUserNameCharacters;
        string rawSource = !string.IsNullOrWhiteSpace(payload.Name)
            ? payload.Name
            : payload.Email.Split('@')[0];

        var sb = new StringBuilder(rawSource.Length);
        foreach (char ch in rawSource)
        {
            if (string.IsNullOrEmpty(allowed) || allowed.Contains(ch))
            {
                sb.Append(ch);
            }
            else if (ch == ' ' && (string.IsNullOrEmpty(allowed) || allowed.Contains('_')))
            {
                sb.Append('_');
            }
        }

        var baseName = sb.ToString().Trim('_');
        if (string.IsNullOrEmpty(baseName))
        {
            baseName = DefaultGoogleUserNamePrefix;
        }
        if (baseName.Length > GameConstants.MaxUserNameLength)
        {
            baseName = baseName[..GameConstants.MaxUserNameLength];
        }

        if (await _userManager.FindByNameAsync(baseName) == null)
        {
            return baseName;
        }

        for (int suffix = 2; suffix < MaxGeneratedUserNameAttempts + 2; suffix++)
        {
            var suffixStr = suffix.ToString();
            int maxBaseLen = Math.Max(1, GameConstants.MaxUserNameLength - suffixStr.Length);
            var candidate = (baseName.Length > maxBaseLen ? baseName[..maxBaseLen] : baseName) + suffixStr;
            if (await _userManager.FindByNameAsync(candidate) == null)
            {
                return candidate;
            }
        }

        return $"{DefaultGoogleUserNamePrefix}_{Guid.NewGuid().ToString("N")[..8]}";
    }

    private string GenerateJwtToken(ApplicationUser user)
    {
        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, user.Id),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            new Claim(ClaimTypes.NameIdentifier, user.Id),
            new Claim(ClaimTypes.Name, user.UserName ?? "")
        };

        return WriteToken(claims);
    }

    // Single place where a token is actually signed. Guest and registered tokens differ only in their
    // claims; every other parameter comes from the startup-validated JwtOptions singleton, so neither
    // path can drift from what Program.cs validates against. UtcNow (not Now) because the expiry is
    // serialized as a Unix timestamp — .NET converts a Local kind correctly, but stating UTC removes the
    // question entirely.
    private string WriteToken(IEnumerable<Claim> claims)
    {
        var credentials = new SigningCredentials(_jwtOptions.SigningKey, SecurityAlgorithms.HmacSha256);

        var token = new JwtSecurityToken(
            issuer: JwtOptions.Issuer,
            audience: JwtOptions.Audience,
            claims: claims,
            expires: DateTime.UtcNow.Add(JwtOptions.TokenLifetime),
            signingCredentials: credentials
        );

        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
