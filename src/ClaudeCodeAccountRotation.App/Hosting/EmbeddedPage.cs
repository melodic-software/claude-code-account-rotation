using System.Reflection;

namespace ClaudeCodeAccountRotation.App.Hosting;

internal static class EmbeddedPage
{
    private const string ResourceName = "ClaudeCodeAccountRotation.App.wwwroot.index.html";

    private static readonly Lazy<string> _indexHtml = new(Load);

    public static string IndexHtml => _indexHtml.Value;

    private static string Load()
    {
        Assembly assembly = typeof(EmbeddedPage).Assembly;
        using Stream stream = assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("The embedded page " + ResourceName + " is missing from the executable.");
        using StreamReader reader = new(stream);
        return reader.ReadToEnd();
    }
}
