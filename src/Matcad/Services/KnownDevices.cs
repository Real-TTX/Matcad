using System.Security.Cryptography;
using Matcad.Auth;
using Microsoft.AspNetCore.DataProtection;

namespace Matcad.Services;

/// <summary>
/// The known-device cookie (OWASP "device cookies"): after a successful sign-in the browser gets a protected cookie that names the account,
/// one per scope of <see cref="LoginAttemptTracker"/> (the Matcad sign-in, or the login portal of one authentication). While someone keeps the
/// account-wide counter of the throttle over its limit on purpose, a browser that shows this cookie still gets in, so the owner is not locked out;
/// its own per-client limits still hold. It proves an earlier sign-in from this browser, nothing more: the password is checked as always.
/// </summary>
public sealed class KnownDevices
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(90);

    private readonly ITimeLimitedDataProtector _protector;

    public KnownDevices(IDataProtectionProvider dp) =>
        _protector = dp.CreateProtector("Matcad.KnownDevice.v1").ToTimeLimitedDataProtector();

    /// <summary><c>matcad_device</c> for the Matcad sign-in (scope <c>admin</c>), <c>matcad_device_portal&lt;id&gt;</c> for a login portal.</summary>
    public static string CookieName(string scope) => scope == "admin" ? "matcad_device" : "matcad_device_" + scope;

    /// <summary>The account the browser's cookie for <paramref name="scope"/> names; null without one, or when it is forged or expired.</summary>
    public string? AccountOf(HttpContext http, string scope)
    {
        if (!http.Request.Cookies.TryGetValue(CookieName(scope), out var value) || string.IsNullOrEmpty(value)) return null;
        try
        {
            var parts = _protector.Unprotect(value).Split('\n', 2);
            return parts.Length == 2 && parts[0] == scope ? parts[1] : null;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    /// <summary>Sets the cookie after a successful sign-in. <paramref name="path"/>: <c>/</c> on Matcad's host, <c>/auth/</c> on a protected host
    /// (only the login pages see it there, never the site behind).</summary>
    public void Remember(HttpContext http, string scope, string account, string path) =>
        http.Response.Cookies.Append(CookieName(scope), _protector.Protect($"{scope}\n{account}", Lifetime), new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = http.Request.IsHttpsClient(),
            Expires = DateTimeOffset.UtcNow.Add(Lifetime),
            Path = path,
            IsEssential = true
        });
}
