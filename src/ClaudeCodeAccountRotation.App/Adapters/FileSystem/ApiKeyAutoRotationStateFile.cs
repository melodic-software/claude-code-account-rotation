using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Configuration;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

/// <summary>
/// Persisted state for unattended CI Console API key rotation: which
/// organizations had metered API keys disabled (<c>METERED_API_KEYS_ENABLED=false</c>)
/// by auto-rotation (so manual operator disables are never overridden), plus the
/// last check timestamp, summary, and error.
/// </summary>
internal sealed record ApiKeyAutoRotationSnapshot(
    ImmutableHashSet<string> DisabledOrganizations,
    DateTimeOffset? LastCheckedAt,
    string? LastSummary,
    string? LastError)
{
    public static ApiKeyAutoRotationSnapshot Empty { get; } = new(
        ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase),
        LastCheckedAt: null,
        LastSummary: null,
        LastError: null);

    public bool IsAutoDisabled(string organization) => DisabledOrganizations.Contains(organization);

    public ApiKeyAutoRotationSnapshot WithAutoDisabled(string organization) => this with
    {
        DisabledOrganizations = DisabledOrganizations.Add(organization),
    };

    public ApiKeyAutoRotationSnapshot WithoutAutoDisabled(string organization) => this with
    {
        DisabledOrganizations = DisabledOrganizations.Remove(organization),
    };
}

/// <summary>
/// <c>state/api-key-auto-rotation.json</c> under app data. Tolerant of absent
/// or corrupted files on startup and written atomically.
/// </summary>
internal sealed class ApiKeyAutoRotationStateFile : IDisposable
{
    public const string FileName = "api-key-auto-rotation.json";

    private static string CostGateName => ConfigurationSwitchCatalog.Default.CostGate.Name;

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

    private static JsonObject ToJson(ApiKeyAutoRotationSnapshot snapshot) => new()
    {
        ["costGate"] = CostGateName,
        ["disabledOrganizations"] = new JsonArray([.. snapshot.DisabledOrganizations.Order(StringComparer.OrdinalIgnoreCase).Select(static org => (JsonNode)org)]),
        ["lastCheckedAt"] = snapshot.LastCheckedAt?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        ["lastSummary"] = snapshot.LastSummary,
        ["lastError"] = snapshot.LastError,
    };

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

            ImmutableHashSet<string>.Builder disabled = ImmutableHashSet.CreateBuilder<string>(StringComparer.OrdinalIgnoreCase);
            if (root["disabledOrganizations"] is JsonArray orgs)
            {
                bool canonicalFile = root["costGate"] is JsonValue gateValue
                    && gateValue.TryGetValue(out string? gateName)
                    && string.Equals(gateName, CostGateName, StringComparison.Ordinal)
                    && root["disabledVariables"] is null;
                var varsObject = root["disabledVariables"] as JsonObject;
                foreach (JsonNode? item in orgs)
                {
                    if (item is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text))
                    {
                        string org = text.Trim();
                        if (canonicalFile || HasCanonicalCostGateOwnership(varsObject, org))
                        {
                            disabled.Add(org);
                        }
                    }
                }
            }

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

            return new ApiKeyAutoRotationSnapshot(disabled.ToImmutable(), lastCheckedAt, lastSummary, lastError);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return ApiKeyAutoRotationSnapshot.Empty;
        }
    }

    private static bool HasCanonicalCostGateOwnership(JsonObject? disabledVariables, string organization)
    {
        if (disabledVariables is null)
        {
            return false;
        }

        foreach (KeyValuePair<string, JsonNode?> pair in disabledVariables)
        {
            if (!string.Equals(pair.Key, organization, StringComparison.OrdinalIgnoreCase)
                || pair.Value is not JsonArray names)
            {
                continue;
            }

            foreach (JsonNode? item in names)
            {
                if (item is JsonValue value
                    && value.TryGetValue(out string? name)
                    && string.Equals(name, CostGateName, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
