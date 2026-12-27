using System.Text.Json.Nodes;

namespace ClaudeCodeAccountRotation.App.Adapters.Peers;

internal sealed record ImportRequestBody(string? Email, string? ClaimedPath, string? Fingerprint, JsonObject? Account, string? ExportPath);

internal sealed record ImportCommitBody(string? Email);

internal sealed record ImportAnswerView(string? ExportedFingerprint, string? Outgoing, bool AlreadyImported, ImportResultView? Result);

internal sealed record ImportResultView(string? Outgoing, string? OutgoingFingerprint, JsonObject? OutgoingAccount, bool AlreadyImported);

internal sealed record ImportStatusView(
    bool Imported,
    string? JournalStep,
    string? LiveFingerprint,
    JsonObject? LiveAccountBlock,
    string Detail,
    DateTimeOffset? LoginExpiresAt = null);

internal sealed record FollowerDashboardView(
    string Role,
    string Side,
    string? LiveAccount,
    string? LiveFingerprint,
    string? ImportJournalStep,
    string? Version,
    JsonObject? LiveAccountBlock,
    TeeView? Tee = null,
    DateTimeOffset? LoginExpiresAt = null,
    bool LiveLoginDead = false,
    int? ProtocolVersion = null);

internal sealed record LogOutView(bool LoggedOut, string Detail);

internal sealed record UsageReadBody(string? Email, string? Fingerprint);

internal sealed record UsageReadView(string Outcome, JsonObject? Body, double? RetryAfterSeconds, string Detail, DateTimeOffset? CapturedAt = null);

internal sealed record TeeView(
    DateTimeOffset CapturedAt,
    string? Account,
    double? FiveHourPercent,
    DateTimeOffset? FiveHourResetsAt,
    double? SevenDayPercent,
    DateTimeOffset? SevenDayResetsAt);
