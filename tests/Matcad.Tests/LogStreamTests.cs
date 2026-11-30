using System.Net;
using System.Text.Json;
using Matcad.Config;
using Matcad.Data;
using Matcad.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Matcad.Tests;

/// <summary>The whole app on a temp data folder, with the live stream checking its session and the setting every second.</summary>
public sealed class LiveLogFactory : WebApplicationFactory<Program>
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "matcad-tests-" + Guid.NewGuid().ToString("N")[..8]);

    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        builder.UseSetting(Microsoft.AspNetCore.Hosting.WebHostDefaults.EnvironmentKey, "Production");
        builder.UseSetting("Matcad:DataDir", _folder);
        builder.UseSetting("Matcad:ConfigDir", Path.Combine(_folder, "config"));
        builder.UseSetting("Matcad:CaddyLogDir", Path.Combine(_folder, "caddy-logs"));
        builder.UseSetting("Matcad:ApiKey", MatcadFactory.ApiKey);
        builder.UseSetting("Matcad:Caddy:AdminUrl", "http://127.0.0.1:1");
        builder.UseSetting("Matcad:LiveLogCheckSeconds", "1");
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing) return;
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { /* temp folder */ }
    }
}

/// <summary>The two switches of the logs in the app: the live stream, the pages, the platform tile.</summary>
public sealed class LogStreamTests(LiveLogFactory factory) : IClassFixture<LiveLogFactory>
{
    private ConfigStore Store => factory.Services.GetRequiredService<ConfigStore>();

    private void Logs(bool history, bool live)
    {
        var settings = Store.Settings;
        settings.SetupCompleted = true;
        settings.RequestLogEnabled = history;
        settings.LiveLogEnabled = live;
        Store.SaveSettings(settings);
    }

    private async Task<Browser> SignedInAsync(string name, UserRole role = UserRole.User)
    {
        var auth = factory.Services.CreateScope().ServiceProvider.GetRequiredService<AuthService>();
        if (await auth.FindByLogin(name) == null)
            await auth.CreateUser(name, null, name + "-password", role, null);
        var browser = new Browser(factory);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.LoginAsync(name, name + "-password")).StatusCode);
        return browser;
    }

    /// <summary>Reads the stream until it ends or <paramref name="timeout"/> passes; true when it ended.</summary>
    private static async Task<(bool Ended, string Text)> ReadToEndAsync(HttpResponseMessage response, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        var stream = await response.Content.ReadAsStreamAsync();
        var text = new System.Text.StringBuilder();
        var buffer = new byte[4096];
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer, cts.Token);
                if (read == 0) return (true, text.ToString());
                text.Append(System.Text.Encoding.UTF8.GetString(buffer, 0, read));
            }
        }
        catch (OperationCanceledException)
        {
            return (false, text.ToString());
        }
    }

    [Fact]
    public async Task With_the_live_log_off_the_stream_is_refused_with_204()
    {
        Logs(history: true, live: false);
        var browser = await SignedInAsync("stream-off");

        var response = await browser.Client.GetAsync("/logs/stream", HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Logs(history: true, live: true);
    }

    [Fact]
    public async Task Switching_the_live_log_off_ends_an_open_stream_with_the_off_event()
    {
        Logs(history: true, live: true);
        var browser = await SignedInAsync("stream-switch");
        var response = await browser.Client.GetAsync("/logs/stream", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        Logs(history: true, live: false);
        var (ended, text) = await ReadToEndAsync(response, TimeSpan.FromSeconds(10));

        Assert.True(ended);
        Assert.Contains("event: off\ndata: off\n\n", text);
        Logs(history: true, live: true);
    }

    [Fact]
    public async Task The_stream_ends_with_the_session()
    {
        Logs(history: true, live: true);
        var browser = await SignedInAsync("stream-deleted");
        var response = await browser.Client.GetAsync("/logs/stream", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using (var scope = factory.Services.CreateScope())
        {
            var auth = scope.ServiceProvider.GetRequiredService<AuthService>();
            await auth.DeleteUser((await auth.FindByLogin("stream-deleted"))!.Id);
        }
        var (ended, text) = await ReadToEndAsync(response, TimeSpan.FromSeconds(10));

        Assert.True(ended);
        Assert.DoesNotContain("event: off", text); // not "off": the session is gone
    }

    [Fact]
    public async Task The_settings_switch_the_logs_keep_the_retention_and_caddy_follows()
    {
        Logs(history: true, live: true);
        var settings = Store.Settings;
        settings.LogRetentionDays = 12;
        settings.LogRetentionMaxRows = 3456;
        Store.SaveSettings(settings);
        var browser = await SignedInAsync("log-admin", UserRole.Admin);

        // No retention fields in the post (a field the page hides is not sent): the stored values stay.
        var response = await browser.PostFormAsync("/Settings", "/Settings", new()
        {
            ["PortalMode"] = "inline", ["RequestLogEnabled"] = "false", ["LiveLogEnabled"] = "false", ["SystemRouteEnabled"] = "true",
        });

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.False(Store.Settings.RequestLogEnabled);
        Assert.False(Store.Settings.LiveLogEnabled);
        Assert.Equal(12, Store.Settings.LogRetentionDays);
        Assert.Equal(3456, Store.Settings.LogRetentionMaxRows);
        var caddy = JsonDocument.Parse(factory.Services.GetRequiredService<CaddyService>().BuildJson()).RootElement;
        Assert.False(caddy.GetProperty("logging").GetProperty("logs").TryGetProperty("access", out _));

        var (_, html) = await browser.GetAsync("/Settings?tab=logs");
        Assert.Matches("<input(?=[^>]*id=\"RequestLogEnabled\")(?![^>]*checked)[^>]*>", html);
        Assert.Matches("<input(?=[^>]*id=\"LiveLogEnabled\")(?![^>]*checked)[^>]*>", html);
        Assert.Contains("form=\"clear-request-log\"", html);
        Assert.Contains("value=\"12\"", html); // the retention stays visible and filled
        Logs(history: true, live: true);
    }

    [Fact]
    public async Task Deleting_the_stored_requests_empties_the_log()
    {
        Logs(history: true, live: true);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MatcadDbContext>();
            db.RequestLogs.Add(new RequestLog { Host = "a.example.com", Path = "/", Method = "GET", Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
            await db.SaveChangesAsync();
        }
        var browser = await SignedInAsync("log-admin", UserRole.Admin);
        var (_, page) = await browser.GetAsync("/Settings?tab=logs");
        Assert.Matches("data-confirm=\"Delete all [1-9][0-9,.]* stored requests", page);

        var response = await browser.PostFormAsync("/Settings", "/Settings?handler=ClearRequestLog", new());

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        using var check = factory.Services.CreateScope();
        Assert.Equal(0, await check.ServiceProvider.GetRequiredService<MatcadDbContext>().RequestLogs.CountAsync());
    }

    [Fact]
    public async Task The_pages_say_when_a_log_is_off()
    {
        var browser = await SignedInAsync("log-pages");

        Logs(history: false, live: false);
        var (_, dashboard) = await browser.GetAsync("/");
        var (_, statistics) = await browser.GetAsync("/Statistics");
        Logs(history: true, live: true);
        var (_, dashboardOn) = await browser.GetAsync("/");

        Assert.DoesNotContain("id=\"log-stream\"", dashboard); // no stream is opened
        Assert.Contains("The live log is off", dashboard);
        Assert.Contains("The request history is off", dashboard);
        Assert.Contains("The request history is off", statistics);
        Assert.Contains("id=\"log-stream\"", dashboardOn);
        Assert.DoesNotContain("The live log is off", dashboardOn);
    }

    [Fact]
    public async Task The_platform_tile_says_that_it_does_not_know_when_both_logs_are_off()
    {
        var api = factory.CreateClient();
        api.DefaultRequestHeaders.Add("X-Api-Key", MatcadFactory.ApiKey);

        Logs(history: false, live: false);
        using var off = JsonDocument.Parse(await api.GetStringAsync("/api/state"));
        Logs(history: false, live: true);
        using var live = JsonDocument.Parse(await api.GetStringAsync("/api/state"));
        Logs(history: true, live: true);

        var tile = off.RootElement.GetProperty("values").GetProperty("upstreamErrors");
        Assert.Equal(JsonValueKind.Null, tile.GetProperty("value").ValueKind);
        Assert.Equal("Request log off", tile.GetProperty("text").GetString());
        Assert.Equal(0, live.RootElement.GetProperty("values").GetProperty("upstreamErrors").GetProperty("value").GetInt32());
    }
}
