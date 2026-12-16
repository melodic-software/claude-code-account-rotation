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
/// by auto-rotation (so manual operator disables are never overridden), which
/// records can't be used any more, which organizations were already notified of an
/// unexpected switch value, in how many passes in a row a disable failed, plus the
/// last check timestamp, summary, and error.
/// </summary>
internal sealed record ApiKeyAutoRotationSnapshot(
    ImmutableHashSet<string> DisabledOrganizations,
    DateTimeOffset? LastCheckedAt,
    string? LastSummary,
    string? LastError,
    ImmutableHashSet<string>? DroppedRecords = null,
    ImmutableHashSet<string>? UnexpectedValueNotified = null,
    ImmutableDictionary<string, int>? FailedStopPasses = null)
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
        DroppedRecords = DroppedRecords?.Remove(organization),
    };

    public ApiKeyAutoRotationSnapshot WithRecordDropped(string organization) => WithoutAutoDisabled(organization) with
    {
        DroppedRecords = (DroppedRecords ?? ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase)).Add(organization),
    };

    public bool IsRecordDropped(string organization) => DroppedRecords?.Contains(organization) == true;

    public bool IsUnexpectedValueNotified(string organization) => UnexpectedValueNotified?.Contains(organization) == true;

    public ApiKeyAutoRotationSnapshot WithUnexpectedValueNotified(string organization, bool notified)
    {
        ImmutableHashSet<string> current = UnexpectedValueNotified ?? ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase);
        return this with { UnexpectedValueNotified = notified ? current.Add(organization) : current.Remove(organization) };
    }

    public int FailedStopPassesFor(string organization) => FailedStopPasses?.GetValueOrDefault(organization) ?? 0;

    public ApiKeyAutoRotationSnapshot WithFailedStopPasses(string organization, int passes)
    {
        ImmutableDictionary<string, int> current = FailedStopPasses ?? ImmutableDictionary.Create<string, int>(StringComparer.OrdinalIgnoreCase);
        return this with { FailedStopPasses = passes == 0 ? current.Remove(organization) : current.SetItem(organization, passes) };
    }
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
        ["disabledOrganizations"] = ToJson(snapshot.DisabledOrganizations),
        ["droppedRecords"] = ToJson(snapshot.DroppedRecords),
        ["unexpectedValueNotified"] = ToJson(snapshot.UnexpectedValueNotified),
        ["failedStopPasses"] = new JsonObject((snapshot.FailedStopPasses ?? ImmutableDictionary<string, int>.Empty)
            .OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(static pair => KeyValuePair.Create(pair.Key, (JsonNode?)pair.Value))),
        ["lastCheckedAt"] = snapshot.LastCheckedAt?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        ["lastSummary"] = snapshot.LastSummary,
        ["lastError"] = snapshot.LastError,
    };

    private static JsonArray ToJson(ImmutableHashSet<string>? organizations) =>
        new([.. (organizations ?? []).Order(StringComparer.OrdinalIgnoreCase).Select(static org => (JsonNode)org)]);

    private static ImmutableHashSet<string> Organizations(JsonNode? node) =>
        ImmutableHashSet.CreateRange(
            StringComparer.OrdinalIgnoreCase,
            (node as JsonArray ?? [])
                .Select(static item => item is JsonValue value && value.TryGetValue(out string? text) ? text.Trim() : string.Empty)
                .Where(static name => name.Length > 0));

    private static ImmutableDictionary<string, int> Counts(JsonNode? node)
    {
        ImmutableDictionary<string, int>.Builder counts = ImmutableDictionary.CreateBuilder<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach ((string organization, JsonNode? item) in node as JsonObject ?? [])
        {
            if (item is JsonValue value && value.TryGetValue(out int count) && count > 0)
            {
                counts[organization] = count;
            }
        }

        return counts.ToImmutable();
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

            ImmutableHashSet<string> recorded = Organizations(root["disabledOrganizations"]);
            bool canonicalFile = root["costGate"] is JsonValue gateValue
                && gateValue.TryGetValue(out string? gateName)
                && string.Equals(gateName, CostGateName, StringComparison.Ordinal)
                && root["disabledVariables"] is null;
            var varsObject = root["disabledVariables"] as JsonObject;
            ImmutableHashSet<string> disabled = canonicalFile
                ? recorded
                : recorded.Except(recorded.Where(org => !HasCanonicalCostGateOwnership(varsObject, org)));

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

            return new ApiKeyAutoRotationSnapshot(
                disabled,
                lastCheckedAt,
                lastSummary,
                lastError,
                Organizations(root["droppedRecords"]).Union(recorded.Except(disabled)),
                Organizations(root["unexpectedValueNotified"]),
                Counts(root["failedStopPasses"]));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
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
