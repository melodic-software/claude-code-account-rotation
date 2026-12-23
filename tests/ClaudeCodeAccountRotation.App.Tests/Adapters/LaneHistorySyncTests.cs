using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core.Accounts;

namespace ClaudeCodeAccountRotation.App.Tests.Adapters;

public sealed class LaneHistorySyncTests : IDisposable
{
    private static readonly CiRole _automations = new("AUTOMATIONS", CiSecretScope.Organization, "octo");
    private static readonly CiRole _reviews = new("REVIEWS", CiSecretScope.Organization, "octo");
    private static readonly DateTimeOffset _t0 = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void DeduplicationKeyIsDeterministicAcrossTimezoneOffsetsAndCasing()
    {
        DateTimeOffset utc = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        DateTimeOffset plusTwo = utc.ToOffset(TimeSpan.FromHours(2));

        LaneHistoryEntry left = new(utc, _automations, LaneHistoryEntry.TokenHalf, "alice@example.com", "bob@example.com", LaneVia.Assign);
        LaneHistoryEntry right = new(
            plusTwo,
            new CiRole("automations", CiSecretScope.Organization, "OCTO"),
            "TOKEN",
            "ALICE@EXAMPLE.COM",
            "BOB@EXAMPLE.COM",
            "ASSIGN");
        LaneHistoryEntry differentHalf = left with { Half = LaneHistoryEntry.KeyHalf };

        left.DeduplicationKey().ShouldBe(right.DeduplicationKey());
        left.DeduplicationKey().ShouldNotBe(differentHalf.DeduplicationKey());
    }

    [Fact]
    public async Task ReadSinceAsyncPagesIncrementallyStrictlyUnderByteCapWithoutSkippingEntries()
    {
        string appData = Path.Combine(_root, "paged");
        using LaneHistoryFile file = new(appData);

        List<LaneHistoryEntry> seeded = [];
        for (int i = 0; i < 12; i++)
        {
            DateTimeOffset at = _t0.AddMinutes(i >> 1);
            string half = i % 2 == 0 ? LaneHistoryEntry.TokenHalf : LaneHistoryEntry.KeyHalf;
            seeded.Add(new LaneHistoryEntry(at, _automations, half, $"user{i}@example.com", null, LaneVia.Assign));
        }

        await file.AppendAsync(seeded, Token);

        const int maxBytes = 500;
        DateTimeOffset? cursor = null;
        HashSet<string> receivedKeys = new(StringComparer.Ordinal);
        List<LaneHistoryEntry> collected = [];
        int pages = 0;

        while (true)
        {
            LaneHistoryBatch batch = await file.ReadSinceAsync(cursor, maxBytes, Token);
            pages++;
            batch.EstimatedBytes.ShouldBeLessThanOrEqualTo(maxBytes);

            string serializedArray = new JsonArray([.. batch.Entries.Select(static e => (JsonNode)e.ToJson())]).ToJsonString();
            Encoding.UTF8.GetByteCount(serializedArray).ShouldBeLessThanOrEqualTo(maxBytes);

            foreach (LaneHistoryEntry entry in batch.Entries)
            {
                if (receivedKeys.Add(entry.DeduplicationKey()))
                {
                    collected.Add(entry);
                }
            }

            cursor = batch.NextCursor;
            if (!batch.HasMore)
            {
                break;
            }

            pages.ShouldBeLessThan(20, "pagination must make forward progress");
        }

        pages.ShouldBeGreaterThan(2);
        collected.Count.ShouldBe(seeded.Count);

        LaneHistoryBatch caughtUp = await file.ReadSinceAsync(cursor, PeerRequestAuthenticator.MaxBodyBytes, Token);
        caughtUp.Entries.ShouldBeEmpty();
        caughtUp.HasMore.ShouldBeFalse();

        LaneHistoryEntry newest = new(_t0.AddHours(1), _reviews, LaneHistoryEntry.TokenHalf, "new@example.com", null, LaneVia.Edit);
        await file.AppendAsync([newest], Token);

        LaneHistoryBatch delta = await file.ReadSinceAsync(caughtUp.NextCursor, PeerRequestAuthenticator.MaxBodyBytes, Token);
        delta.Entries.ShouldHaveSingleItem().Account.ShouldBe("new@example.com");
        delta.HasMore.ShouldBeFalse();
    }

    [Fact]
    public async Task ReadSinceAsyncNeverExceedsMaxBytesWhenSingleEntryIsLargerThanBudget()
    {
        string appData = Path.Combine(_root, "tiny-cap");
        using LaneHistoryFile file = new(appData);
        await file.AppendAsync(
            [new LaneHistoryEntry(_t0, _automations, LaneHistoryEntry.TokenHalf, "alice@example.com", null, LaneVia.Assign)],
            Token);

        LaneHistoryBatch batch = await file.ReadSinceAsync(null, maxBytes: 16, Token);

        batch.Entries.ShouldBeEmpty();
        batch.HasMore.ShouldBeTrue();
        batch.EstimatedBytes.ShouldBe(0);
        batch.NextCursor.ShouldBe(_t0);
        batch.NextAfterKey.ShouldNotBeNullOrEmpty();

        LaneHistoryBatch next = await file.ReadSinceAsync(batch.NextCursor, maxBytes: 16, Token, batch.NextAfterKey);
        next.Entries.ShouldBeEmpty();
        next.HasMore.ShouldBeFalse();
    }

    [Fact]
    public async Task ReadSinceAsyncAdvancesPastOversizedFirstEntryAndDeliversSubsequentEntriesWithoutLooping()
    {
        string appData = Path.Combine(_root, "oversized-progress");
        using LaneHistoryFile file = new(appData);

        CiRole oversizedRole = new("LONG_" + new string('X', 120), CiSecretScope.Organization, "aaa-very-long-org-" + new string('a', 120));
        LaneHistoryEntry oversized = new(_t0, oversizedRole, LaneHistoryEntry.TokenHalf, "oversized@example.com", null, LaneVia.Assign);
        LaneHistoryEntry normalSameTick = new(_t0, _reviews, LaneHistoryEntry.TokenHalf, "same-tick@example.com", null, LaneVia.Assign);
        LaneHistoryEntry normalLater = new(_t0.AddMinutes(5), _automations, LaneHistoryEntry.KeyHalf, "later@example.com", null, LaneVia.Push);

        await file.AppendAsync([oversized, normalSameTick, normalLater], Token);

        int normalBytes = Encoding.UTF8.GetByteCount(normalSameTick.ToJson().ToJsonString()) + 16;
        int oversizedBytes = Encoding.UTF8.GetByteCount(oversized.ToJson().ToJsonString());
        normalBytes.ShouldBeLessThan(oversizedBytes);

        DateTimeOffset? cursor = null;
        string? afterKey = null;
        List<LaneHistoryEntry> collected = [];
        int pages = 0;

        while (true)
        {
            LaneHistoryBatch batch = await file.ReadSinceAsync(cursor, normalBytes, Token, afterKey);
            pages++;
            batch.EstimatedBytes.ShouldBeLessThanOrEqualTo(normalBytes);
            collected.AddRange(batch.Entries);

            cursor = batch.NextCursor;
            afterKey = batch.NextAfterKey;
            if (!batch.HasMore)
            {
                break;
            }

            pages.ShouldBeLessThan(10, "oversized entry must advance cursor and never loop forever");
        }

        collected.Select(static e => e.Account).ShouldBe(["same-tick@example.com", "later@example.com"]);
    }

    [Fact]
    public async Task ReadSinceAsyncPaginatesLargeSameTimestampBurstWithZeroDuplicatesAndForwardProgress()
    {
        string appData = Path.Combine(_root, "same-tick-burst");
        using LaneHistoryFile file = new(appData);

        List<LaneHistoryEntry> burst = [];
        for (int i = 0; i < 8; i++)
        {
            CiRole role = new($"ROLE_{i}", CiSecretScope.Organization, "octo");
            burst.Add(new LaneHistoryEntry(_t0, role, LaneHistoryEntry.TokenHalf, $"user{i}@example.com", null, LaneVia.Assign));
        }

        await file.AppendAsync(burst, Token);

        const int maxBytes = 420;
        DateTimeOffset? cursor = null;
        string? afterKey = null;
        List<LaneHistoryEntry> collected = [];
        int pages = 0;

        while (true)
        {
            LaneHistoryBatch batch = await file.ReadSinceAsync(cursor, maxBytes, Token, afterKey);
            pages++;
            batch.EstimatedBytes.ShouldBeLessThanOrEqualTo(maxBytes);
            batch.Entries.ShouldNotBeEmpty();
            collected.AddRange(batch.Entries);

            cursor = batch.NextCursor;
            afterKey = batch.NextAfterKey;
            if (!batch.HasMore)
            {
                break;
            }

            pages.ShouldBeLessThan(15, "same-timestamp burst must make strict forward progress");
        }

        pages.ShouldBeGreaterThan(2);
        collected.Count.ShouldBe(burst.Count);
        collected.Select(static e => e.DeduplicationKey()).Distinct(StringComparer.Ordinal).Count().ShouldBe(burst.Count);
    }

    [Fact]
    public async Task MergeEntriesAsyncDeduplicatesExistingIncomingAndRejectsInvalidEntries()
    {
        string sourceDir = Path.Combine(_root, "source");
        string targetDir = Path.Combine(_root, "target");
        using LaneHistoryFile source = new(sourceDir);
        using LaneHistoryFile target = new(targetDir);

        LaneHistoryEntry shared = new(_t0, _automations, LaneHistoryEntry.TokenHalf, "alice@example.com", null, LaneVia.Assign);
        LaneHistoryEntry remoteOnly = new(_t0.AddMinutes(5), _reviews, LaneHistoryEntry.TokenHalf, "bob@example.com", "alice@example.com", LaneVia.Push);
        LaneHistoryEntry invalidVia = new(_t0.AddMinutes(6), _reviews, LaneHistoryEntry.TokenHalf, "carol@example.com", null, "unknown-via");
        LaneHistoryEntry invalidHalf = new(_t0.AddMinutes(7), _reviews, "invalid-half", "carol@example.com", null, LaneVia.Edit);

        await target.AppendAsync([shared], Token);
        await source.AppendAsync([shared, remoteOnly], Token);

        LaneHistoryBatch batch = await source.ReadSinceAsync(null, PeerRequestAuthenticator.MaxBodyBytes, Token);
        List<LaneHistoryEntry> payload = [.. batch.Entries, remoteOnly, invalidVia, invalidHalf];

        int mergedFirst = await target.MergeEntriesAsync(payload, Token);
        int mergedSecond = await target.MergeEntriesAsync(payload, Token);

        mergedFirst.ShouldBe(1);
        mergedSecond.ShouldBe(0);

        IReadOnlyList<LaneHistoryEntry> finalEntries = await target.ReadAsync(null, Token);
        finalEntries.Count.ShouldBe(2);
        finalEntries[0].Account.ShouldBe("alice@example.com");
        finalEntries[1].Account.ShouldBe("bob@example.com");

        string[] lines = (await File.ReadAllTextAsync(Path.Combine(targetDir, LaneHistoryFile.FileName), Token))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines.Length.ShouldBe(2);
        foreach (string line in lines)
        {
            JsonObject obj = JsonNode.Parse(line)!.AsObject();
            obj.Select(static pair => pair.Key).Order().ShouldBe(["account", "at", "half", "previous", "role", "via"]);
        }
    }

    [Fact]
    public async Task MergeEntriesAsyncMatchesAStoredEntryAtTheSameInstantWrittenWithAnotherOffset()
    {
        string targetDir = Path.Combine(_root, "target");
        using LaneHistoryFile target = new(targetDir);
        LaneHistoryEntry older = new(_t0.AddMinutes(-5), _reviews, LaneHistoryEntry.TokenHalf, "bob@example.com", null, LaneVia.Assign);
        LaneHistoryEntry stored = new(_t0, _automations, LaneHistoryEntry.TokenHalf, "alice@example.com", null, LaneVia.Assign);
        LaneHistoryEntry sameInstant = stored with { At = _t0.ToOffset(TimeSpan.FromHours(-5)) };
        LaneHistoryEntry later = stored with { At = _t0.AddMinutes(5), Account = "carol@example.com" };
        await target.AppendAsync([older, stored], Token);

        int merged = await target.MergeEntriesAsync([later, sameInstant], Token);

        merged.ShouldBe(1);
        (await target.ReadAsync(null, Token)).Select(static entry => entry.Account)
            .ShouldBe(["bob@example.com", "alice@example.com", "carol@example.com"]);
    }
}
