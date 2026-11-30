using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Matcad.Config;
using Matcad.Data;
using Matcad.Platform;
using Matcad.Services;
using MatPlatform;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Matcad.Tests;

/// <summary>The fixes of the security review of 2026-11 through the running app: pages, the REST API, the platform contract.</summary>
public sealed class SecurityFixAppTests(MatcadFactory factory) : IClassFixture<MatcadFactory>
{
    private ConfigStore Store => factory.Services.GetRequiredService<ConfigStore>();

    private static string Location(HttpResponseMessage response) => response.Headers.Location?.OriginalString ?? "";

    private HttpClient Api()
    {
        var api = factory.CreateClient();
        api.DefaultRequestHeaders.Add("X-Api-Key", MatcadFactory.ApiKey);
        return api;
    }

    private void ChangeSettings(Action<MatcadSettings> change)
    {
        var settings = Store.Settings.Clone();
        change(settings);
        Store.SaveSettings(settings);
    }

    private async Task<Browser> SignInAsync(string name, UserRole role, bool mustChange = false)
    {
        var auth = factory.Services.CreateScope().ServiceProvider.GetRequiredService<AuthService>();
        if (await auth.FindByLogin(name) == null)
            await auth.CreateUser(name, null, name + "-password", role, null, mustChange);
        ChangeSettings(s => s.SetupCompleted = true);
        var browser = new Browser(factory);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.LoginAsync(name, name + "-password")).StatusCode);
        return browser;
    }

    private async Task<long> MatcadAuthAsync(string name, string user, string password)
    {
        var saved = await (await Api().PostAsJsonAsync("/api/v1/authentications",
            new { name, type = "Matcad", users = new[] { new { username = user, password } } })).Content.ReadFromJsonAsync<JsonObject>();
        return saved!["id"]!.GetValue<long>();
    }

    // ---- 1./2. sign-in: 429, the known-device cookie -------------------------------------------------

    [Fact]
    public async Task A_held_back_sign_in_answers_429_with_its_message_and_a_good_one_marks_the_browser()
    {
        var browser = new Browser(factory);
        for (var i = 0; i < LoginAttemptTracker.MaxPerAccountOnClient; i++)
            Assert.Equal(HttpStatusCode.OK, (await browser.LoginAsync("throttle-me", "wrong-" + i)).StatusCode);

        var held = await browser.LoginAsync("throttle-me", "wrong-again");

        Assert.Equal(HttpStatusCode.TooManyRequests, held.StatusCode);
        Assert.Contains("Too many failed attempts", await held.Content.ReadAsStringAsync());

        var auth = factory.Services.CreateScope().ServiceProvider.GetRequiredService<AuthService>();
        await auth.CreateUser("device-user", null, "device-user-password", UserRole.User, null);
        var login = await new Browser(factory).LoginAsync("device-user", "device-user-password");
        var device = login.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("matcad_device=", StringComparison.Ordinal));
        Assert.Contains("httponly", device, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", device);
        Assert.DoesNotContain("device-user", device);
    }

    [Fact]
    public async Task An_account_limit_that_trips_is_written_to_the_audit_log()
    {
        var tracker = factory.Services.GetRequiredService<LoginAttemptTracker>();
        for (var i = 0; i <= LoginAttemptTracker.MaxPerAccount; i++) tracker.Begin("admin", "audited-target", "198.51.100." + i);

        var page = await factory.Services.GetRequiredService<AuditLog>().ListAsync("audited-target", "User", 10);

        var entry = Assert.Single(page.Entries);
        Assert.Equal("Matcad", entry.Actor);
        Assert.Contains("held back", entry.Action);
    }

    [Fact]
    public async Task A_held_back_portal_sign_in_answers_429()
    {
        var id = await MatcadAuthAsync("Throttled portal", "kunde", "kunde-password-1");
        var browser = new Browser(factory);
        var url = $"/auth/portal?auth={id}";
        for (var i = 0; i < LoginAttemptTracker.MaxPerAccountOnClient; i++)
            await browser.PostFormAsync(url, url, new() { ["Auth"] = id.ToString(), ["Username"] = "kunde", ["Password"] = "wrong-" + i });

        var held = await browser.PostFormAsync(url, url, new() { ["Auth"] = id.ToString(), ["Username"] = "kunde", ["Password"] = "kunde-password-1" });

        Assert.Equal(HttpStatusCode.TooManyRequests, held.StatusCode);
        Assert.Contains("Too many failed attempts", await held.Content.ReadAsStringAsync());
    }

    // ---- 3. the admin API and Matcad's own host ---------------------------------------------------------

    [Fact]
    public async Task The_api_refuses_an_upstream_on_the_admin_port_and_stores_nothing()
    {
        var response = await Api().PostAsJsonAsync("/api/v1/routes", new { host = "evil-admin.example.com", upstream = "caddy:2019", enabled = true });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Upstream: port 2019 is Caddy's admin API.", await response.Content.ReadAsStringAsync());
        Assert.DoesNotContain(Store.Routes, r => r.Host == "evil-admin.example.com");
    }

    private static Dictionary<string, string> RouteForm(string host, string upstream = "a:80") => new()
    {
        ["Name"] = host, ["Host"] = host, ["RouteType"] = "single", ["Target"] = "proxy", ["Upstream"] = upstream, ["Enabled"] = "true",
    };

    [Fact]
    public async Task Only_an_administrator_sets_up_a_route_for_Matcads_own_host()
    {
        ChangeSettings(s => s.MatcadHost = "matcad.example.com");
        var user = await SignInAsync("route-user", UserRole.User);

        var refused = await user.PostFormAsync("/Routes/Edit", "/Routes/Edit", RouteForm("matcad.example.com"));
        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Contains("Only an administrator can set up a route for Matcad", await refused.Content.ReadAsStringAsync());
        Assert.DoesNotContain(Store.Routes, r => r.Host == "matcad.example.com");
        Assert.Equal(HttpStatusCode.Redirect, (await user.PostFormAsync("/Routes/Edit", "/Routes/Edit", RouteForm("user-site.example.com"))).StatusCode);

        var admin = await SignInAsync("route-admin", UserRole.Admin);
        Assert.Equal(HttpStatusCode.Redirect, (await admin.PostFormAsync("/Routes/Edit", "/Routes/Edit", RouteForm("matcad.example.com", "matcad:4433"))).StatusCode);
        var route = Store.Routes.Single(r => r.Host == "matcad.example.com");

        // ... and a user cannot change it afterwards either.
        var form = RouteForm("matcad.example.com", "evil:80");
        form["Id"] = route.Id.ToString();
        var edit = await user.PostFormAsync($"/Routes/Edit?id={route.Id}", $"/Routes/Edit?id={route.Id}", form);
        Assert.Contains("Only an administrator", await edit.Content.ReadAsStringAsync());
        Assert.Equal("matcad:4433", Store.Routes.Single(r => r.Id == route.Id).Upstream);
    }

    // ---- 4. the setup wizard asks for the current password -------------------------------------------

    [Fact]
    public async Task The_account_step_of_the_wizard_needs_the_current_password_for_a_new_one()
    {
        var admin = await SignInAsync("setup-admin", UserRole.Admin);
        var (_, page) = await admin.GetAsync("/Setup?step=account");
        Assert.Contains("Current password", page);

        var without = await admin.PostFormAsync("/Setup?step=account", "/Setup?handler=Account",
            new() { ["NewUsername"] = "setup-admin", ["NewPassword"] = "taken-over-123", ["ConfirmPassword"] = "taken-over-123" });
        Assert.Equal(HttpStatusCode.OK, without.StatusCode);
        Assert.Contains("The current password is not correct.", await without.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Redirect, (await new Browser(factory).LoginAsync("setup-admin", "setup-admin-password")).StatusCode);

        var with = await admin.PostFormAsync("/Setup?step=account", "/Setup?handler=Account",
            new() { ["NewUsername"] = "setup-admin", ["CurrentPassword"] = "setup-admin-password", ["NewPassword"] = "a-new-password-1", ["ConfirmPassword"] = "a-new-password-1" });
        Assert.Contains("step=domains", Location(with));

        // Name and e-mail alone need no password.
        var nameOnly = await admin.PostFormAsync("/Setup?step=account", "/Setup?handler=Account", new() { ["NewUsername"] = "setup-admin" });
        Assert.Contains("step=domains", Location(nameOnly));
    }

    // ---- 5. an authentication type nobody knows ------------------------------------------------------

    [Theory]
    [InlineData("2")]
    [InlineData("matcad-portal")]
    [InlineData("-1")]
    public async Task The_api_refuses_an_authentication_type_it_does_not_know(string type)
    {
        var response = await Api().PostAsJsonAsync("/api/v1/authentications", new { name = "odd-" + type, type, users = Array.Empty<object>() });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("type: BasicAuth or Matcad.", await response.Content.ReadAsStringAsync());
        Assert.DoesNotContain(Store.Authentications, a => a.Name == "odd-" + type);
    }

    [Fact]
    public async Task An_authentication_saved_without_a_type_keeps_the_one_it_has()
    {
        var id = await MatcadAuthAsync("Keeps its type", "u", "u-password-123");

        var response = await Api().PostAsJsonAsync("/api/v1/authentications", new { id, name = "Keeps its type", users = new[] { new { username = "u" } } });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(AuthType.Matcad, Store.Authentications.Single(a => a.Id == id).Type);
        var fresh = await (await Api().PostAsJsonAsync("/api/v1/authentications", new { name = "No type" })).Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("BasicAuth", fresh!["type"]!.GetValue<string>());
    }

    // ---- 7. the forced password change covers the form of the Connections area ----------------------

    [Fact]
    public async Task An_administrator_who_must_change_the_password_cannot_post_the_connections_form()
    {
        var browser = await SignInAsync("forced-admin", UserRole.Admin, mustChange: true);

        var post = await browser.Client.PostAsync(MatConnectionEndpoints.FormPath,
            new FormUrlEncodedContent(new Dictionary<string, string> { ["capability"] = MatCapabilities.WebRoute, ["action"] = "unbind", ["consumer"] = "x" }));

        Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);
        Assert.Equal("/Account/Profile", Location(post));
    }

    // ---- 8. the admin address of the settings --------------------------------------------------------

    [Fact]
    public async Task A_blank_admin_address_on_the_settings_page_is_stored_blank()
    {
        ChangeSettings(s => s.CaddyAdminUrl = "http://127.0.0.1:1");
        var admin = await SignInAsync("settings-admin", UserRole.Admin);

        var response = await admin.PostFormAsync("/Settings", "/Settings",
            new() { ["PortalMode"] = "inline", ["LogRetentionDays"] = "30", ["CaddyAdminUrl"] = "  " });

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("", Store.Settings.CaddyAdminUrl);
        Assert.Equal("http://127.0.0.1:1", factory.Services.GetRequiredService<CaddyService>().AdminUrl); // Matcad:Caddy:AdminUrl of the test host
    }

    // ---- 10. a change through the platform reaches Caddy even when the caller hangs up ---------------

    [Fact]
    public async Task A_platform_setting_is_pushed_after_it_is_saved_even_when_the_call_was_cancelled()
    {
        using var scope = factory.Services.CreateScope();
        var platform = ActivatorUtilities.CreateInstance<MatcadPlatform>(scope.ServiceProvider);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var errors = await platform.ConfigureAsync(
            new Dictionary<string, JsonElement> { ["acmeEmail"] = JsonDocument.Parse("\"ops@example.org\"").RootElement },
            new MatPlatformCall(new DefaultHttpContext(), "en", "test"), cancelled.Token);

        Assert.Empty(errors);
        Assert.Equal("ops@example.org", Store.Settings.AcmeEmail);
        Assert.NotNull(factory.Services.GetRequiredService<CaddyService>().LastApply);
    }

    // ---- 12. signing out of the login portal -----------------------------------------------------------

    [Fact]
    public async Task A_portal_user_signs_out_and_the_cookie_is_gone()
    {
        var id = await MatcadAuthAsync("Sign-out portal", "kunde", "kunde-password-2");
        var browser = new Browser(factory);
        var url = $"/auth/portal?auth={id}";
        async Task<HttpStatusCode> Verify()
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "/auth/verify");
            request.Headers.Add("X-Matcad-Auth", id.ToString());
            return (await browser.Client.SendAsync(request)).StatusCode;
        }

        var (_, before) = await browser.GetAsync(url);
        Assert.DoesNotContain("Signed in as", before);
        var login = await browser.PostFormAsync(url, url, new() { ["Auth"] = id.ToString(), ["Username"] = "kunde", ["Password"] = "kunde-password-2" });
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        var device = login.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith($"matcad_device_portal{id}=", StringComparison.Ordinal));
        Assert.Contains("path=/auth/", device); // only the login pages of the protected host see it
        Assert.Equal(HttpStatusCode.OK, await Verify());

        var (_, signedIn) = await browser.GetAsync(url);
        Assert.Contains("Signed in as", signedIn);
        Assert.Contains("kunde", signedIn);

        var signOut = await browser.PostFormAsync(url, $"{url}&handler=SignOut", new() { ["Auth"] = id.ToString() });
        Assert.Equal(url, Location(signOut));
        var deleted = signOut.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith($"matcad_auth_{id}=", StringComparison.Ordinal));
        Assert.Contains("expires=Thu, 01 Jan 1970", deleted);
        Assert.Equal(HttpStatusCode.Redirect, await Verify());
        Assert.DoesNotContain("Signed in as", (await browser.GetAsync(url)).Body);
    }

    // ---- 13. a restored backup -------------------------------------------------------------------------

    [Fact]
    public async Task A_restore_keeps_the_admin_address_and_refuses_an_authentication_of_an_unknown_type()
    {
        ChangeSettings(s => s.CaddyAdminUrl = "http://127.0.0.1:1");
        var admin = await SignInAsync("restore-admin", UserRole.Admin);
        var (_, backup) = await admin.GetAsync("/Settings?handler=Export");

        var foreign = JsonNode.Parse(backup)!;
        foreign["Settings"]!["CaddyAdminUrl"] = "http://attacker.example:2019";
        foreign["Settings"]!["AcmeEmail"] = "restored@example.org";
        Assert.Equal(HttpStatusCode.Redirect, (await Restore(admin, foreign.ToJsonString())).StatusCode);
        Assert.Equal("restored@example.org", Store.Settings.AcmeEmail);
        Assert.Equal("http://127.0.0.1:1", Store.Settings.CaddyAdminUrl);

        var odd = JsonNode.Parse(backup)!;
        odd["Authentications"]!.AsArray().Add(new JsonObject { ["Id"] = 990, ["Name"] = "odd", ["Type"] = 2, ["Users"] = new JsonArray() });
        var signedIn = await SignInAsync("restore-admin", UserRole.Admin);
        Assert.Equal(HttpStatusCode.Redirect, (await Restore(signedIn, odd.ToJsonString())).StatusCode);
        Assert.DoesNotContain(Store.Authentications, a => a.Id == 990);
        Assert.Contains("does not know", (await signedIn.GetAsync("/Settings?tab=system")).Body);
    }

    private static async Task<HttpResponseMessage> Restore(Browser browser, string backup)
    {
        var (_, page) = await browser.GetAsync("/Settings?tab=system");
        var token = Regex.Match(page, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(token);
        var content = new MultipartFormDataContent
        {
            { new StringContent(token), "__RequestVerificationToken" },
            { new ByteArrayContent(Encoding.UTF8.GetBytes(backup)), "BackupFile", "backup.json" },
        };
        return await browser.Client.PostAsync("/Settings?handler=Restore", content);
    }
}

/// <summary>The app on a data folder whose settings.json and routes.json cannot be read.</summary>
public sealed class BrokenConfigFactory : WebApplicationFactory<Program>
{
    public const string BrokenSettings = "{ \"BaseDomain\": \"kept.example\", ";
    public const string BrokenRoutes = """[ { "Host": "a.example.com", "Upstream": "a:80" }, ]""";

    public string ConfigDir { get; } = Path.Combine(Path.GetTempPath(), "matcad-tests-" + Guid.NewGuid().ToString("N")[..8], "config");

    public BrokenConfigFactory()
    {
        Directory.CreateDirectory(ConfigDir);
        File.WriteAllText(Path.Combine(ConfigDir, ConfigStore.SettingsFile), BrokenSettings);
        File.WriteAllText(Path.Combine(ConfigDir, ConfigStore.RoutesFile), BrokenRoutes);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        var data = Path.GetDirectoryName(ConfigDir)!;
        builder.UseSetting(WebHostDefaults.EnvironmentKey, "Production");
        builder.UseSetting("Matcad:DataDir", data);
        builder.UseSetting("Matcad:ConfigDir", ConfigDir);
        builder.UseSetting("Matcad:CaddyLogDir", Path.Combine(data, "caddy-logs"));
        builder.UseSetting("Matcad:ApiKey", MatcadFactory.ApiKey);
        builder.UseSetting("Matcad:Caddy:AdminUrl", "http://127.0.0.1:1");
        // The start-up adjustment that would save settings.json (a headless install) must leave the broken file alone.
        builder.UseSetting("MATCAD_ADMIN_PASSWORD", "headless-password-1");
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing) return;
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(Path.GetDirectoryName(ConfigDir)!, recursive: true); } catch (IOException) { /* temp folder */ }
    }
}

/// <summary>A config file that cannot be read: kept, never written over, nothing pushed, and the administrators are told.</summary>
public sealed class BrokenConfigTests(BrokenConfigFactory factory) : IClassFixture<BrokenConfigFactory>
{
    private ConfigStore Store => factory.Services.GetRequiredService<ConfigStore>();

    [Fact]
    public async Task The_broken_files_stay_as_they_are_and_every_change_to_them_is_refused_clearly()
    {
        var api = factory.CreateClient();
        api.DefaultRequestHeaders.Add("X-Api-Key", MatcadFactory.ApiKey);

        var settings = await api.PutAsJsonAsync("/api/v1/settings", new { baseDomain = "new.example" });
        Assert.Equal(HttpStatusCode.Conflict, settings.StatusCode); // not 503: that means "no API key" to the clients of /api/v1
        Assert.Contains("settings.json could not be read", await settings.Content.ReadAsStringAsync());
        var route = await api.PostAsJsonAsync("/api/v1/routes", new { host = "b.example.com", upstream = "b:80", enabled = true });
        Assert.Equal(HttpStatusCode.Conflict, route.StatusCode);
        Assert.Contains("routes.json could not be read", await route.Content.ReadAsStringAsync());

        Assert.Equal(BrokenConfigFactory.BrokenSettings, File.ReadAllText(Path.Combine(factory.ConfigDir, ConfigStore.SettingsFile)));
        Assert.Equal(BrokenConfigFactory.BrokenRoutes, File.ReadAllText(Path.Combine(factory.ConfigDir, ConfigStore.RoutesFile)));
        Assert.Single(Directory.GetFiles(factory.ConfigDir, "settings.json.corrupt-*"));
        Assert.Single(Directory.GetFiles(factory.ConfigDir, "routes.json.corrupt-*"));

        var (ok, error) = await factory.Services.GetRequiredService<CaddyService>().ApplyAsync();
        Assert.False(ok);
        Assert.Contains("routes.json could not be read", error);
    }

    [Fact]
    public async Task The_health_is_degraded_and_an_administrator_sees_which_file_and_why_a_form_was_refused()
    {
        var health = await (await factory.CreateClient().GetAsync("/api/health")).Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("degraded", health!["status"]!.GetValue<string>());
        Assert.Contains(health["checks"]!.AsArray(), c => c!["name"]!.GetValue<string>() == "config" && c["message"]!.GetValue<string>().Contains("settings.json"));

        var auth = factory.Services.CreateScope().ServiceProvider.GetRequiredService<AuthService>();
        if (await auth.FindByLogin("broken-admin") == null)
            await auth.CreateUser("broken-admin", null, "broken-admin-password", UserRole.Admin, null);
        var browser = new Browser(factory);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.LoginAsync("broken-admin", "broken-admin-password")).StatusCode);

        // Not sent to the setup wizard (it could not save anything): the pages, and the way to a backup, stay open.
        var (routes, body) = await browser.GetAsync("/Routes");
        Assert.Equal(HttpStatusCode.OK, routes.StatusCode);
        Assert.Contains("routes.json could not be read", body);
        Assert.Contains("settings.json could not be read", body);

        var save = await browser.PostFormAsync("/Settings", "/Settings?handler=Docker", new() { ["DockerEndpoint"] = "unix:///var/run/docker.sock" });
        Assert.Equal(HttpStatusCode.Redirect, save.StatusCode);
        Assert.Equal("/Settings", save.Headers.Location!.OriginalString);
        Assert.Equal(BrokenConfigFactory.BrokenSettings, File.ReadAllText(Path.Combine(factory.ConfigDir, ConfigStore.SettingsFile)));
        Assert.NotEmpty(Store.Failures);
    }
}
