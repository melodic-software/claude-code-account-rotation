namespace ClaudeCodeAccountRotation.Core.Configuration;

/// <summary>
/// Configurable bounded local log retention, diagnostics ring-buffer capacity,
/// and opt-in OpenTelemetry OTLP export settings.
/// </summary>
public sealed record ObservabilityOptions(
    long LogMaxFileBytes = ObservabilityOptions.DefaultLogMaxFileBytes,
    int LogMaxFiles = ObservabilityOptions.DefaultLogMaxFiles,
    int DiagnosticsRingCapacity = ObservabilityOptions.DefaultDiagnosticsRingCapacity,
    string? OtlpEndpoint = null,
    bool HashAccountEmailsInMetrics = true)
{
    public const long DefaultLogMaxFileBytes = 5 * 1024 * 1024;

    public const long MinLogMaxFileBytes = 64 * 1024;

    public const long MaxLogMaxFileBytes = 100 * 1024 * 1024;

    public const int DefaultLogMaxFiles = 7;

    public const int MinLogMaxFiles = 1;

    public const int MaxLogMaxFiles = 30;

    public const int DefaultDiagnosticsRingCapacity = 250;

    public const int MinDiagnosticsRingCapacity = 10;

    public const int MaxDiagnosticsRingCapacity = 10_000;

    public static ObservabilityOptions Default { get; } = new();

    public static bool TryParseOtlpEndpoint(string? raw, out Uri? uri) =>
        CiAutomationOptions.TryParseWebhookUrl(raw, out uri);
}
