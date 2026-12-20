using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Fleet.Edge;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.App.Tests.Fleet;

public sealed class FleetSnapshotCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public FleetSnapshotCacheTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task SanitizedDashboardSnapshotRoundTripsCleanly()
    {
        FleetSnapshotCache cache = new(_root);
        MachineId primary = MachineId.Parse("desktop-01").Value;
        DateTimeOffset now = new(2026, 12, 20, 4, 30, 0, TimeSpan.Zero);
        JsonObject dashboard = new()
        {
            ["accounts"] = new JsonArray(new JsonObject { ["email"] = "a@example.com", ["standing"] = "usable" }),
            ["warnings"] = new JsonArray(),
        };

        Result<Unit, string> saved = await cache.SaveAsync(new CachedFleetSnapshot(now, primary, dashboard), Token);
        saved.IsSuccess.ShouldBeTrue(saved.IsFailure ? saved.Error : null);

        CachedFleetSnapshot? loaded = await cache.LoadAsync(Token);
        loaded.ShouldNotBeNull();
        loaded.CachedAt.ShouldBe(now);
        loaded.PrimaryMachine.ShouldBe(primary);
        loaded.Dashboard["accounts"]![0]!["email"]!.GetValue<string>().ShouldBe("a@example.com");
    }

    [Fact]
    public async Task MissingOrCorruptCacheFileReturnsNullWithoutThrowing()
    {
        FleetSnapshotCache cache = new(_root);

        (await cache.LoadAsync(Token)).ShouldBeNull();

        Directory.CreateDirectory(Path.GetDirectoryName(cache.CachePath)!);
        await File.WriteAllTextAsync(cache.CachePath, "{ truncated", Token);
        (await cache.LoadAsync(Token)).ShouldBeNull();
    }

    [Theory]
    [InlineData("refreshToken")]
    [InlineData("accessToken")]
    [InlineData("claudeAiOauth")]
    [InlineData("signingPkcs8")]
    [InlineData("apiKey")]
    public async Task CacheRefusesToSaveOrLoadSnapshotsContainingCredentialKeys(string forbiddenKey)
    {
        FleetSnapshotCache cache = new(_root);
        DateTimeOffset now = new(2026, 12, 20, 4, 30, 0, TimeSpan.Zero);
        JsonObject tainted = new()
        {
            ["accounts"] = new JsonArray(new JsonObject { ["email"] = "a@example.com", [forbiddenKey] = "secret-value" }),
        };

        Result<Unit, string> saved = await cache.SaveAsync(new CachedFleetSnapshot(now, MachineId.Local, tainted), Token);
        saved.IsFailure.ShouldBeTrue();
        File.Exists(cache.CachePath).ShouldBeFalse();

        Directory.CreateDirectory(Path.GetDirectoryName(cache.CachePath)!);
        JsonObject tamperedOnDisk = new()
        {
            ["cachedAt"] = now.ToString("O"),
            ["primaryMachine"] = "desktop-01",
            ["dashboard"] = tainted,
        };
        await File.WriteAllTextAsync(cache.CachePath, tamperedOnDisk.ToJsonString(), Token);

        (await cache.LoadAsync(Token)).ShouldBeNull();
    }

    [Theory]
    [InlineData("oat01-")]
    [InlineData("ort01-")]
    [InlineData("api03-")]
    [InlineData("admin-")]
    public async Task CacheRefusesToSaveOrLoadSnapshotsContainingTokenValues(string prefixSuffix)
    {
        FleetSnapshotCache cache = new(_root);
        DateTimeOffset now = new(2026, 12, 20, 4, 30, 0, TimeSpan.Zero);
        string syntheticToken = string.Concat("sk-ant-", prefixSuffix, "synthetic");
        JsonObject tainted = new()
        {
            ["accounts"] = new JsonArray(),
            ["warnings"] = new JsonArray("unexpected detail: " + syntheticToken),
        };

        Result<Unit, string> saved = await cache.SaveAsync(new CachedFleetSnapshot(now, MachineId.Local, tainted), Token);
        saved.IsFailure.ShouldBeTrue();
        File.Exists(cache.CachePath).ShouldBeFalse();

        Directory.CreateDirectory(Path.GetDirectoryName(cache.CachePath)!);
        JsonObject tamperedOnDisk = new()
        {
            ["cachedAt"] = now.ToString("O"),
            ["primaryMachine"] = "desktop-01",
            ["dashboard"] = tainted,
        };
        await File.WriteAllTextAsync(cache.CachePath, tamperedOnDisk.ToJsonString(), Token);

        (await cache.LoadAsync(Token)).ShouldBeNull();
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
