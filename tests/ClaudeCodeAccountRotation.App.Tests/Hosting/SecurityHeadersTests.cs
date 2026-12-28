namespace ClaudeCodeAccountRotation.App.Tests.Hosting;

public sealed class SecurityHeadersTests
{
    [Fact]
    public async Task ThePageAndItsAssetsCarryTheContentSecurityPolicyAndNosniff()
    {
        await using AppFactory factory = new();
        using HttpClient client = factory.CreateClient();
        string root = Path.Combine(RepositoryFiles.Root, "src", "ClaudeCodeAccountRotation.App", "wwwroot");
        IEnumerable<string> assets = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(static path => Path.GetExtension(path) is ".js" or ".css" or ".woff2")
            .Select(path => "/" + Path.GetRelativePath(root, path).Replace('\\', '/'));

        foreach (string path in assets.Prepend("/"))
        {
            using HttpResponseMessage response = await client.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);
            response.IsSuccessStatusCode.ShouldBeTrue(path);
            Header(response, "Content-Security-Policy").ShouldBe("default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'", path);
            Header(response, "X-Content-Type-Options").ShouldBe("nosniff", path);
        }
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
