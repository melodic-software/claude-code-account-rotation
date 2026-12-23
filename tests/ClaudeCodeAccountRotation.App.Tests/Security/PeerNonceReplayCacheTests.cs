using ClaudeCodeAccountRotation.App.Security;

namespace ClaudeCodeAccountRotation.App.Tests.Security;

public sealed class PeerNonceReplayCacheTests
{
    private static readonly DateTimeOffset _now = new(2026, 9, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan _ttl = TimeSpan.FromMinutes(1);

    [Fact]
    public void ANonceIsRefusedUntilItExpiresAndThenAcceptedAgain()
    {
        PeerNonceReplayCache cache = new();

        cache.TryRecord("key", "nonce", _now, _ttl).ShouldBeTrue();
        cache.TryRecord("key", "nonce", _now, _ttl).ShouldBeFalse();
        cache.TryRecord("key", "nonce", _now + _ttl, _ttl).ShouldBeTrue();
        cache.TryRecord("key", "nonce", _now + _ttl, _ttl).ShouldBeFalse();
    }

    [Fact]
    public void AFullCacheRefusesNewNoncesUntilAnEntryExpires()
    {
        PeerNonceReplayCache cache = new(maxEntries: 1);

        cache.TryRecord("key", "first", _now, _ttl).ShouldBeTrue();
        cache.TryRecord("key", "second", _now, _ttl).ShouldBeFalse();
        cache.TryRecord("key", "second", _now + _ttl, _ttl).ShouldBeTrue();
    }
}
