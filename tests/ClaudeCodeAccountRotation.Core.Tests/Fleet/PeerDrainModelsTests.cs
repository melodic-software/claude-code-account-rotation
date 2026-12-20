using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.Core.Tests.Fleet;

public sealed class PeerDrainModelsTests
{
    [Fact]
    public void PrepareResultCarriesReadinessTokenAndDetail()
    {
        PeerDrainPrepareResult ready = new(Ready: true, Token: "drain-token-1", Detail: "ready to drain");
        PeerDrainPrepareResult refused = new(Ready: false, Token: null, Detail: "import journal open");

        ready.Ready.ShouldBeTrue();
        ready.Token.ShouldBe("drain-token-1");
        ready.Detail.ShouldBe("ready to drain");

        refused.Ready.ShouldBeFalse();
        refused.Token.ShouldBeNull();
        refused.Detail.ShouldBe("import journal open");
    }

    [Fact]
    public void CommitResultCarriesStopOutcomeAndDetail()
    {
        PeerDrainCommitResult stopped = new(Stopped: true, Detail: "draining");
        PeerDrainCommitResult rejected = new(Stopped: false, Detail: "token expired");

        stopped.Stopped.ShouldBeTrue();
        stopped.Detail.ShouldBe("draining");

        rejected.Stopped.ShouldBeFalse();
        rejected.Detail.ShouldBe("token expired");
    }
}
