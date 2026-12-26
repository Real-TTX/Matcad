using System.Net;
using System.Text.RegularExpressions;
using Matcad.Config;
using Matcad.Data;
using Matcad.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Matcad.Tests;

/// <summary>
/// The settings pages of the UI rework: one tab per address with only its own data, forms that keep what was typed when they are refused,
/// the list of the users, the user page and the setup wizard of the toolkit.
/// </summary>
public sealed class SettingsPagesTests(MatcadFactory factory) : IClassFixture<MatcadFactory>
{
    private ConfigStore Store => factory.Services.GetRequiredService<ConfigStore>();

    private async Task<Browser> AdminAsync(string name = "settings-admin")
    {
        var auth = factory.Services.CreateScope().ServiceProvider.GetRequiredService<AuthService>();
        if (await auth.FindByLogin(name) == null)
            await auth.CreateUser(name, $"{name}@contoso.com", name + "-password", UserRole.Admin, null);
        var settings = Store.Settings;
        settings.SetupCompleted = true;
        Store.SaveSettings(settings);
        var browser = new Browser(factory);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.LoginAsync(name, name + "-password")).StatusCode);
        return browser;
    }

    private static string Location(HttpResponseMessage response) => response.Headers.Location?.OriginalString ?? "";

    /// <summary>The field of the toolkit for a control id, with the error the server put there (empty when none).</summary>
    private static string FieldError(string html, string id)
    {
        var field = Regex.Match(html, $"<div[^>]*class=\"mat-field is-invalid[^\"]*\"[^>]*>\\s*<label class=\"mat-label\" for=\"{id}\".*?<span class=\"mat-error\" id=\"{id}-err\" aria-live=\"polite\">([^<]*)</span>", RegexOptions.Singleline);
        return WebUtility.HtmlDecode(field.Groups[1].Value);
    }

    [Theory]
    [InlineData("/Settings", "general")]
    [InlineData("/Settings?tab=caddy", "caddy")]
    [InlineData("/Settings?tab=logs", "logs")]
    [InlineData("/Settings?tab=region", "region")]
    [InlineData("/Settings?tab=docker", "docker")]
    [InlineData("/Settings?tab=backup", "backup")]
    [InlineData("/Settings?tab=system", "backup")] // the old name of the tab
    [InlineData("/Settings?tab=nothing", "general")]
    public async Task Every_tab_is_a_link_and_the_page_draws_only_its_own(string url, string tab)
    {
        var browser = await AdminAsync();

        var (response, html) = await browser.GetAsync(url);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("<nav class=\"mat-tabs\" aria-label=\"Settings\" data-mc-tabs>", html);
        Assert.Single(Regex.Matches(html, "class=\"mat-tab is-active\""));
        Assert.Matches($"<a class=\"mat-tab is-active\" href=\"/Settings{(tab == "general" ? "" : "\\?tab=" + tab)}\" aria-current=\"page\">", html);
        Assert.DoesNotContain("role=\"tabpanel\"", html);
        Assert.DoesNotContain("<li><a href=\"#", html); // a page that is only shown has no errors in its summary
        Assert.DoesNotContain("is-invalid", html);
        // Each tab draws its own forms and nothing of the others.
        Assert.Equal(tab == "general", html.Contains("id=\"BaseDomain\"", StringComparison.Ordinal));
        Assert.Equal(tab == "caddy", html.Contains("id=\"cfg-generated\"", StringComparison.Ordinal));
        Assert.Equal(tab == "caddy", html.Contains("id=\"RawCaddyJson\"", StringComparison.Ordinal));
        Assert.Equal(tab == "logs", html.Contains("id=\"RequestLogEnabled\"", StringComparison.Ordinal));
        Assert.Equal(tab == "region", html.Contains("id=\"default-region-allow\"", StringComparison.Ordinal));
        Assert.Equal(tab == "docker", html.Contains("id=\"DockerEndpoint\"", StringComparison.Ordinal));
        Assert.Equal(tab == "backup", html.Contains("id=\"BackupFile\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_users_tab_of_old_links_leads_to_the_list_of_the_users()
    {
        var browser = await AdminAsync();

        var (response, _) = await browser.GetAsync("/Settings?tab=users");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/Settings/Users", Location(response));
    }

    [Fact]
    public async Task A_refused_extra_json_keeps_what_was_typed_and_saves_nothing()
    {
        var settings = Store.Settings;
        settings.RawCaddyJson = "";
        settings.AcmeEmail = "kept@contoso.com";
        Store.SaveSettings(settings);
        var browser = await AdminAsync();
        const string typed = "{ \"apps\": { \"http\": { \"servers\": ";

        var response = await browser.PostFormAsync("/Settings?tab=caddy", "/Settings?handler=Caddy", new()
        {
            ["CaddyAdminUrl"] = "", ["AcmeEmail"] = "new@contoso.com", ["AcmePropagationDelaySeconds"] = "0", ["AcmePropagationTimeoutSeconds"] = "0",
            ["RawCaddyJson"] = typed,
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.StartsWith("This is not valid JSON", FieldError(html, "RawCaddyJson"));
        Assert.Contains(typed + "</textarea>", html); // what was typed, not what is stored
        Assert.Contains("value=\"new@contoso.com\"", html);
        Assert.Contains("<li><a href=\"#RawCaddyJson\">Extra JSON: This is not valid JSON", html);
        Assert.Contains("<a class=\"mat-tab is-active\" href=\"/Settings?tab=caddy\" aria-current=\"page\">", html);
        Assert.Contains("id=\"cfg-generated\"", html); // the rest of the tab is there too
        Assert.Equal("", Store.Settings.RawCaddyJson);
        Assert.Equal("kept@contoso.com", Store.Settings.AcmeEmail);
    }

    [Fact]
    public async Task The_caddy_form_saves_its_fields_and_goes_back_to_its_tab()
    {
        var browser = await AdminAsync();

        var response = await browser.PostFormAsync("/Settings?tab=caddy", "/Settings?handler=Caddy", new()
        {
            ["CaddyAdminUrl"] = "", ["AcmeEmail"] = " certs@contoso.com ", ["AcmePropagationDelaySeconds"] = "120", ["AcmePropagationTimeoutSeconds"] = "-5",
            ["RawCaddyJson"] = " {\"apps\":{}} ",
        });

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/Settings?tab=caddy", Location(response));
        Assert.Equal("certs@contoso.com", Store.Settings.AcmeEmail);
        Assert.Equal(120, Store.Settings.AcmePropagationDelaySeconds);
        Assert.Equal(-1, Store.Settings.AcmePropagationTimeoutSeconds);
        Assert.Equal("{\"apps\":{}}", Store.Settings.RawCaddyJson);
        Store.SaveSettings(Store.Settings.Clone().With(s => s.RawCaddyJson = ""));
    }

    [Fact]
    public async Task A_number_that_is_none_is_refused_at_its_field()
    {
        var settings = Store.Settings;
        settings.LogRetentionDays = 21;
        Store.SaveSettings(settings);
        var browser = await AdminAsync();

        var response = await browser.PostFormAsync("/Settings?tab=logs", "/Settings?handler=Logs", new()
        {
            ["RequestLogEnabled"] = "true", ["LiveLogEnabled"] = "true", ["LogRetentionDays"] = "", ["LogRetentionMaxRows"] = "many",
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Equal("Please enter a number of days.", FieldError(html, "LogRetentionDays"));
        Assert.Equal("Please enter a whole number.", FieldError(html, "LogRetentionMaxRows"));
        Assert.Contains("value=\"many\"", html);
        Assert.Equal(21, Store.Settings.LogRetentionDays);
    }

    [Fact]
    public async Task The_logs_form_saves_the_switches_and_the_retention()
    {
        var browser = await AdminAsync();

        var response = await browser.PostFormAsync("/Settings?tab=logs", "/Settings?handler=Logs", new()
        {
            ["RequestLogEnabled"] = "false", ["LiveLogEnabled"] = "true", ["LogRetentionDays"] = "9", ["LogRetentionMaxRows"] = "5000",
        });

        Assert.Equal("/Settings?tab=logs", Location(response));
        Assert.False(Store.Settings.RequestLogEnabled);
        Assert.True(Store.Settings.LiveLogEnabled);
        Assert.Equal(9, Store.Settings.LogRetentionDays);
        Assert.Equal(5000, Store.Settings.LogRetentionMaxRows);
        var (_, html) = await browser.GetAsync("/Settings?tab=logs");
        Assert.Contains("Stored now", html);
        Assert.Contains("form=\"clear-request-log\"", html);
        Store.SaveSettings(Store.Settings.Clone().With(s => { s.RequestLogEnabled = true; s.LogRetentionDays = 30; s.LogRetentionMaxRows = 1_000_000; }));
    }

    [Fact]
    public async Task A_refused_country_rule_comes_back_at_the_field_with_the_countries_as_chosen()
    {
        var browser = await AdminAsync();

        var response = await browser.PostFormAsync("/Settings?tab=region", "/Settings?handler=Region", new()
        {
            ["DefaultRegionMode"] = "allow", ["DefaultRegionCountriesText"] = "DE ZZ", ["DefaultRegionAllowPrivate"] = "true", ["LogCountries"] = "false",
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Contains("not a known country code", FieldError(html, "DefaultRegionCountriesText"));
        Assert.Contains("value=\"DE ZZ\"", html);
        Assert.Matches("<input(?=[^>]*id=\"default-region-allow\")(?=[^>]*checked)", html);
        // The picker of the toolkit with every country by its name.
        Assert.Contains("data-picker=\"select\" data-multiple data-search data-clearable data-sep=\" \"", html);
        Assert.Contains("data-value=\"DE\" data-keywords=\"DE\">Germany</button>", html);
        Assert.Null(Store.Settings.DefaultRegion);
    }

    [Fact]
    public async Task The_docker_tab_shows_one_state_of_its_containers_at_a_time()
    {
        var browser = await AdminAsync();

        var (_, html) = await browser.GetAsync("/Settings?tab=docker");

        Assert.Single(Regex.Matches(html, "class=\"mat-empty\""));
        Assert.Contains("Docker discovery is off", html);
        Assert.DoesNotContain("No running containers", html);
    }

    [Fact]
    public async Task Push_again_and_run_the_setup_again_are_forms_of_their_own()
    {
        var browser = await AdminAsync();

        var (_, caddy) = await browser.GetAsync("/Settings?tab=caddy");
        var (_, backup) = await browser.GetAsync("/Settings?tab=backup");
        var (_, general) = await browser.GetAsync("/Settings");

        Assert.Matches("<form(?=[^>]*action=\"/Settings\\?handler=Repush\")[^>]*>\\s*<button type=\"submit\"", caddy);
        Assert.Matches("<form(?=[^>]*class=\"mat-card\")(?=[^>]*action=\"/Settings\\?handler=RerunSetup\")[^>]*>", backup);
        Assert.Contains("data-confirm=\"Run the setup again?", backup);
        Assert.Contains("class=\"mat-upload\" data-upload", backup);
        Assert.Matches("<a class=\"mat-btn mat-btn--secondary\" href=\"/Settings/Import\">", backup);
        Assert.DoesNotContain("handler=Repush", general);
        Assert.DoesNotContain("handler=RerunSetup", general);
        var push = await browser.PostFormAsync("/Settings?tab=caddy", "/Settings?handler=Repush", new());
        Assert.Equal("/Settings?tab=caddy", Location(push));
    }

    [Fact]
    public async Task The_users_have_a_list_page_with_its_toolbar_and_the_way_to_a_new_one()
    {
        var auth = factory.Services.CreateScope().ServiceProvider.GetRequiredService<AuthService>();
        if (await auth.FindByLogin("list-maria") == null)
            await auth.CreateUser("list-maria", "maria@contoso.com", "list-maria-password", UserRole.User, null, mustChangePassword: true);
        var browser = await AdminAsync("list-admin");

        var (response, html) = await browser.GetAsync("/Settings/Users");
        var (_, searched) = await browser.GetAsync("/Settings/Users?q=maria");
        var (_, nothing) = await browser.GetAsync("/Settings/Users?q=nobody-is-called-this");
        Assert.DoesNotContain("User name", html);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Matches("<li><a href=\"/\">Matcad</a></li>\\s*<li aria-current=\"page\">Users</li>", html);
        var toolbar = html.IndexOf("class=\"mat-toolbar\"", StringComparison.Ordinal);
        var table = html.IndexOf("class=\"mat-table-wrap\"", StringComparison.Ordinal);
        var actions = html.IndexOf("class=\"mat-actions\"", StringComparison.Ordinal);
        Assert.True(toolbar > 0 && toolbar < table && table < actions);
        Assert.Matches("<td class=\"mat-table__primary\" data-label=\"User\">\\s*<div class=\"mat-table__name mat-row\">\\s*<a class=\"mc-user__name\" href=\"/Settings/User\\?id=\\d+\">list-admin</a>\\s*<span class=\"mat-tag\">You</span>", html);
        Assert.Contains("New password due", html);
        Assert.Contains("href=\"/Settings/User\"", html);
        Assert.Contains(">list-maria</a>", searched);
        Assert.DoesNotContain(">list-admin</a>", searched);
        Assert.Contains("Nothing matches", nothing);
        Assert.Contains("value=\"nobody-is-called-this\"", nothing);
    }

    [Fact]
    public async Task The_user_page_belongs_to_the_list_and_keeps_what_was_typed_when_it_is_refused()
    {
        var browser = await AdminAsync();

        var (_, page) = await browser.GetAsync("/Settings/User");
        var response = await browser.PostFormAsync("/Settings/User", "/Settings/User", new()
        {
            ["Username"] = "typed-user", ["Email"] = "typed@contoso.com", ["Password"] = "short", ["Role"] = "User", ["MustChangePassword"] = "true",
        });

        Assert.Matches("<li><a href=\"/Settings/Users\">Users</a></li>\\s*<li aria-current=\"page\">New user</li>", page);
        Assert.Contains("href=\"/Settings/Users\"><svg", page); // Back
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Equal("The password must be at least 8 characters.", FieldError(html, "Password"));
        Assert.Contains("value=\"typed-user\"", html);
        Assert.Contains("value=\"typed@contoso.com\"", html);
        Assert.Equal("", FieldError(html, "Username"));

        var saved = await browser.PostFormAsync("/Settings/User", "/Settings/User", new()
        {
            ["Username"] = "typed-user", ["Email"] = "", ["Password"] = "long-enough-1", ["Role"] = "User", ["MustChangePassword"] = "false",
        });
        Assert.Equal("/Settings/Users", Location(saved));
    }

    [Fact]
    public async Task The_setup_is_the_wizard_of_the_toolkit_and_says_what_is_wrong_at_the_field()
    {
        var browser = await AdminAsync("wizard-admin");

        var (_, account) = await browser.GetAsync("/Setup?step=account");
        var (_, domains) = await browser.GetAsync("/Setup?step=domains");
        var refused = await browser.PostFormAsync("/Setup?step=account", "/Setup?handler=Account", new()
        {
            ["NewUsername"] = "wizard-admin", ["CurrentPassword"] = "not-it", ["NewPassword"] = "a-new-password-1", ["ConfirmPassword"] = "a-new-password-1",
        });
        var badDomain = await browser.PostFormAsync("/Setup?step=domains", "/Setup?handler=Domains", new()
        {
            ["BaseDomain"] = "https://example.org/x", ["MatcadHost"] = "", ["PortalMode"] = "inline", ["AcmeEmail"] = "", ["SystemRouteEnabled"] = "true",
        });

        Assert.Contains("class=\"mat-auth__card mat-auth__card--wide mat-wizard\"", account);
        Assert.Contains("<p class=\"mat-muted\">Step 1 of 4: Your account</p>", account);
        Assert.Contains("class=\"mat-btn-row mat-wizard__actions\"", account);
        Assert.Contains("Current password", account);
        Assert.Contains("form=\"setup-skip\"", account);
        Assert.Contains("id=\"setup-skip\"", account);
        Assert.DoesNotContain(">Back<", account); // no Back on the first step
        Assert.Contains("<p class=\"mat-muted\">Step 2 of 4: Domains and login</p>", domains);
        Assert.Contains("<li class=\"is-done\"><span class=\"mat-sr-only\">Step 1, Your account, done</span></li>", domains);
        Assert.Contains(">Back<", domains);

        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Equal("The current password is not correct.", FieldError(WebUtility.HtmlDecode(await refused.Content.ReadAsStringAsync()), "CurrentPassword"));
        Assert.Equal(HttpStatusCode.OK, badDomain.StatusCode);
        var html = WebUtility.HtmlDecode(await badDomain.Content.ReadAsStringAsync());
        Assert.StartsWith("A plain name", FieldError(html, "BaseDomain"));
        Assert.Contains("value=\"https://example.org/x\"", html);
        Assert.Equal("", FieldError(html, "MatcadHost")); // empty is a value, not an error
    }

    [Fact]
    public async Task The_import_asks_for_a_caddyfile_at_its_field()
    {
        var browser = await AdminAsync();

        var response = await browser.PostFormAsync("/Settings/Import", "/Settings/Import?handler=Preview", new() { ["Caddyfile"] = " " });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Equal("Please paste a Caddyfile.", FieldError(html, "Caddyfile"));
        Assert.Matches("<li><a href=\"/Settings\\?tab=backup\">Backup</a></li>", html);
    }
}

internal static class SettingsCloneExtensions
{
    public static MatcadSettings With(this MatcadSettings settings, Action<MatcadSettings> change)
    {
        change(settings);
        return settings;
    }
}
