using System.Net;
using Matcad.Config;
using Matcad.Data;
using Matcad.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Matcad.Tests;

/// <summary>The routes list says when each route last got a request (the dashboard showed it before the rework; the list is where a route is looked at now).</summary>
public sealed class RouteLastRequestTests(MatcadFactory factory) : IClassFixture<MatcadFactory>
{
    [Fact]
    public async Task The_routes_list_shows_the_last_request_of_a_route_and_nothing_for_a_quiet_one()
    {
        var store = factory.Services.GetRequiredService<ConfigStore>();
        var settings = store.Settings.Clone();
        settings.SetupCompleted = true;
        store.SaveSettings(settings);
        store.UpsertRoute(new RouteConfig { Host = "busy.last-request.example", Upstream = "http://a:80", Enabled = true }, null);
        store.UpsertRoute(new RouteConfig { Host = "quiet.last-request.example", Upstream = "http://b:80", Enabled = true }, null);
        var at = DateTimeOffset.UtcNow.AddMinutes(-7);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MatcadDbContext>();
            db.RequestLogs.Add(new RequestLog
            {
                Host = "busy.last-request.example", Path = "/", Method = "GET", Status = 200, RemoteIp = "10.0.0.1", Timestamp = at.ToUnixTimeMilliseconds()
            });
            await db.SaveChangesAsync();
        }
        var auth = factory.Services.CreateScope().ServiceProvider.GetRequiredService<AuthService>();
        if (await auth.FindByLogin("last-request-admin") == null)
            await auth.CreateUser("last-request-admin", null, "last-request-password", UserRole.Admin, null);
        var browser = new Browser(factory);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.LoginAsync("last-request-admin", "last-request-password")).StatusCode);

        var (response, html) = await browser.GetAsync("/Routes?q=last-request");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // The row of a route: the list shows its first label in the name cell, the whole host in its links.
        string RowOf(string host)
        {
            var inside = html.IndexOf(host, StringComparison.Ordinal);
            var start = html.LastIndexOf("<tr", inside, StringComparison.Ordinal);
            return html[start..html.IndexOf("</tr>", inside, StringComparison.Ordinal)];
        }
        Assert.Contains($"<td data-label=\"Last request\" class=\"mc-route__last mat-nowrap\"><time data-local=\"ago\" datetime=\"{at.UtcDateTime:yyyy-MM-ddTHH:mm:ss}Z\">", RowOf("busy.last-request.example"));
        Assert.DoesNotContain("<time", RowOf("quiet.last-request.example"));
    }
}
