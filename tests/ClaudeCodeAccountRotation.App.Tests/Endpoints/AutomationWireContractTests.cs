using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Cli;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Tests.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.Extensions.DependencyInjection;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

public sealed class AutomationWireContractTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task StatusEtagIgnoresGrowingAgesAndFollowsEveryOtherChange()
    {
        await using var mesh = InProcessPeerMesh.Create();
        using HttpClient client = mesh.Desktop.CreateMutatingClient();
        using HttpResponseMessage added = await client.PostAsJsonAsync(
            new Uri("/api/accounts", UriKind.Relative),
            new { email = "stale@example.com" },
            Token);
        added.StatusCode.ShouldBe(HttpStatusCode.OK);
        DateTimeOffset now = mesh.Desktop.Clock.GetUtcNow();
        mesh.Desktop.Services.GetRequiredService<QuotaState>().RecordSnapshot(new UsageSnapshot(
            AccountEmail.Parse("stale@example.com").Value,
            now.AddHours(-2),
            QuotaSource.OnDemandRefresh,
            [new UsageLimit("seven_day", LimitKind.WeeklyAll, null, 20.1, null, now.AddHours(18), null, IsActive: true)],
            null));

        (string firstEtag, JsonObject first) = await ReadStatusAsync(client);
        mesh.Desktop.Clock.Advance(TimeSpan.FromSeconds(3));
        (string laterEtag, JsonObject later) = await ReadStatusAsync(client);
        mesh.Desktop.Services.GetRequiredService<DiagnosticsRingBuffer>().RecordRefusal("EtagTest", "Refused", "\u00e9chec");
        (string changedEtag, _) = await ReadStatusAsync(client);

        int firstAge = first["stale"]!.AsArray().ShouldHaveSingleItem()!["stalenessSeconds"]!.GetValue<int>();
        int laterAge = later["stale"]!.AsArray().ShouldHaveSingleItem()!["stalenessSeconds"]!.GetValue<int>();
        first["peers"]!.AsArray().ShouldHaveSingleItem()!.AsObject().ContainsKey("syncLagSeconds").ShouldBeTrue();
        laterAge.ShouldBe(firstAge + 3);
        laterEtag.ShouldBe(firstEtag);
        changedEtag.ShouldNotBe(firstEtag);
    }

    [Theory]
    [InlineData("/api/telemetry/ui", "", HttpStatusCode.BadRequest, "request body must be a JSON object")]
    [InlineData("/api/telemetry/ui", "{", HttpStatusCode.BadRequest, "request body must be a valid JSON object")]
    [InlineData("/api/telemetry/ui", "[]", HttpStatusCode.BadRequest, "request body must be a valid JSON object")]
    public async Task UnusableEventBodiesAreRefusedWithTheirOwnMessage(string path, string body, HttpStatusCode status, string error)
    {
        await using var factory = new AppFactory();
        using HttpClient client = factory.CreateMutatingClient();
        using var content = new StringContent(body, Encoding.UTF8, "application/json");

        using HttpResponseMessage response = await client.PostAsync(new Uri(path, UriKind.Relative), content, Token);

        response.StatusCode.ShouldBe(status);
        (await ErrorOfAsync(response)).ShouldBe(error);
    }

    [Theory]
    [InlineData("/api/telemetry/ui", "UI telemetry payload exceeds 16 KB limit", false)]
    [InlineData("/api/telemetry/ui", "UI telemetry payload exceeds 16 KB limit", true)]
    public async Task OversizedEventBodiesAreRefusedWithOrWithoutADeclaredLength(string path, string error, bool chunked)
    {
        await using var factory = new AppFactory();
        using HttpClient client = factory.CreateMutatingClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(path, UriKind.Relative))
        {
            Content = new StringContent("{\"kind\":\"" + new string('x', 17 * 1024) + "\"}", Encoding.UTF8, "application/json"),
        };
        request.Headers.TransferEncodingChunked = chunked;

        using HttpResponseMessage response = await client.SendAsync(request, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        (await ErrorOfAsync(response)).ShouldBe(error);
    }

    [Theory]
    [InlineData("nowhere", "unknown machine 'nowhere'")]
    [InlineData("%20nowhere%20", "unknown machine 'nowhere'")]
    [InlineData("%20", "unknown machine ''")]
    public async Task RefreshingAnUnknownMachineIsNotFound(string machine, string error)
    {
        await using var factory = new AppFactory();
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(
            new Uri("/api/machines/" + machine + "/refresh", UriKind.Relative),
            content: null,
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await ErrorOfAsync(response)).ShouldBe(error);
    }

    [Theory]
    [InlineData(200, "{\"finished\":true,\"email\":\"a@example.com\"}", 200, "{\"finished\":true,\"email\":\"a@example.com\"}")]
    [InlineData(409, "{\"refusal\":\"RateLimited\",\"message\":\"wait\",\"retryAfterSeconds\":30}", 409, "{\"refusal\":\"RateLimited\",\"message\":\"wait\",\"retryAfterSeconds\":30}")]
    [InlineData(202, "", 202, "{}")]
    [InlineData(200, "{\"refreshToken\":\"marker\"}", 502, "{\"error\":\"peer payload failed sanitization check\"}")]
    [InlineData(409, "{\"message\":{\"accessToken\":\"marker\"}}", 502, "{\"error\":\"peer payload failed sanitization check\"}")]
    [InlineData(200, "not json", 502, "{\"error\":\"peer payload failed sanitization check\"}")]
    public async Task PeerRefreshAnswersPassThroughOnlyWhenTheyHoldNoSecretFields(int peerStatus, string peerBody, int status, string body)
    {
        await using var mesh = InProcessPeerMesh.Create();
        mesh.InterceptOperation = (_, _) => new PeerTransportResponse(peerStatus, Encoding.UTF8.GetBytes(peerBody));
        using HttpClient client = mesh.Desktop.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(
            new Uri("/api/machines/" + InProcessPeerMesh.LaptopId.Value + "/refresh", UriKind.Relative),
            content: null,
            Token);

        ((int)response.StatusCode).ShouldBe(status);
        (await response.Content.ReadAsStringAsync(Token)).ShouldBe(body);
    }

    [Theory]
    [InlineData(null, null, "/api/diagnostics")]
    [InlineData(null, 0, "/api/diagnostics")]
    [InlineData(null, 5, "/api/diagnostics?limit=5")]
    [InlineData(" box 1 ", null, "/api/diagnostics?machine=box%201")]
    [InlineData("box&1", 5, "/api/diagnostics?limit=5&machine=box%261")]
    public void DiagnosticsPathPutsTheLimitBeforeTheMachine(string? machine, int? limit, string expected) =>
        CliCommands.BuildDiagnosticsPath(machine, limit).ShouldBe(expected);

    [Theory]
    [InlineData(null, "/api/status")]
    [InlineData(" ", "/api/status")]
    [InlineData(" box 1 ", "/api/status?machine=box%201")]
    public void StatusPathNamesTheMachineOnlyWhenOneIsGiven(string? machine, string expected) =>
        CliCommands.BuildStatusPath(machine).ShouldBe(expected);

    private static async Task<(string Etag, JsonObject Body)> ReadStatusAsync(HttpClient client)
    {
        using HttpResponseMessage response = await client.GetAsync(new Uri("/api/status", UriKind.Relative), Token);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (response.Headers.ETag!.Tag, JsonNode.Parse(await response.Content.ReadAsStringAsync(Token))!.AsObject());
    }

    private static async Task<string> ErrorOfAsync(HttpResponseMessage response) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync(Token))!["error"]!.GetValue<string>();
}
