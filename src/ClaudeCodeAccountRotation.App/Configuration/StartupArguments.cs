using System.Globalization;
using ClaudeCodeAccountRotation.App.Cli;
using ClaudeCodeAccountRotation.Core;

namespace ClaudeCodeAccountRotation.App.Configuration;

/// <summary>The command line: <c>--config &lt;path&gt;</c>, <c>--port &lt;n&gt;</c>, <c>--open</c>, <c>--read-ci-usage</c>, JSON CLI subcommands (<c>status</c>, <c>refresh</c>, <c>plan</c>, <c>rotate-ci</c>, <c>diagnostics</c>), <c>mcp</c>, <c>--version</c>, <c>--help</c>.</summary>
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
    IReadOnlyList<string>? SubcommandArgs = null)
{
    public const string Usage = """
        claude-code-account-rotation [subcommand] [--config <path>] [--port <n>] [--open] [--read-ci-usage [--emails] [--all-accounts]] [--version] [--help]

          status            print compact JSON fleet status from the running leader and exit
          refresh           trigger a budget-safe quota refresh (--account <email>, --machine <id>, --wait) and exit
          plan              print burn-order queue and local/CI recommendations JSON and exit
          rotate-ci         execute Smart Rotate CI (--dry-run, --allow-overlap, --no-requeue, --force, --role <prefix>) and exit
          diagnostics       print diagnostics ring-buffer, log retention stats, and health JSON and exit
          mcp               run the built-in stdio MCP JSON-RPC 2.0 server backed by the running leader

          --config <path>   configuration file (default: <app data>/claude-code-account-rotation/config.json)
          --port <n>        listen port for this launch (overrides the configured port; 0 lets the operating system choose a free port)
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
        string? configPath = null;
        int? port = null;
        bool open = false;
        bool showVersion = false;
        bool showHelp = false;
        bool readCiUsage = false;
        bool emails = false;
        bool allAccounts = false;
        string? subcommand = null;
        List<string> subcommandArgs = [];

        int index = 0;
        while (index < arguments.Count)
        {
            string current = arguments[index];
            if (current == "--config" && index + 1 < arguments.Count)
            {
                configPath = arguments[++index];
                index++;
                continue;
            }

            if (subcommand is not null)
            {
                if (current is "--help" or "-h" or "/?")
                {
                    showHelp = true;
                }
                else
                {
                    subcommandArgs.Add(current);
                }

                index++;
                continue;
            }

            if (CliCommands.IsSubcommand(current))
            {
                subcommand = current;
                index++;
                continue;
            }

            switch (current)
            {
                case "--port" when index + 1 < arguments.Count:
                    if (!int.TryParse(arguments[++index], NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) || parsed is < 0 or > 65535)
                    {
                        return Result<StartupArguments, string>.Failure("--port expects a number between 0 and 65535");
                    }

                    port = parsed;
                    break;
                case "--open":
                    open = true;
                    break;
                case "--read-ci-usage":
                    readCiUsage = true;
                    break;
                case "--emails":
                    emails = true;
                    break;
                case "--all-accounts":
                    allAccounts = true;
                    break;
                case "--version":
                    showVersion = true;
                    break;
                case "--help" or "-h" or "/?":
                    showHelp = true;
                    break;
                default:
                    break;
            }

            index++;
        }

        if (emails && !readCiUsage)
        {
            return Result<StartupArguments, string>.Failure("--emails is valid only with --read-ci-usage");
        }

        if (allAccounts && !readCiUsage)
        {
            return Result<StartupArguments, string>.Failure("--all-accounts is valid only with --read-ci-usage");
        }

        return Result<StartupArguments, string>.Success(new StartupArguments(
            configPath,
            port,
            open,
            showVersion,
            showHelp,
            readCiUsage,
            emails,
            allAccounts,
            subcommand,
            subcommandArgs.Count > 0 ? subcommandArgs : null));
    }
}
