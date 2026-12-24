using System.Net;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.App.Tests.Adapters;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Tests.Hosting;

public sealed class OutboundClientLoggingTests
{
    private const string AccessToken = "an-access-token-that-must-never-be-logged";
    private const string UserAgent = "claude-code-account-rotation/1.2.3 (+https://example.invalid)";
    private const string NoHeaderValueInLogs =
        "No header value may reach a log line. Log no header yourself, and remove any RedactLoggedHeaders call: it shows every header it does not name, and the default redacts them all. Adding names to its list is not a fix.";

    [Fact]
    public async Task NoHeaderValueReachesALogLine()
    {
        using AppFactory.LogSink logs = new();
        using RecordingHandler handler = new(RecordingHandler.Json(HttpStatusCode.OK, """{"limits":[]}"""));
        await using ServiceProvider provider = BuildProvider(logs, handler);
        IUsageEndpointClient client = provider.GetRequiredService<IUsageEndpointClient>();

        (await client.ReadUsageAsync(AccessToken, TestContext.Current.CancellationToken)).Value.Dispose();

        logs.Lines.ShouldContain(line => line.Contains("Authorization", StringComparison.Ordinal));
        logs.Lines.ShouldAllBe(line => !line.Contains(AccessToken, StringComparison.Ordinal), NoHeaderValueInLogs);
        logs.Lines.ShouldAllBe(line => !line.Contains(UserAgent, StringComparison.Ordinal), NoHeaderValueInLogs);
    }

    [Fact]
    public async Task NoAdminKeyReachesALogLine()
    {
        string adminKey = "sk-ant-" + "admin01-planted-admin-key-9f2b";
        using AppFactory.LogSink logs = new();
        using RecordingHandler handler = new(RecordingHandler.Json(HttpStatusCode.OK, """{"data":[],"has_more":false,"first_id":null,"last_id":null}"""));
        await using ServiceProvider provider = BuildProvider(logs, handler);
        IAdminApiKeysClient client = provider.GetRequiredService<IAdminApiKeysClient>();

        (await client.ListAsync(adminKey, TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();

        handler.Requests.Single().Headers.GetValues("x-api-key").Single().ShouldBe(adminKey);
        logs.Lines.ShouldContain(line => line.Contains("x-api-key", StringComparison.Ordinal));
        logs.Lines.ShouldAllBe(line => !line.Contains(adminKey, StringComparison.Ordinal), NoHeaderValueInLogs);
    }

    private static ServiceProvider BuildProvider(AppFactory.LogSink logs, RecordingHandler handler)
    {
        ServiceCollection services = new();
        services.AddLogging(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);
            builder.AddProvider(logs);
        });
        AppComposition.AddOutboundClients(services, UserAgent);
        OutboundHandlerStub.Install(services, handler);
        return services.BuildServiceProvider();
    }
}
