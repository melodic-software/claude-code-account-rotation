using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Tests.Adapters;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

public sealed class CallerBrowserLoginTests
{
    private const string ParkedEmail = "parked@example.com";
    private const string Code = "caller-auth-code#state-1";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("query")]
    [InlineData("body")]
    public async Task LoginWithCallerBrowserTargetSkipsLocalLauncherReturnsSignInUrlAndAcceptsCode(string mode)
    {
        await using AppFactory factory = await RosteredAsync(Token);
        factory.LoginChild.OnCode = LoginChildScript.CompleteLoginAsync;
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage startedResponse = mode == "query"
            ? await client.PostAsync(new Uri($"/api/accounts/{Uri.EscapeDataString(ParkedEmail)}/login?browserTarget=caller", UriKind.Relative), content: null, Token)
            : await client.PostAsJsonAsync(new Uri($"/api/accounts/{Uri.EscapeDataString(ParkedEmail)}/login", UriKind.Relative), new { browserTarget = "caller" }, Token);

        startedResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject started = (await startedResponse.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        factory.Browser.Launched.ShouldBeEmpty();
        started["signInUrl"]!.GetValue<string>().ShouldContain("authorize");
        started["browserError"].ShouldBeNull();

        string id = started["id"]!.GetValue<string>();
        using HttpResponseMessage codeResponse = await client.PostAsJsonAsync(
            new Uri($"/api/login-sessions/{Uri.EscapeDataString(id)}/code", UriKind.Relative),
            new { code = Code },
            Token);
        codeResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject completed = (await codeResponse.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        completed["state"]!.GetValue<string>().ShouldBe(nameof(LoginSessionState.Completed));
    }

    [Fact]
    public async Task LoginWithInvalidBrowserTargetReturns400()
    {
        await using AppFactory factory = await RosteredAsync(Token);
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(
            new Uri($"/api/accounts/{Uri.EscapeDataString(ParkedEmail)}/login?browserTarget=remote", UriKind.Relative),
            content: null,
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        factory.Browser.Launched.ShouldBeEmpty();
    }

    [Fact]
    public async Task LoginWithChunkedJsonCallerBrowserTargetSkipsLocalLauncher()
    {
        await using AppFactory factory = await RosteredAsync(Token);
        using HttpClient client = factory.CreateMutatingClient();
        using MemoryStream stream = new(System.Text.Encoding.UTF8.GetBytes("""{"browserTarget":"caller"}"""));
        using StreamContent chunked = new(stream);
        chunked.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        using HttpRequestMessage request = new(HttpMethod.Post, new Uri($"/api/accounts/{Uri.EscapeDataString(ParkedEmail)}/login", UriKind.Relative))
        {
            Content = chunked,
        };
        request.Headers.TransferEncodingChunked = true;

        using HttpResponseMessage response = await client.SendAsync(request, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject started = (await response.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        factory.Browser.Launched.ShouldBeEmpty();
        started["signInUrl"]!.GetValue<string>().ShouldContain("authorize");
        started["browserError"].ShouldBeNull();
    }

    [Fact]
    public async Task CiTokenWithCallerBrowserTargetSkipsLocalLauncherAndReturnsSignInUrl()
    {
        await using AppFactory factory = await RosteredAsync(Token);
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            new Uri($"/api/accounts/{Uri.EscapeDataString(ParkedEmail)}/ci-token", UriKind.Relative),
            new { secretName = "CLAUDE_CODE_OAUTH_TOKEN", organization = "octo", visibility = "private", browserTarget = "caller" },
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject started = (await response.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        factory.Browser.Launched.ShouldBeEmpty();
        started["signInUrl"]!.GetValue<string>().ShouldContain("authorize");
        started["browserError"].ShouldBeNull();
    }

    [Fact]
    public async Task CiTokenWithInvalidBrowserTargetReturns400()
    {
        await using AppFactory factory = await RosteredAsync(Token);
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            new Uri($"/api/accounts/{Uri.EscapeDataString(ParkedEmail)}/ci-token", UriKind.Relative),
            new { secretName = "CLAUDE_CODE_OAUTH_TOKEN", organization = "octo", visibility = "private", browserTarget = "invalid" },
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        factory.Browser.Launched.ShouldBeEmpty();
    }

    private static async Task<AppFactory> RosteredAsync(CancellationToken cancellationToken)
    {
        AppFactory factory = new();
        factory.Cli.Email = ParkedEmail;
        using HttpClient client = factory.CreateMutatingClient();
        using HttpResponseMessage added = await client.PostAsJsonAsync(
            new Uri("/api/accounts", UriKind.Relative),
            new { email = ParkedEmail, browser = "chrome", browserProfileDirectory = "Profile 1" },
            cancellationToken);
        added.StatusCode.ShouldBe(HttpStatusCode.OK);
        return factory;
    }
}
