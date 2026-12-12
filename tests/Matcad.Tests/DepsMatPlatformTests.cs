using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Matcad.Data;
using Matcad.Services;
using MatPlatform;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Matcad.Tests;

/// <summary>MatPlatform 2.4: the quotas endpoint is there (Matcad counts nothing per person, so it knows nobody).</summary>
public sealed class DepsMatPlatformTests(PlatformFactory site) : IClassFixture<PlatformFactory>
{
    [Fact]
    public async Task The_definition_lists_the_quotas_endpoint()
    {
        using var doc = JsonDocument.Parse(await site.Api(null).GetStringAsync("/api"));

        Assert.Contains("/api/quotas", doc.RootElement.GetProperty("endpoints").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task The_quotas_of_a_person_are_404_with_the_key_and_401_without()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await site.Api().GetAsync("/api/quotas/x")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await site.Api(null).GetAsync("/api/quotas/x")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await site.Api("wrong-key").GetAsync("/api/quotas/x")).StatusCode);
    }
}

/// <summary>What MatIdentity said about a person (MatPlatform's <c>people.json</c>) is kept at the sign-in and goes when the account is deleted.</summary>
public sealed class DepsMatAccessTests(IdentityFactory site) : IClassFixture<IdentityFactory>
{
    [Fact]
    public async Task Deleting_a_user_forgets_what_MatIdentity_said_about_them()
    {
        var access = site.Services.GetRequiredService<MatAccess>();
        var people = Path.Combine(site.Services.GetRequiredService<MatPlatformOptions>().DataDirectory!, "matplatform", MatAccess.FileName);
        await SignInThroughIdentityAsync(new MatIdentityPerson("sub-deps-ida", null, "Ida", "ida", null, "id.token", new ClaimsPrincipal()) { EmailVerified = true });
        await SignInThroughIdentityAsync(new MatIdentityPerson("sub-deps-jan", null, "Jan", "jan", null, "id.token", new ClaimsPrincipal()) { EmailVerified = true });
        Assert.NotNull(await access.GetAsync("sub-deps-ida"));
        Assert.Contains("sub-deps-ida", await File.ReadAllTextAsync(people), StringComparison.Ordinal);

        using (var scope = site.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MatcadDbContext>();
            var ida = await db.Users.AsNoTracking().SingleAsync(u => u.ExternalSubject == "sub-deps-ida");
            await scope.ServiceProvider.GetRequiredService<AuthService>().DeleteUser(ida.Id);
        }

        Assert.Null(await access.GetAsync("sub-deps-ida"));
        Assert.DoesNotContain("sub-deps-ida", await File.ReadAllTextAsync(people), StringComparison.Ordinal);
        Assert.NotNull(await access.GetAsync("sub-deps-jan"));
    }

    private async Task SignInThroughIdentityAsync(MatIdentityPerson person)
    {
        using var scope = site.Services.CreateScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        http.Request.Scheme = "http";
        http.Request.Host = new HostString("localhost");
        await MatIdentitySignIn.CompleteSignInAsync(http, person);
    }
}
