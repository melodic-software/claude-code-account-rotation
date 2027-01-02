using System.Text.RegularExpressions;

namespace ClaudeCodeAccountRotation.App.Tests;

public sealed partial class PublicHygieneContractTests
{
    private static readonly HashSet<string> _textExtensions =
    [
        with(StringComparer.OrdinalIgnoreCase),
        ".md",
        ".txt",
        ".sh",
        ".ps1",
        ".cs",
        ".json",
        ".yml",
        ".yaml",
        ".html",
        ".js",
        ".ts",
        ".mjs",
        ".cjs",
        ".xml",
        ".csproj",
        ".slnx",
        ".config",
    ];

    [Fact]
    public void TrackedDocsAndTestsContainNoPersonalEmailsOrPrivateFleetHostnames()
    {
        string repoRoot = LocateRepositoryRoot();
        List<string> violations = [];

        foreach (string file in EnumerateDocsAndTestFiles(repoRoot))
        {
            string relativePath = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            string[] lines = File.ReadAllLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                foreach (Match match in PersonalLiveEmailPattern().Matches(line))
                {
                    violations.Add($"{relativePath}:{i + 1}: personal email domain match '{match.Value}'");
                }

                foreach (Match match in PrivateFleetHostnamePattern().Matches(line))
                {
                    violations.Add($"{relativePath}:{i + 1}: private fleet hostname '{match.Value}'");
                }
            }
        }

        violations.ShouldBeEmpty(
            "CC-03 public-hygiene check failed: tracked docs and tests must not contain personal consumer email "
            + "addresses or private fleet hostnames (melo-desk-NNN / melo-lap-NNN / melo-phone-NNN). "
            + "Fix: replace personal emails with 'user@example.com' and private fleet hostnames with generic "
            + "placeholders such as 'desktop-host' or 'laptop-host'.");
    }

    private static IEnumerable<string> EnumerateDocsAndTestFiles(string repoRoot)
    {
        foreach (string rootMarkdown in Directory.EnumerateFiles(repoRoot, "*.md", SearchOption.TopDirectoryOnly))
        {
            yield return rootMarkdown;
        }

        foreach (string folderName in new[] { "docs", "tests" })
        {
            string folder = Path.Combine(repoRoot, folderName);
            if (!Directory.Exists(folder))
            {
                continue;
            }

            foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                if (IsBuildOutputPath(folder, file))
                {
                    continue;
                }

                if (_textExtensions.Contains(Path.GetExtension(file)))
                {
                    yield return file;
                }
            }
        }
    }

    private static bool IsBuildOutputPath(string root, string file)
    {
        string relative = Path.GetRelativePath(root, file).Replace('\\', '/');
        string[] segments = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string segment in segments)
        {
            if (string.Equals(segment, "bin", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segment, "obj", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segment, "node_modules", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static string LocateRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ClaudeCodeAccountRotation.slnx")))
        {
            directory = directory.Parent;
        }

        return directory.ShouldNotBeNull().FullName;
    }

    [GeneratedRegex(@"@live\.com\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PersonalLiveEmailPattern();

    [GeneratedRegex(@"\bmelo-(?:desk|lap|phone)-\d{3}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PrivateFleetHostnamePattern();
}
