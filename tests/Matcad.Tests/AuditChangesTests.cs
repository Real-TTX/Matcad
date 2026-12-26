using Matcad.Config;
using Matcad.Data;
using Matcad.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Matcad.Tests;

/// <summary>What the audit log says about a change: names of fields, never a value.</summary>
public sealed class ObjectChangesTests
{
    [Fact]
    public void A_route_names_its_fields_in_the_words_of_its_page()
    {
        var before = new RouteConfig { Host = "old.example.org", Name = "old.example.org", Upstream = "a:80", AuthenticationId = 2, RequireHeader = new() { Name = "X-Edge", Value = "one-secret" }, AllowedIps = ["10.0.0.0/8"] };
        var after = new RouteConfig
        {
            Host = "new.example.org", Name = "new.example.org", Upstream = "b:80", RequireHeader = new() { Name = "X-Edge", Value = "two-secret" }, Enabled = false,
            Hsts = true, HealthPath = "/health", HealthIntervalSeconds = 10, Region = new RegionPolicy { Mode = RegionModes.Off }, Id = 7, UpdateUserId = 3,
        };

        var names = ObjectChanges.Between(before, after);

        Assert.Equal(["Host (was old.example.org)", "Target", "Authentication removed", "Required header", "Allowed IP addresses removed", "Country rule", "HSTS", "Health check"],
            names.OrderBy(n => Array.IndexOf(["Host (was old.example.org)", "Target", "Authentication removed", "Required header", "Allowed IP addresses removed", "Country rule", "HSTS", "Health check"], n)));
        Assert.DoesNotContain(names, n => n.Contains("secret") || n.Contains("b:80") || n.Contains("/health"));
        Assert.Empty(ObjectChanges.Between(before, before));
    }

    [Fact]
    public void Every_stored_property_of_a_route_has_a_word()
    {
        // A property that is named by itself is allowed (nothing is missing), but the page has words for all of them today.
        string[] own = [nameof(RouteConfig.Id), nameof(RouteConfig.CreateDate), nameof(RouteConfig.CreateUserId), nameof(RouteConfig.UpdateDate), nameof(RouteConfig.UpdateUserId),
            nameof(RouteConfig.Host), nameof(RouteConfig.Enabled)];
        var before = new RouteConfig { Host = "a.example" };
        foreach (var property in typeof(RouteConfig).GetProperties().Where(p => p.CanWrite && !own.Contains(p.Name)
                     && p.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonIgnoreAttribute), false).Length == 0))
        {
            var after = new RouteConfig { Host = "a.example" };
            var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            object value = type == typeof(string) ? "x" : type == typeof(bool) ? !(bool)property.GetValue(before)! : type == typeof(int) ? 77 : type == typeof(long) ? 77L
                : type == typeof(List<string>) ? new List<string> { "x" } : type == typeof(List<HeaderPair>) ? new List<HeaderPair> { new() } : type == typeof(List<ResponseHeader>) ? new List<ResponseHeader> { new() }
                : type == typeof(List<RouteLocation>) ? new List<RouteLocation> { new() } : Activator.CreateInstance(type)!;
            property.SetValue(after, value);

            var name = Assert.Single(ObjectChanges.Between(before, after));
            Assert.True(name != property.Name || property.Name == nameof(RouteConfig.Name), $"{property.Name} has no word");
        }
    }

    [Fact]
    public void An_authentication_names_its_users_and_a_provider_its_keys()
    {
        BasicAuthUser User(string name, string hash) => new() { Username = name, PasswordHash = hash };
        var before = new AuthenticationConfig { Name = "Family", Users = [User("alex", "h1"), User("bob", "h2"), User("eva", "h3")] };
        var after = new AuthenticationConfig { Name = "Home", Users = [User("alex", "h9"), User("eva", "h3"), User("kim", "h4")], BrandTitle = "Welcome", BrandColor = "#123456" };

        Assert.Equal(["Login page", "Name (was Family)", "Users (kim added, alex new password, bob removed)"], ObjectChanges.Between(before, after).Order());

        var dns = new ProviderConfig { Name = "dns", Credentials = new() { ["api_key"] = "k1", ["user"] = "u" } };
        Assert.Equal("Credentials (api_key, token)", Assert.Single(ObjectChanges.Between(dns,
            new ProviderConfig { Name = "dns", Credentials = new() { ["user"] = "u", ["api_key"] = "k2", ["token"] = "t" } })));
    }
}

/// <summary>The audit log as the store and the accounts write it, and its page.</summary>
public sealed class AuditChangesTests
{
    private static List<string> Entries(QuietFactory site, string kind)
    {
        using var scope = site.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<MatcadDbContext>().AuditEntries.AsNoTracking().Where(e => e.Kind == kind).OrderBy(e => e.Id)
            .Select(e => e.Subject + " | " + e.Action + " | " + e.Actor).ToList();
    }

    [Fact]
    public void The_store_says_what_changed_and_the_switch_is_an_action()
    {
        using var site = new QuietFactory();
        var audit = site.Services.GetRequiredService<AuditLog>();
        Assert.NotNull(audit);
        var route = new RouteConfig { Host = "shop.example.net", Upstream = "a:80", Enabled = true };
        site.Store.UpsertRoute(route, null);

        site.Store.UpsertRoute(new RouteConfig { Id = route.Id, Host = "shop.example.net", Upstream = "b:80", Enabled = false }, null);
        site.Store.UpsertRoute(new RouteConfig { Id = route.Id, Host = "shop.example.net", Upstream = "b:80", Enabled = false }, null); // nothing changed
        var stored = site.Store.Routes.Single();
        stored.Enabled = true; // changed in place: the file knows what was before
        site.Store.UpsertRoute(stored, null);
        site.Store.DeleteRoute(route.Id);

        Assert.Equal(["shop.example.net | created | Matcad", "shop.example.net | disabled | Matcad", "shop.example.net: Target | changed | Matcad",
            "shop.example.net | enabled | Matcad", "shop.example.net | deleted | Matcad"], Entries(site, "Route"));
    }

    [Fact]
    public async Task Accounts_say_who_became_an_administrator_and_what_MatIdentity_did()
    {
        using var site = new QuietFactory();
        using var scope = site.Services.CreateScope();
        var auth = scope.ServiceProvider.GetRequiredService<AuthService>();
        var before = Entries(site, "User").Count;

        var boss = await auth.CreateUser("boss", null, "boss-password", UserRole.Admin, null);
        var kim = await auth.CreateUser("kim", null, "kim-password-1", UserRole.User, null);
        kim.Username = "kimberly";
        kim.Email = "kim@example.org";
        kim.Role = UserRole.Admin;
        await auth.UpdateUser(kim, "kim-password-2", null, boss.Id);
        await auth.UpdateUser(kim, null, null, boss.Id); // nothing changed
        await auth.SignInExternal(new ExternalIdentity("sub-1", "nina@example.org", "Nina", "nina", "user"));
        await auth.SignInExternal(new ExternalIdentity("sub-1", "nina@example.org", "Nina", "nina", "admin"));
        await auth.SignInExternal(new ExternalIdentity("sub-1", "nina@example.org", "Nina", "nina", "admin"));
        await auth.LinkExternal(boss.Id, new ExternalIdentity("sub-2", null, null, null, null));

        var entries = Entries(site, "User").Skip(before).ToList();
        Assert.Equal(["boss: Role (Admin) | created | Matcad", "kim | created | Matcad",
            "kimberly: User name (was kim), E-mail address, Role (Admin), New password | changed | Matcad",
            "nina | created | MatIdentity", "nina: Role (Admin) | changed | MatIdentity", "boss | linked with MatIdentity | MatIdentity"], entries);
        Assert.DoesNotContain(entries, e => e.Contains("example.org") || e.Contains("password-"));
    }

    [Fact]
    public async Task The_page_links_to_what_still_exists_and_finds_without_case()
    {
        using var site = new QuietFactory();
        var admin = await site.SignedInAsync("audit-link-admin", UserRole.Admin);
        var route = new RouteConfig { Host = "Linked.example.net", Upstream = "a:80", Enabled = true };
        site.Store.UpsertRoute(route, null);
        site.Store.UpsertRoute(new RouteConfig { Id = route.Id, Host = "Linked.example.net", Upstream = "b:80", Enabled = true }, null);
        site.Store.UpsertAuthentication(new AuthenticationConfig { Name = "Team: login" }, null);
        var login = site.Store.Authentications.Single().Id;
        var gone = new RouteConfig { Host = "gone_a.example.net", Upstream = "a:80" };
        site.Store.UpsertRoute(gone, null);
        site.Store.DeleteRoute(gone.Id);
        site.Store.UpsertRoute(new RouteConfig { Host = "gonexa.example.net", Upstream = "a:80" }, null);

        var (_, found) = await admin.GetAsync("/Settings/Audit?q=LINKED.example");
        var (_, team) = await admin.GetAsync("/Settings/Audit?q=team%3A");
        var (_, deleted) = await admin.GetAsync("/Settings/Audit?q=gone_a");
        var (_, own) = await admin.GetAsync("/Settings/Audit?kind=Route&subject=example.net");
        Assert.DoesNotContain("inked.example.net", own); // a name that only ends alike is another object
        Assert.Contains("Name: example.net", own);
        var (_, users) = await admin.GetAsync("/Settings/Audit?kind=User");
        var (_, page) = await admin.GetAsync($"/Routes/Edit?id={route.Id}");
        var (_, loginPage) = await admin.GetAsync($"/Authentications/Edit?id={login}");

        Assert.Contains("2 entries", found);
        Assert.Contains($"<span class=\"mat-text-break\"><a href=\"/Routes/Edit?id={route.Id}\">Linked.example.net</a>: Target</span> <span class=\"mat-muted\">changed</span>", found);
        Assert.Contains($"<a href=\"/Authentications/Edit?id={login}\">Team: login</a>", team);
        Assert.Contains("2 entries", deleted); // the underscore is meant as it is
        Assert.DoesNotContain("/Routes/Edit?id=", deleted.Split("<table")[1]);
        Assert.Matches("<a href=\"/Settings/User\\?id=\\d+\">audit-link-admin</a>: Role \\(Admin\\)", users);
        Assert.Contains("href=\"/Settings/Audit?kind=Route&amp;subject=Linked.example.net\"", page);
        Assert.Contains("href=\"/Settings/Audit?kind=Authentication&amp;subject=Team%3A%20login\"", loginPage);
    }
}
