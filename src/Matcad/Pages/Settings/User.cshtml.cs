using Matcad.Auth;
using Matcad.Data;
using Matcad.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matcad.Pages.Settings;

public class UserModel : PageModel
{
    private readonly AuthService _auth;
    public UserModel(AuthService auth) => _auth = auth;

    [BindProperty(SupportsGet = true)] public long? Id { get; set; }
    [BindProperty] public string Username { get; set; } = "";
    [BindProperty] public string? Email { get; set; }
    [BindProperty] public string? Password { get; set; }
    [BindProperty] public UserRole Role { get; set; } = UserRole.User;
    /// <summary>An administrator chooses the password, so the user picks their own at the first sign-in.</summary>
    [BindProperty] public bool MustChangePassword { get; set; } = true;

    public bool IsNew => Id is null or 0;

    /// <summary>The name of the page: the user as saved, not what a refused form had in its field.</summary>
    public string Heading { get; private set; } = "New user";

    /// <summary>The account is the only administrator (stored): it cannot be demoted or deleted.</summary>
    public bool LastAdmin { get; private set; }

    /// <summary>The account signs in through MatIdentity only (no password of its own yet).</summary>
    public bool WithoutPassword { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        if (!IsNew)
        {
            var u = await _auth.GetUser(Id!.Value);
            if (u == null) return Gone();
            Username = u.Username;
            Email = u.Email;
            Role = u.Role;
            MustChangePassword = u.MustChangePassword;
            await DescribeAsync(u);
        }
        return Page();
    }

    private async Task DescribeAsync(User? stored)
    {
        if (stored != null) Heading = stored.Username;
        LastAdmin = stored is { Role: UserRole.Admin } && await IsLastAdmin();
        WithoutPassword = stored != null && string.IsNullOrEmpty(stored.PasswordHash);
    }

    public async Task<IActionResult> OnPostAsync()
    {
        // The binder's notes are not ours (a non-nullable string counts as required): the checks below decide, each at its field.
        ModelState.Clear();
        Username = (Username ?? "").Trim();
        var email = AuthService.NormalizeEmail(Email);
        var user = IsNew ? null : await _auth.GetUser(Id!.Value);
        if (!IsNew && user == null) return Gone();

        if ((!string.IsNullOrEmpty(Password) || IsNew) && AuthService.ValidatePassword(Password) is { } passwordError)
            ModelState.AddModelError(nameof(Password), passwordError);
        if (await _auth.ValidateIdentity(Username, email, user?.Id) is { } identityError)
            ModelState.AddModelError(IdentityField(identityError), identityError);
        // Keep at least one admin.
        if (user is { Role: UserRole.Admin } && Role != UserRole.Admin && await IsLastAdmin())
            ModelState.AddModelError(nameof(Role), "The last admin cannot be demoted.");
        if (ModelState.ErrorCount > 0)
        {
            await DescribeAsync(user);
            return Page();
        }

        if (user == null)
        {
            await _auth.CreateUser(Username, email, Password!, Role, User.GetUserId(), MustChangePassword);
        }
        else
        {
            user.Username = Username;
            user.Email = email;
            user.Role = Role;
            await _auth.UpdateUser(user, Password, MustChangePassword, User.GetUserId(),
                keepSession: user.Id == User.GetUserId() ? Request.GetSessionToken() : null);
        }

        TempData["Flash"] = $"User {Username} saved.";
        return RedirectToPage("Users");
    }

    /// <summary>The field an error of <see cref="AuthService.ValidateIdentity"/> belongs to: the e-mail address when only its form is wrong, else the name.</summary>
    private static string IdentityField(string error) =>
        error.StartsWith("Please enter a valid e-mail", StringComparison.Ordinal) ? nameof(Email) : nameof(Username);

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (Id is > 0)
        {
            var u = await _auth.GetUser(Id.Value);
            if (u == null) return Gone();
            if (u.Role == UserRole.Admin && await IsLastAdmin())
            {
                TempData["FlashError"] = "The last admin cannot be deleted.";
                return RedirectToPage("User", new { id = Id });
            }
            await _auth.DeleteUser(Id.Value);
            TempData["Flash"] = $"User {u.Username} deleted.";
        }
        return RedirectToPage("Users");
    }

    private IActionResult Gone()
    {
        TempData["FlashError"] = "This user no longer exists.";
        return RedirectToPage("Users");
    }

    private async Task<bool> IsLastAdmin() => await _auth.CountAdmins() <= 1;
}
