using ArchUnitNET.Domain;
using ArchUnitNET.Fluent;
using ArchUnitNET.Loader;
using ArchUnitNET.xUnitV3;

namespace ClaudeCodeAccountRotation.Core.Tests;

public sealed class ArchitectureTests
{
    private static readonly Architecture _coreArchitecture = new ArchLoader()
        .LoadAssemblies(typeof(ArchitectureTests).Assembly.GetReferencedAssemblies()
            .Where(a => string.Equals(a.Name, "ClaudeCodeAccountRotation.Core", StringComparison.Ordinal))
            .Select(System.Reflection.Assembly.Load)
            .ToArray())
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
}
