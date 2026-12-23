using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;

namespace MatTicket.Tests.Integration;

/// <summary>
/// The real app against a real PostgreSQL. Runs when MATTICKET_TEST_DB names a server ("Host=localhost;Port=2742;Username=matticket;Password=matticket"),
/// as the CI does; skipped otherwise. Every run uses a database of its own.
/// </summary>
[Collection("app")]
public sealed class AppTests : IClassFixture<AppFactory>
{
    private readonly AppFactory _factory;

    public AppTests(AppFactory factory) => _factory = factory;

    private HttpClient Client() => _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    [DbFact]
    public async Task The_app_starts_and_asks_for_the_first_administrator()
    {
        var client = Client();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        var start = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        Assert.Equal("/Account/Setup", start.Headers.Location?.OriginalString);
    }

    [DbFact]
    public async Task Crawlers_only_see_what_is_public()
    {
        var client = Client();
        var robots = await client.GetStringAsync("/robots.txt");
        Assert.Contains("Disallow: /", robots);
        Assert.Contains("Allow: /hilfe", robots);
        var llms = await client.GetStringAsync("/llms.txt");
        Assert.StartsWith("# ", llms);
    }

    [DbFact]
    public async Task Pages_send_a_strict_content_security_policy()
    {
        var response = await Client().GetAsync("/health");
        Assert.Contains("script-src 'self'", response.Headers.GetValues("Content-Security-Policy").Single());
    }
}
