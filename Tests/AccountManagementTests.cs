using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Imperial2030.Server.Data;
using Imperial2030.Server.Models;
using Imperial2030.Server.Services;
using Imperial2030.Shared.Auth;
using Imperial2030.Shared.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Imperial2030.Tests;

public class AccountManagementTests
{
    private sealed class FakeGoogleTokenValidator : IGoogleTokenValidator
    {
        public string? ClientId { get; set; } = "test-google-client-id.apps.googleusercontent.com";
        public bool IsConfigured => !string.IsNullOrEmpty(ClientId);
        public Dictionary<string, GoogleTokenPayload> ValidTokens { get; } = new(StringComparer.Ordinal);

        public Task<GoogleTokenPayload?> ValidateAsync(string idToken, CancellationToken cancellationToken = default)
        {
            if (!IsConfigured || string.IsNullOrEmpty(idToken))
                return Task.FromResult<GoogleTokenPayload?>(null);

            return Task.FromResult(ValidTokens.TryGetValue(idToken, out var payload) ? payload : null);
        }
    }

    private sealed class SpyNotificationService : INotificationService
    {
        public List<(string ToEmail, string UserName, string ResetUrl)> SentPasswordResets { get; } = new();

        public Task NotifyGameStartedAsync(Game game) => Task.CompletedTask;
        public Task NotifyGameFinishedAsync(Game game, string summary) => Task.CompletedTask;

        public Task SendPasswordResetEmailAsync(string toEmail, string userName, string resetUrl)
        {
            SentPasswordResets.Add((toEmail, userName, resetUrl));
            return Task.CompletedTask;
        }
    }

    private sealed class AccountTestFactory : RealAuthWebApplicationFactory<Program>
    {
        public const string ConfiguredPublicBaseUrl = "https://imperial.example.test";

        public FakeGoogleTokenValidator GoogleValidator { get; } = new();
        public SpyNotificationService Notifications { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("RateLimiting:AuthPermitLimit", "1000");
            builder.UseSetting("PublicBaseUrl", ConfiguredPublicBaseUrl);

            builder.ConfigureServices(services =>
            {
                var existingGoogle = services.Where(d => d.ServiceType == typeof(IGoogleTokenValidator)).ToList();
                foreach (var d in existingGoogle) services.Remove(d);
                services.AddSingleton<IGoogleTokenValidator>(GoogleValidator);

                var existingNotify = services.Where(d => d.ServiceType == typeof(INotificationService)).ToList();
                foreach (var d in existingNotify) services.Remove(d);
                services.AddSingleton<INotificationService>(Notifications);
            });
        }
    }

    private static async Task<string> RegisterAndLoginAsync(HttpClient client, string userName, string email, string password)
    {
        var reg = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest
        {
            UserName = userName,
            Email = email,
            Password = password,
            ConfirmPassword = password
        });
        Assert.Equal(HttpStatusCode.OK, reg.StatusCode);

        var login = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest
        {
            UserName = userName,
            Password = password
        });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginResult = await login.Content.ReadFromJsonAsync<LoginResult>();
        Assert.NotNull(loginResult);
        Assert.True(loginResult!.Successful);
        Assert.False(string.IsNullOrEmpty(loginResult.Token));
        return loginResult.Token!;
    }

    [Fact]
    public async Task GetProviders_ReturnsConfiguredGoogleClientId()
    {
        using var factory = new AccountTestFactory();
        using var client = factory.CreateClient();

        var providers = await client.GetFromJsonAsync<AuthProvidersDto>("/api/auth/providers");
        Assert.NotNull(providers);
        Assert.Equal(factory.GoogleValidator.ClientId, providers!.GoogleClientId);
    }

    [Fact]
    public async Task GetAccount_ReturnsEmailAndUsername_AndBlocksGuests()
    {
        using var factory = new AccountTestFactory();
        using var client = factory.CreateClient();

        // Guest token is forbidden from /api/auth/account.
        var guestResp = await client.PostAsync("/api/auth/guest-login", null);
        var guestLogin = await guestResp.Content.ReadFromJsonAsync<LoginResult>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", guestLogin!.Token);
        var guestAccountResp = await client.GetAsync("/api/auth/account");
        Assert.Equal(HttpStatusCode.Forbidden, guestAccountResp.StatusCode);

        // Registered user gets full account details.
        var token = await RegisterAndLoginAsync(client, "Alice", "alice@example.com", "Pass1234!");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var account = await client.GetFromJsonAsync<AccountInfoDto>("/api/auth/account");
        Assert.NotNull(account);
        Assert.Equal("Alice", account!.UserName);
        Assert.Equal("alice@example.com", account.Email);
        Assert.True(account.HasPassword);
        Assert.False(account.HasGoogleLinked);
        Assert.True(account.GoogleLoginEnabled);
    }

    [Fact]
    public async Task UpdateUserName_UpdatesIdentityReissuesJwtUpdatesWinnerNameAndRejectsDuplicates()
    {
        using var factory = new AccountTestFactory();
        using var client = factory.CreateClient();

        var aliceToken = await RegisterAndLoginAsync(client, "AliceOld", "alice@example.com", "Pass1234!");
        await RegisterAndLoginAsync(client, "BobTaken", "bob@example.com", "Pass1234!");

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", aliceToken);
        var accountBefore = await client.GetFromJsonAsync<AccountInfoDto>("/api/auth/account");
        Assert.NotNull(accountBefore);

        // Seed a finished game won by AliceOld.
        Guid finishedGameId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var game = new Game
            {
                Id = finishedGameId,
                Name = "Finished Match",
                Status = GameStatus.Finished,
                WinnerName = "AliceOld",
                FinishedAt = DateTime.UtcNow
            };
            db.Games.Add(game);
            db.Players.Add(new Player
            {
                Id = Guid.NewGuid(),
                GameId = finishedGameId,
                UserId = accountBefore!.UserId,
                IsHost = true,
                IsBot = false,
                Cash = 20
            });
            await db.SaveChangesAsync();
        }

        // Duplicate username rejected.
        var dupResp = await client.PutAsJsonAsync("/api/auth/account/username", new UpdateUserNameRequest { UserName = "BobTaken" });
        Assert.Equal(HttpStatusCode.BadRequest, dupResp.StatusCode);

        // Rename to AliceNew succeeds and returns a fresh JWT with ClaimTypes.Name == "AliceNew".
        var okResp = await client.PutAsJsonAsync("/api/auth/account/username", new UpdateUserNameRequest { UserName = "AliceNew" });
        Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
        var renameResult = await okResp.Content.ReadFromJsonAsync<UpdateUserNameResult>();
        Assert.NotNull(renameResult);
        Assert.True(renameResult!.Successful);
        Assert.Equal("AliceNew", renameResult.UserName);
        Assert.False(string.IsNullOrEmpty(renameResult.Token));

        var parsedJwt = new JwtSecurityTokenHandler().ReadJwtToken(renameResult.Token);
        Assert.Equal("AliceNew", parsedJwt.Claims.First(c => c.Type == ClaimTypes.Name).Value);

        // New token works on /api/auth/me and /api/auth/account, and WinnerName on finished game was updated.
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", renameResult.Token);
        var me = await client.GetFromJsonAsync<CurrentUserDto>("/api/auth/me");
        Assert.Equal("AliceNew", me!.UserName);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var game = await db.Games.FindAsync(finishedGameId);
            Assert.Equal("AliceNew", game!.WinnerName);
        }

        // Can sign in with the new username.
        var relogin = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest
        {
            UserName = "AliceNew",
            Password = "Pass1234!"
        });
        Assert.Equal(HttpStatusCode.OK, relogin.StatusCode);
    }

    [Fact]
    public async Task ChangePassword_ChangesLocalPassword_AndRejectsWrongCurrentPassword()
    {
        using var factory = new AccountTestFactory();
        using var client = factory.CreateClient();

        var token = await RegisterAndLoginAsync(client, "Charlie", "charlie@example.com", "OldPass1!");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // Wrong current password fails.
        var badResp = await client.PutAsJsonAsync("/api/auth/account/password", new ChangePasswordRequest
        {
            CurrentPassword = "WrongPassword1!",
            NewPassword = "NewPass2!",
            ConfirmNewPassword = "NewPass2!"
        });
        Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);

        // Valid password change succeeds.
        var okResp = await client.PutAsJsonAsync("/api/auth/account/password", new ChangePasswordRequest
        {
            CurrentPassword = "OldPass1!",
            NewPassword = "NewPass2!",
            ConfirmNewPassword = "NewPass2!"
        });
        Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);

        // Old password no longer works; new password works.
        client.DefaultRequestHeaders.Authorization = null;
        var oldLogin = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest { UserName = "Charlie", Password = "OldPass1!" });
        Assert.Equal(HttpStatusCode.BadRequest, oldLogin.StatusCode);

        var newLogin = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest { UserName = "Charlie", Password = "NewPass2!" });
        Assert.Equal(HttpStatusCode.OK, newLogin.StatusCode);
    }

    [Fact]
    public async Task GoogleLogin_CreatesUser_AllowsSettingPasswordAndUnlinking_AndBlocksUnlinkedEmailCollision()
    {
        using var factory = new AccountTestFactory();
        factory.GoogleValidator.ValidTokens["tok-google-new"] = new GoogleTokenPayload(
            Subject: "google-sub-100",
            Email: "dana.google@example.com",
            EmailVerified: true,
            Name: "Dana Imperial");
        factory.GoogleValidator.ValidTokens["tok-google-collision"] = new GoogleTokenPayload(
            Subject: "google-sub-200",
            Email: "existing@example.com",
            EmailVerified: true,
            Name: "Existing User");

        using var client = factory.CreateClient();

        // Invalid token rejected.
        var invalidResp = await client.PostAsJsonAsync("/api/auth/google-login", new GoogleLoginRequest { IdToken = "invalid" });
        Assert.Equal(HttpStatusCode.BadRequest, invalidResp.StatusCode);

        // Pre-existing unlinked local user email is NOT silently merged (prevents pre-hijacking).
        await RegisterAndLoginAsync(client, "ExistingLocal", "existing@example.com", "LocalPass1!");
        var collisionResp = await client.PostAsJsonAsync("/api/auth/google-login", new GoogleLoginRequest { IdToken = "tok-google-collision" });
        Assert.Equal(HttpStatusCode.BadRequest, collisionResp.StatusCode);

        // Brand-new Google user is auto-created with HasPassword=false, HasGoogleLinked=true.
        var googleResp = await client.PostAsJsonAsync("/api/auth/google-login", new GoogleLoginRequest { IdToken = "tok-google-new" });
        Assert.Equal(HttpStatusCode.OK, googleResp.StatusCode);
        var googleLogin = await googleResp.Content.ReadFromJsonAsync<LoginResult>();
        Assert.NotNull(googleLogin);
        Assert.True(googleLogin!.Successful);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", googleLogin.Token);
        var account = await client.GetFromJsonAsync<AccountInfoDto>("/api/auth/account");
        Assert.NotNull(account);
        Assert.Equal("Dana_Imperial", account!.UserName);
        Assert.Equal("dana.google@example.com", account.Email);
        Assert.False(account.HasPassword);
        Assert.True(account.HasGoogleLinked);

        // Returning Google login resolves the exact same account.
        var secondResp = await client.PostAsJsonAsync("/api/auth/google-login", new GoogleLoginRequest { IdToken = "tok-google-new" });
        Assert.Equal(HttpStatusCode.OK, secondResp.StatusCode);

        // Cannot unlink Google before setting a local password.
        var blockedUnlink = await client.DeleteAsync("/api/auth/account/link-google");
        Assert.Equal(HttpStatusCode.BadRequest, blockedUnlink.StatusCode);

        // Set initial password without CurrentPassword.
        var setPwd = await client.PutAsJsonAsync("/api/auth/account/password", new ChangePasswordRequest
        {
            NewPassword = "SetFirstPass1!",
            ConfirmNewPassword = "SetFirstPass1!"
        });
        Assert.Equal(HttpStatusCode.OK, setPwd.StatusCode);

        // Now unlinking Google succeeds, and local password login works.
        var unlinkOk = await client.DeleteAsync("/api/auth/account/link-google");
        Assert.Equal(HttpStatusCode.OK, unlinkOk.StatusCode);

        var afterUnlink = await client.GetFromJsonAsync<AccountInfoDto>("/api/auth/account");
        Assert.True(afterUnlink!.HasPassword);
        Assert.False(afterUnlink.HasGoogleLinked);
    }

    [Fact]
    public async Task LinkGoogle_LinksSignedInLocalUser_RejectsDuplicateOwner_AndEnablesGoogleLogin()
    {
        using var factory = new AccountTestFactory();
        factory.GoogleValidator.ValidTokens["tok-eve"] = new GoogleTokenPayload(
            Subject: "google-sub-eve",
            Email: "eve@example.com",
            EmailVerified: true,
            Name: "Eve");

        using var client = factory.CreateClient();

        var eveToken = await RegisterAndLoginAsync(client, "EveLocal", "eve@example.com", "EvePass1!");
        var otherToken = await RegisterAndLoginAsync(client, "FrankLocal", "frank@example.com", "FrankPass1!");

        // Eve links her Google account.
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", eveToken);
        var linkResp = await client.PostAsJsonAsync("/api/auth/account/link-google", new GoogleLoginRequest { IdToken = "tok-eve" });
        Assert.Equal(HttpStatusCode.OK, linkResp.StatusCode);

        // Frank cannot link Eve's Google account.
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", otherToken);
        var dupLinkResp = await client.PostAsJsonAsync("/api/auth/account/link-google", new GoogleLoginRequest { IdToken = "tok-eve" });
        Assert.Equal(HttpStatusCode.BadRequest, dupLinkResp.StatusCode);

        // Eve can now sign in via Google and gets her EveLocal account.
        client.DefaultRequestHeaders.Authorization = null;
        var googleLoginResp = await client.PostAsJsonAsync("/api/auth/google-login", new GoogleLoginRequest { IdToken = "tok-eve" });
        Assert.Equal(HttpStatusCode.OK, googleLoginResp.StatusCode);
        var login = await googleLoginResp.Content.ReadFromJsonAsync<LoginResult>();
        var parsedJwt = new JwtSecurityTokenHandler().ReadJwtToken(login!.Token);
        Assert.Equal("EveLocal", parsedJwt.Claims.First(c => c.Type == ClaimTypes.Name).Value);
    }

    [Fact]
    public async Task ForgotAndResetPassword_SendsCanonicalLink_ResetsPasswordOnce_ClearsLockout_AndDoesNotEnumerate()
    {
        using var factory = new AccountTestFactory();
        using var client = factory.CreateClient();

        await RegisterAndLoginAsync(client, "Grace", "grace@example.com", "InitialPass1!");

        // Unknown email still returns generic 200 OK without sending any email.
        var unknownResp = await client.PostAsJsonAsync("/api/auth/forgot-password", new ForgotPasswordRequest { Email = "nobody@example.com" });
        Assert.Equal(HttpStatusCode.OK, unknownResp.StatusCode);
        Assert.Empty(factory.Notifications.SentPasswordResets);

        // Lock Grace out via failed login attempts to verify reset also clears lockout.
        for (int i = 0; i < Imperial2030.Server.Configuration.AuthSecurity.MaxFailedAccessAttempts; i++)
        {
            await client.PostAsJsonAsync("/api/auth/login", new LoginRequest { UserName = "Grace", Password = "WrongPassword!" });
        }
        var lockedResp = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest { UserName = "Grace", Password = "InitialPass1!" });
        Assert.Equal(HttpStatusCode.BadRequest, lockedResp.StatusCode);

        // Request password reset for Grace's email.
        var forgotResp = await client.PostAsJsonAsync("/api/auth/forgot-password", new ForgotPasswordRequest { Email = "GRACE@example.com" });
        Assert.Equal(HttpStatusCode.OK, forgotResp.StatusCode);

        var sent = Assert.Single(factory.Notifications.SentPasswordResets);
        Assert.Equal("grace@example.com", sent.ToEmail);
        Assert.Equal("Grace", sent.UserName);
        Assert.StartsWith($"{AccountTestFactory.ConfiguredPublicBaseUrl}/reset-password?", sent.ResetUrl);

        var uri = new Uri(sent.ResetUrl);
        var query = QueryHelpers.ParseQuery(uri.Query);
        var userId = query["userId"].ToString();
        var token = query["token"].ToString();
        Assert.False(string.IsNullOrEmpty(userId));
        Assert.False(string.IsNullOrEmpty(token));

        // Tampered token rejected.
        var badReset = await client.PostAsJsonAsync("/api/auth/reset-password", new ResetPasswordRequest
        {
            UserId = userId,
            Token = "not-a-valid-token",
            NewPassword = "RecoveredPass2!",
            ConfirmNewPassword = "RecoveredPass2!"
        });
        Assert.Equal(HttpStatusCode.BadRequest, badReset.StatusCode);

        // Valid token resets password and clears lockout.
        var okReset = await client.PostAsJsonAsync("/api/auth/reset-password", new ResetPasswordRequest
        {
            UserId = userId,
            Token = token,
            NewPassword = "RecoveredPass2!",
            ConfirmNewPassword = "RecoveredPass2!"
        });
        Assert.Equal(HttpStatusCode.OK, okReset.StatusCode);

        // Reusing the same reset token must fail (single-use).
        var reuseReset = await client.PostAsJsonAsync("/api/auth/reset-password", new ResetPasswordRequest
        {
            UserId = userId,
            Token = token,
            NewPassword = "AnotherPass3!",
            ConfirmNewPassword = "AnotherPass3!"
        });
        Assert.Equal(HttpStatusCode.BadRequest, reuseReset.StatusCode);

        // Old password fails; new password signs in immediately (lockout cleared).
        var oldLogin = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest { UserName = "Grace", Password = "InitialPass1!" });
        Assert.Equal(HttpStatusCode.BadRequest, oldLogin.StatusCode);

        var newLogin = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest { UserName = "Grace", Password = "RecoveredPass2!" });
        Assert.Equal(HttpStatusCode.OK, newLogin.StatusCode);
    }
}
