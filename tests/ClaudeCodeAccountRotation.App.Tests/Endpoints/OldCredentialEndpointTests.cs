using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

public sealed class OldCredentialEndpointTests
{
    private const string Secret = "refresh-token-never-shown";
    private const string QuarantinedTemp = "quarantine/20260901T000000Z-temp-acct/.credentials.json.0123.tmp";
    private const string SupersededFamily = "quarantine/superseded/acct-abcdef012345/.credentials.json";
    private const string StaleRecovery = "recovery/stale/acct.20260801T000000000Z.credentials.json";
    private const string RecoveryRootFile = "recovery/notes.txt";

    private static readonly Uri _list = new("/api/old-credentials", UriKind.Relative);
    private static readonly Uri _delete = new("/api/old-credentials/delete", UriKind.Relative);
    private static readonly string[] _staleOnly = [StaleRecovery];
    private static readonly string[] _tempAndStale = [QuarantinedTemp, StaleRecovery];
    private static readonly string[] _linkedOnly = ["quarantine/linked/.credentials.json"];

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

        string raw = await client.GetStringAsync(_list, TestContext.Current.CancellationToken);
        JsonArray listed = JsonNode.Parse(raw)!.AsArray();

        listed.Select(static entry => entry!["path"]!.GetValue<string>())
            .ShouldBe([QuarantinedTemp, SupersededFamily, StaleRecovery]);
        listed.Select(static entry => entry!["area"]!.GetValue<string>())
            .ShouldBe(["quarantine", "superseded", "recovery-stale"]);
        listed.Select(static entry => entry!["ageSeconds"]!.GetValue<long>())
            .ShouldBe([6 * 86400L, 3 * 3600L, 37 * 86400L]);
        listed[2]!["sizeBytes"]!.GetValue<long>().ShouldBe(new FileInfo(stale).Length);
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
            "quarantine",
            "recovery/stale",
            string.Empty,
        ];
        using HttpClient client = factory.CreateMutatingClient();

        JsonObject result = await DeleteAsync(client, new { paths = names, confirm = true }, HttpStatusCode.OK);

        result["deleted"]!.AsArray().ShouldBeEmpty();
        result["refused"]!.AsArray().Select(static refusal => refusal!["reason"]!.GetValue<string>()).ShouldAllBe(static reason => reason == "NotListed");
        result["refused"]!.AsArray().Count.ShouldBe(names.Length);
        File.Exists(factory.ConfigPath).ShouldBeTrue();
        File.Exists(live).ShouldBeTrue();
        Directory.Exists(Full(factory, "recovery/stale")).ShouldBeTrue();
    }

    [Fact(SkipUnless = nameof(OnWindows), Skip = "Junctions are a Windows reparse point")]
    public async Task AJunctionInsideTheQuarantineIsNeitherListedNorFollowed()
    {
        await using AppFactory factory = new();
        string outside = Path.Combine(factory.Root, "outside");
        Directory.CreateDirectory(outside);
        string victim = Path.Combine(outside, ".credentials.json");
        await File.WriteAllTextAsync(victim, "{}", TestContext.Current.CancellationToken);
        Directory.CreateDirectory(Full(factory, "quarantine"));
        string junction = Full(factory, "quarantine/linked");
        if (!WindowsJunction.TryCreate(junction, outside))
        {
            Assert.Skip("This process cannot create a directory junction.");
        }

        try
        {
            using HttpClient client = factory.CreateMutatingClient();
            JsonArray listed = (await client.GetFromJsonAsync<JsonArray>(_list, TestContext.Current.CancellationToken))!;
            JsonObject result = await DeleteAsync(client, new { paths = _linkedOnly, confirm = true }, HttpStatusCode.OK);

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
