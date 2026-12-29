using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Tests.Adapters;

public abstract class ClaudeCliUsageTest : ClaudeCliTestWorkspace
{
    private const string Fake = """
        const fs = require("fs");
        const [mode, answerPath, recordPath, ...args] = process.argv.slice(2);
        const record = {
          args,
          cwd: process.cwd(),
          configDir: process.env.CLAUDE_CONFIG_DIR ?? null,
          flag: process.env.CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC ?? null,
          oauth: process.env.CLAUDE_CODE_OAUTH_TOKEN ?? null,
        };
        const say = (o) => process.stdout.write(JSON.stringify(o) + "\n");
        say({ type: "system", subtype: "hook_started", hook_name: "SessionStart" });
        if (mode === "too-old") {
          process.stderr.write("error: unknown option '--safe-mode'\n");
          process.exit(1);
        }
        let buffer = "";
        let answered = false;
        process.stdin.on("data", (chunk) => {
          buffer += chunk;
          const end = buffer.indexOf("\n");
          if (answered || end < 0) return;
          answered = true;
          record.request = JSON.parse(buffer.slice(0, end));
          fs.writeFileSync(recordPath, JSON.stringify(record));
          if (mode === "hang") return;
          say({ type: "control_response", response: { subtype: "success", request_id: "someone-else", response: {} } });
          const usage = JSON.parse(fs.readFileSync(answerPath, "utf8"));
          say({ type: "control_response", response: { subtype: "success", request_id: record.request.request_id, response: usage } });
        });
        process.stdin.on("end", () => process.exit(0));
        if (mode === "hang") setInterval(() => {}, 1000);
        """;

    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    protected string LiveDirectory => Path.Combine(Root, "live");

    protected string WorkingDirectory => Path.Combine(Root, "cli-usage");

    private string RecordPath => Path.Combine(Root, "record.json");

    private protected ClaudeCliUsageReader Reader(string mode, JsonObject? usage = null, TimeSpan? timeout = null)
    {
        string node = RequiredTool.OnPath("node");
        string script = Path.Combine(Root, "claude.cjs");
        string answer = Path.Combine(Root, "answer.json");
        File.WriteAllText(script, Fake);
        File.WriteAllText(answer, (usage ?? new JsonObject()).ToJsonString());
        return new ClaudeCliUsageReader(
            new ClaudeExecutable(node, [script, mode, answer, RecordPath]),
            ClaudeCliUsageReader.ConfigDirectoryFor(LiveDirectory, Path.Combine(LiveDirectory, ".claude.json"), Root),
            WorkingDirectory,
            timeout ?? TimeSpan.FromSeconds(30),
            TimeProvider.System);
    }

    protected JsonObject Record() => JsonNode.Parse(File.ReadAllText(RecordPath))!.AsObject();

    internal static JsonObject Usage(DateTimeOffset asOf) => JsonNode.Parse(
        """
        {
          "session": { "total_cost_usd": 0 },
          "subscription_type": "max",
          "rate_limits_available": true,
          "rate_limits": {
            "five_hour": { "utilization": 23, "resets_at": "2026-10-28T21:30:00.490598+00:00", "limit_dollars": null, "used_dollars": null, "remaining_dollars": null, "locked_reason": null },
            "seven_day": { "utilization": 6, "resets_at": "2026-11-03T22:00:00.490650+00:00", "limit_dollars": null, "used_dollars": null, "remaining_dollars": null, "locked_reason": null },
            "seven_day_opus": null,
            "iguana_necktie": { "utilization": 100, "resets_at": "2026-11-05T07:59:00+00:00", "limit_dollars": 250, "used_dollars": 250.2, "remaining_dollars": 0, "locked_reason": null },
            "extra_usage": { "is_enabled": false, "disabled_reason": null, "spend_limit_reached": false },
            "limits": [
              { "kind": "session", "group": "session", "percent": 23, "severity": "normal", "resets_at": "2026-10-28T21:30:00.490598+00:00", "scope": null, "is_active": true },
              { "kind": "weekly_all", "group": "weekly", "percent": 6, "severity": "normal", "resets_at": "2026-11-03T22:00:00.490650+00:00", "scope": null, "is_active": false }
            ],
            "seven_day_breakdown": { "as_of": "AS_OF", "rows": [] },
            "model_scoped": [ { "display_name": "Fable", "utilization": 0, "resets_at": "2026-11-03T22:00:00+00:00" } ]
          },
          "behaviors": null
        }
        """.Replace("AS_OF", asOf.ToString("O", System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal))!.AsObject();
}

[Collection(typeof(ProcessEnvironment))]
public sealed class ClaudeCliUsageEnvironmentTests : ClaudeCliUsageTest
{
    [Fact]
    public async Task AFreshAnswerComesBackInTheEndpointsShapeFromACleanChild()
    {
        DateTimeOffset asOf = TimeProvider.System.GetUtcNow();
        string? trafficFlag = Environment.GetEnvironmentVariable("CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC");
        string? oauthToken = Environment.GetEnvironmentVariable("CLAUDE_CODE_OAUTH_TOKEN");
        Environment.SetEnvironmentVariable("CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC", "1");
        Environment.SetEnvironmentVariable("CLAUDE_CODE_OAUTH_TOKEN", "not-the-live-login");
        try
        {
            Result<LiveUsageAnswer, string> read = await Reader("answer", Usage(asOf)).ReadAsync(Token);

            read.IsSuccess.ShouldBeTrue(read.IsFailure ? read.Error : null);
            read.Value.Body["limits"]![0]!["percent"]!.GetValue<double>().ShouldBe(23);
            read.Value.Body["extra_usage"]!["is_enabled"]!.GetValue<bool>().ShouldBeFalse();
            read.Value.Body.Select(static pair => pair.Key).ShouldBe(["limits", "extra_usage"], ignoreOrder: true);
            read.Value.CapturedAt.ShouldBe(asOf);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC", trafficFlag);
            Environment.SetEnvironmentVariable("CLAUDE_CODE_OAUTH_TOKEN", oauthToken);
        }

        JsonObject record = Record();
        record["args"]!.AsArray().Select(static arg => arg!.GetValue<string>()).ShouldBe(ClaudeCliUsageReader.Arguments);
        string cwd = Path.TrimEndingDirectorySeparator(record["cwd"]!.GetValue<string>());
        Path.GetFileName(cwd).ShouldBe("cli-usage");
        Path.GetFileName(Path.GetDirectoryName(cwd)).ShouldBe(Path.GetFileName(Root));
        record["configDir"]!.GetValue<string>().ShouldBe(Path.GetFullPath(LiveDirectory));
        record["flag"].ShouldBeNull();
        record["oauth"].ShouldBeNull();
        JsonObject request = record["request"]!.AsObject();
        request["type"]!.GetValue<string>().ShouldBe("control_request");
        request["request"]!["subtype"]!.GetValue<string>().ShouldBe("get_usage");
        request["request"]!["skip_behaviors"]!.GetValue<bool>().ShouldBeTrue();
    }
}

public sealed class ClaudeCliUsageReaderTests : ClaudeCliUsageTest
{
    [Fact]
    public async Task AStaleSnapshotIsRefusedRatherThanShownAsCurrent()
    {
        Result<LiveUsageAnswer, string> read = await Reader("answer", Usage(TimeProvider.System.GetUtcNow() - TimeSpan.FromMinutes(10))).ReadAsync(Token);

        read.IsFailure.ShouldBeTrue();
        read.Error.ShouldContain("snapshot captured at");
        read.Error.ShouldContain("CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC");
    }

    [Fact]
    public async Task ACliTooOldForTheRequestIsAFailureWithItsExitCodeAndNothingItPrinted()
    {
        Result<LiveUsageAnswer, string> read = await Reader("too-old").ReadAsync(Token);

        read.IsFailure.ShouldBeTrue();
        read.Error.ShouldContain("exited with code 1 without answering");
        read.Error.ShouldNotContain("unknown option");
    }

    [Fact]
    public async Task ACliThatNeverAnswersIsKilledAtTheTimeout()
    {
        Result<LiveUsageAnswer, string> read = await Reader("hang", timeout: TimeSpan.FromSeconds(2)).ReadAsync(Token);

        read.IsFailure.ShouldBeTrue();
        read.Error.ShouldContain("did not answer within 2 s");
    }

    [Fact]
    public async Task AMissingCliIsAFailure()
    {
        ClaudeCliUsageReader reader = new(
            new ClaudeExecutable(Path.Combine(Root, "no-such-claude"), []),
            ClaudeCliUsageReader.ConfigDirectoryFor(LiveDirectory, Path.Combine(LiveDirectory, ".claude.json"), Root),
            WorkingDirectory,
            TimeSpan.FromSeconds(5),
            TimeProvider.System);

        Result<LiveUsageAnswer, string> read = await reader.ReadAsync(Token);

        read.IsFailure.ShouldBeTrue();
        read.Error.ShouldBe("the CLI could not be started");
    }
}
