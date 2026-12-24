using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.Core.Accounts;

public sealed record KeyHintMatch
{
    private KeyHintMatch(ListedApiKey? key, string? reason)
    {
        Key = key;
        Reason = reason;
    }

    public ListedApiKey? Key { get; }

    public string? Reason { get; }

    public static KeyHintMatch Found(ListedApiKey key) => new(key, null);

    public static KeyHintMatch CannotTell(string reason) => new(null, reason);
}

public static class PartialKeyHint
{
    // partial_key_hint example: https://platform.claude.com/docs/en/api/beta/organization/api_keys/list
    private const string Elision = "...";

    public static KeyHintMatch Match(string key, IEnumerable<ListedApiKey> listed)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(listed);
        List<ListedApiKey> fits = [];
        int unreadable = 0;
        foreach (ListedApiKey candidate in listed)
        {
            bool? fit = Fits(candidate.PartialKeyHint, key);
            if (fit is null)
            {
                unreadable++;
            }
            else if (fit.Value)
            {
                fits.Add(candidate);
            }
        }

        return (fits.Count, unreadable) switch
        {
            (1, 0) => KeyHintMatch.Found(fits[0]),
            (_, > 0) => KeyHintMatch.CannotTell("the listing gives no readable hint for " + Count(unreadable) + ", which could be this one"),
            (0, _) => KeyHintMatch.CannotTell("no listed key's hint fits this key"),
            _ => KeyHintMatch.CannotTell(Count(fits.Count) + " fit this key's hint"),
        };
    }

    private static bool? Fits(string? hint, string key)
    {
        if (hint is null)
        {
            return null;
        }

        int at = hint.IndexOf(Elision, StringComparison.Ordinal);
        if (at <= 0 || at + Elision.Length >= hint.Length || hint.IndexOf(Elision, at + 1, StringComparison.Ordinal) >= 0)
        {
            return null;
        }

        string prefix = hint[..at];
        string suffix = hint[(at + Elision.Length)..];
        return key.Length > prefix.Length + suffix.Length
            && key.StartsWith(prefix, StringComparison.Ordinal)
            && key.EndsWith(suffix, StringComparison.Ordinal);
    }

    private static string Count(int keys) =>
        keys.ToString(System.Globalization.CultureInfo.InvariantCulture) + (keys == 1 ? " key" : " keys");
}
