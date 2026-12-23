using System.Collections.Immutable;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.App.Tests.Fleet;

public sealed class RosterFileSyncTests : IDisposable
{
    private static readonly MachineId _desktop = MachineId.Parse("desktop-01").Value;
    private static readonly MachineId _laptop = MachineId.Parse("laptop-01").Value;
    private static readonly CiRole _automations = new("AUTOMATIONS", CiSecretScope.Organization, "octo");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static AccountEmail Email(string value) => AccountEmail.Parse(value).Value;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task LegacyV381RosterLoadsUntouchedAndPopulatesStampsOnLocalEdit()
    {
        string appData = Path.Combine(_root, "legacy");
        Directory.CreateDirectory(appData);
        string rosterPath = Path.Combine(appData, RosterFile.FileName);
        const string legacyJson = """{"accounts":[{"email":"alice@example.com","alias":"Work","paused":false,"notes":"v381"}]}""";
        await File.WriteAllTextAsync(rosterPath, legacyJson, Token);

        using RosterFile file = new(appData, _clock, localMachine: _desktop);
        RosterSnapshot readBefore = await file.ReadSnapshotAsync(Token);

        readBefore.Roster.Find(Email("alice@example.com"))!.Notes.ShouldBe("v381");
        readBefore.Metadata.IsEmpty.ShouldBeTrue();
        (await File.ReadAllTextAsync(rosterPath, Token)).ShouldBe(legacyJson);

        await file.UpdateAsync(
            roster => roster.With(roster.Find(Email("alice@example.com"))! with { Notes = "updated" }),
            Token);

        using RosterFile reopened = new(appData, _clock, localMachine: _desktop);
        RosterSnapshot after = await reopened.ReadSnapshotAsync(Token);
        after.Roster.Find(Email("alice@example.com"))!.Notes.ShouldBe("updated");
        after.Metadata.MetadataFor(Email("alice@example.com")).Notes.ShouldBe(new FieldStamp(_clock.GetUtcNow(), _desktop));
    }

    [Fact]
    public async Task MergeFromPeerAsyncWritesMergedStateSilentlyWithoutAppendingLaneHistory()
    {
        string desktopDir = Path.Combine(_root, "desktop");
        string laptopDir = Path.Combine(_root, "laptop");
        AccountEmail alice = Email("alice@example.com");

        using RosterFile desktopFile = new(desktopDir, _clock, localMachine: _desktop);
        using RosterFile laptopFile = new(laptopDir, _clock, localMachine: _laptop);

        DateOnly day = new(2026, 12, 10);
        await desktopFile.UpdateAsync(
            roster => roster.With(new RosterEntry(alice, Alias: "Primary").ClaimingToken(_automations, day, _clock.GetUtcNow())),
            Token,
            via: LaneVia.Assign);

        (await desktopFile.History.ReadAsync(null, Token)).Count.ShouldBe(1);

        RosterSnapshot desktopSnapshot = RosterCrDT.StripMachineLocalFields(await desktopFile.ReadSnapshotAsync(Token));
        RosterMergeResult merged = await laptopFile.MergeFromPeerAsync(desktopSnapshot, Token);

        merged.Changed.ShouldBeTrue();
        (await laptopFile.ReadAsync(Token)).Find(alice)!.CiRoles.ShouldHaveSingleItem();

        (await laptopFile.History.ReadAsync(null, Token)).ShouldBeEmpty();
        File.Exists(Path.Combine(laptopDir, LaneHistoryFile.FileName)).ShouldBeFalse();

        RosterMergeResult second = await laptopFile.MergeFromPeerAsync(desktopSnapshot, Token);
        second.Changed.ShouldBeFalse();
    }

    [Fact]
    public async Task ReceivingDeletionTombstoneRemovesOnlyRosterEntryAndNeverDeletesLocalCredentials()
    {
        string desktopDir = Path.Combine(_root, "desktop");
        string laptopDir = Path.Combine(_root, "laptop");
        string laptopProfiles = Path.Combine(_root, "laptop-profiles");
        AccountEmail alice = Email("alice@example.com");

        string aliceFolder = Path.Combine(laptopProfiles, alice.Value);
        Directory.CreateDirectory(aliceFolder);
        await CredentialFiles.WriteAsync(aliceFolder, "refresh-alice-local", Token);

        using RosterFile desktopFile = new(desktopDir, _clock, localMachine: _desktop);
        using RosterFile laptopFile = new(laptopDir, _clock, localMachine: _laptop);

        await desktopFile.UpdateAsync(roster => roster.With(new RosterEntry(alice)), Token);
        await laptopFile.MergeFromPeerAsync(await desktopFile.ReadSnapshotAsync(Token), Token);
        (await laptopFile.ReadAsync(Token)).Find(alice).ShouldNotBeNull();

        _clock.Advance(TimeSpan.FromMinutes(5));
        await desktopFile.UpdateAsync(roster => roster.Without(alice), Token, via: LaneVia.Delete);

        RosterMergeResult merged = await laptopFile.MergeFromPeerAsync(await desktopFile.ReadSnapshotAsync(Token), Token);

        merged.Changed.ShouldBeTrue();
        (await laptopFile.ReadAsync(Token)).Find(alice).ShouldBeNull();
        (await laptopFile.ReadSnapshotAsync(Token)).Metadata.Tombstones.ContainsKey(alice).ShouldBeTrue();

        File.Exists(Path.Combine(aliceFolder, CredentialFiles.FileName)).ShouldBeTrue();
    }

    [Fact]
    public async Task LegacyCiTokenSecretRosterMergesCleanlyWithPeerRoleRemovalAndPersistsDeletedBefore()
    {
        string legacyDir = Path.Combine(_root, "legacy-secret");
        string peerDir = Path.Combine(_root, "peer-modern");
        Directory.CreateDirectory(legacyDir);
        AccountEmail alice = Email("alice@example.com");

        const string legacyJson = """
            {
              "accounts": [
                {
                  "email": "alice@example.com",
                  "alias": "Legacy",
                  "paused": false,
                  "ciTokenGeneratedOn": "2026-12-01",
                  "ciTokenSecret": {
                    "name": "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN",
                    "organization": "octo"
                  }
                }
              ]
            }
            """;
        await File.WriteAllTextAsync(Path.Combine(legacyDir, RosterFile.FileName), legacyJson, Token);

        using RosterFile legacyFile = new(legacyDir, _clock, localMachine: _desktop);
        using RosterFile peerFile = new(peerDir, _clock, localMachine: _laptop);

        await peerFile.UpdateAsync(
            roster => roster.With(new RosterEntry(alice).ClaimingToken(_automations, new DateOnly(2026, 12, 1), _clock.GetUtcNow())),
            Token);
        _clock.Advance(TimeSpan.FromMinutes(5));
        await peerFile.UpdateAsync(
            roster => roster.With(roster.Find(alice)!.WithCiRoles([])),
            Token);

        RosterMergeResult merged = await legacyFile.MergeFromPeerAsync(await peerFile.ReadSnapshotAsync(Token), Token);
        merged.Changed.ShouldBeTrue();

        RosterEntry upgraded = (await legacyFile.ReadAsync(Token)).Find(alice)!;
        upgraded.CiRoles.ShouldBeEmpty();
        upgraded.CiTokenGeneratedOn.ShouldBeNull();
        upgraded.Alias.ShouldBe("Legacy");

        _clock.Advance(TimeSpan.FromMinutes(5));
        await peerFile.UpdateAsync(roster => roster.Without(alice), Token, via: LaneVia.Delete);
        _clock.Advance(TimeSpan.FromMinutes(5));
        await peerFile.UpdateAsync(roster => roster.With(new RosterEntry(alice)), Token);

        using RosterFile reopened = new(peerDir, _clock, localMachine: _laptop);
        RosterSnapshot reloaded = await reopened.ReadSnapshotAsync(Token);
        reloaded.Metadata.MetadataFor(alice).DeletedBefore.IsZero.ShouldBeFalse();
        reloaded.Metadata.MetadataFor(alice).CreatedAt.ShouldBeGreaterThan(reloaded.Metadata.MetadataFor(alice).DeletedBefore);

        _clock.Advance(TimeSpan.FromMinutes(5));
        await reopened.UpdateAsync(
            roster => roster.With(roster.Find(alice)!.ClaimingToken(_automations, new DateOnly(2026, 12, 10), _clock.GetUtcNow())),
            Token);
        _clock.Advance(TimeSpan.FromMinutes(5));
        await reopened.UpdateAsync(roster => roster.Without(alice), Token, via: LaneVia.Delete);

        using RosterFile reloadedAfterDelete = new(peerDir, _clock, localMachine: _laptop);
        RosterSnapshot tombstoneSnapshot = await reloadedAfterDelete.ReadSnapshotAsync(Token);
        tombstoneSnapshot.Metadata.Tombstones[alice].DeletedCiRoleHalves
            .ContainsKey(new CiRoleHalfKey(_automations, CiRoleHalf.Token))
            .ShouldBeTrue();
    }

    [Fact]
    public async Task TheWireAndDiskFormsKeepTheirPropertyNamesAndOrder()
    {
        FieldStamp stamp = new(_clock.GetUtcNow(), _desktop);
        CiRole repositoryRole = new("AUTOMATIONS", CiSecretScope.Repository, "octo/lanes");
        CiRole literalRole = new(string.Empty, CiSecretScope.Organization, "acme", "MY_TOKEN");
        RosterSnapshot snapshot = new(
            new Roster([new RosterEntry(Email("alice@example.com"), Alias: "Work")
            {
                Browser = BrowserFamily.Chrome,
                ConsoleApiKeySetOn = new DateOnly(2026, 12, 1),
                ApiCreditResetDay = 8,
            }.ClaimingToken(_automations, new DateOnly(2026, 12, 10), _clock.GetUtcNow())]),
            new RosterSyncMetadata(
                ImmutableDictionary<AccountEmail, RosterEntrySyncMetadata>.Empty.Add(
                    Email("alice@example.com"),
                    RosterEntrySyncMetadata.Empty with
                    {
                        CreatedAt = stamp,
                        CiRoleHalves = ImmutableDictionary<CiRoleHalfKey, CiRoleHalfStamp>.Empty
                            .Add(new CiRoleHalfKey(_automations, CiRoleHalf.Key), new CiRoleHalfStamp(stamp, IsDeleted: true))
                            .Add(new CiRoleHalfKey(_automations, CiRoleHalf.Token), new CiRoleHalfStamp(stamp))
                            .Add(new CiRoleHalfKey(literalRole, CiRoleHalf.Token), new CiRoleHalfStamp(stamp)),
                    }),
                ImmutableDictionary<AccountEmail, AccountTombstone>.Empty.Add(
                    Email("bob@example.com"),
                    new AccountTombstone(
                        Email("bob@example.com"),
                        stamp,
                        ImmutableDictionary<CiRoleHalfKey, FieldStamp>.Empty
                            .Add(new CiRoleHalfKey(repositoryRole, CiRoleHalf.Token), stamp)
                            .Add(new CiRoleHalfKey(literalRole, CiRoleHalf.Token), stamp)))));
        const string at = "\"at\":\"2026-12-10T12:00:00.0000000+00:00\",\"by\":\"desktop-01\"";
        const string literalHalf = "{\"role\":{\"prefix\":\"\",\"organization\":\"acme\",\"tokenSecret\":\"MY_TOKEN\"},\"half\":\"token\"," + at;
        const string sync =
            "{\"entries\":{\"alice@example.com\":{\"createdAt\":{" + at + "},\"ciRoleHalves\":["
            + literalHalf + ",\"deleted\":false},"
            + "{\"role\":{\"prefix\":\"AUTOMATIONS\",\"organization\":\"octo\"},\"half\":\"token\"," + at + ",\"deleted\":false},"
            + "{\"role\":{\"prefix\":\"AUTOMATIONS\",\"organization\":\"octo\"},\"half\":\"key\"," + at + ",\"deleted\":true}]}},"
            + "\"tombstones\":{\"bob@example.com\":{" + at + ",\"deletedCiRoleHalves\":["
            + literalHalf + "},"
            + "{\"role\":{\"prefix\":\"AUTOMATIONS\",\"repository\":\"octo/lanes\"},\"half\":\"token\"," + at + "}]}}}";
        const string role = """[{"prefix":"AUTOMATIONS","organization":"octo","tokenSetOn":"2026-12-10","tokenSetAt":"2026-12-10T12:00:00.0000000+00:00","keySetOn":null,"keySetAt":null}]""";
        const string wire =
            """{"accounts":[{"email":"alice@example.com","alias":"Work","paused":false,"notes":null,"ciTokenGeneratedOn":"2026-12-10","ciTokenSecret":{"name":"AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN","organization":"octo"},"costSettingsConfirmedOn":null,"apiCreditResetDay":8,"apiCreditExhaustedAt":null,"ciRoles":"""
            + role + "}],\"sync\":" + sync + "}";
        JsonSerializerOptions unescaped = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        RosterFile.SerializeFleetSnapshot(snapshot).ToJsonString(unescaped).ShouldBe(wire);
        RosterFile.SerializeFleetSnapshot(RosterFile.DeserializeFleetSnapshot(JsonNode.Parse(wire))!).ToJsonString(unescaped).ShouldBe(wire);

        string appData = Path.Combine(_root, "disk-form");
        Directory.CreateDirectory(appData);
        string rosterPath = Path.Combine(appData, RosterFile.FileName);
        await File.WriteAllTextAsync(rosterPath, wire, Token);
        using RosterFile file = new(appData, _clock, localMachine: _desktop);
        await file.UpdateAsync(
            static roster => roster.With(roster.Find(Email("alice@example.com"))! with { Browser = BrowserFamily.Chrome, ConsoleApiKeySetOn = new DateOnly(2026, 12, 1) }),
            Token);
        JsonNode.Parse(await File.ReadAllTextAsync(rosterPath, Token))!.ToJsonString(unescaped).ShouldBe(
            """{"accounts":[{"email":"alice@example.com","alias":"Work","browser":"chrome","browserProfileDirectory":null,"paused":false,"notes":null,"ciTokenGeneratedOn":"2026-12-10","ciTokenSecret":{"name":"AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN","organization":"octo"},"consoleApiKeySetOn":"2026-12-01","adminKeySetOn":null,"ciTokenStoredOn":null,"costSettingsConfirmedOn":null,"apiCreditResetDay":8,"apiCreditExhaustedAt":null,"ciRoles":"""
            + role + "}],\"sync\":" + sync + "}");
    }
}
