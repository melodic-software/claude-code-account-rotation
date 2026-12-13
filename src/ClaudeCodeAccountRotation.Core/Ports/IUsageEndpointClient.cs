using System.Text.Json;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.Core.Ports;

/// <summary>
/// The one read the tool makes of Anthropic's usage endpoint: on demand,
/// every fifteen minutes for the accounts that back a CI role, and once for a
/// roster account after its usage window resets. The body comes back unparsed so
/// <see cref="UsageResponseParser"/> stays a pure function over it.
/// </summary>
public interface IUsageEndpointClient
{
    Task<Result<JsonDocument, UsageReadFailure>> ReadUsageAsync(string accessToken, CancellationToken cancellationToken);
}
