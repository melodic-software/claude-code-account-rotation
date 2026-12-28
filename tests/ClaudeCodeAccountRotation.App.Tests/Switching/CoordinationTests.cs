using ClaudeCodeAccountRotation.App.Adapters.FileSystem;

namespace ClaudeCodeAccountRotation.App.Tests.Switching;

public sealed class CoordinationTests
{
    [Fact]
    public async Task TheMutationGateAdmitsOneHolderAtATime()
    {
        using CredentialMutationGate gate = new();
        using (await gate.AcquireAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken))
        {
            await Should.ThrowAsync<TimeoutException>(() => gate.AcquireAsync(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken));
        }

        using IDisposable second = await gate.AcquireAsync(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ABusyGateAnswersATryWithNoPermitAndAFreeOneWithAPermitThatHoldsIt()
    {
        using CredentialMutationGate gate = new();
        using (IDisposable? first = await gate.TryAcquireAsync(TimeSpan.Zero, TestContext.Current.CancellationToken))
        {
            first.ShouldNotBeNull();
            (await gate.TryAcquireAsync(TimeSpan.Zero, TestContext.Current.CancellationToken)).ShouldBeNull();
        }

        using IDisposable? second = await gate.TryAcquireAsync(TimeSpan.Zero, TestContext.Current.CancellationToken);
        second.ShouldNotBeNull();
    }

    [Fact]
    public async Task APermitReleasedAfterTheGateIsDisposedDoesNotThrow()
    {
        CredentialMutationGate gate = new();
        IDisposable permit = await gate.AcquireAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        gate.Dispose();

        Should.NotThrow(permit.Dispose);
    }
}
