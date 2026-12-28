using System.Text.RegularExpressions;
using ClaudeCodeAccountRotation.App.Tests.Endpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace ClaudeCodeAccountRotation.App.Tests;

public sealed partial class FeaturesDocParityTests
{
    private const string FeaturesFileName = "FEATURES.md";
    private const string McpServerRelativePath = "src/ClaudeCodeAccountRotation.App/Mcp/McpStdioServer.cs";
    private const string McpRowPrefix = "| `claude-code-account-rotation mcp ";
    private const string HttpSectionHeading = "## HTTP Endpoints";
    private const string SectionHeadingPrefix = "## ";
    private const string LeaderMode = "Leader";
    private const string FollowerMode = "Follower";
    private const string BothModes = "Both";
    private const string DashboardShellPath = "/";
    private const string MissingMethod = "<no method>";
    private const int RouteColumn = 1;
    private const int ModeColumn = 2;

    private static readonly HashSet<string> _jsonRpcProtocolMethods = new(StringComparer.Ordinal) { "initialize", "ping" };
    private static readonly char[] _querySuffixStarts = ['[', '?'];

    [Fact]
    public void FeaturesDocListsEveryMcpToolAndTelemetryStream()
    {
        string source = ReadRepositoryFile(McpServerRelativePath);
        HashSet<string> tools = NamesIn(ToolDefinitionPattern().Matches(source));
        HashSet<string> streams = NamesIn(SwitchArmPattern().Matches(source));
        streams.ExceptWith(_jsonRpcProtocolMethods);
        streams.ExceptWith(tools);
        tools.ShouldNotBeEmpty();
        streams.ShouldNotBeEmpty();

        string mcpRow = ReadRepositoryFile(FeaturesFileName)
            .Split('\n')
            .Single(static line => line.StartsWith(McpRowPrefix, StringComparison.Ordinal));
        string streamList = StreamListPattern().Match(mcpRow).Value;
        HashSet<string> documentedStreams = NamesIn(DocumentedNamePattern().Matches(streamList));
        HashSet<string> documentedTools = NamesIn(DocumentedNamePattern().Matches(mcpRow));
        documentedTools.ExceptWith(documentedStreams);

        string[] drift =
        [
            .. Drift("MCP tool", tools, documentedTools),
            .. Drift("get_telemetry stream", streams, documentedStreams),
        ];

        drift.ShouldBeEmpty(
            $"CC-01 MCP parity check failed: the mcp row in {FeaturesFileName} must match {McpServerRelativePath}. "
            + "Fix: add each missing name to that row and delete each stale one; list tools as `name` and "
            + "get_telemetry streams inside '(streams: `name`, ...)'.");
    }

    [Fact]
    public async Task FeaturesDocListsEveryMappedHttpRoute()
    {
        await using AppFactory leader = new();
        await using FollowerAppFactory follower = new();
        _ = leader.CreateClient();
        _ = follower.CreateClient();
        HashSet<string> live = [.. MappedRoutes(leader.Services, LeaderMode), .. MappedRoutes(follower.Services, FollowerMode)];
        live.ShouldNotBeEmpty();

        string[] drift = [.. Drift("route", live, DocumentedRoutes(ReadRepositoryFile(FeaturesFileName)))];

        drift.ShouldBeEmpty(
            $"CC-02 HTTP route parity check failed: the '{HttpSectionHeading}' table in {FeaturesFileName} must match the "
            + "routes that Endpoints/*.cs and Hosting/AppComposition*.cs map in each mode. Fix: add each missing route as "
            + $"`METHOD /path` in a row whose Mode is {LeaderMode}, {FollowerMode} or {BothModes}, and delete each stale one; "
            + "a wildcard does not document a route.");
    }

    private static IEnumerable<string> Drift(string kind, HashSet<string> live, HashSet<string> documented) =>
    [
        .. live.Except(documented, StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(name => $"missing {kind}: {name}"),
        .. documented.Except(live, StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(name => $"stale {kind}: {name}"),
    ];

    private static IEnumerable<string> MappedRoutes(IServiceProvider services, string mode) =>
        services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .SelectMany(endpoint => (endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [HttpMethods.Get])
                .Select(method => RouteEntry(method, endpoint.RoutePattern.RawText.ShouldNotBeNull(), mode)));

    private static HashSet<string> DocumentedRoutes(string features)
    {
        IEnumerable<string[]> rows = features
            .Split('\n')
            .SkipWhile(static line => !line.StartsWith(HttpSectionHeading, StringComparison.Ordinal))
            .Skip(1)
            .TakeWhile(static line => !line.StartsWith(SectionHeadingPrefix, StringComparison.Ordinal))
            .Where(static line => line.StartsWith('|') && line.Contains('`', StringComparison.Ordinal))
            .Select(static line => line.Split('|', StringSplitOptions.TrimEntries));

        HashSet<string> routes = new(StringComparer.Ordinal);
        foreach (string[] cells in rows)
        {
            string[] modes = string.Equals(cells[ModeColumn], BothModes, StringComparison.Ordinal)
                ? [LeaderMode, FollowerMode]
                : [cells[ModeColumn]];
            routes.UnionWith(RoutesInCell(cells[RouteColumn])
                .Where(static route => !IsStaticFile(route.Path))
                .SelectMany(route => modes.Select(mode => RouteEntry(route.Method, route.Path, mode))));
        }

        return routes;
    }

    private static IEnumerable<(string Method, string Path)> RoutesInCell(string cell)
    {
        List<string> methods = [];
        bool methodsUsed = false;
        foreach (string token in CodeSpanPattern().Matches(cell)
            .SelectMany(static span => span.Groups["code"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)))
        {
            if (!token.StartsWith('/'))
            {
                if (methodsUsed)
                {
                    methods.Clear();
                    methodsUsed = false;
                }

                methods.Add(token);
                continue;
            }

            methodsUsed = true;
            string path = token.Split(_querySuffixStarts)[0];
            foreach (string method in methods.DefaultIfEmpty(MissingMethod))
            {
                yield return (method, path);
            }
        }
    }

    private static bool IsStaticFile(string path) =>
        string.Equals(path, DashboardShellPath, StringComparison.Ordinal) || Path.HasExtension(path);

    private static string RouteEntry(string method, string path, string mode) => $"{method} {path} ({mode})";

    private static HashSet<string> NamesIn(MatchCollection matches) =>
        matches.Select(static match => match.Groups["name"].Value).ToHashSet(StringComparer.Ordinal);

    private static string ReadRepositoryFile(string relativePath) =>
        File.ReadAllText(Path.Combine(PublicHygieneContractTests.LocateRepositoryRoot(), relativePath));

    [GeneratedRegex(@"\bToolDef\(\s*""(?<name>[a-z_]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex ToolDefinitionPattern();

    [GeneratedRegex(@"^\s+""(?<name>[a-z_]+)"" =>", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex SwitchArmPattern();

    [GeneratedRegex(@"\(streams: [^)]*\)", RegexOptions.CultureInvariant)]
    private static partial Regex StreamListPattern();

    [GeneratedRegex("`(?<name>[a-z_]+)`", RegexOptions.CultureInvariant)]
    private static partial Regex DocumentedNamePattern();

    [GeneratedRegex("`(?<code>[^`]+)`", RegexOptions.CultureInvariant)]
    private static partial Regex CodeSpanPattern();
}
