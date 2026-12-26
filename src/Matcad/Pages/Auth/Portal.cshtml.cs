using Matcad.Auth;
using Matcad.Config;
using Matcad.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matcad.Pages.Auth;

/// <summary>
/// The Matcad login portal for forward-auth. It is scoped to one authentication
/// (?auth=&lt;id&gt;): it validates against that authentication's own user list
/// and renders its branding. On success it issues the per-authentication forward
/// cookie and redirects back to the originally requested URL. Sign-out deletes
/// that cookie again (with the Domain and Path it was issued with).
/// Throttled like the Matcad sign-in (<see cref="LoginAttemptTracker"/>, 429 when held back);
/// a browser that signed in here before is a known device (<see cref="KnownDevices"/>).
/// </summary>
public class PortalModel : PageModel
{
    // Verified when the user does not exist, so the response time does not reveal which users exist.
    private static readonly Lazy<string> TimingEqualizerHash = new(() => BCrypt.Net.BCrypt.HashPassword("matcad-timing-equalizer"));

    private readonly ConfigStore _store;
    private readonly ForwardAuthTokens _tokens;
    private readonly LoginAttemptTracker _attempts;
    private readonly KnownDevices _devices;
    public PortalModel(ConfigStore store, ForwardAuthTokens tokens, LoginAttemptTracker attempts, KnownDevices devices)
    { _store = store; _tokens = tokens; _attempts = attempts; _devices = devices; }

    [BindProperty] public string Username { get; set; } = "";
    [BindProperty] public string Password { get; set; } = "";
    [BindProperty(SupportsGet = true)] public long Auth { get; set; }
    [BindProperty(SupportsGet = true)] public string? Rd { get; set; }

    public AuthenticationConfig? AuthConfig { get; private set; }
    public string? Error { get; private set; }

    /// <summary>The user this browser is signed in as for the authentication (its cookie is valid); null when it is not. The page then offers the sign-out.</summary>
    public string? SignedInAs { get; private set; }

    /// <summary>What the visitor signs in to: the title of the authentication, else the host they asked for - of the address they go back to, when it
    /// is one the portal would send them to, else the one they are on. Null when there is neither (the portal opened on Matcad's own address).</summary>
    public string? Heading
    {
        get
        {
            if (AuthConfig == null) return null;
            if (!string.IsNullOrWhiteSpace(AuthConfig.BrandTitle)) return AuthConfig.BrandTitle.Trim();
            var (baseDomain, currentHost) = Hosts();
            if (Uri.TryCreate(SafeRedirect(Rd, baseDomain, currentHost), UriKind.Absolute, out var asked) && asked.Scheme is "http" or "https") return asked.Host;
            var portalHost = Uri.TryCreate(_store.Settings.EffectivePortalUrl(), UriKind.Absolute, out var portal) ? portal.Host : null;
            var onMatcad = new[] { _store.Settings.MatcadHost?.Trim(), portalHost }.Contains(currentHost, StringComparer.OrdinalIgnoreCase);
            return !onMatcad && RouteEditor.IsHostName(currentHost) ? currentHost : null;
        }
    }

    /// <summary>The scope of the throttle and of the known-device cookie: one per authentication.</summary>
    private string Scope => $"portal{Auth}";

    private AuthenticationConfig? Load() =>
        _store.Authentications.FirstOrDefault(a => a.Id == Auth && a.Type == AuthType.Matcad);

    public void OnGet()
    {
        AuthConfig = Load();
        if (AuthConfig != null && Request.Cookies.TryGetValue(ForwardAuthTokens.CookieName(AuthConfig.Id), out var token) && !string.IsNullOrEmpty(token))
            SignedInAs = _tokens.Validate(token, AuthConfig.Id)?.Username;
    }

    public IActionResult OnPost()
    {
        AuthConfig = Load();
        if (AuthConfig == null) return Page(); // the page says that the link is no longer valid

        // Cut before it is counted: a login longer than any user name is not kept in full by the throttle.
        var username = Username ?? "";
        if (username.Length > LoginAttemptTracker.MaxLoginLength) username = username[..LoginAttemptTracker.MaxLoginLength];
        username = username.Trim();
        var knownDevice = _devices.AccountOf(HttpContext, Scope) == LoginAttemptTracker.Normalize(username);
        if (_attempts.Begin(Scope, username, HttpContext.ClientIp(), knownDevice) is not { } attempt)
        {
            Error = "Too many failed attempts. Please wait a few minutes and try again.";
            Response.StatusCode = StatusCodes.Status429TooManyRequests;
            return Page();
        }

        var user = AuthConfig.Users.FirstOrDefault(u => u.Username.Equals(username, StringComparison.OrdinalIgnoreCase));
        var valid = PasswordHashing.Verify(Password ?? "", user?.PasswordHash ?? TimingEqualizerHash.Value);
        if (user == null || !valid)
        {
            Error = "Incorrect username or password.";
            return Page();
        }
        _attempts.Succeeded(attempt);
        // On the protected host only the login pages (/auth/) see it, never the site behind.
        _devices.Remember(HttpContext, Scope, LoginAttemptTracker.Normalize(user.Username), "/auth/");

        var (baseDomain, currentHost) = Hosts();
        Response.Cookies.Append(ForwardAuthTokens.CookieName(AuthConfig.Id),
            _tokens.Issue(AuthConfig.Id, user.Username, user.PasswordHash), new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = Request.IsHttpsClient(),
                Expires = DateTimeOffset.UtcNow.Add(ForwardAuthTokens.Lifetime),
                Path = "/",
                Domain = CookieDomain(currentHost, baseDomain)
            });

        return Redirect(SafeRedirect(Rd, baseDomain, currentHost));
    }

    /// <summary>
    /// Signs out of the authentication: the forward-auth cookie is deleted with the Domain and Path it was issued with. The base domain may have
    /// changed since, so the host-only cookie is deleted as well. Then the portal again (it shows the sign-in).
    /// </summary>
    public IActionResult OnPostSignOut()
    {
        var (baseDomain, currentHost) = Hosts();
        var name = ForwardAuthTokens.CookieName(Auth);
        var domain = CookieDomain(currentHost, baseDomain);
        // Host-only first: deleting it would also drop an earlier deletion of the same name and path from the answer, whatever its domain.
        foreach (var d in domain == null ? new string?[] { null } : [null, domain])
            Response.Cookies.Delete(name, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = Request.IsHttpsClient(),
                Path = "/",
                Domain = d
            });
        return Redirect(PortalUrl(Auth));
    }

    /// <summary>The address of the portal of an authentication (relative: it is served on the host the visitor is on).</summary>
    public static string PortalUrl(long authId) => $"/auth/portal?auth={authId}";

    /// <summary>The configured base domain and the public host the browser used (Caddy forwards it); host only, no port.</summary>
    private (string? BaseDomain, string CurrentHost) Hosts() =>
        (_store.Settings.BaseDomain?.Trim(),
         (Request.Headers["X-Forwarded-Host"].FirstOrDefault() ?? Request.Host.Value ?? "").Split(',')[0].Split(':')[0].Trim());

    /// <summary>Scope the forward-auth cookie so the browser sends it back on the
    /// protected host. Use the configured base domain only when the current host is
    /// actually within it (enables one sign-in across its subdomains); otherwise a
    /// host-only cookie (Domain=null), which always works - critical when protected
    /// hosts live on domains other than the base domain.</summary>
    public static string? CookieDomain(string? currentHost, string? baseDomain)
    {
        if (string.IsNullOrEmpty(baseDomain) || string.IsNullOrEmpty(currentHost)) return null;
        return IsWithin(currentHost, baseDomain) ? baseDomain : null;
    }

    /// <summary>Avoid open redirects: allow the same host the user is on (covers the
    /// single-host / no-base-domain case), any host within the configured base
    /// domain, or a path on this site. Everything else falls back to "/".</summary>
    public static string SafeRedirect(string? rd, string? baseDomain, string? currentHost)
    {
        // Browsers drop tabs and line breaks inside a URL, so "/<tab>/host" would become "//host": no control characters at all.
        if (string.IsNullOrWhiteSpace(rd) || rd.Any(char.IsControl)) return "/";
        // "//host" and "/\host" are addresses on another site, not paths.
        if (rd[0] == '/') return rd.Length > 1 && rd[1] is '/' or '\\' ? "/" : rd;

        if (!Uri.TryCreate(rd, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return "/";
        var host = uri.Host;
        var sameHost = !string.IsNullOrEmpty(currentHost) && host.Equals(currentHost, StringComparison.OrdinalIgnoreCase);
        var insideBaseDomain = !string.IsNullOrEmpty(baseDomain) && IsWithin(host, baseDomain);
        // What is sent is the address that was checked, in its canonical form, not the raw text.
        return sameHost || insideBaseDomain ? uri.AbsoluteUri : "/";
    }

    private static bool IsWithin(string host, string domain) =>
        host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
}
