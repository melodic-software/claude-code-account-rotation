using System.Text.RegularExpressions;

namespace ClaudeCodeAccountRotation.App.Tests;

public sealed partial class GlossaryTokenFamilyLoginContractTests
{
    [Fact]
    public void SourceAndTestsUseTokenFamilyLoginTerminology()
    {
        string root = PublicHygieneContractTests.LocateRepositoryRoot();
        string[] folders = [Path.Combine(root, "src"), Path.Combine(root, "tests")];
        List<string> violations = [];
        foreach (string file in folders.SelectMany(EnumerateTextFiles).Order(StringComparer.Ordinal))
        {
            string relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative is "tests/ClaudeCodeAccountRotation.App.Tests/GlossaryTokenFamilyLoginContractTests.cs"
                or "tests/ClaudeCodeAccountRotation.App.Tests/ArchitectureTests.cs"
                or "tests/ClaudeCodeAccountRotation.App.Tests/PostureContractTests.cs"
                or "tests/ClaudeCodeAccountRotation.Core.Tests/ArchitectureTests.cs"
                or "tests/js/architecture.test.js")
            {
                continue;
            }

            int lineNumber = 0;
            foreach (string line in File.ReadLines(file))
            {
                lineNumber++;
                if (IsHistoricalAcceptanceRun(relative, line))
                {
                    continue;
                }

                foreach (Match match in RejectedGlossaryPattern().Matches(line))
                {
                    violations.Add($"{relative}:{lineNumber}: {match.Value}");
                }
            }
        }

        violations.ShouldBeEmpty(
            "Rejected glossary terms found (see 'Token family' in GLOSSARY.md). "
            + "Fix: rename lineage to tokenFamily and session login to tokenFamilyLogin.");
    }

    private static bool IsHistoricalAcceptanceRun(string relative, string line) =>
        relative == "tests/acceptance/README.md" && line.StartsWith("| 2026-09-21 |", StringComparison.Ordinal);

    private static IEnumerable<string> EnumerateTextFiles(string directory)
    {
        foreach (string file in Directory.EnumerateFiles(directory))
        {
            if (!file.EndsWith(".woff2", StringComparison.OrdinalIgnoreCase))
            {
                yield return file;
            }
        }

        foreach (string child in Directory.EnumerateDirectories(directory))
        {
            if (Path.GetFileName(child) is "bin" or "obj" or "TestResults" or "publish" or "node_modules")
            {
                continue;
            }

            foreach (string file in EnumerateTextFiles(child))
            {
                yield return file;
            }
        }
    }

    [GeneratedRegex(@"lineage|session[-_ ]?login", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RejectedGlossaryPattern();
}
