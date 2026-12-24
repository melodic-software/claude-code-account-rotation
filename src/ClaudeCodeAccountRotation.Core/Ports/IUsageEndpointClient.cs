using System.Text.Json;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.Core.Ports;

public interface IUsageEndpointClient
{
    Task<Result<JsonDocument, UsageReadFailure>> ReadUsageAsync(string accessToken, CancellationToken cancellationToken);
}
