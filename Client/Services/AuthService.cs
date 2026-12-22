using Imperial2030.Shared.Auth;
using Microsoft.Extensions.Localization;
using System.Net.Http.Json;

namespace Imperial2030.Client.Services;

public class AuthService
{
    private readonly HttpClient _httpClient;
    private readonly CustomAuthenticationStateProvider _authStateProvider;
    private readonly IStringLocalizer<SharedResource> _localizer;

    public AuthService(HttpClient httpClient, CustomAuthenticationStateProvider authStateProvider,
        IStringLocalizer<SharedResource> localizer)
    {
        _httpClient = httpClient;
        _authStateProvider = authStateProvider;
        _localizer = localizer;
    }

    /// <summary>
    /// Shown when the server's response body could not be deserialized into a LoginResult, so there
    /// is no server-supplied error text to display instead.
    /// </summary>
    private string ParseFailureMessage => _localizer["Auth_ParseResponseFailed"];

    public async Task<LoginResult> Login(LoginRequest loginRequest)
    {
        var response = await _httpClient.PostAsJsonAsync("api/auth/login", loginRequest);
        var result = await response.Content.ReadFromJsonAsync<LoginResult>();

        if (result != null && result.Successful)
        {
            await _authStateProvider.MarkUserAsAuthenticated(result.Token!);
        }

        return result ?? new LoginResult { Successful = false, Error = ParseFailureMessage };
    }

    public async Task<LoginResult> Register(RegisterRequest registerRequest)
    {
        var response = await _httpClient.PostAsJsonAsync("api/auth/register", registerRequest);
        return await response.Content.ReadFromJsonAsync<LoginResult>() ?? new LoginResult { Successful = false, Error = ParseFailureMessage };
    }

    public async Task<LoginResult> LoginAsGuest()
    {
        var response = await _httpClient.PostAsync("api/auth/guest-login", null);
        var result = await response.Content.ReadFromJsonAsync<LoginResult>();

        if (result != null && result.Successful)
        {
            await _authStateProvider.MarkUserAsAuthenticated(result.Token!);
        }

        return result ?? new LoginResult { Successful = false, Error = ParseFailureMessage };
    }

    public async Task Logout()
    {
        await _authStateProvider.MarkUserAsLoggedOut();
    }

    public async Task<AuthProvidersDto> GetAuthProvidersAsync()
    {
        try
        {
            return await _httpClient.GetFromJsonAsync<AuthProvidersDto>("api/auth/providers")
                ?? new AuthProvidersDto();
        }
        catch
        {
            return new AuthProvidersDto();
        }
    }

    public async Task<LoginResult> LoginWithGoogleAsync(string idToken)
    {
        var response = await _httpClient.PostAsJsonAsync("api/auth/google-login", new GoogleLoginRequest { IdToken = idToken });
        var result = await TryReadJsonAsync<LoginResult>(response);

        if (result != null && result.Successful && !string.IsNullOrEmpty(result.Token))
        {
            await _authStateProvider.MarkUserAsAuthenticated(result.Token);
        }

        return result ?? new LoginResult { Successful = false, Error = ParseFailureMessage };
    }

    public async Task<AccountInfoDto?> GetAccountInfoAsync()
    {
        var response = await _httpClient.GetAsync("api/auth/account");
        if (!response.IsSuccessStatusCode) return null;
        return await TryReadJsonAsync<AccountInfoDto>(response);
    }

    public async Task<UpdateUserNameResult> UpdateUserNameAsync(string newUserName)
    {
        var response = await _httpClient.PutAsJsonAsync(
            "api/auth/account/username",
            new UpdateUserNameRequest { UserName = newUserName });
        var result = await TryReadJsonAsync<UpdateUserNameResult>(response);

        if (result != null && result.Successful && !string.IsNullOrEmpty(result.Token))
        {
            await _authStateProvider.MarkUserAsAuthenticated(result.Token);
        }

        return result ?? new UpdateUserNameResult { Successful = false, Error = ParseFailureMessage };
    }

    public async Task<AccountActionResult> ChangePasswordAsync(ChangePasswordRequest request)
    {
        var response = await _httpClient.PutAsJsonAsync("api/auth/account/password", request);
        var result = await TryReadJsonAsync<AccountActionResult>(response);
        return result ?? new AccountActionResult { Successful = false, Error = ParseFailureMessage };
    }

    public async Task<AccountActionResult> LinkGoogleAsync(string idToken)
    {
        var response = await _httpClient.PostAsJsonAsync(
            "api/auth/account/link-google",
            new GoogleLoginRequest { IdToken = idToken });
        var result = await TryReadJsonAsync<AccountActionResult>(response);
        return result ?? new AccountActionResult { Successful = false, Error = ParseFailureMessage };
    }

    public async Task<AccountActionResult> UnlinkGoogleAsync()
    {
        var response = await _httpClient.DeleteAsync("api/auth/account/link-google");
        var result = await TryReadJsonAsync<AccountActionResult>(response);
        return result ?? new AccountActionResult { Successful = false, Error = ParseFailureMessage };
    }

    public async Task<AccountActionResult> ForgotPasswordAsync(string email)
    {
        var response = await _httpClient.PostAsJsonAsync(
            "api/auth/forgot-password",
            new ForgotPasswordRequest { Email = email });
        var result = await TryReadJsonAsync<AccountActionResult>(response);
        return result ?? new AccountActionResult { Successful = false, Error = ParseFailureMessage };
    }

    public async Task<AccountActionResult> ResetPasswordAsync(ResetPasswordRequest request)
    {
        var response = await _httpClient.PostAsJsonAsync("api/auth/reset-password", request);
        var result = await TryReadJsonAsync<AccountActionResult>(response);
        return result ?? new AccountActionResult { Successful = false, Error = ParseFailureMessage };
    }

    private static async Task<T?> TryReadJsonAsync<T>(HttpResponseMessage response)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>();
        }
        catch
        {
            return default;
        }
    }
}
