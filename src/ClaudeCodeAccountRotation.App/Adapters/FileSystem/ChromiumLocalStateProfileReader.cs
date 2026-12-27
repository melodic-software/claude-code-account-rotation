using System.Globalization;
using System.Text.Json;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

internal sealed class ChromiumLocalStateProfileReader : IBrowserProfileReader
{
    private readonly Func<BrowserFamily, string?> _localStatePath;

    public ChromiumLocalStateProfileReader(Func<BrowserFamily, string?>? localStatePath = null) =>
        _localStatePath = localStatePath ?? LocalStatePath;

    public async Task<IReadOnlyList<BrowserProfile>> ReadAsync(CancellationToken cancellationToken)
    {
        List<BrowserProfile> profiles = [];
        foreach (BrowserFamily browser in Enum.GetValues<BrowserFamily>())
        {
            profiles.AddRange(await ReadAsync(browser, cancellationToken));
        }

        return profiles;
    }

    internal static string WindowsVendorPath(BrowserFamily browser) => browser switch
    {
        BrowserFamily.Chrome => Path.Combine("Google", "Chrome"),
        BrowserFamily.Edge => Path.Combine("Microsoft", "Edge"),
        _ => Path.Combine("BraveSoftware", "Brave-Browser"),
    };

    internal static string? LocalStatePath(BrowserFamily browser)
    {
        if (OperatingSystem.IsWindows())
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return string.IsNullOrWhiteSpace(root)
                ? null
                : Path.Combine(root, WindowsVendorPath(browser), "User Data", "Local State");
        }

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
        {
            return null;
        }

        if (OperatingSystem.IsMacOS())
        {
            string bundle = browser switch
            {
                BrowserFamily.Chrome => Path.Combine("Google", "Chrome"),
                BrowserFamily.Edge => "Microsoft Edge",
                _ => Path.Combine("BraveSoftware", "Brave-Browser"),
            };
            return Path.Combine(home, "Library", "Application Support", bundle, "Local State");
        }

        string configured = browser switch
        {
            BrowserFamily.Chrome => "google-chrome",
            BrowserFamily.Edge => "microsoft-edge",
            _ => Path.Combine("BraveSoftware", "Brave-Browser"),
        };
        return Path.Combine(home, ".config", configured, "Local State");
    }

    private async Task<IReadOnlyList<BrowserProfile>> ReadAsync(BrowserFamily browser, CancellationToken cancellationToken)
    {
        if (_localStatePath(browser) is not string path || string.IsNullOrWhiteSpace(path))
        {
            return [];
        }

        byte[] bytes;
        try
        {
            bytes = await SharedFileReader.ReadAllBytesAsync(path, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(bytes);
            return Profiles(browser, document.RootElement);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static List<BrowserProfile> Profiles(BrowserFamily browser, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("profile", out JsonElement profile)
            || profile.ValueKind != JsonValueKind.Object
            || !profile.TryGetProperty("info_cache", out JsonElement cache)
            || cache.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        List<BrowserProfile> profiles = [];
        foreach (JsonProperty entry in cache.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            profiles.Add(new BrowserProfile(browser, entry.Name, Text(entry.Value, "name") ?? entry.Name, SignedInAs(entry.Value)));
        }

        profiles.Sort(static (left, right) => CompareDirectories(left.Directory, right.Directory));
        return profiles;
    }

    private static int CompareDirectories(string left, string right)
    {
        (int leftRank, int leftNumber) = Rank(left);
        (int rightRank, int rightNumber) = Rank(right);
        int byRank = leftRank.CompareTo(rightRank);
        if (byRank != 0)
        {
            return byRank;
        }

        int byNumber = leftNumber.CompareTo(rightNumber);
        return byNumber == 0 ? string.CompareOrdinal(left, right) : byNumber;
    }

    private static (int Rank, int Number) Rank(string directory)
    {
        const string prefix = "Profile ";
        if (directory == "Default")
        {
            return (0, 0);
        }

        if (directory.StartsWith(prefix, StringComparison.Ordinal)
            && int.TryParse(directory.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int number))
        {
            return (1, number);
        }

        return (2, 0);
    }

    private static AccountEmail? SignedInAs(JsonElement profile) =>
        Text(profile, "user_name") is string address
            ? AccountEmail.Parse(address).Match(static parsed => (AccountEmail?)parsed, static _ => null)
            : null;

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value)
        && value.ValueKind == JsonValueKind.String
        && value.GetString() is string text
        && !string.IsNullOrWhiteSpace(text)
            ? text
            : null;
}
