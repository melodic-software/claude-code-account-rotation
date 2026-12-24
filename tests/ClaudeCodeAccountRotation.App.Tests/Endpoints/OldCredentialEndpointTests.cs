using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.DependencyInjection;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

public sealed class OldCredentialEndpointTests
{
    private const string Secret = "refresh-token-never-shown";
    private const string QuarantinedTemp = "quarantine/20260901T000000Z-temp-acct/.credentials.json.0123.tmp";
    private const string SupersededFamily = "quarantine/superseded/acct-abcdef012345/.credentials.json";
    private const string StaleRecovery = "recovery/stale/acct.20260801T000000000Z.credentials.json";
    private const string RecoveryRootFile = "recovery/notes.txt";
    private const string LiveRecovery = "recovery/acct.credentials.json";
    private const long SeededBytes = 44;

    private static readonly Uri _list = new("/api/old-credentials", UriKind.Relative);
    private static readonly Uri _delete = new("/api/old-credentials/delete", UriKind.Relative);
    private static readonly string[] _staleOnly = [StaleRecovery];
    private static readonly string[] _tempAndStale = [QuarantinedTemp, StaleRecovery];
    private static readonly string[] _linkedOnly = ["quarantine/linked/.credentials.json"];
    private static readonly string[] _supersededOnly = [SupersededFamily];

    public static bool OnUnix => !OperatingSystem.IsWindows();

    public static bool OnWindows => OperatingSystem.IsWindows();

    private static string Full(AppFactory factory, string relative) =>
        Path.Combine(factory.AppData, relative.Replace('/', Path.DirectorySeparatorChar));

    private static string Seed(AppFactory factory, string relative, TimeSpan age)
    {
        string path = Full(factory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{\"refreshToken\":\"" + Secret + "\"}");
        File.SetLastWriteTimeUtc(path, (factory.Clock.GetUtcNow() - age).UtcDateTime);
        return path;
    }

    private static async Task<JsonObject> DeleteAsync(HttpClient client, object body, HttpStatusCode expected)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync(_delete, body, TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(expected);
        return (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
    }

    [Fact]
    public async Task ListsTheThreeFoldersByNameSizeAndAgeAndNothingElse()
    {
        await using AppFactory factory = new();
        Seed(factory, QuarantinedTemp, TimeSpan.FromDays(6));
        Seed(factory, SupersededFamily, TimeSpan.FromHours(3));
        string stale = Seed(factory, StaleRecovery, TimeSpan.FromDays(37));
        Seed(factory, RecoveryRootFile, TimeSpan.FromDays(1));
        using HttpClient client = factory.CreateClient();
        Seed(factory, LiveRecovery, TimeSpan.FromDays(1));

        string raw = await client.GetStringAsync(_list, TestContext.Current.CancellationToken);
        JsonArray listed = JsonNode.Parse(raw)!.AsArray();

        listed.Select(static entry => entry!["path"]!.GetValue<string>())
            .ShouldBe([QuarantinedTemp, SupersededFamily, StaleRecovery]);
        listed.Select(static entry => entry!["area"]!.GetValue<string>())
            .ShouldBe(["quarantine", "superseded", "recovery-stale"]);
        listed.Select(static entry => entry!["ageSeconds"]!.GetValue<long>())
            .ShouldBe([6 * 86400L, 3 * 3600L, 37 * 86400L]);
        listed.Select(static entry => entry!["sizeBytes"]!.GetValue<long>()).ShouldAllBe(static size => size == SeededBytes);
        File.Exists(stale).ShouldBeTrue();
        raw.ShouldNotContain(Secret);
    }

    [Fact]
    public async Task NothingIsDeletedWithoutConfirmation()
    {
        await using AppFactory factory = new();
        string path = Seed(factory, StaleRecovery, TimeSpan.FromDays(2));
        using HttpClient client = factory.CreateMutatingClient();

        JsonObject missing = await DeleteAsync(client, new { paths = _staleOnly }, HttpStatusCode.Conflict);
        JsonObject declined = await DeleteAsync(client, new { paths = _staleOnly, confirm = false }, HttpStatusCode.Conflict);
        JsonObject textual = await DeleteAsync(client, new { paths = _staleOnly, confirm = "true" }, HttpStatusCode.Conflict);

        missing["refusal"]!.GetValue<string>().ShouldBe("NotConfirmed");
        declined["refusal"]!.GetValue<string>().ShouldBe("NotConfirmed");
        textual["refusal"]!.GetValue<string>().ShouldBe("NotConfirmed");
        File.Exists(path).ShouldBeTrue();
    }

    [Fact]
    public async Task AConfirmedDeleteRemovesOnlyTheNamedFilesAndTheirEmptyEntryFolders()
    {
        await using AppFactory factory = new();
        string temp = Seed(factory, QuarantinedTemp, TimeSpan.FromDays(6));
        string family = Seed(factory, SupersededFamily, TimeSpan.FromDays(6));
        string stale = Seed(factory, StaleRecovery, TimeSpan.FromDays(6));
        using HttpClient client = factory.CreateMutatingClient();

        JsonObject result = await DeleteAsync(client, new { paths = _tempAndStale, confirm = true }, HttpStatusCode.OK);

        result["deleted"]!.AsArray().Select(static name => name!.GetValue<string>()).ShouldBe([QuarantinedTemp, StaleRecovery]);
        result["refused"]!.AsArray().ShouldBeEmpty();
        File.Exists(temp).ShouldBeFalse();
        File.Exists(stale).ShouldBeFalse();
        File.Exists(family).ShouldBeTrue();
        Directory.Exists(Path.GetDirectoryName(temp)).ShouldBeFalse();
        Directory.Exists(Full(factory, "quarantine")).ShouldBeTrue();
        Directory.Exists(Full(factory, "recovery/stale")).ShouldBeTrue();
        JsonArray left = (await client.GetFromJsonAsync<JsonArray>(_list, TestContext.Current.CancellationToken))!;
        left.Select(static entry => entry!["path"]!.GetValue<string>()).ShouldBe([SupersededFamily]);
    }

    [Fact]
    public async Task ANameOutsideTheThreeFoldersIsRefusedAndKept()
    {
        await using AppFactory factory = new();
        Seed(factory, StaleRecovery, TimeSpan.FromDays(2));
        string live = Seed(factory, RecoveryRootFile, TimeSpan.FromDays(2));
        string[] names =
        [
            "config.json",
            "../appdata/config.json",
            "quarantine/../config.json",
            "recovery/stale/../../config.json",
            factory.ConfigPath,
            RecoveryRootFile,
            LiveRecovery,
            "quarantine",
            "recovery/stale",
            string.Empty,
        ];
        using HttpClient client = factory.CreateMutatingClient();
        string liveRecovery = Seed(factory, LiveRecovery, TimeSpan.FromDays(2));

        JsonObject result = await DeleteAsync(client, new { paths = names, confirm = true }, HttpStatusCode.OK);

        result["deleted"]!.AsArray().ShouldBeEmpty();
        result["refused"]!.AsArray().Select(static refusal => refusal!["reason"]!.GetValue<string>()).ShouldAllBe(static reason => reason == "NotListed");
        result["refused"]!.AsArray().Count.ShouldBe(names.Length);
        File.Exists(factory.ConfigPath).ShouldBeTrue();
        File.Exists(live).ShouldBeTrue();
        File.Exists(liveRecovery).ShouldBeTrue();
        Directory.Exists(Full(factory, "recovery/stale")).ShouldBeTrue();
    }

    [Fact]
    public async Task DeletingTheLastFileOfAnAreaKeepsTheAreaFolders()
    {
        await using AppFactory factory = new();
        string family = Seed(factory, SupersededFamily, TimeSpan.FromDays(6));
        using HttpClient client = factory.CreateMutatingClient();

        JsonObject result = await DeleteAsync(client, new { paths = _supersededOnly, confirm = true }, HttpStatusCode.OK);

        result["deleted"]!.AsArray().Count.ShouldBe(1);
        File.Exists(family).ShouldBeFalse();
        Directory.Exists(Path.GetDirectoryName(family)).ShouldBeFalse();
        Directory.Exists(Full(factory, "quarantine/superseded")).ShouldBeTrue();
    }

    [Fact]
    public async Task ARequestNamingNoFileIsRefused()
    {
        await using AppFactory factory = new();
        using HttpClient client = factory.CreateMutatingClient();

        JsonObject refusal = await DeleteAsync(client, new { paths = Array.Empty<string>(), confirm = true }, HttpStatusCode.Conflict);

        refusal["refusal"]!.GetValue<string>().ShouldBe("NothingNamed");
    }

    [Fact]
    public async Task NothingIsDeletedWhileAnotherCredentialChangeHoldsTheGate()
    {
        await using AppFactory factory = new();
        string path = Seed(factory, StaleRecovery, TimeSpan.FromDays(2));
        using HttpClient client = factory.CreateMutatingClient();
        using IDisposable permit = await factory.Services.GetRequiredService<CredentialMutationGate>()
            .AcquireAsync(TimeSpan.Zero, TestContext.Current.CancellationToken);

        JsonObject refusal = await DeleteAsync(client, new { paths = _staleOnly, confirm = true }, HttpStatusCode.Conflict);

        refusal["refusal"]!.GetValue<string>().ShouldBe("MutationInProgress");
        File.Exists(path).ShouldBeTrue();
    }

    [Fact]
    public async Task NothingIsDeletedWhileASwitchJournalIsOpen()
    {
        await using AppFactory factory = new();
        string path = Seed(factory, SupersededFamily, TimeSpan.FromDays(2));
        using HttpClient client = factory.CreateMutatingClient();
        await new SwitchJournal(factory.AppData).WriteAsync(
            new SwitchJournalEntry(
                new AccountEmail("a@example.com"),
                new RefreshTokenFingerprint(new string('1', 64)),
                Path.Combine(factory.ProfilesRoot, "a@example.com"),
                new AccountEmail("b@example.com"),
                new RefreshTokenFingerprint(new string('2', 64)),
                Path.Combine(factory.ProfilesRoot, "b@example.com"),
                SwitchStep.Parked,
                DateTimeOffset.UnixEpoch),
            TestContext.Current.CancellationToken);

        JsonObject refusal = await DeleteAsync(client, new { paths = _supersededOnly, confirm = true }, HttpStatusCode.Conflict);

        refusal["refusal"]!.GetValue<string>().ShouldBe("SwitchInFlight");
        File.Exists(path).ShouldBeTrue();
    }

    private static async Task<(string Outside, string Victim)> SeedOutsideVictimAsync(AppFactory factory)
    {
        string outside = Path.Combine(factory.Root, "outside");
        Directory.CreateDirectory(outside);
        string victim = Path.Combine(outside, ".credentials.json");
        await File.WriteAllTextAsync(victim, "{}", TestContext.Current.CancellationToken);
        Directory.CreateDirectory(Full(factory, "quarantine"));
        return (outside, victim);
    }

    private static async Task<(JsonArray Listed, JsonObject Result)> ListThenDeleteLinkedAsync(AppFactory factory)
    {
        using HttpClient client = factory.CreateMutatingClient();
        JsonArray listed = (await client.GetFromJsonAsync<JsonArray>(_list, TestContext.Current.CancellationToken))!;
        JsonObject result = await DeleteAsync(client, new { paths = _linkedOnly, confirm = true }, HttpStatusCode.OK);
        return (listed, result);
    }

    [Fact(SkipUnless = nameof(OnUnix), Skip = "Directory symbolic links need no privilege on Unix")]
    public async Task ASymbolicLinkInsideTheQuarantineIsNeitherListedNorFollowed()
    {
        await using AppFactory factory = new();
        (string outside, string victim) = await SeedOutsideVictimAsync(factory);
        Directory.CreateSymbolicLink(Full(factory, "quarantine/linked"), outside);
        (JsonArray listed, JsonObject result) = await ListThenDeleteLinkedAsync(factory);

        listed.ShouldBeEmpty();
        result["refused"]![0]!["reason"]!.GetValue<string>().ShouldBe("NotListed");
        File.Exists(victim).ShouldBeTrue();
    }

    [Fact(SkipUnless = nameof(OnWindows), Skip = "Junctions are a Windows reparse point")]
    public async Task AJunctionInsideTheQuarantineIsNeitherListedNorFollowed()
    {
        await using AppFactory factory = new();
        (string outside, string victim) = await SeedOutsideVictimAsync(factory);
        string junction = Full(factory, "quarantine/linked");
        if (!WindowsJunction.TryCreate(junction, outside))
        {
            Assert.Skip("This process cannot create a directory junction.");
        }

        try
        {
            (JsonArray listed, JsonObject result) = await ListThenDeleteLinkedAsync(factory);

            listed.ShouldBeEmpty();
            result["refused"]![0]!["reason"]!.GetValue<string>().ShouldBe("NotListed");
            File.Exists(victim).ShouldBeTrue();
        }
        finally
        {
            Directory.Delete(junction);
        }
    }

    [Fact]
    public async Task ADeleteWithoutTheMutationHeaderIsRefused()
    {
        await using AppFactory factory = new();
        string path = Seed(factory, StaleRecovery, TimeSpan.FromDays(2));
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            _delete, new { paths = _staleOnly, confirm = true }, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        File.Exists(path).ShouldBeTrue();
    }
}
