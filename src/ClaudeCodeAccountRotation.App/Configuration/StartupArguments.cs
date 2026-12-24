using System.Globalization;
using ClaudeCodeAccountRotation.App.Cli;
using ClaudeCodeAccountRotation.App.Sandbox;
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

          status            print compact JSON fleet status from the running leader and exit
          refresh           trigger a budget-safe quota refresh (--account <email>, --machine <id>, --wait) and exit
          plan              print burn-order queue and local/CI recommendations JSON and exit
          rotate-ci         execute Smart Rotate CI (--dry-run, --allow-overlap, --no-requeue, --force, --role <prefix>) and exit
          diagnostics       print diagnostics ring-buffer, log retention stats, and health JSON and exit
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
            if (current == "--config" && next is not null)
            {
                parsed = parsed with { ConfigPath = next };
                index++;
            }
            else if (parsed.Subcommand is not null && !IsHelp(current))
            {
                subcommandArgs.Add(current);
            }
            else if (current == "--port")
            {
                if (next is null || ParsePort(next) is not int port)
                {
                    return Result<StartupArguments, string>.Failure("--port expects a number between 0 and 65535");
                }

                parsed = parsed with { Port = port };
                index++;
            }
            else if (current == "--sandbox")
            {
                if (string.IsNullOrWhiteSpace(next))
                {
                    return Result<StartupArguments, string>.Failure("--sandbox requires a directory path");
                }

                parsed = parsed with { SandboxDirectory = next };
                index++;
            }
            else if (current == "--provider")
            {
                if (string.IsNullOrWhiteSpace(next))
                {
                    return Result<StartupArguments, string>.Failure("--provider expects 'fake' or 'replay'");
                }

                string rawProvider = next.Trim().ToLowerInvariant();
                if (rawProvider is not (SandboxProvider.Fake or SandboxProvider.Replay))
                {
                    return Result<StartupArguments, string>.Failure("--provider expects 'fake' or 'replay'");
                }

                parsed = parsed with { Provider = rawProvider };
                index++;
            }
            else if (current == "--scenario")
            {
                if (string.IsNullOrWhiteSpace(next))
                {
                    return Result<StartupArguments, string>.Failure("--scenario requires a JSON file path");
                }

                parsed = parsed with { ScenarioPath = next };
                index++;
            }
            else
            {
                parsed = parsed.WithSwitch(current);
            }
        }

        return subcommandArgs.Count > 0
            ? (parsed with { SubcommandArgs = subcommandArgs }).Validated()
            : parsed.Validated();
    }

    private static int? ParsePort(string text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int port) && port is >= 0 and <= 65535
            ? port
            : null;

    private static bool IsHelp(string argument) => argument is "--help" or "-h" or "/?";

    private StartupArguments WithSwitch(string argument) => argument switch
    {
        "--open" => this with { Open = true },
        "--read-ci-usage" => this with { ReadCiUsage = true },
        "--emails" => this with { Emails = true },
        "--all-accounts" => this with { AllAccounts = true },
        "--version" => this with { ShowVersion = true },
        _ when IsHelp(argument) => this with { ShowHelp = true },
        _ when CliCommands.IsSubcommand(argument)
            || string.Equals(argument, CliSnapshotCommand.SubcommandName, StringComparison.Ordinal) => this with { Subcommand = argument },
        _ => this,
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
