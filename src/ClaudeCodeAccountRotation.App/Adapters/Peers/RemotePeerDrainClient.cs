using System.Globalization;
using System.Text;
using System.Text.Json;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Adapters.Peers;

/// <summary>
/// <see cref="IPeerDrainClient"/> over <see cref="IPeerTransport"/> driving
/// <c>/api/peer/v2/drain/{prepare,commit,cancel}</c>.
/// </summary>
internal sealed class RemotePeerDrainClient : IPeerDrainClient
{
    private readonly TargetId _target;
    private readonly IPeerTransport _transport;
    private readonly TimeProvider _clock;

    public RemotePeerDrainClient(MachineId machine, IPeerTransport transport, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(clock);
        _target = new TargetId(machine, SideName.Windows);
        _transport = transport;
        _clock = clock;
    }

    public string Name => _target.Machine.Value;

    public Task<Result<PeerDrainPrepareResult, string>> PrepareAsync(CancellationToken cancellationToken) =>
        SendAsync<PeerDrainPrepareResult>("prepare", ReadOnlyMemory<byte>.Empty, cancellationToken);

    public Task<Result<PeerDrainCommitResult, string>> CommitAsync(string token, CancellationToken cancellationToken) =>
        SendAsync<PeerDrainCommitResult>("commit", TokenPayload(token), cancellationToken);

    public async Task<Result<Unit, string>> CancelAsync(string token, CancellationToken cancellationToken)
    {
        Result<PeerTransportResponse, string> response = await SendAsync("cancel", TokenPayload(token), cancellationToken);
        return response.IsSuccess
            ? Result<Unit, string>.Success(Unit.Value)
            : Result<Unit, string>.Failure(response.Error);
    }

    private async Task<Result<T, string>> SendAsync<T>(string operation, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
        where T : class
    {
        Result<PeerTransportResponse, string> response = await SendAsync(operation, payload, cancellationToken);
        if (response.IsFailure)
        {
            return Result<T, string>.Failure(response.Error);
        }

        return TryDeserialize<T>(response.Value.Payload.Span) is T parsed
            ? Result<T, string>.Success(parsed)
            : Result<T, string>.Failure(FormatHttpFailure(operation, response.Value));
    }

    private async Task<Result<PeerTransportResponse, string>> SendAsync(string operation, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        Result<PeerTransportResponse, string> response = await _transport.SendAsync(
            new PeerTransportRequest(_target, "POST /api/peer/v2/drain/" + operation, payload, _clock.GetUtcNow()),
            cancellationToken);
        return response.IsFailure || IsSuccessStatus(response.Value.StatusCode)
            ? response
            : Result<PeerTransportResponse, string>.Failure(FormatHttpFailure(operation, response.Value));
    }

    private static byte[] TokenPayload(string token) =>
        JsonSerializer.SerializeToUtf8Bytes(new PeerV2Protocol.PeerV2DrainTokenBody { Token = token }, PeerV2Protocol.JsonOptions);

    private static bool IsSuccessStatus(int statusCode) => statusCode is >= 200 and < 300;

    private static string FormatHttpFailure(string operation, PeerTransportResponse response)
    {
        string body = Encoding.UTF8.GetString(response.Payload.Span).Trim();
        string prefix = "peer drain " + operation + " returned HTTP " + response.StatusCode.ToString(CultureInfo.InvariantCulture);
        return string.IsNullOrEmpty(body) ? prefix : prefix + ": " + body;
    }

    private static T? TryDeserialize<T>(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(bytes, PeerV2Protocol.JsonOptions);
        }
        catch (JsonException)
        {
            return default;
        }
    }
}
