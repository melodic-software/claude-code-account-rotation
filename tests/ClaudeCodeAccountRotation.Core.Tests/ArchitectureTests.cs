using System.Text.RegularExpressions;
using ArchUnitNET.Domain;
using ArchUnitNET.Domain.Dependencies;
using ArchUnitNET.Fluent;
using ArchUnitNET.Loader;
using ArchUnitNET.xUnitV3;
using ClaudeCodeAccountRotation.Core.Configuration;

namespace ClaudeCodeAccountRotation.Core.Tests;

public sealed partial class ArchitectureTests
{
    private const string CoreNamespacePrefix = "ClaudeCodeAccountRotation.Core";

    private static readonly System.Reflection.Assembly _coreAssembly = typeof(Unit).Assembly;

    private static readonly Architecture _coreArchitecture = new ArchLoader()
        .LoadAssemblies(_coreAssembly)
        .Build();

    [Fact]
    public void CoreDoesNotDependOnAppOrAspNetCore()
    {
        IArchRule rule = ArchRuleDefinition.Types()
            .That().ResideInNamespaceMatching("^ClaudeCodeAccountRotation\\.Core")
            .Should().NotDependOnAnyTypesThat()
            .ResideInNamespaceMatching("^(ClaudeCodeAccountRotation\\.App|Microsoft\\.AspNetCore)");

        rule.Check(_coreArchitecture);
    }

    [Fact]
    public void CoreReferencesOnlyBaseClassLibraryAssemblies()
    {
        string[] nonBclReferences = [.. _coreAssembly.GetReferencedAssemblies()
            .Select(static name => name.Name ?? string.Empty)
            .Where(static name => !IsBclAssembly(name))];

        nonBclReferences.ShouldBeEmpty();
    }

    [Fact]
    public void CoreDoesNotDependOnIoHttpOrOperatingSystem()
    {
        IArchRule ioAndHttpRule = ArchRuleDefinition.Types()
            .That().ResideInNamespaceMatching("^ClaudeCodeAccountRotation\\.Core")
            .And().AreNot(typeof(ConfigurationSwitchCatalog))
            .Should().NotDependOnAnyTypesThat()
            .ResideInNamespaceMatching("^(ClaudeCodeAccountRotation\\.App|Microsoft\\.AspNetCore|System\\.IO|System\\.Net)");

        ioAndHttpRule.Check(_coreArchitecture);

        IArchRule osRule = ArchRuleDefinition.Types()
            .That().ResideInNamespaceMatching("^ClaudeCodeAccountRotation\\.Core")
            .Should().NotDependOnAnyTypesThat()
            .HaveFullName("System.OperatingSystem");

        osRule.Check(_coreArchitecture);
    }

    [Fact]
    public void CoreDomainNamespacesDoNotDependOnPorts()
    {
        IArchRule rule = ArchRuleDefinition.Types()
            .That().ResideInNamespaceMatching("^ClaudeCodeAccountRotation\\.Core\\.(Accounts|Configuration|Fleet|Identity|Providers|Quota|Routing|Switching)")
            .Should().NotDependOnAnyTypesThat()
            .ResideInNamespaceMatching("^ClaudeCodeAccountRotation\\.Core\\.Ports");

        rule.Check(_coreArchitecture);
    }

    [Fact]
    public void CoreNamespacesFormADirectedAcyclicGraph()
    {
        List<string> cycles = FindNamespaceCycles(_coreArchitecture, CoreNamespacePrefix);

        cycles.ShouldBeEmpty();
    }

    [Fact]
    public void CoreSourceFilesForbidRejectedGlossaryTerms()
    {
        string coreSource = Path.Combine(LocateRepositoryRoot(), "src", "ClaudeCodeAccountRotation.Core");
        List<string> violations = [];
        foreach (string file in Directory.EnumerateFiles(coreSource, "*.cs", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(coreSource, file);
            if (IsBuildOutput(relative))
            {
                continue;
            }

            string text = File.ReadAllText(file);
            foreach (Match match in RejectedGlossaryPattern().Matches(text))
            {
                violations.Add($"{relative}: {match.Value}");
            }
        }

        violations.ShouldBeEmpty();
    }

    private static readonly char[] _pathSeparators = ['/', '\\'];

    private static bool IsBuildOutput(string relativePath)
    {
        string[] segments = relativePath.Split(_pathSeparators);
        return segments.Length >= 1
            && (string.Equals(segments[0], "obj", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segments[0], "bin", StringComparison.OrdinalIgnoreCase));
    }

    private static string LocateRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ClaudeCodeAccountRotation.slnx")))
        {
            directory = directory.Parent;
        }

        return directory.ShouldNotBeNull().FullName;
    }

    [GeneratedRegex(@"\b(?:lineage|active\s+lanes)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RejectedGlossaryPattern();

    private static bool IsBclAssembly(string name) =>
        string.Equals(name, "netstandard", StringComparison.Ordinal)
        || string.Equals(name, "mscorlib", StringComparison.Ordinal)
        || name.StartsWith("System.", StringComparison.Ordinal);

    private static List<string> FindNamespaceCycles(Architecture architecture, string namespacePrefix)
    {
        Dictionary<string, HashSet<string>> adjacency = new(StringComparer.Ordinal);
        foreach (IType type in architecture.Types)
        {
            string? sourceNs = type.Namespace?.FullName;
            if (!IsInScope(sourceNs, namespacePrefix))
            {
                continue;
            }

            if (!adjacency.TryGetValue(sourceNs!, out HashSet<string>? targets))
            {
                targets = new HashSet<string>(StringComparer.Ordinal);
                adjacency[sourceNs!] = targets;
            }

            foreach (ITypeDependency dependency in type.Dependencies)
            {
                string? targetNs = dependency.Target?.Namespace?.FullName;
                if (IsInScope(targetNs, namespacePrefix)
                    && !string.Equals(sourceNs, targetNs, StringComparison.Ordinal))
                {
                    targets.Add(targetNs!);
                    adjacency.TryAdd(targetNs!, new HashSet<string>(StringComparer.Ordinal));
                }
            }
        }

        List<List<string>> sccs = TarjanScc(adjacency);
        return [.. sccs.Select(static scc => string.Join(" <-> ", scc))];
    }

    private static bool IsInScope(string? ns, string prefix) =>
        ns is not null
        && (string.Equals(ns, prefix, StringComparison.Ordinal)
            || ns.StartsWith(prefix + ".", StringComparison.Ordinal));

    private static List<List<string>> TarjanScc(Dictionary<string, HashSet<string>> adjacency)
    {
        TarjanState state = new(adjacency);
        foreach (string node in adjacency.Keys.OrderBy(static key => key, StringComparer.Ordinal))
        {
            if (!state.Indices.ContainsKey(node))
            {
                state.StrongConnect(node);
            }
        }

        return state.Components;
    }

    private sealed class TarjanState(Dictionary<string, HashSet<string>> adjacency)
    {
        private int _nextIndex;
        private readonly Stack<string> _stack = new();
        private readonly HashSet<string> _onStack = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _lowlinks = new(StringComparer.Ordinal);

        public Dictionary<string, int> Indices { get; } = new(StringComparer.Ordinal);

        public List<List<string>> Components { get; } = [];

        public void StrongConnect(string node)
        {
            Indices[node] = _nextIndex;
            _lowlinks[node] = _nextIndex;
            _nextIndex++;
            _stack.Push(node);
            _onStack.Add(node);

            foreach (string neighbor in adjacency[node].OrderBy(static key => key, StringComparer.Ordinal))
            {
                VisitNeighbor(node, neighbor);
            }

            if (_lowlinks[node] == Indices[node])
            {
                PopComponent(node);
            }
        }

        private void VisitNeighbor(string node, string neighbor)
        {
            if (!Indices.TryGetValue(neighbor, out int neighborIndex))
            {
                StrongConnect(neighbor);
                _lowlinks[node] = Math.Min(_lowlinks[node], _lowlinks[neighbor]);
            }
            else if (_onStack.Contains(neighbor))
            {
                _lowlinks[node] = Math.Min(_lowlinks[node], neighborIndex);
            }
        }

        private void PopComponent(string root)
        {
            List<string> component = [];
            while (true)
            {
                string member = _stack.Pop();
                _onStack.Remove(member);
                component.Add(member);
                if (string.Equals(member, root, StringComparison.Ordinal))
                {
                    break;
                }
            }

            if (component.Count > 1)
            {
                component.Sort(StringComparer.Ordinal);
                Components.Add(component);
            }
        }
    }
}
