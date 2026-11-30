using Matcad.Auth;
using Matcad.Data;
using Matcad.Services;
using MatPlatform;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matcad.Pages.Account;

/// <summary>The signed-in user's own account: username, e-mail address and password, and the ways the account signs in
/// (its own password, MatIdentity). An account that MatIdentity created has no password of its own and cannot set one here.</summary>
public class ProfileModel : PageModel
{
    private readonly AuthService _auth;
    private readonly MatPlatformSettings _platform;
    public ProfileModel(AuthService auth, MatPlatformSettings platform)
    {
        _auth = auth;
        _platform = platform;
    }

    [BindProperty] public string Username { get; set; } = "";
    [BindProperty] public string? Email { get; set; }
    [BindProperty] public string? CurrentPassword { get; set; }
    [BindProperty] public string? NewPassword { get; set; }
    [BindProperty] public string? ConfirmPassword { get; set; }

    public bool MustChange => User.MustChangePassword();

    /// <summary>The account has a password of its own (one that MatIdentity created has none).</summary>
    public bool HasPassword { get; private set; }

    /// <summary>The account is connected with a person of MatIdentity (its <c>sub</c>).</summary>
    public bool IdentityLinked { get; private set; }

    /// <summary>Matcad signs in through MatIdentity (<c>MATIDENTITY_AUTHORITY</c>).</summary>
    public bool IdentityEnabled => _platform.IdentityEnabled;

    public UserRole Role { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        var user = await CurrentUser();
        if (user == null) return RedirectToPage("/Login");
        Describe(user);
        Username = user.Username;
        Email = user.Email;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var user = await CurrentUser();
        if (user == null) return RedirectToPage("/Login");
        Describe(user);

        var username = (Username ?? "").Trim();
        var email = AuthService.NormalizeEmail(Email);
        var changePassword = !string.IsNullOrEmpty(NewPassword);

        // Whoever has to pick a new password has just signed in with the old one; everyone else proves it.
        if (MustChange && !changePassword)
            return Fail(nameof(NewPassword), "Please choose a new password to go on.");
        if (changePassword && AuthService.ValidatePasswordChange(user, requireCurrent: !MustChange, CurrentPassword, NewPassword, ConfirmPassword) is { } passwordError)
            return Fail(PasswordField(passwordError), passwordError);
        if (await _auth.ValidateIdentity(username, email, user.Id) is { } identityError)
            return Fail(identityError.StartsWith("Please enter a valid e-mail", StringComparison.Ordinal) ? nameof(Email) : nameof(Username), identityError);

        user.Username = username;
        user.Email = email;
        await _auth.UpdateUser(user, changePassword ? NewPassword : null, mustChangePassword: false, user.Id, keepSession: Request.GetSessionToken());

        TempData["Flash"] = "Account saved.";
        // The session cookie stays; its claims are rebuilt on the next request (a cleared must-change flag lets the user on).
        return RedirectToPage("/Index");
    }

    /// <summary>The field an error of <see cref="AuthService.ValidatePasswordChange"/> is about: it checks the current password first, then the new one, then the repeat.</summary>
    private string PasswordField(string error) =>
        !MustChange && error == CurrentPasswordWrong ? nameof(CurrentPassword)
        : error == AuthService.ValidatePassword(NewPassword) ? nameof(NewPassword)
        : nameof(ConfirmPassword);

    /// <summary>The message of <see cref="AuthService.ValidatePasswordChange"/> for a wrong current password.</summary>
    private const string CurrentPasswordWrong = "The current password is not correct.";

    /// <summary>The form again, with what was typed (passwords are never sent back) and the error at its field.</summary>
    private PageResult Fail(string field, string message)
    {
        // Only the error of this page: the binder's own "field is required" of an empty text is no error here.
        ModelState.Clear();
        ModelState.AddModelError(field, message);
        return Page();
    }

    private void Describe(User user)
    {
        HasPassword = !string.IsNullOrEmpty(user.PasswordHash);
        IdentityLinked = !string.IsNullOrEmpty(user.ExternalSubject);
        Role = user.Role;
    }

    private Task<User?> CurrentUser() =>
        User.GetUserId() is { } id ? _auth.GetUser(id) : Task.FromResult<User?>(null);
}
