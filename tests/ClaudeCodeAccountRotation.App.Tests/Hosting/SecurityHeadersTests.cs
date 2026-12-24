namespace ClaudeCodeAccountRotation.App.Tests.Hosting;

public sealed class SecurityHeadersTests(SecurityHeadersHost host) : IClassFixture<SecurityHeadersHost>
{
    [Theory]
    [InlineData("/")]
    [InlineData("/app.js")]
    [InlineData("/app.css")]
    [InlineData("/modules/boot.js")]
    [InlineData("/modules/views.css")]
    [InlineData("/modules/drawer.css")]
    [InlineData("/modules/overlays.css")]
    [InlineData("/modules/fleet-peers.css")]
    [InlineData("/modules/fleet-api.js")]
    [InlineData("/modules/fleet-domain.js")]
    [InlineData("/modules/views/fleet-peers.js")]
    [InlineData("/modules/views/burn-view.js")]
    [InlineData("/fonts/poppins-400.woff2")]
    public async Task ThePageAndItsAssetsCarryTheContentSecurityPolicyAndNosniff(string path)
    {
        using HttpClient client = host.CreateClient();

        using HttpResponseMessage response = await client.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);

        response.IsSuccessStatusCode.ShouldBeTrue();
        Header(response, "Content-Security-Policy").ShouldBe("default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'");
        Header(response, "X-Content-Type-Options").ShouldBe("nosniff");
    }

    private static string Header(HttpResponseMessage response, string name)
    {
        if (response.Headers.TryGetValues(name, out IEnumerable<string>? values))
        {
            return values.Single();
        }

        return response.Content.Headers.TryGetValues(name, out IEnumerable<string>? content)
            ? content.Single()
            : throw new InvalidOperationException("missing header " + name);
    }
}

public sealed class SecurityHeadersHost : IAsyncDisposable
{
    private readonly AppFactory _factory = new();

    public HttpClient CreateClient() => _factory.CreateClient();

    public ValueTask DisposeAsync() => _factory.DisposeAsync();
}
