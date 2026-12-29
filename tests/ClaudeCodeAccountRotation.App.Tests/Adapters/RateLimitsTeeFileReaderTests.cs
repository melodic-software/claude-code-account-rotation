using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Tests.Adapters;

public sealed class RateLimitsTeeFileReaderTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
    private readonly string _teePath;

    public RateLimitsTeeFileReaderTests()
    {
        Directory.CreateDirectory(_directory);
        _teePath = Path.Combine(_directory, "rate-limits.json");
    }

    [Fact]
    public async Task AMissingFileIsAnAbsentSnapshot()
    {
        (await ReadAsync()).ShouldBeNull();
    }

    [Fact]
    public async Task TornJsonIsAnAbsentSnapshot()
    {
        await WriteAsync("""{"captured_at":"2026-09-07T15:33:52Z","rate_limits":{"five_ho""");

        (await ReadAsync()).ShouldBeNull();
    }

    [Fact]
    public async Task AFileWithoutRateLimitsIsAnAbsentSnapshot()
    {
        await WriteAsync("""{"captured_at":"2026-09-07T15:33:52Z","session_id":"s-1"}""");

        (await ReadAsync()).ShouldBeNull();
    }

    [Fact]
    public async Task ParsesBothWindowsAndTheSessionId()
    {
        await WriteAsync(Tee(email: null));

        StatuslineSnapshot snapshot = (await ReadAsync())!;

        snapshot.CapturedAt.ShouldBe(DateTimeOffset.Parse("2026-09-07T15:33:52Z", System.Globalization.CultureInfo.InvariantCulture));
        snapshot.SessionId.ShouldBe("00000000-0000-4000-8000-000000000001");
        snapshot.FiveHourPercent.ShouldBe(69);
        snapshot.FiveHourResetsAt.ShouldBe(DateTimeOffset.FromUnixTimeSeconds(1788800400));
        snapshot.SevenDayPercent.ShouldBe(43);
        snapshot.SevenDayResetsAt.ShouldBe(DateTimeOffset.FromUnixTimeSeconds(1789315200));
    }

    [Fact]
    public async Task ParsesAccountEmailWhenPresent()
    {
        await WriteAsync(Tee("Dev.A@example.com"));

        StatuslineSnapshot snapshot = (await ReadAsync())!;

        snapshot.Account!.Value.Value.ShouldBe("dev.a@example.com");
    }

    [Fact]
    public async Task AnOlderWriterWithoutAnAccountKeyLeavesTheSnapshotUnattributed()
    {
        await WriteAsync(Tee(email: null));

        (await ReadAsync())!.Account.ShouldBeNull();
    }

    [Theory]
    [InlineData("""{"uuid":"u-1"}""")]
    [InlineData("\"not-an-email\"")]
    public async Task AnUntrustworthyAccountValueLeavesTheSnapshotUnattributed(string accountValue)
    {
        await WriteAsync("""{"captured_at":"2026-09-07T15:33:52Z","rate_limits":{"five_hour":{"used_percentage":69,"resets_at":1788800400}},"account":"""
            + accountValue
            + "}");

        (await ReadAsync())!.Account.ShouldBeNull();
    }

    [Fact]
    public async Task AnAbsurdPercentageLeavesThatWindowUnknownAndKeepsTheOther()
    {
        await WriteAsync("""
            {"captured_at":"2026-09-07T15:33:52Z","rate_limits":{"five_hour":{"used_percentage":4200,"resets_at":1788800400},"seven_day":{"used_percentage":43,"resets_at":1789315200}}}
            """);

        StatuslineSnapshot snapshot = (await ReadAsync())!;

        snapshot.FiveHourPercent.ShouldBeNull();
        snapshot.SevenDayPercent.ShouldBe(43);
    }

    [Theory]
    [InlineData(1000000000000000000L)]
    [InlineData(-1000000000000000000L)]
    public async Task AnOutOfRangeResetTimeLeavesThatWindowsInstantUnknown(long absurd)
    {
        await WriteAsync(Tee("dev.a@example.com", fiveHourResetsAt: absurd));

        StatuslineSnapshot snapshot = (await ReadAsync())!;

        snapshot.FiveHourResetsAt.ShouldBeNull();
        snapshot.FiveHourPercent.ShouldBe(69);
        snapshot.SevenDayResetsAt.ShouldBe(DateTimeOffset.FromUnixTimeSeconds(1789315200));
        snapshot.Account!.Value.Value.ShouldBe("dev.a@example.com");
    }

    [Fact]
    public async Task AnOutOfRangeCapturedAtIsAnAbsentSnapshot()
    {
        await WriteAsync("""{"captured_at":1000000000000000000,"rate_limits":{"five_hour":{"used_percentage":69}}}""");

        (await ReadAsync()).ShouldBeNull();
    }

    [Fact]
    public async Task APathThatCannotBeOpenedIsAnAbsentSnapshot()
    {
        await WriteAsync(Tee("dev.a@example.com"));
        DenyReading(_teePath);
        try
        {
            File.Exists(_teePath).ShouldBeTrue();
            Should.Throw<UnauthorizedAccessException>(() => new FileStream(_teePath, FileMode.Open, FileAccess.Read));

            (await ReadAsync()).ShouldBeNull();
        }
        finally
        {
            AllowReading(_teePath);
        }
    }

    internal static void DenyReading(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            SetWindowsReadDeny(path, deny: true);
        }
        else
        {
            File.SetUnixFileMode(path, UnixFileMode.None);
        }
    }

    internal static void AllowReading(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            SetWindowsReadDeny(path, deny: false);
        }
        else
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void SetWindowsReadDeny(string path, bool deny)
    {
        FileInfo file = new(path);
        System.Security.AccessControl.FileSecurity security = file.GetAccessControl();
        System.Security.AccessControl.FileSystemAccessRule rule = new(
            System.Security.Principal.WindowsIdentity.GetCurrent().User!,
            System.Security.AccessControl.FileSystemRights.Read,
            System.Security.AccessControl.AccessControlType.Deny);
        if (deny)
        {
            security.AddAccessRule(rule);
        }
        else
        {
            security.RemoveAccessRuleAll(rule);
        }

        file.SetAccessControl(security);
    }

    internal static string Tee(string? email, long fiveHourResetsAt = 1788800400, long sevenDayResetsAt = 1789315200)
    {
        JsonObject tee = new()
        {
            ["captured_at"] = "2026-09-07T15:33:52Z",
            ["session_id"] = "00000000-0000-4000-8000-000000000001",
            ["session_name"] = "a session",
            ["rate_limits"] = new JsonObject
            {
                ["five_hour"] = new JsonObject { ["used_percentage"] = 69, ["resets_at"] = fiveHourResetsAt },
                ["seven_day"] = new JsonObject { ["used_percentage"] = 43, ["resets_at"] = sevenDayResetsAt },
            },
        };
        if (email is not null)
        {
            tee["account"] = new JsonObject { ["email"] = email };
        }

        return tee.ToJsonString();
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public async Task ReadsVersionedXdgInstanceMatchingConfigDirectoryAndIgnoresOtherInstances()
    {
        string usageRoot = Path.Combine(_directory, "xdg-state");
        string liveA = Path.Combine(_directory, "claude-a");
        string liveB = Path.Combine(_directory, "claude-b");
        string dirA = Path.Combine(usageRoot, "instances", "opaque-key-1");
        string dirB = Path.Combine(usageRoot, "instances", "opaque-key-2");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        await File.WriteAllTextAsync(
            Path.Combine(dirA, "rate-limits.json"),
            VersionedTee("a@example.com", liveA, "2026-09-07T15:40:00Z", 42),
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(dirB, "rate-limits.json"),
            VersionedTee("b@example.com", liveB, "2026-09-07T15:45:00Z", 88),
            TestContext.Current.CancellationToken);

        RateLimitsTeeFileReader readerA = new(usageRoot, liveA, []);
        RateLimitsTeeFileReader readerB = new(usageRoot, liveB, []);

        StatuslineSnapshot snapA = (await readerA.ReadAsync(TestContext.Current.CancellationToken)).ShouldNotBeNull();
        StatuslineSnapshot snapB = (await readerB.ReadAsync(TestContext.Current.CancellationToken)).ShouldNotBeNull();
        snapA.Account!.Value.Value.ShouldBe("a@example.com");
        snapA.FiveHourPercent.ShouldBe(42);
        snapB.Account!.Value.Value.ShouldBe("b@example.com");
        snapB.FiveHourPercent.ShouldBe(88);

        RateLimitsTeeFileReader.MatchesConfigDirectory(@"D:\Profiles\Example\.claude", @"d:\profiles\example\.claude\", isWindows: true).ShouldBeTrue();
        RateLimitsTeeFileReader.MatchesConfigDirectory("/srv/Example/.claude", "/srv/example/.claude", isWindows: false).ShouldBeFalse();
    }

    [Fact]
    public async Task IgnoresAndLogsUnknownSchemaVersionAndPicksNewestAcrossVersionedAndLegacyPaths()
    {
        string usageRoot = Path.Combine(_directory, "xdg-state");
        string live = Path.Combine(_directory, "claude-live");
        string badDir = Path.Combine(usageRoot, "instances", "bad-ver");
        string goodDir = Path.Combine(usageRoot, "instances", "good-ver");
        Directory.CreateDirectory(badDir);
        Directory.CreateDirectory(goodDir);

        await File.WriteAllTextAsync(
            Path.Combine(badDir, "rate-limits.json"),
            VersionedTee("future@example.com", live, "2026-09-07T16:00:00Z", 99, schemaVersion: 99),
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(goodDir, "rate-limits.json"),
            VersionedTee("xdg@example.com", live, "2026-09-07T15:35:00Z", 55),
            TestContext.Current.CancellationToken);
        await WriteAsync(Tee("legacy@example.com"));

        RecordingLogger logger = new();
        RateLimitsTeeFileReader reader = new(usageRoot, live, [_teePath], logger);
        StatuslineSnapshot newest = (await reader.ReadAsync(TestContext.Current.CancellationToken)).ShouldNotBeNull();

        newest.Account!.Value.Value.ShouldBe("xdg@example.com");
        newest.FiveHourPercent.ShouldBe(55);
        logger.Messages.ShouldContain(m => m.Contains("99", StringComparison.Ordinal));
    }

    private static string VersionedTee(string email, string configDirectory, string capturedAt, double fiveHourPercent, int schemaVersion = 1) =>
        new JsonObject
        {
            ["schema_version"] = schemaVersion,
            ["config_directory"] = configDirectory,
            ["captured_at"] = capturedAt,
            ["account"] = new JsonObject { ["email"] = email },
            ["rate_limits"] = new JsonObject
            {
                ["five_hour"] = new JsonObject { ["used_percentage"] = fiveHourPercent, ["resets_at"] = 1788800400 },
                ["seven_day"] = new JsonObject { ["used_percentage"] = 43, ["resets_at"] = 1789315200 },
            },
        }.ToJsonString();

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    private Task<StatuslineSnapshot?> ReadAsync() => new RateLimitsTeeFileReader(_teePath).ReadAsync(TestContext.Current.CancellationToken);

    private Task WriteAsync(string content) => File.WriteAllTextAsync(_teePath, content, TestContext.Current.CancellationToken);
}
