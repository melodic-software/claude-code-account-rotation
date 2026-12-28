using System.Globalization;
using ClaudeCodeAccountRotation.Core;

namespace ClaudeCodeAccountRotation.App.Configuration;

internal sealed record StartupArguments(
    string? ConfigPath,
    int? Port,
    bool Open,
    bool ShowVersion,
    bool ShowHelp,
    bool ReadCiUsage = false,
    bool Emails = false,
    bool AllAccounts = false,
    string? Subcommand = null,
    IReadOnlyList<string>? SubcommandArgs = null,
    string? SandboxDirectory = null,
    string? Provider = null,
    string? ScenarioPath = null)
{
    public bool IsSandbox => !string.IsNullOrWhiteSpace(SandboxDirectory);

    public string EffectiveProvider => Provider ?? (IsSandbox ? SandboxProvider.Fake : SandboxProvider.Live);

    public const string Usage = """
        claude-code-account-rotation [subcommand] [--config <path>] [--port <n>] [--sandbox <dir> [--provider fake|replay] [--scenario <path>]] [--open] [--read-ci-usage [--emails] [--all-accounts]] [--version] [--help]

          status            print compact JSON fleet status from the running leader (--machine <id>, --json) and exit
          refresh           trigger a budget-safe quota refresh (--account <email>, --machine <id>, --wait) and exit
          plan              print burn-order queue and local/CI recommendations JSON (--json) and exit
          switch            switch an eligible side (--machine <id>, --side <name>, --account <email>, --dry-run) and exit
          automation        print the running leader's automation policy (--json) and exit
          rotate-ci         execute Smart Rotate CI (--dry-run, --account <current holder>, --role <prefix>, --roles <csv>, --allow-overlap, --requeue, --no-requeue, --force) and exit
          diagnostics       print diagnostics ring-buffer, log retention stats, and health JSON (--machine <id>, --limit <n>, --json) and exit
          snapshot-redacted capture an anonymized sandbox scenario JSON from the running leader and exit
          mcp               run the built-in stdio MCP JSON-RPC 2.0 server backed by the running leader

          --config <path>   configuration file (default: <app data>/claude-code-account-rotation/config.json)
          --port <n>        listen port for this launch (overrides the configured port; 0 lets the operating system choose a free port)
          --sandbox <dir>   run in isolated non-destructive sandbox mode with all files scoped under <dir>
          --provider <kind> adapter provider when running with --sandbox: fake (default) or replay
          --scenario <path> optional JSON scenario file to seed into --sandbox <dir>
          --open            open the dashboard in the default browser, signed in; if an instance is already running, open that one and exit;
                            on Windows with none running, start one in the background with no window, open it, and exit
          --read-ci-usage   ask the running instance to read every CI-role account's usage now, wait for it,
                            print one line per account (roster index, roles, read outcome, each window), and exit
          --emails          with --read-ci-usage, add each account's e-mail to the table
          --all-accounts    with --read-ci-usage, print every roster account, not only the CI-role ones;
                            only the CI-role accounts are read, the rest show their last figures
          --version         print the version and exit
          --help, -h, /?    print this text and exit
        """;

    public static Result<StartupArguments, string> Parse(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        StartupArguments parsed = new(ConfigPath: null, Port: null, Open: false, ShowVersion: false, ShowHelp: false);
        List<string> subcommandArgs = [];

        int index = 0;
        while (index < arguments.Count)
        {
            string current = arguments[index++];
            string? next = index < arguments.Count ? arguments[index] : null;
            if (parsed.WithValue(current, next) is Result<StartupArguments, string> valued)
            {
                if (valued.IsFailure)
                {
                    return valued;
                }

                parsed = valued.Value;
                index++;
            }
            else if (parsed.Subcommand is not null && !IsHelp(current))
            {
                subcommandArgs.Add(current);
            }
            else
            {
                Result<StartupArguments, string> switched = parsed.WithSwitch(current);
                if (switched.IsFailure)
                {
                    return switched;
                }

                parsed = switched.Value;
            }
        }

        return subcommandArgs.Count > 0
            ? (parsed with { SubcommandArgs = subcommandArgs }).Validated()
            : parsed.Validated();
    }

    private Result<StartupArguments, string>? WithValue(string option, string? value) => option switch
    {
        "--config" when !string.IsNullOrWhiteSpace(value) => Result<StartupArguments, string>.Success(this with { ConfigPath = value }),
        "--config" => Result<StartupArguments, string>.Failure("--config requires a file path"),
        "--port" when ParsePort(value) is int port => Result<StartupArguments, string>.Success(this with { Port = port }),
        "--port" => Result<StartupArguments, string>.Failure("--port expects a number between 0 and 65535"),
        "--sandbox" when !string.IsNullOrWhiteSpace(value) => Result<StartupArguments, string>.Success(this with { SandboxDirectory = value }),
        "--sandbox" => Result<StartupArguments, string>.Failure("--sandbox requires a directory path"),
        "--provider" when value?.Trim().ToLowerInvariant() is (SandboxProvider.Fake or SandboxProvider.Replay) and string provider =>
            Result<StartupArguments, string>.Success(this with { Provider = provider }),
        "--provider" => Result<StartupArguments, string>.Failure("--provider expects 'fake' or 'replay'"),
        "--scenario" when !string.IsNullOrWhiteSpace(value) => Result<StartupArguments, string>.Success(this with { ScenarioPath = value }),
        "--scenario" => Result<StartupArguments, string>.Failure("--scenario requires a JSON file path"),
        _ when IsKnownHostKey(option) && value is not null => Result<StartupArguments, string>.Success(this),
        _ when IsKnownHostKey(option) => Result<StartupArguments, string>.Failure(option + ": missing value"),
        _ => null,
    };

    private static readonly string[] _knownHostKeys =
    [
        "--environment",
        "--contentRoot",
        "--applicationName",
        "--urls",
    ];

    private static readonly string[] _knownHostConfigPrefixes =
    [
        "--ClaudeCodeAccountRotation:",
        "--Logging:",
    ];

    private static readonly string[] _knownHostAssignmentPrefixes =
    [
        "--environment=",
        "--contentRoot=",
        "--applicationName=",
        "--urls=",
        "--ClaudeCodeAccountRotation=",
    ];

    private static bool IsKnownHostKey(string option) =>
        _knownHostKeys.Any(key => option.Equals(key, StringComparison.OrdinalIgnoreCase))
        || (IsKnownHostConfigPrefix(option) && !option.Contains('=', StringComparison.Ordinal));

    private static bool IsKnownHostAssignment(string argument) =>
        _knownHostAssignmentPrefixes.Any(prefix => argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        || (IsKnownHostConfigPrefix(argument) && argument.Contains('=', StringComparison.Ordinal));

    private static bool IsKnownHostConfigPrefix(string argument) =>
        _knownHostConfigPrefixes.Any(prefix => argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private static int? ParsePort(string? text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int port) && port is >= 0 and <= 65535
            ? port
            : null;

    private static bool IsHelp(string argument) => argument is "--help" or "-h" or "/?";

    private Result<StartupArguments, string> WithSwitch(string argument) => argument switch
    {
        "--open" => Result<StartupArguments, string>.Success(this with { Open = true }),
        "--read-ci-usage" => Result<StartupArguments, string>.Success(this with { ReadCiUsage = true }),
        "--emails" => Result<StartupArguments, string>.Success(this with { Emails = true }),
        "--all-accounts" => Result<StartupArguments, string>.Success(this with { AllAccounts = true }),
        "--version" => Result<StartupArguments, string>.Success(this with { ShowVersion = true }),
        _ when IsHelp(argument) => Result<StartupArguments, string>.Success(this with { ShowHelp = true }),
        _ when IsKnownHostAssignment(argument) => Result<StartupArguments, string>.Success(this),
        _ when CliSubcommands.IsSubcommand(argument) =>
            Result<StartupArguments, string>.Success(this with { Subcommand = argument }),
        _ => Result<StartupArguments, string>.Failure("unknown option or subcommand: " + argument),
    };

    private Result<StartupArguments, string> Validated()
    {
        if (Emails && !ReadCiUsage)
        {
            return Result<StartupArguments, string>.Failure("--emails is valid only with --read-ci-usage");
        }

        if (AllAccounts && !ReadCiUsage)
        {
            return Result<StartupArguments, string>.Failure("--all-accounts is valid only with --read-ci-usage");
        }

        if (Provider is not null && !IsSandbox)
        {
            return Result<StartupArguments, string>.Failure(
                "--provider " + Provider + " is refused without --sandbox <dir>; non-live providers require an isolated sandbox directory");
        }

        if (ScenarioPath is not null && !IsSandbox)
        {
            return Result<StartupArguments, string>.Failure("--scenario is valid only with --sandbox <dir>");
        }

        return Result<StartupArguments, string>.Success(
            IsSandbox && Provider is null ? this with { Provider = SandboxProvider.Fake } : this);
    }
}
