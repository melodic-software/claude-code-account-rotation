using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Tests.Switching;

internal sealed class InterceptingTransport(
    IPeerTransport inner,
    Func<(string Operation, PeerTransportResponse Response), PeerTransportResponse>? intercept = null,
    Func<string, bool>? dropOperation = null) : IPeerTransport
{
    public PeerTransportKind Kind => inner.Kind;

    public static Func<string, bool> DropOnce(string operation)
    {
        bool dropped = false;
        return requested =>
        {
            if (dropped || requested != operation)
            {
                return false;
            }

            dropped = true;
            return true;
        };
    }

    public async Task<Result<PeerTransportResponse, string>> SendAsync(PeerTransportRequest request, CancellationToken cancellationToken)
    {
        if (dropOperation?.Invoke(request.Operation) == true)
        {
            return Result<PeerTransportResponse, string>.Failure("simulated network timeout");
        }

        Result<PeerTransportResponse, string> answer = await inner.SendAsync(request, cancellationToken);
        if (answer.IsSuccess && intercept is not null)
        {
            return Result<PeerTransportResponse, string>.Success(intercept((request.Operation, answer.Value)));
        }

        return answer;
    }

    public Task<Result<Unit, string>> ProbeAsync(TargetId target, CancellationToken cancellationToken) =>
        inner.ProbeAsync(target, cancellationToken);
}
