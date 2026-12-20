using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.App.Fleet.Edge;

/// <summary>One sanitized fleet dashboard snapshot cached locally on an edge host.</summary>
internal sealed record CachedFleetSnapshot(
    DateTimeOffset CachedAt,
    MachineId? PrimaryMachine,
    JsonObject Dashboard);

/// <summary>
/// Persists token-free fleet dashboard snapshots at
/// <c>&lt;appDataDirectory&gt;/state/fleet-cache.json</c> using owner-only atomic
/// writes. Refuses to store or load any payload containing credential fields.
/// </summary>
internal sealed class FleetSnapshotCache
{
    public const string FileName = "fleet-cache.json";

    private static readonly HashSet<string> _forbiddenKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "accessToken",
        "refreshToken",
        "claudeAiOauth",
        "signingPkcs8",
        "encryptionPkcs8",
        "apiKey",
        "consoleApiKey",
        "adminApiKey",
        "oauthToken",
        "tokenSecretValue",
    };

    private static readonly string[] _forbiddenValuePrefixes =
    [
        string.Concat("sk-ant-", "oat01-"),
        string.Concat("sk-ant-", "ort01-"),
        string.Concat("sk-ant-", "api03-"),
        string.Concat("sk-ant-", "admin"),
    ];

    private readonly string _path;

    public FleetSnapshotCache(string appDataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataDirectory);
        _path = Path.Combine(Path.GetFullPath(appDataDirectory), "state", FileName);
    }

    public string CachePath => _path;

    public async Task<Result<Unit, string>> SaveAsync(CachedFleetSnapshot snapshot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(snapshot.Dashboard);
        if (ContainsForbiddenSecretKey(snapshot.Dashboard))
        {
            return Result<Unit, string>.Failure("fleet snapshot contains forbidden credential fields and cannot be cached");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        JsonObject envelope = new()
        {
            ["cachedAt"] = snapshot.CachedAt.ToString("O", CultureInfo.InvariantCulture),
            ["primaryMachine"] = snapshot.PrimaryMachine?.Value,
            ["dashboard"] = snapshot.Dashboard.DeepClone(),
        };
        await AtomicJsonFile.WriteAsync(_path, envelope, cancellationToken);
        return Result<Unit, string>.Success(Unit.Value);
    }

    public async Task<CachedFleetSnapshot?> LoadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_path))
        {
            return null;
        }

        JsonObject? raw;
        try
        {
            byte[] bytes = await SharedFileReader.ReadAllBytesAsync(_path, cancellationToken);
            raw = JsonNode.Parse(bytes) as JsonObject;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (raw is null || ContainsForbiddenSecretKey(raw))
        {
            return null;
        }

        if (raw["cachedAt"] is not JsonValue cachedAtValue
            || !cachedAtValue.TryGetValue(out string? cachedAtText)
            || !DateTimeOffset.TryParse(cachedAtText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset cachedAt))
        {
            return null;
        }

        if (raw["dashboard"] is not JsonObject dashboard)
        {
            return null;
        }

        MachineId? primary = null;
        if (raw.TryGetPropertyValue("primaryMachine", out JsonNode? machineNode) && machineNode is not null)
        {
            if (machineNode is not JsonValue machineVal
                || !machineVal.TryGetValue(out string? machineText)
                || MachineId.Parse(machineText) is not { IsSuccess: true } parsedMachine)
            {
                return null;
            }

            primary = parsedMachine.Value;
        }

        return new CachedFleetSnapshot(cachedAt, primary, dashboard.DeepClone().AsObject());
    }

    internal static bool ContainsForbiddenSecretKey(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            foreach ((string key, JsonNode? child) in obj)
            {
                if (_forbiddenKeys.Contains(key) || ContainsForbiddenSecretKey(child))
                {
                    return true;
                }
            }

            return false;
        }

        if (node is JsonArray array)
        {
            return array.Any(ContainsForbiddenSecretKey);
        }

        if (node is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrEmpty(text))
        {
            return _forbiddenValuePrefixes.Any(prefix => text.Contains(prefix, StringComparison.OrdinalIgnoreCase));
        }

        return false;
    }
}
