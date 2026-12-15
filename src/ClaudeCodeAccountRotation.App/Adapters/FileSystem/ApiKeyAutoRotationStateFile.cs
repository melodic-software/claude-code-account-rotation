using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Switching;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

/// <summary>
/// Persisted state for unattended CI Console API key rotation: which
/// organizations had metered API keys disabled (<c>METERED_API_KEYS_ENABLED=false</c>
/// / legacy <c>CLAUDE_API_KEYS_DISABLED=true</c>) by
/// auto-rotation (so manual operator disables are never overridden), which were
/// already notified of an unexpected switch value, how many passes in a row could
/// not read the switches for a disable, plus the last check timestamp, summary, and
/// error.
/// </summary>
internal sealed record ApiKeyAutoRotationSnapshot(
    ImmutableHashSet<string> DisabledOrganizations,
    DateTimeOffset? LastCheckedAt,
    string? LastSummary,
    string? LastError,
    ImmutableDictionary<string, ImmutableHashSet<string>>? DisabledVariablesByOrganization = null,
    ImmutableHashSet<string>? UnexpectedValueNotified = null,
    ImmutableDictionary<string, int>? UnreadStopPasses = null)
{
    public static ApiKeyAutoRotationSnapshot Empty { get; } = new(
        ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase),
        LastCheckedAt: null,
        LastSummary: null,
        LastError: null,
        ImmutableDictionary.Create<string, ImmutableHashSet<string>>(StringComparer.OrdinalIgnoreCase));

    public bool IsAutoDisabled(string organization) => DisabledOrganizations.Contains(organization);

    public bool IsUnexpectedValueNotified(string organization) => UnexpectedValueNotified?.Contains(organization) == true;

    public ApiKeyAutoRotationSnapshot WithUnexpectedValueNotified(string organization, bool notified)
    {
        ImmutableHashSet<string> current = UnexpectedValueNotified ?? ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase);
        return this with { UnexpectedValueNotified = notified ? current.Add(organization) : current.Remove(organization) };
    }

    public int UnreadStopPassesFor(string organization) => UnreadStopPasses?.GetValueOrDefault(organization) ?? 0;

    public ApiKeyAutoRotationSnapshot WithUnreadStopPasses(string organization, int passes)
    {
        ImmutableDictionary<string, int> current = UnreadStopPasses ?? ImmutableDictionary.Create<string, int>(StringComparer.OrdinalIgnoreCase);
        return this with { UnreadStopPasses = passes == 0 ? current.Remove(organization) : current.SetItem(organization, passes) };
    }

    public IReadOnlyCollection<string> ManagedVariablesFor(string organization) =>
        DisabledVariablesByOrganization is not null
        && DisabledVariablesByOrganization.TryGetValue(organization, out ImmutableHashSet<string>? variables)
            ? variables
            : Array.Empty<string>();

    public ApiKeyAutoRotationSnapshot WithAutoDisabled(string organization, IReadOnlyCollection<string> variables)
    {
        ImmutableDictionary<string, ImmutableHashSet<string>> map = DisabledVariablesByOrganization
            ?? ImmutableDictionary.Create<string, ImmutableHashSet<string>>(StringComparer.OrdinalIgnoreCase);
        ImmutableHashSet<string> tracked = variables.Count == 0
            ? ImmutableHashSet.Create<string>(StringComparer.Ordinal)
            : ImmutableHashSet.CreateRange(StringComparer.Ordinal, variables);
        return this with
        {
            DisabledOrganizations = DisabledOrganizations.Add(organization),
            DisabledVariablesByOrganization = tracked.Count == 0 ? map.Remove(organization) : map.SetItem(organization, tracked),
        };
    }

    public ApiKeyAutoRotationSnapshot WithoutAutoDisabled(string organization) => this with
    {
        DisabledOrganizations = DisabledOrganizations.Remove(organization),
        DisabledVariablesByOrganization = DisabledVariablesByOrganization?.Remove(organization),
    };

    public ApiKeyAutoRotationSnapshot WithoutManagedVariable(string organization, string variableName) =>
        WithoutManagedVariables(organization, [variableName]);

    public ApiKeyAutoRotationSnapshot WithoutManagedVariables(
        string organization,
        IReadOnlyCollection<string> variableNames,
        bool clearOrganizationWhenEmpty = true)
    {
        if (variableNames.Count == 0
            || DisabledVariablesByOrganization is null
            || !DisabledVariablesByOrganization.TryGetValue(organization, out ImmutableHashSet<string>? current))
        {
            return this;
        }

        ImmutableHashSet<string> remaining = current.Except(variableNames);
        if (remaining.Count == 0)
        {
            return clearOrganizationWhenEmpty
                ? WithoutAutoDisabled(organization)
                : this with { DisabledVariablesByOrganization = DisabledVariablesByOrganization.Remove(organization) };
        }

        return this with { DisabledVariablesByOrganization = DisabledVariablesByOrganization.SetItem(organization, remaining) };
    }
}

/// <summary>
/// <c>state/api-key-auto-rotation.json</c> under app data. Tolerant of absent
/// or corrupted files on startup and written atomically.
/// </summary>
internal sealed class ApiKeyAutoRotationStateFile : IDisposable
{
    public const string FileName = "api-key-auto-rotation.json";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _path;
    private ApiKeyAutoRotationSnapshot _snapshot;

    public ApiKeyAutoRotationStateFile(SwitchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _path = Path.Combine(Path.GetFullPath(options.AppDataDirectory), "state", FileName);
        _snapshot = LoadSync(_path);
    }

    public ApiKeyAutoRotationSnapshot Snapshot => Volatile.Read(ref _snapshot);

    public async Task<ApiKeyAutoRotationSnapshot> UpdateAsync(
        Func<ApiKeyAutoRotationSnapshot, ApiKeyAutoRotationSnapshot> change,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ApiKeyAutoRotationSnapshot before = _snapshot;
            ApiKeyAutoRotationSnapshot updated = change(before);
            Volatile.Write(ref _snapshot, updated);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            await AtomicJsonFile.WriteAsync(_path, ToJson(updated), cancellationToken);
            return updated;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    private static JsonObject ToJson(ApiKeyAutoRotationSnapshot snapshot)
    {
        JsonObject varsNode = [];
        if (snapshot.DisabledVariablesByOrganization is not null)
        {
            foreach (KeyValuePair<string, ImmutableHashSet<string>> pair in snapshot.DisabledVariablesByOrganization.OrderBy(static entry => entry.Key, StringComparer.OrdinalIgnoreCase))
            {
                varsNode[pair.Key] = new JsonArray([.. pair.Value.Order(StringComparer.Ordinal).Select(static name => (JsonNode)name)]);
            }
        }

        JsonObject unreadNode = [];
        foreach (KeyValuePair<string, int> pair in (snapshot.UnreadStopPasses ?? ImmutableDictionary<string, int>.Empty).OrderBy(static entry => entry.Key, StringComparer.OrdinalIgnoreCase))
        {
            unreadNode[pair.Key] = pair.Value;
        }

        return new JsonObject
        {
            ["disabledOrganizations"] = new JsonArray([.. snapshot.DisabledOrganizations.Order(StringComparer.OrdinalIgnoreCase).Select(static org => (JsonNode)org)]),
            ["disabledVariables"] = varsNode,
            ["unexpectedValueNotified"] = new JsonArray([.. (snapshot.UnexpectedValueNotified ?? []).Order(StringComparer.OrdinalIgnoreCase).Select(static org => (JsonNode)org)]),
            ["unreadStopPasses"] = unreadNode,
            ["lastCheckedAt"] = snapshot.LastCheckedAt?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            ["lastSummary"] = snapshot.LastSummary,
            ["lastError"] = snapshot.LastError,
        };
    }

    private static ApiKeyAutoRotationSnapshot LoadSync(string path)
    {
        if (!File.Exists(path))
        {
            return ApiKeyAutoRotationSnapshot.Empty;
        }

        try
        {
            if (JsonNode.Parse(File.ReadAllBytes(path)) is not JsonObject root)
            {
                return ApiKeyAutoRotationSnapshot.Empty;
            }

            ImmutableHashSet<string> disabled = Organizations(root["disabledOrganizations"]);

            DateTimeOffset? lastCheckedAt = root["lastCheckedAt"] is JsonValue checkedValue
                && checkedValue.TryGetValue(out string? checkedText)
                && DateTimeOffset.TryParse(checkedText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsed)
                    ? parsed
                    : null;
            string? lastSummary = root["lastSummary"] is JsonValue summaryValue && summaryValue.TryGetValue(out string? summaryText) && !string.IsNullOrWhiteSpace(summaryText)
                ? summaryText
                : null;
            string? lastError = root["lastError"] is JsonValue errorValue && errorValue.TryGetValue(out string? errorText) && !string.IsNullOrWhiteSpace(errorText)
                ? errorText
                : null;

            ImmutableDictionary<string, ImmutableHashSet<string>>.Builder varsBuilder =
                ImmutableDictionary.CreateBuilder<string, ImmutableHashSet<string>>(StringComparer.OrdinalIgnoreCase);
            if (root["disabledVariables"] is JsonObject varsObject)
            {
                foreach (KeyValuePair<string, JsonNode?> pair in varsObject)
                {
                    if (pair.Value is not JsonArray names)
                    {
                        continue;
                    }

                    ImmutableHashSet<string>.Builder set = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
                    foreach (JsonNode? item in names)
                    {
                        if (item is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text))
                        {
                            set.Add(text.Trim());
                        }
                    }

                    if (set.Count > 0 && disabled.Contains(pair.Key))
                    {
                        varsBuilder[pair.Key] = set.ToImmutable();
                    }
                }
            }

            ImmutableDictionary<string, int>.Builder unreadBuilder = ImmutableDictionary.CreateBuilder<string, int>(StringComparer.OrdinalIgnoreCase);
            if (root["unreadStopPasses"] is JsonObject unreadObject)
            {
                foreach (KeyValuePair<string, JsonNode?> pair in unreadObject)
                {
                    if (pair.Value is JsonValue value && value.TryGetValue(out int passes) && passes > 0)
                    {
                        unreadBuilder[pair.Key] = passes;
                    }
                }
            }

            return new ApiKeyAutoRotationSnapshot(
                disabled,
                lastCheckedAt,
                lastSummary,
                lastError,
                varsBuilder.ToImmutable(),
                Organizations(root["unexpectedValueNotified"]),
                unreadBuilder.ToImmutable());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return ApiKeyAutoRotationSnapshot.Empty;
        }
    }

    private static ImmutableHashSet<string> Organizations(JsonNode? node)
    {
        ImmutableHashSet<string>.Builder organizations = ImmutableHashSet.CreateBuilder<string>(StringComparer.OrdinalIgnoreCase);
        if (node is JsonArray items)
        {
            foreach (JsonNode? item in items)
            {
                if (item is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text))
                {
                    organizations.Add(text.Trim());
                }
            }
        }

        return organizations.ToImmutable();
    }
}
