using ArchUnitNET.Domain;
using ArchUnitNET.Fluent;
using ArchUnitNET.Loader;
using ArchUnitNET.xUnitV3;

namespace ClaudeCodeAccountRotation.Core.Tests;

public sealed class ArchitectureTests
{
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
    public void FleetAndProvidersDoNotDependOnAppOrIoOrHttpNamespaces()
    {
        IArchRule rule = ArchRuleDefinition.Types()
            .That().ResideInNamespaceMatching("^ClaudeCodeAccountRotation\\.Core\\.(Fleet|Providers)")
            .Should().NotDependOnAnyTypesThat()
            .ResideInNamespaceMatching("^(ClaudeCodeAccountRotation\\.App|Microsoft\\.AspNetCore|System\\.IO|System\\.Net)");

        rule.Check(_coreArchitecture);
    }

    private static bool IsBclAssembly(string name) =>
        string.Equals(name, "System.Runtime", StringComparison.Ordinal)
        || string.Equals(name, "netstandard", StringComparison.Ordinal)
        || string.Equals(name, "mscorlib", StringComparison.Ordinal)
        || name.StartsWith("System.", StringComparison.Ordinal);
}
