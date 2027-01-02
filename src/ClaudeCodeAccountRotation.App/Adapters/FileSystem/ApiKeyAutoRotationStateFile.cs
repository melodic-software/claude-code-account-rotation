using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

internal sealed record ApiKeyAutoRotationSnapshot(
    ImmutableHashSet<string> DisabledOrganizations,
    DateTimeOffset? LastCheckedAt,
    string? LastSummary,
    string? LastError,
    ImmutableHashSet<string> DroppedRecords,
    ImmutableHashSet<string> UnexpectedValueNotified,
    ImmutableDictionary<string, int> FailedStopPasses)
{
    private static readonly ImmutableHashSet<string> _noOrganizations = ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase);

    public static ApiKeyAutoRotationSnapshot Empty { get; } = new(
        _noOrganizations,
        LastCheckedAt: null,
        LastSummary: null,
        LastError: null,
        DroppedRecords: _noOrganizations,
        UnexpectedValueNotified: _noOrganizations,
        FailedStopPasses: ImmutableDictionary.Create<string, int>(StringComparer.OrdinalIgnoreCase));

    public bool IsAutoDisabled(string organization) => DisabledOrganizations.Contains(organization);

    public ApiKeyAutoRotationSnapshot WithAutoDisabled(string organization) => this with
    {
        DisabledOrganizations = DisabledOrganizations.Add(organization),
    };

    public ApiKeyAutoRotationSnapshot WithoutAutoDisabled(string organization) => this with
    {
        DisabledOrganizations = DisabledOrganizations.Remove(organization),
        DroppedRecords = DroppedRecords.Remove(organization),
    };

    public ApiKeyAutoRotationSnapshot WithRecordDropped(string organization) => WithoutAutoDisabled(organization) with
    {
        DroppedRecords = DroppedRecords.Add(organization),
    };

    public bool IsRecordDropped(string organization) => DroppedRecords.Contains(organization);

    public bool IsUnexpectedValueNotified(string organization) => UnexpectedValueNotified.Contains(organization);

    public ApiKeyAutoRotationSnapshot WithUnexpectedValueNotified(string organization, bool notified) => this with
    {
        UnexpectedValueNotified = notified ? UnexpectedValueNotified.Add(organization) : UnexpectedValueNotified.Remove(organization),
    };

    public int FailedStopPassesFor(string organization) => FailedStopPasses.GetValueOrDefault(organization);

    public ApiKeyAutoRotationSnapshot WithFailedStopPasses(string organization, int passes) => this with
    {
        FailedStopPasses = passes == 0 ? FailedStopPasses.Remove(organization) : FailedStopPasses.SetItem(organization, passes),
    };
}

internal sealed class ApiKeyAutoRotationStateFile : IDisposable
{
    public const string FileName = "api-key-auto-rotation.json";

    private static string CostGateName => ConfigurationSwitchCatalog.Default.CostGate.Name;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _path;
    private ApiKeyAutoRotationSnapshot _snapshot;

    public ApiKeyAutoRotationStateFile(string appDataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataDirectory);
        _path = Path.Combine(Path.GetFullPath(appDataDirectory), "state", FileName);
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
        ["failedStopPasses"] = new JsonObject(snapshot.FailedStopPasses
            .OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(static pair => KeyValuePair.Create(pair.Key, (JsonNode?)pair.Value))),
        ["lastCheckedAt"] = snapshot.LastCheckedAt?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        ["lastSummary"] = snapshot.LastSummary,
        ["lastError"] = snapshot.LastError,
    };

    private static JsonArray ToJson(ImmutableHashSet<string> organizations) =>
        [with([.. organizations.Order(StringComparer.OrdinalIgnoreCase).Select(static org => (JsonNode)org)])];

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
            bool canonicalFile = string.Equals(JsonText.NonBlank(root, "costGate"), CostGateName, StringComparison.Ordinal)
                && root["disabledVariables"] is null;
            var varsObject = root["disabledVariables"] as JsonObject;
            ImmutableHashSet<string> disabled = canonicalFile
                ? recorded
                : recorded.Except(recorded.Where(org => !HasCanonicalCostGateOwnership(varsObject, org)));

            DateTimeOffset? lastCheckedAt =
                DateTimeOffset.TryParse(JsonText.NonBlank(root, "lastCheckedAt"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsed)
                    ? parsed
                    : null;

            return new ApiKeyAutoRotationSnapshot(
                disabled,
                lastCheckedAt,
                JsonText.NonBlank(root, "lastSummary"),
                JsonText.NonBlank(root, "lastError"),
                Organizations(root["droppedRecords"]).Union(recorded.Except(disabled)),
                Organizations(root["unexpectedValueNotified"]),
                Counts(root["failedStopPasses"]));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return ApiKeyAutoRotationSnapshot.Empty;
        }
    }

    private static bool HasCanonicalCostGateOwnership(JsonObject? disabledVariables, string organization) =>
        disabledVariables?.Any(pair =>
            string.Equals(pair.Key, organization, StringComparison.OrdinalIgnoreCase)
            && pair.Value is JsonArray names
            && names.Any(static item => item is JsonValue value
                && value.TryGetValue(out string? name)
                && string.Equals(name, CostGateName, StringComparison.Ordinal))) == true;
}
