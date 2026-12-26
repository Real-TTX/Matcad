using System.Net;
using System.Text.RegularExpressions;
using Matcad.Config;
using Matcad.Data;
using Matcad.Pages;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Matcad.Tests;

/// <summary>The settings, the setup, the users and the audit log: few words, what is wrong is named, what was changed is named without its value.</summary>
public sealed class UxAdminTests(QuietFactory factory) : IClassFixture<QuietFactory>
{
    private ConfigStore Store => factory.Store;

    private Task<Browser> AdminAsync() => factory.SignedInAsync("ux-admin", UserRole.Admin);

    private List<string> SettingsEntries()
    {
        using var scope = factory.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<MatcadDbContext>().AuditEntries.AsNoTracking()
            .Where(e => e.Kind == "Settings").OrderBy(e => e.Id).Select(e => e.Subject + " " + e.Action).ToList();
    }

    private void Change(Action<MatcadSettings> change)
    {
        var settings = Store.Settings.Clone();
        change(settings);
        Store.SaveSettings(settings);
    }

    // ---- the audit log --------------------------------------------------------------------------------

    [Fact]
    public async Task The_audit_log_names_the_settings_that_changed_and_never_a_value()
    {
        var browser = await AdminAsync();
        Change(s => { s.BaseDomain = "before.example"; s.RawCaddyJson = ""; s.PortalMode = "inline"; });
        var before = SettingsEntries().Count;

        Change(s =>
        {
            s.BaseDomain = "after.example";
            s.PortalMode = "redirect";
            s.RawCaddyJson = """{ "apps": { "secret": "audit-secret-value" } }""";
            s.Docker.Endpoint = "tcp://audit-docker:2375";
        });
        var written = Assert.Single(SettingsEntries().Skip(before));

        Assert.Equal("settings: Base domain, Login behaviour, Extra JSON, Docker changed", written);
        Assert.DoesNotContain(SettingsEntries(), e => e.Contains("audit-secret-value") || e.Contains("after.example") || e.Contains("audit-docker"));
        var (_, page) = await browser.GetAsync("/Settings/Audit?q=Login+behaviour");
        Assert.Contains("<a href=\"/Settings\">settings</a>: Base domain, Login behaviour, Extra JSON, Docker", page);
        Change(s => { s.RawCaddyJson = ""; s.PortalMode = "inline"; });
    }

    [Fact]
    public void A_save_that_changes_nothing_is_no_entry_and_one_on_the_instance_of_the_store_is_noticed()
    {
        Change(s => s.LogRetentionDays = 30);
        var before = SettingsEntries().Count;

        Change(_ => { });
        Assert.Equal(before, SettingsEntries().Count);

        var same = Store.Settings; // changed in place: the store compares with what it wrote, not with this instance
        same.LogRetentionDays = 31;
        Store.SaveSettings(same);
        Assert.Equal("settings: Keep for (days) changed", Assert.Single(SettingsEntries().Skip(before)));
    }

    [Fact]
    public void Every_setting_has_a_word_of_its_own()
    {
        var properties = typeof(MatcadSettings).GetProperties().Where(p => p.CanWrite).Select(p => p.Name).ToList();
        var other = new MatcadSettings
        {
            BaseDomain = "x", PortalMode = "x", AuthPortalUrl = "x", MatcadHost = "x", SystemRouteEnabled = false, SetupCompleted = true, LogRetentionDays = 1,
            LogRetentionMaxRows = 1, RequestLogEnabled = false, LiveLogEnabled = false, CaddyAdminUrl = "x", AcmeEmail = "x", AcmePropagationDelaySeconds = 1,
            AcmePropagationTimeoutSeconds = 1, RawCaddyJson = "x", UnknownHost = "drop", UnknownHostRedirect = "x", Docker = new() { Enabled = true },
            DefaultRegion = new() { Mode = "block", Countries = ["RU"] }, LogCountries = true,
        };

        var names = SettingsChanges.Between(new MatcadSettings(), other);

        Assert.Equal(properties.Count, names.Distinct().Count()); // a new setting: set it above and give it a word in SettingsChanges
        Assert.Empty(names.Intersect(properties.Where(p => p != "Docker")));
        Assert.Empty(SettingsChanges.Between(other, other.Clone()));
    }

    // ---- the settings ---------------------------------------------------------------------------------

    [Fact]
    public async Task The_geoip_database_is_only_missing_while_something_needs_it()
    {
        var browser = await AdminAsync();
        Change(s => { s.DefaultRegion = null; s.LogCountries = false; });
        var (_, idle) = await browser.GetAsync("/Settings?tab=region");
        Change(s => s.LogCountries = true);
        var (_, log) = await browser.GetAsync("/Settings?tab=region");
        Change(s => s.DefaultRegion = new RegionPolicy { Mode = "block", Countries = ["RU"] });
        Store.UpsertRoute(new RouteConfig { Host = "region.ux.example", Upstream = "a:80", Enabled = true }, null);
        var (_, rule) = await browser.GetAsync("/Settings?tab=region");
        Change(s => { s.DefaultRegion = null; s.LogCountries = false; });

        Assert.True(idle.IndexOf("Default country rule", StringComparison.Ordinal) < idle.IndexOf("id=\"geoip-title\"", StringComparison.Ordinal));
        Assert.Contains("mat-pill--plain\">Not needed yet</span>", idle);
        Assert.Contains("mat-pill--warn\">Missing</span>", log);
        Assert.Contains("mat-pill--error\">Missing</span>", rule);
        Assert.Contains("Routes with a country rule answer 503 until it is loaded.", rule);
    }

    [Fact]
    public async Task Example_data_is_only_offered_and_loaded_while_matcad_is_empty()
    {
        using var site = new QuietFactory();
        var browser = await site.SignedInAsync("ux-example-admin", UserRole.Admin);
        var (_, empty) = await browser.GetAsync("/Settings?tab=backup");
        site.Store.UpsertRoute(new RouteConfig { Host = "mine.example", Upstream = "a:80", Enabled = true }, null);
        var settings = site.Store.Settings.Clone();
        settings.BaseDomain = "mine.example";
        site.Store.SaveSettings(settings);

        var (_, used) = await browser.GetAsync("/Settings?tab=backup");
        var response = await browser.PostFormAsync("/Settings?tab=backup", "/Settings?handler=LoadExample", new());
        var (_, answer) = await browser.GetAsync("/Settings?tab=backup");

        Assert.Contains("handler=LoadExample", empty);
        Assert.DoesNotContain("handler=LoadExample", used);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("The example data is only for an empty Matcad.", answer);
        Assert.Equal("mine.example", site.Store.Settings.BaseDomain);
        Assert.Equal(["mine.example"], site.Store.Routes.Select(r => r.Host));
        Assert.Empty(site.Store.Providers);
    }

    [Fact]
    public async Task The_connections_page_wraps_the_shared_area_and_leads_to_a_new_route()
    {
        var browser = await AdminAsync();

        var (_, html) = await browser.GetAsync("/Settings/Connections");

        Assert.Matches("<a class=\"mat-btn mat-btn--secondary\" href=\"/Routes/Edit\">", html);
        Assert.Contains("<div class=\"mc-connections\">", html);
        // The rule of matcad.css hides exactly this form: it has to be written like that.
        Assert.Matches("(?s)<form[^>]*>.*<div class=\"mat-btn-row\"><button[^>]*value=\"connect\"", html);
    }

    // ---- the setup ------------------------------------------------------------------------------------

    [Fact]
    public async Task The_last_step_of_the_setup_leads_to_the_first_route()
    {
        var browser = await AdminAsync();

        var (_, provider) = await browser.GetAsync("/Setup?step=provider");
        var (_, done) = await browser.GetAsync("/Setup?step=done");

        Assert.Contains("Only needed for wildcard certificates.", provider);
        Assert.DoesNotContain("Skip the setup", provider);
        Assert.Matches("<a class=\"mat-btn mat-btn--primary\" href=\"/Routes/Edit\">", done);
        Assert.Matches("<a class=\"mat-btn mat-btn--secondary\" href=\"/Settings/Import\">", done);
        Assert.Contains("Go to the dashboard", done);
        Assert.Single(Regex.Matches(done, "mat-btn--primary"));
    }

    // ---- the users ------------------------------------------------------------------------------------

    [Fact]
    public async Task How_an_account_signs_in_is_only_shown_with_matidentity()
    {
        var browser = await AdminAsync();
        var (_, local) = await browser.GetAsync("/Settings/Users?source=matidentity");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MatcadDbContext>();
            db.Users.Add(new User { Username = "ux-linked", ExternalSubject = "sub-ux", CreateDate = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var (_, linked) = await browser.GetAsync("/Settings/Users?source=matidentity");

        Assert.DoesNotContain("data-label=\"Sign-in\"", local);
        Assert.DoesNotContain("name=\"source\"", local);
        Assert.Contains(">ux-admin</a>", local); // the filter nobody can see is not in effect
        Assert.Contains("data-label=\"Sign-in\"", linked);
        Assert.Contains(">ux-linked</a>", linked);
        Assert.DoesNotContain(">ux-admin</a>", linked);
    }

    // ---- the error page -------------------------------------------------------------------------------

    [Theory]
    [InlineData("/Routes/Edit", "?id=4&handler=Delete", "/Routes/Edit?id=4")]
    [InlineData("/Statistics", "?host=a.example", "/Statistics?host=a.example")]
    [InlineData("//evil.example/x", "", null)]
    [InlineData("/\\evil.example", "", null)]
    [InlineData(null, "", null)]
    public void Try_again_opens_the_page_that_failed_and_never_another_server(string? path, string query, string? expected)
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString(query);
        if (path != null) context.Features.Set<IExceptionHandlerPathFeature>(new ExceptionHandlerFeature { Path = path });

        Assert.Equal(expected, new ErrorModel { PageContext = new PageContext { HttpContext = context } }.RetryUrl);
    }

    // ---- unsaved changes ------------------------------------------------------------------------------

    [Fact]
    public async Task The_long_forms_ask_before_they_are_left_and_a_refused_one_counts_as_unsaved()
    {
        var browser = await AdminAsync();

        foreach (var url in new[] { "/Routes/Edit", "/Authentications/Edit", "/Providers/Edit" })
            Assert.Matches("<form[^>]*data-mc-guard(=\"\")?[ >]", (await browser.GetAsync(url)).Body);
        var refused = await browser.PostFormAsync("/Providers/Edit", "/Providers/Edit", new() { ["Name"] = "", ["Type"] = "hetzner" });

        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Contains("data-mc-guard=\"unsaved\"", await refused.Content.ReadAsStringAsync());
    }
}
