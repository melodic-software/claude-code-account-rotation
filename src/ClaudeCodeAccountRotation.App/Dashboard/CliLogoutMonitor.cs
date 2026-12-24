using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Identity;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Dashboard;

internal sealed partial class CliLogoutMonitor(
    ClaudeStateFile stateFile,
    SwitchOptions options,
    TimeProvider timeProvider,
    ILogger<CliLogoutMonitor> logger)
{
    private readonly object _gate = new();
    private bool _sawPair;
    private bool _logged;
    private DateTimeOffset? _loggedOutAt;

    public DateTimeOffset? LoggedOutAt
    {
        get
        {
            lock (_gate)
            {
                return _loggedOutAt;
            }
        }
    }

    public static bool IsTokenAbsence(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception.Message.Contains(CredentialPair.LacksTokensReason, StringComparison.Ordinal);
    }

    public void ObservePair()
    {
        lock (_gate)
        {
            _sawPair = true;
            _loggedOutAt = null;
            _logged = false;
        }
    }

    public async Task ObserveTokenAbsenceAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_sawPair)
            {
                return;
            }

            if (_loggedOutAt is null)
            {
                _loggedOutAt = timeProvider.GetUtcNow();
            }

            if (_logged)
            {
                return;
            }
        }

        string? email = await AccountAsync(cancellationToken);
        lock (_gate)
        {
            if (_loggedOutAt is null || _logged)
            {
                return;
            }

            _logged = true;
        }

        if (email is null)
        {
            LogLoggedOut();
        }
        else
        {
            LogLoggedOutOf(email);
        }
    }

    public string? Sentence(DateTimeOffset now)
    {
        if (LoggedOutAt is not DateTimeOffset loggedOutAt)
        {
            return null;
        }

        DateTime utc = loggedOutAt.UtcDateTime;
        string clock = utc.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (loggedOutAt.UtcDateTime.Date == now.UtcDateTime.Date)
        {
            return "The CLI logged out at " + clock + ".";
        }

        string date = utc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return "The CLI logged out at " + clock + " on " + date + ".";
    }

    private async Task<string?> AccountAsync(CancellationToken cancellationToken)
    {
        string? fromState = await StateEmailAsync(cancellationToken);
        return fromState ?? await OwnerEmailAsync(cancellationToken);
    }

    private async Task<string?> StateEmailAsync(CancellationToken cancellationToken)
    {
        try
        {
            OAuthAccountBlock? block = await stateFile.ReadAccountBlockAsync(cancellationToken);
            return block?.Email?.Value;
        }
        catch (Exception exception) when (exception is IOException or JsonException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    private async Task<string?> OwnerEmailAsync(CancellationToken cancellationToken)
    {
        string path = LiveOwnerRecord.PathUnder(options.AppDataDirectory);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            byte[] bytes = await SharedFileReader.ReadAllBytesAsync(path, cancellationToken);
            if (JsonNode.Parse(bytes) is not JsonObject record
                || record["email"] is not JsonValue value
                || !value.TryGetValue(out string? email)
                || email is null)
            {
                return null;
            }

            return AccountEmail.Parse(email).Match(static parsed => parsed.Value, static _ => (string?)null);
        }
        catch (Exception exception) when (exception is IOException or JsonException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "the CLI logged out of {Account}")]
    private partial void LogLoggedOutOf(string account);

    [LoggerMessage(Level = LogLevel.Error, Message = "the CLI logged out")]
    private partial void LogLoggedOut();
}
