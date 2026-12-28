using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.Core.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Observability;

internal sealed class OtlpCapture : IDisposable
{
    private readonly PostCaptureHandler _handler;

    public OtlpCapture(AppTelemetry owner, ObservabilityOptions? options = null, TimeProvider? clock = null)
    {
        _handler = new PostCaptureHandler((uri, body) => Posted.Add((uri, body)));
        Exporter = new OtlpJsonExporter(
            options ?? new ObservabilityOptions(OtlpEndpoint: "http://127.0.0.1:4318"),
            NullLogger<OtlpJsonExporter>.Instance,
            environment: static _ => null,
            clientFactory: () => new HttpClient(_handler, disposeHandler: false),
            clock: clock,
            owner: owner);
    }

    public OtlpJsonExporter Exporter { get; }

    public List<(Uri Uri, string Body)> Posted { get; } = [];

    public string Body(string signalPath) =>
        Posted.Single(post => post.Uri.AbsolutePath.EndsWith(signalPath, StringComparison.Ordinal)).Body;

    public void Dispose()
    {
        Exporter.Dispose();
        _handler.Dispose();
    }
}
