using System.Text.Json.Nodes;

namespace ClaudeCodeAccountRotation.Core.Ports;

public interface ILiveUsageReader
{
    Task<Result<LiveUsageAnswer, string>> ReadAsync(CancellationToken cancellationToken);
}

public sealed record LiveUsageAnswer(JsonObject Body, DateTimeOffset CapturedAt);
