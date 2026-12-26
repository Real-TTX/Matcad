using System.Net;
using System.Text.RegularExpressions;
using Matcad.Config;
using Matcad.Controls;
using Matcad.Data;
using Matcad.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Matcad.Tests;

/// <summary>
/// The pages of the authentications, DNS providers, certificates, the audit log, the account, the sign-in, the login portal and the error pages
/// as the browser gets them: the list conventions of the toolkit, errors at the field with what was typed kept, the pager, the busy check.
/// </summary>
public sealed class PagesUiTests(MatcadFactory factory) : IClassFixture<MatcadFactory>
{
    private ConfigStore Store => factory.Services.GetRequiredService<ConfigStore>();

    private async Task<Browser> AdminAsync(string name = "pages-admin")
    {
        var auth = factory.Services.CreateScope().ServiceProvider.GetRequiredService<AuthService>();
        if (await auth.FindByLogin(name) == null)
            await auth.CreateUser(name, null, name + "-password", UserRole.Admin, null);
        var settings = Store.Settings;
        settings.SetupCompleted = true;
        Store.SaveSettings(settings);
        var browser = new Browser(factory);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.LoginAsync(name, name + "-password")).StatusCode);
        return browser;
    }

    /// <summary>The markup of the field that holds the control <paramref name="id"/>, from its start to its error line.</summary>
    private static string FieldOf(string body, string id) =>
        Regex.Match(body, $"(?s)<div class=\"mat-field[^\"]*\">(?:(?!<div class=\"mat-field).)*?id=\"{Regex.Escape(id)}\".*?<span class=\"mat-error\"[^>]*>.*?</span>").Value;

    // ---- lists --------------------------------------------------------------------------------------

    [Fact]
    public async Task The_lists_open_a_record_from_its_name_and_say_what_is_missing_in_words()
    {
        Store.UpsertAuthentication(new AuthenticationConfig { Name = "Pages nobody", Type = AuthType.BasicAuth }, null);
        Store.UpsertProvider(new ProviderConfig { Name = "Pages dns", Type = "hetzner", Credentials = new() { ["api_token"] = "t" } }, null);
        var browser = await AdminAsync();

        var (_, auths) = await browser.GetAsync("/Authentications?q=Pages nobody");
        var (_, providers) = await browser.GetAsync("/Providers?q=Pages dns");

        Assert.Matches("<td data-label=\"Name\" class=\"mat-table__primary\"><div class=\"mat-table__name mat-row\"><a href=\"/Authentications/Edit\\?id=\\d+\">Pages nobody</a>", auths);
        Assert.Contains("<span class=\"mat-pill mat-pill--warn\">No users</span>", auths);
        Assert.Contains("<td data-label=\"Used by\"><span class=\"mat-muted\">", auths); // an en dash
        Assert.Matches("<td data-label=\"Name\" class=\"mat-table__primary\">.*Pages dns</a>", providers);
    }

    [Fact]
    public async Task An_empty_list_offers_the_first_item_and_hides_the_same_button_below()
    {
        using var empty = new MatcadFactory();
        var auth = empty.Services.CreateScope().ServiceProvider.GetRequiredService<AuthService>();
        await auth.CreateUser("empty-admin", null, "empty-admin-password", UserRole.Admin, null);
        var store = empty.Services.GetRequiredService<ConfigStore>();
        var settings = store.Settings;
        settings.SetupCompleted = true; // else an administrator is sent to the setup first
        store.SaveSettings(settings);
        var browser = new Browser(empty);
        await browser.LoginAsync("empty-admin", "empty-admin-password");

        foreach (var url in new[] { "/Authentications", "/Providers", "/Certificates" })
        {
            var (_, body) = await browser.GetAsync(url);
            Assert.Contains("class=\"mat-empty mat-empty--first\"", body);
        }
        var (_, searched) = await browser.GetAsync("/Providers?q=nothing-like-this");
        Assert.DoesNotContain("mat-empty--first", searched);
        Assert.Contains("Nothing matches", searched);
    }

    // ---- authentication editor ----------------------------------------------------------------------

    [Fact]
    public async Task A_refused_authentication_keeps_what_was_typed_and_puts_the_error_at_its_field()
    {
        Store.UpsertAuthentication(new AuthenticationConfig { Name = "Pages refused", Type = AuthType.Matcad, BrandTitle = "Stored title" }, null);
        var id = Store.Authentications.Single(a => a.Name == "Pages refused").Id;
        var browser = await AdminAsync();
        var url = $"/Authentications/Edit?id={id}";

        var response = await browser.PostFormPairsAsync(url, url, [
            new("Id", id.ToString()), new("Name", "Pages refused renamed"), new("Type", "Matcad"),
            new("Usernames", "alice"), new("Passwords", "alice-password-1"),
            new("BrandTitle", "Typed title"), new("BrandText", ""), new("BrandColor", "not-a-colour"), new("LogoSource", "none"),
        ]);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("value=\"Pages refused renamed\"", body);
        Assert.Contains("value=\"Typed title\"", body);
        Assert.Contains("is-invalid", FieldOf(body, "BrandColor"));
        Assert.Contains("The accent colour must look like #2f6feb.", FieldOf(body, "BrandColor"));
        Assert.Contains("<a href=\"#BrandColor\">Accent colour: The accent colour must look like #2f6feb.</a>", body);
        Assert.DoesNotMatch("<span class=\"mat-error\"[^>]*>[^<]*field is required", body); // only the page's own messages
        // the row of the new user comes back and says that its password has to be typed again
        Assert.Contains("value=\"alice\"", body);
        Assert.Contains("placeholder=\"Type the password\"", body);
        // nothing was stored
        Assert.Equal("Stored title", Store.Authentications.Single(a => a.Id == id).BrandTitle);
        Assert.Equal("Pages refused", Store.Authentications.Single(a => a.Id == id).Name);
    }

    [Fact]
    public async Task The_logo_of_a_login_page_is_chosen_as_none_an_address_or_an_uploaded_image()
    {
        Store.UpsertAuthentication(new AuthenticationConfig { Name = "Pages logo", Type = AuthType.Matcad, BrandLogo = "data:image/png;base64,iVBORw0KGgo=" }, null);
        var id = Store.Authentications.Single(a => a.Name == "Pages logo").Id;
        var browser = await AdminAsync();

        var (_, body) = await browser.GetAsync($"/Authentications/Edit?id={id}");

        Assert.Matches("id=\"logo-source-upload\" checked=\"checked\"", body);
        // the saved image travels in a hidden field, never in the address field
        Assert.Contains("<input type=\"hidden\" name=\"BrandLogo\" id=\"logo-kept\" value=\"data:image/png;base64,iVBORw0KGgo=\" />", body);
        Assert.Matches("<input class=\"mat-input\" id=\"BrandLogo\" name=\"BrandLogo\" value=\"\"", body);
        Assert.Contains("class=\"mat-upload mat-upload--compact\" data-upload data-max-size=\"256KB\"", body);
        Assert.Matches("<input class=\"mat-upload__input\" type=\"file\" id=\"LogoFile\" name=\"LogoFile\" accept=\"image/\\*\"", body);

        // saving without a new file keeps the image
        var url = $"/Authentications/Edit?id={id}";
        var saved = await browser.PostFormPairsAsync(url, url, [
            new("Id", id.ToString()), new("Name", "Pages logo"), new("Type", "Matcad"), new("LogoSource", "upload"),
            new("BrandLogo", "data:image/png;base64,iVBORw0KGgo="), new("BrandLogoLayout", "left"),
        ]);
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        Assert.Equal("data:image/png;base64,iVBORw0KGgo=", Store.Authentications.Single(a => a.Id == id).BrandLogo);
    }

    // ---- provider editor ----------------------------------------------------------------------------

    [Fact]
    public async Task A_refused_provider_puts_each_error_at_its_field_and_keeps_what_was_typed()
    {
        var browser = await AdminAsync();

        var response = await browser.PostFormPairsAsync("/Providers/Edit", "/Providers/Edit", [
            new("Name", ""), new("Type", "custom"), new("CustomModule", "Bad Module"),
            new("CustomKeys", "api_token"), new("CustomValues", "typed-secret"),
        ]);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Please give the provider a name.", FieldOf(body, "Name"));
        Assert.DoesNotMatch("<span class=\"mat-error\"[^>]*>[^<]*field is required", body);
        Assert.Contains("is-invalid", FieldOf(body, ProviderFieldsModel.CustomModuleId));
        Assert.Contains("The DNS module name may only contain", FieldOf(body, ProviderFieldsModel.CustomModuleId));
        Assert.Contains("value=\"Bad Module\"", body);
        Assert.Contains("value=\"api_token\"", body);
        Assert.Contains("<a href=\"#Name\">Name: Please give the provider a name.</a>", body);
        Assert.Contains($"<a href=\"#{ProviderFieldsModel.CustomModuleId}\">Caddy DNS module:", body);
        Assert.DoesNotContain(Store.Providers, p => p.Type == "Bad Module");
    }

    [Fact]
    public async Task The_provider_page_has_the_credentials_in_a_card_of_their_own_and_a_test_needs_no_name()
    {
        var browser = await AdminAsync();

        var (_, page) = await browser.GetAsync("/Providers/Edit");
        var test = await browser.PostFormPairsAsync("/Providers/Edit", "/Providers/Edit?handler=Test", [new("Name", ""), new("Type", "hetzner"), new("cred_hetzner_api_token", "x")]);
        var tested = await test.Content.ReadAsStringAsync();

        Assert.Contains("id=\"credentials-title\">Credentials</h2>", page);
        Assert.Contains("data-password-toggle=\"cred_netcup_api_key\"", page);
        Assert.Equal(HttpStatusCode.OK, test.StatusCode);
        Assert.Contains("id=\"provider-test\"", tested);
        Assert.Contains("data-validation-summary hidden=\"hidden\"", tested);
    }

    // ---- certificates -------------------------------------------------------------------------------

    [Fact]
    public async Task Check_now_shows_the_check_as_running_and_the_page_loads_itself_again()
    {
        var browser = await AdminAsync();

        var check = await browser.PostFormAsync("/Certificates", "/Certificates?handler=Check", new());
        var (_, running) = await browser.GetAsync("/Certificates");

        Assert.Equal(HttpStatusCode.Redirect, check.StatusCode);
        Assert.Contains("class=\"mat-btn mat-btn--primary is-loading\" aria-busy=\"true\"", running);
        Assert.Contains("data-mc-reload=\"5\"", running);
        Assert.Matches("<script src=\"/js/certificates.js\\?v=[^\"]+\"></script>", running);
    }

    // ---- audit log ----------------------------------------------------------------------------------

    [Fact]
    public async Task The_audit_log_pages_with_the_search_kept_in_every_link()
    {
        var audit = factory.Services.GetRequiredService<AuditLog>();
        for (var i = 0; i < Matcad.Pages.Settings.AuditModel.PageSize + 5; i++)
            audit.Record("Route", "created", $"paged-{i:D3}.example.com", "pages-test");
        var browser = await AdminAsync();

        var (_, first) = await browser.GetAsync("/Settings/Audit?q=paged-");
        var (_, second) = await browser.GetAsync("/Settings/Audit?q=paged-&page=2");
        var (_, beyond) = await browser.GetAsync("/Settings/Audit?q=paged-&page=99");

        Assert.Contains("<nav class=\"mat-pager\" aria-label=\"Pagination\">", first);
        Assert.Contains("1 to 50 of 55", first);
        Assert.Contains("href=\"/Settings/Audit?q=paged-&amp;page=2\"", first);
        Assert.Contains("paged-054.example.com", first); // newest first
        Assert.Contains("51 to 55 of 55", second);
        Assert.Contains("paged-000.example.com", second);
        Assert.Contains("<span class=\"mat-pager__btn is-current\" aria-current=\"page\">2</span>", second);
        Assert.Contains("51 to 55 of 55", beyond); // past the end: the last page
        Assert.Contains("class=\"mat-table__primary\"", first);
    }

    [Fact]
    public void The_pager_shows_the_first_the_last_and_two_around_the_current_page()
    {
        var pager = new PagerModel { Page = 6, PageSize = 10, Total = 200, Url = p => $"/x?page={p}" };

        Assert.Equal([1, 0, 4, 5, 6, 7, 8, 0, 20], pager.Window());
        Assert.Equal("/list?q=a&page=3", PagerModel.WithPage("/list?q=a", 3));
        Assert.Equal("/list", PagerModel.WithPage("/list", 1));
    }

    // ---- account ------------------------------------------------------------------------------------

    [Fact]
    public async Task The_account_shows_how_it_signs_in_and_a_wrong_current_password_stands_at_its_field()
    {
        var browser = await AdminAsync("pages-profile");

        var (_, page) = await browser.GetAsync("/Account/Profile");
        var response = await browser.PostFormAsync("/Account/Profile", "/Account/Profile", new()
        {
            ["Username"] = "pages-profile", ["Email"] = "typed@example.com",
            ["CurrentPassword"] = "not-it", ["NewPassword"] = "a-new-password", ["ConfirmPassword"] = "a-new-password",
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Contains("How you sign in", page);
        Assert.Contains("Matcad password", page);
        Assert.Contains("Not set up", page); // no MatIdentity in the tests
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("The current password is not correct.", FieldOf(body, "CurrentPassword"));
        Assert.Contains("value=\"typed@example.com\"", body);
    }

    // ---- sign-in, portal, error pages ---------------------------------------------------------------

    [Fact]
    public async Task A_held_back_sign_in_says_it_is_a_pause_not_a_wrong_password()
    {
        using var site = new MatcadFactory();
        var browser = new Browser(site);
        for (var i = 0; i < LoginAttemptTracker.MaxPerAccountOnClient; i++)
            await browser.LoginAsync("pages-throttled", "wrong-" + i);

        var held = await browser.LoginAsync("pages-throttled", "wrong-again");
        var body = await held.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.TooManyRequests, held.StatusCode);
        Assert.Contains("id=\"login-throttled\"", body);
        Assert.Contains("Sign-in paused", body);
        Assert.DoesNotContain("id=\"login-error\"", body);
    }

    [Fact]
    public async Task The_portal_links_its_files_with_the_version_and_a_signed_in_browser_sees_who_and_the_way_out()
    {
        Store.UpsertAuthentication(new AuthenticationConfig
        {
            Name = "Pages portal", Type = AuthType.Matcad,
            Users = [new BasicAuthUser { Username = "kunde", PasswordHash = BCrypt.Net.BCrypt.HashPassword("kunde-password-9") }],
        }, null);
        var id = Store.Authentications.Single(a => a.Name == "Pages portal").Id;
        var browser = new Browser(factory);
        var url = $"/auth/portal?auth={id}";

        var (_, anonymous) = await browser.GetAsync(url);
        await browser.PostFormAsync(url, url, new() { ["Auth"] = id.ToString(), ["Username"] = "kunde", ["Password"] = "kunde-password-9" });
        var (_, signedIn) = await browser.GetAsync(url);

        var version = Uri.EscapeDataString(Ui.Version);
        Assert.Contains($"href=\"/auth/ui/matui.css?v={version}\"", anonymous);
        Assert.Contains($"src=\"/auth/ui/matui.js?v={version}\"", anonymous);
        Assert.Contains($"href=\"/auth/css/matcad.css?v={version}\"", anonymous);
        Assert.DoesNotContain("portal-session", anonymous);
        Assert.Contains("id=\"portal-session\"", signedIn);
        Assert.Contains("<strong class=\"mat-text-break\">kunde</strong>", signedIn);
        Assert.Contains("Sign in as someone else", signedIn);
        var (css, _) = await browser.GetAsync($"/auth/ui/matui.css?v={version}");
        Assert.Contains("immutable", css.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task The_error_pages_are_the_card_of_the_sign_in_with_the_status_in_words()
    {
        var browser = await AdminAsync();

        var (missing, notFound) = await browser.GetAsync("/no-such-page-here");
        var (_, error) = await browser.GetAsync("/Error");

        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains("class=\"mat-auth__brand\"", notFound);
        Assert.Contains("Error 404", notFound);
        Assert.Contains("<h1>Not found</h1>", notFound);
        Assert.Contains("class=\"mat-auth__brand\"", error);
        Assert.Contains("Request id", error);
    }
}
