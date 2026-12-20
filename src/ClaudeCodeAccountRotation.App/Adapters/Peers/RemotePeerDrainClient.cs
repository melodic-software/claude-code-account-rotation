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

    public async Task<Result<PeerDrainPrepareResult, string>> PrepareAsync(CancellationToken cancellationToken)
    {
        Result<PeerTransportResponse, string> response = await _transport.SendAsync(
            new PeerTransportRequest(_target, "POST /api/peer/v2/drain/prepare", ReadOnlyMemory<byte>.Empty, _clock.GetUtcNow()),
            cancellationToken);
        if (response.IsFailure)
        {
            return Result<PeerDrainPrepareResult, string>.Failure(response.Error);
        }

        if (!IsSuccessStatus(response.Value.StatusCode))
        {
            return Result<PeerDrainPrepareResult, string>.Failure(FormatHttpFailure("prepare", response.Value));
        }

        PeerDrainPrepareResult? parsed = TryDeserialize<PeerDrainPrepareResult>(response.Value.Payload.Span);
        return parsed is null
            ? Result<PeerDrainPrepareResult, string>.Failure(FormatHttpFailure("prepare", response.Value))
            : Result<PeerDrainPrepareResult, string>.Success(parsed);
    }

    public async Task<Result<PeerDrainCommitResult, string>> CommitAsync(string token, CancellationToken cancellationToken)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new PeerV2Protocol.PeerV2DrainTokenBody { Token = token }, PeerV2Protocol.JsonOptions);
        Result<PeerTransportResponse, string> response = await _transport.SendAsync(
            new PeerTransportRequest(_target, "POST /api/peer/v2/drain/commit", payload, _clock.GetUtcNow()),
            cancellationToken);
        if (response.IsFailure)
        {
            return Result<PeerDrainCommitResult, string>.Failure(response.Error);
        }

        if (!IsSuccessStatus(response.Value.StatusCode))
        {
            return Result<PeerDrainCommitResult, string>.Failure(FormatHttpFailure("commit", response.Value));
        }

        PeerDrainCommitResult? parsed = TryDeserialize<PeerDrainCommitResult>(response.Value.Payload.Span);
        return parsed is null
            ? Result<PeerDrainCommitResult, string>.Failure(FormatHttpFailure("commit", response.Value))
            : Result<PeerDrainCommitResult, string>.Success(parsed);
    }

    public async Task<Result<Unit, string>> CancelAsync(string token, CancellationToken cancellationToken)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new PeerV2Protocol.PeerV2DrainTokenBody { Token = token }, PeerV2Protocol.JsonOptions);
        Result<PeerTransportResponse, string> response = await _transport.SendAsync(
            new PeerTransportRequest(_target, "POST /api/peer/v2/drain/cancel", payload, _clock.GetUtcNow()),
            cancellationToken);
        if (response.IsFailure)
        {
            return Result<Unit, string>.Failure(response.Error);
        }

        return IsSuccessStatus(response.Value.StatusCode)
            ? Result<Unit, string>.Success(Unit.Value)
            : Result<Unit, string>.Failure(FormatHttpFailure("cancel", response.Value));
    }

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
