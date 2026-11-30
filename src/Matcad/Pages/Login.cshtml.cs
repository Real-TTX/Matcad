using System.Globalization;
using Matcad.Auth;
using Matcad.Services;
using MatPlatform;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matcad.Pages;

/// <summary>
/// The sign-in. Without MATIDENTITY_AUTHORITY: the local form, as always. With it a visit goes straight on to MatIdentity; the local form stays
/// reachable with <c>?local=1</c> (the way in for the admin when MatIdentity is down - Matcad is often the proxy in front of MatIdentity itself),
/// <c>?signedOut=1</c> stops the automatic sign-in, <c>?ssoError=1</c> says that MatIdentity failed, and when MatIdentity cannot be reached at all
/// the page falls back to the local form (the configuration request gives up after 10 seconds, see Program.cs). <c>?link=1</c>: MatIdentity signed
/// in a person whose name matches an account that is not linked yet; a successful sign-in of exactly that account links it
/// (<see cref="MatIdentityPendingLink"/>, <see cref="AuthService.LinkExternal"/>), another account links nothing, Cancel deletes the pending link.
/// The local form is throttled per account and client (<see cref="LoginAttemptTracker"/>; a held-back attempt answers 429). A successful sign-in marks
/// the browser as a known device of the account (<see cref="KnownDevices"/>), so whoever trips the account's limit does not lock its owner out.
/// </summary>
public class LoginModel : PageModel
{
    /// <summary>The scope of the sign-in throttle and of the known-device cookie for Matcad's own sign-in.</summary>
    private const string Scope = "admin";

    private readonly AuthService _auth;
    private readonly LoginAttemptTracker _attempts;
    private readonly KnownDevices _devices;
    private readonly MatPlatformSettings _platform;
    private readonly ILogger<LoginModel> _log;

    public LoginModel(AuthService auth, LoginAttemptTracker attempts, KnownDevices devices, MatPlatformSettings platform, ILogger<LoginModel> log)
    {
        _auth = auth;
        _attempts = attempts;
        _devices = devices;
        _platform = platform;
        _log = log;
    }

    /// <summary>Username or e-mail address.</summary>
    [BindProperty] public string Username { get; set; } = "";
    [BindProperty] public string Password { get; set; } = "";
    [BindProperty(SupportsGet = true)] public string? ReturnUrl { get; set; }
    public string? Error { get; private set; }

    /// <summary>The attempt was held back by the throttle (the answer is 429): the page says to wait, not that the password was wrong.</summary>
    public bool Throttled { get; private set; }

    /// <summary><c>?local=1</c>: the local form even with MatIdentity.</summary>
    public bool Local { get; private set; }

    /// <summary><c>?signedOut=1</c>: back from the sign-out at MatIdentity, no automatic sign-in.</summary>
    public bool SignedOut { get; private set; }

    /// <summary><c>?ssoError=1</c> (or MatIdentity cannot be reached): the sign-in at MatIdentity failed.</summary>
    public bool SsoError { get; private set; }

    /// <summary><c>?denied=1</c>: MatIdentity signed the person in, but Matcad refused the account (several matches, linked to another person).</summary>
    public bool Denied { get; private set; }

    /// <summary>The pending link to an account, when MatIdentity sent the person here to prove it (<c>?link=1</c>).</summary>
    public MatIdentityPendingLink? PendingLink { get; private set; }

    /// <summary><c>?link=1</c> without a pending link: it expired (10 minutes) or was cancelled.</summary>
    public bool LinkExpired { get; private set; }

    public bool IdentityEnabled => _platform.IdentityEnabled;

    /// <summary>The address that starts the sign-in at MatIdentity again.</summary>
    public string IdentitySignInUrl => string.IsNullOrWhiteSpace(ReturnUrl) ? "/Login" : "/Login?returnUrl=" + Uri.EscapeDataString(ReturnUrl);

    /// <summary>The local form with the same return address.</summary>
    public string LocalSignInUrl => string.IsNullOrWhiteSpace(ReturnUrl) ? "/Login?local=1" : "/Login?local=1&returnUrl=" + Uri.EscapeDataString(ReturnUrl);

    public bool ShowLocalForm => !IdentityEnabled || Local;

    public async Task<IActionResult> OnGetAsync()
    {
        Prepare();

        // Auto login: straight on to MatIdentity, no local form in the way.
        if (IdentityEnabled && !Local && !SignedOut && !SsoError)
        {
            try
            {
                await HttpContext.ChallengeAsync(MatIdentitySignIn.Scheme, new AuthenticationProperties { RedirectUri = ResolveReturnUrl() });
                return new EmptyResult();
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or TaskCanceledException)
            {
                // MatIdentity cannot be reached (its configuration cannot be read): the local form is the way in.
                _log.LogWarning(ex, "MatIdentity is not reachable, showing the local sign-in");
                Local = true;
                SsoError = true;
            }
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        // A posted form is the local sign-in; on an error it shows the form again.
        Local = true;
        Prepare();

        // A login longer than any account can have is cut before it is counted (the throttle keeps nothing unbounded).
        var login = Username ?? "";
        if (login.Length > LoginAttemptTracker.MaxLoginLength) login = login[..LoginAttemptTracker.MaxLoginLength];

        // The attempt is booked before the password is checked: parallel guesses cannot all slip through. A browser that signed in to this
        // account before is not held back by the account-wide counter (someone else may be tripping it on purpose).
        var knownDevice = _devices.AccountOf(HttpContext, Scope) is { } deviceAccount
                          && (await _auth.FindByLogin(login))?.Id.ToString(CultureInfo.InvariantCulture) == deviceAccount;
        if (_attempts.Begin(Scope, login, HttpContext.ClientIp(), knownDevice) is not { } attempt)
        {
            Error = "Too many failed attempts. Please wait a few minutes and try again.";
            Throttled = true;
            Response.StatusCode = StatusCodes.Status429TooManyRequests;
            return Page();
        }

        var user = await _auth.ValidateCredentials(login, Password ?? "");
        if (user == null)
        {
            Error = "Incorrect username or password.";
            return Page();
        }
        _attempts.Succeeded(attempt);
        _devices.Remember(HttpContext, Scope, user.Id.ToString(CultureInfo.InvariantCulture), "/");

        // A pending link of MatIdentity is only ever for the account that matched; it is deleted either way.
        string? idToken = null, externalSessionId = null;
        if (MatIdentityPendingLink.TakeFor(HttpContext, user.Id.ToString(CultureInfo.InvariantCulture)) is { } pending)
        {
            var (linked, error) = await _auth.LinkExternal(user.Id,
                new ExternalIdentity(pending.Subject, pending.Email, pending.Name, pending.PreferredUserName, pending.Role));
            if (linked != null)
            {
                user = linked;
                idToken = pending.IdToken;
                externalSessionId = pending.SessionId;
            }
            else
            {
                _log.LogWarning("User {UserId} signed in, but was not linked with MatIdentity: {Error}", user.Id, error);
            }
        }

        var session = await _auth.CreateSession(user, idToken, externalSessionId);
        SessionCookie.Append(HttpContext, session);
        return Redirect(ResolveReturnUrl());
    }

    /// <summary>Cancel on <c>?link=1</c>: the account is not linked, the pending link is deleted.</summary>
    public IActionResult OnPostCancelLink()
    {
        MatIdentityPendingLink.Clear(HttpContext);
        return Redirect(LocalSignInUrl);
    }

    private void Prepare()
    {
        Local = Local || Flag("local");
        SignedOut = Flag("signedOut");
        SsoError = Flag("ssoError");
        Denied = Flag("denied");
        PendingLink = MatIdentityPendingLink.Peek(HttpContext);
        LinkExpired = PendingLink is null && Flag("link");
        if (PendingLink != null && string.IsNullOrEmpty(Username))
            Username = PendingLink.Email ?? PendingLink.PreferredUserName ?? "";
    }

    /// <summary>A flag in the query: <c>1</c> or <c>true</c>.</summary>
    private bool Flag(string name) => Request.Query[name].ToString() is "1" or "true" or "True";

    /// <summary>Only local addresses, to avoid an open redirect via ?returnUrl=.</summary>
    private string ResolveReturnUrl() =>
        !string.IsNullOrEmpty(ReturnUrl) && Url.IsLocalUrl(ReturnUrl) ? ReturnUrl : "/";
}
