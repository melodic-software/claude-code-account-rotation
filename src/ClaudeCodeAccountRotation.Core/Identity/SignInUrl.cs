namespace ClaudeCodeAccountRotation.Core.Identity;

public static class SignInUrl
{
    public static Uri WithLoginHint(Uri url, AccountEmail email)
    {
        ArgumentNullException.ThrowIfNull(url);
        string query = url.Query.TrimStart('?');
        if (query.Split('&').Any(static pair => pair.StartsWith("login_hint=", StringComparison.Ordinal)))
        {
            return url;
        }

        // login_hint check: https://github.com/melodic-software/claude-code-account-rotation/pull/322
        string hint = "login_hint=" + Uri.EscapeDataString(email.Value);
        return new UriBuilder(url) { Query = query.Length == 0 ? hint : query + "&" + hint }.Uri;
    }
}
