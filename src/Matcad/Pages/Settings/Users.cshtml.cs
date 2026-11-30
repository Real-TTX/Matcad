using Matcad.Auth;
using Matcad.Controls;
using Matcad.Data;
using Matcad.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matcad.Pages.Settings;

/// <summary>The accounts that can sign in to Matcad, as a list with search, filter and sort (LIST-03); a user is edited on <c>/Settings/User</c>.</summary>
public class UsersModel : PageModel
{
    private readonly AuthService _auth;
    public UsersModel(AuthService auth) => _auth = auth;

    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    /// <summary>Filter: Admin or User.</summary>
    [BindProperty(SupportsGet = true)] public string? Role { get; set; }
    /// <summary>Filter: how the account signs in (local, matidentity).</summary>
    [BindProperty(SupportsGet = true)] public string? Source { get; set; }
    [BindProperty(SupportsGet = true)] public string? Sort { get; set; }
    [BindProperty(SupportsGet = true)] public string? Dir { get; set; }

    public ToolbarModel Toolbar { get; private set; } = null!;
    public IReadOnlyList<User> Items { get; private set; } = [];

    /// <summary>How many administrators there are: the last one cannot be demoted or deleted.</summary>
    public int Admins { get; private set; }

    /// <summary>The account of whoever looks at the list.</summary>
    public long? Me => User.GetUserId();

    /// <summary>How an account signs in: with its password, through MatIdentity, or both (a local account that was linked).</summary>
    public static (bool Local, bool MatIdentity) SignInOf(User u) => (!string.IsNullOrEmpty(u.PasswordHash), !string.IsNullOrEmpty(u.ExternalSubject));

    public async Task OnGetAsync()
    {
        var all = await _auth.ListUsers();
        Admins = all.Count(u => u.Role == UserRole.Admin);
        var items = all.AsEnumerable();

        if (!string.IsNullOrWhiteSpace(Q))
            items = items.Where(u => u.Username.Contains(Q.Trim(), StringComparison.OrdinalIgnoreCase)
                                     || (u.Email?.Contains(Q.Trim(), StringComparison.OrdinalIgnoreCase) ?? false));
        if (Enum.TryParse<UserRole>(Role, ignoreCase: true, out var role))
            items = items.Where(u => u.Role == role);
        if (Source == "local") items = items.Where(u => SignInOf(u).Local);
        else if (Source == "matidentity") items = items.Where(u => SignInOf(u).MatIdentity);

        var sort = Sort == "created" ? "created" : "name";
        var descending = string.Equals(Dir, "desc", StringComparison.OrdinalIgnoreCase);
        items = sort == "created"
            ? (descending ? items.OrderByDescending(u => u.CreateDate) : items.OrderBy(u => u.CreateDate))
            : (descending ? items.OrderByDescending(u => u.Username, StringComparer.OrdinalIgnoreCase) : items.OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase));
        Items = items.ToList();

        Toolbar = new ToolbarModel
        {
            Id = "users",
            Action = "/Settings/Users",
            Label = "Users",
            Search = Q,
            SearchPlaceholder = "Search users",
            SearchField = true,
            Noun = "users",
            Total = all.Count,
            Matching = Items.Count,
            Filters =
            [
                new FilterField("role", "Role", [new("Admin", "Admin"), new("User", "User")], Role),
                new FilterField("source", "Sign-in", [new("local", "With a password"), new("matidentity", "Through MatIdentity")], Source),
            ],
            SortOptions = [new("name", "User name"), new("created", "Created")],
            DefaultSort = "name",
            Sort = sort,
            Descending = descending,
        };
    }
}
