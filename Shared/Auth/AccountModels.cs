using System.ComponentModel.DataAnnotations;
using Imperial2030.Shared.Constants;

namespace Imperial2030.Shared.Auth;

public class AccountInfoDto
{
    public string UserId { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public bool HasPassword { get; set; }
    public bool HasGoogleLinked { get; set; }
    public bool GoogleLoginEnabled { get; set; }
}

public class UpdateUserNameRequest
{
    [Required]
    [StringLength(GameConstants.MaxUserNameLength, MinimumLength = 1)]
    public string UserName { get; set; } = string.Empty;
}

public class UpdateUserNameResult
{
    public bool Successful { get; set; }
    public string? Error { get; set; }
    public string? UserName { get; set; }
    public string? Token { get; set; }
}

public class ChangePasswordRequest
{
    public string? CurrentPassword { get; set; }

    [Required]
    public string NewPassword { get; set; } = string.Empty;

    [Required]
    [Compare(nameof(NewPassword), ErrorMessage = "Passwords do not match")]
    public string ConfirmNewPassword { get; set; } = string.Empty;
}

public class AccountActionResult
{
    public bool Successful { get; set; }
    public string? Error { get; set; }
}

public class AuthProvidersDto
{
    public string? GoogleClientId { get; set; }
}

public class GoogleLoginRequest
{
    [Required]
    public string IdToken { get; set; } = string.Empty;
}

public class ForgotPasswordRequest
{
    [Required]
    [EmailAddress]
    public string Email { get; set; } = string.Empty;
}

public class ResetPasswordRequest
{
    [Required]
    public string UserId { get; set; } = string.Empty;

    [Required]
    public string Token { get; set; } = string.Empty;

    [Required]
    public string NewPassword { get; set; } = string.Empty;

    [Required]
    [Compare(nameof(NewPassword), ErrorMessage = "Passwords do not match")]
    public string ConfirmNewPassword { get; set; } = string.Empty;
}
