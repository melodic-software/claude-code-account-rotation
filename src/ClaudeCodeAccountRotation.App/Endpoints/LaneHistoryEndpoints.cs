using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal static class LaneHistoryEndpoints
{
    private const int DefaultLaneHistoryPageLimit = 50;
    private const int MinLaneHistoryPageLimit = 1;
    private const int MaxLaneHistoryPageLimit = 200;

    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        routes.MapGet("/api/lane-history", HandleLaneHistoryAsync);
    }

    private sealed record LaneHistoryQuery(string? Since, int? Limit, string? Cursor, string? Order);

    private static async Task<IResult> HandleLaneHistoryAsync(
        HttpContext http,
        [AsParameters] LaneHistoryQuery query,
        RosterFile rosterFile,
        CancellationToken cancellationToken)
    {
        DateTimeOffset? from = null;
        if (query.Since is not null)
        {
            if (!DateTimeOffset.TryParse(query.Since, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset parsedSince))
            {
                return Results.BadRequest(new { error = "since must be a date or an ISO 8601 time" });
            }

            from = parsedSince;
        }

        if (query is { Limit: null, Cursor: null } && string.IsNullOrWhiteSpace(query.Order))
        {
            IReadOnlyList<LaneHistoryEntry> entries = await rosterFile.History.ReadAsync(from, cancellationToken);
            List<(LaneHistoryEntry Entry, string Key)> ordered = DeduplicateAndOrderLaneHistory(entries, descending: false);
            bool truncated = ordered.Count > MaxLaneHistoryPageLimit;
            IEnumerable<LaneHistoryEntry> bounded = truncated
                ? ordered.TakeLast(MaxLaneHistoryPageLimit).Select(static item => item.Entry)
                : ordered.Select(static item => item.Entry);
            if (truncated)
            {
                http.Response.Headers["X-Truncated"] = "true";
            }

            return Results.Ok(new JsonArray([.. bounded.Select(static entry => (JsonNode)entry.ToJson())]));
        }

        return await ReadPagedLaneHistoryAsync(from, query, rosterFile, cancellationToken);
    }

    private static async Task<IResult> ReadPagedLaneHistoryAsync(
        DateTimeOffset? since,
        LaneHistoryQuery query,
        RosterFile rosterFile,
        CancellationToken cancellationToken)
    {
        (_, int? limit, string? cursor, string? order) = query;
        if (limit is int requested && (requested < MinLaneHistoryPageLimit || requested > MaxLaneHistoryPageLimit))
        {
            return Results.BadRequest(new { error = "limit must be between 1 and 200" });
        }

        if (!TryParseLaneHistoryOrder(order, out bool descending))
        {
            return Results.BadRequest(new { error = "order must be 'asc' or 'desc'" });
        }

        int pageLimit = limit ?? DefaultLaneHistoryPageLimit;
        DateTimeOffset? cursorAt = null;
        string? cursorAfterKey = null;

        if (!string.IsNullOrWhiteSpace(cursor))
        {
            if (!TryDecodeLaneHistoryCursor(cursor, out DateTimeOffset decodedAt, out string? decodedAfterKey))
            {
                return Results.BadRequest(new { error = "cursor is invalid" });
            }

            cursorAt = decodedAt;
            cursorAfterKey = decodedAfterKey;
        }

        IReadOnlyList<LaneHistoryEntry> raw = await rosterFile.History.ReadAsync(since, cancellationToken);
        List<(LaneHistoryEntry Entry, string Key)> ordered = DeduplicateAndOrderLaneHistory(raw, descending);
        List<LaneHistoryEntry> filtered = FilterLaneHistoryAfterCursor(ordered, cursorAt, cursorAfterKey, descending);

        bool hasMore = filtered.Count > pageLimit;
        List<LaneHistoryEntry> page = [.. filtered.Take(pageLimit)];
        string? nextCursor = hasMore ? EncodeLaneHistoryCursor(page[^1]) : null;

        return Results.Ok(new JsonObject
        {
            ["entries"] = new JsonArray([.. page.Select(static entry => (JsonNode)entry.ToJson())]),
            ["nextCursor"] = nextCursor,
            ["hasMore"] = hasMore,
        });
    }

    private static bool TryParseLaneHistoryOrder(string? order, out bool descending)
    {
        if (string.IsNullOrWhiteSpace(order) || string.Equals(order.Trim(), "asc", StringComparison.OrdinalIgnoreCase))
        {
            descending = false;
            return true;
        }

        if (string.Equals(order.Trim(), "desc", StringComparison.OrdinalIgnoreCase))
        {
            descending = true;
            return true;
        }

        descending = false;
        return false;
    }

    private static List<(LaneHistoryEntry Entry, string Key)> DeduplicateAndOrderLaneHistory(
        IReadOnlyList<LaneHistoryEntry> entries,
        bool descending)
    {
        List<(LaneHistoryEntry Entry, string Key)> ordered = LaneHistoryFile.OrderedAfter(entries, since: null, afterKey: null);
        if (descending)
        {
            ordered.Reverse();
        }

        return ordered;
    }

    private static List<LaneHistoryEntry> FilterLaneHistoryAfterCursor(
        List<(LaneHistoryEntry Entry, string Key)> ordered,
        DateTimeOffset? cursorAt,
        string? cursorAfterKey,
        bool descending)
    {
        if (cursorAt is not DateTimeOffset bound)
        {
            return [.. ordered.Select(static item => item.Entry)];
        }

        List<LaneHistoryEntry> result = [];
        foreach ((LaneHistoryEntry entry, string key) in ordered)
        {
            if (IsAfterCursor(entry.At, key, bound, cursorAfterKey, descending))
            {
                result.Add(entry);
            }
        }

        return result;
    }

    private static bool IsAfterCursor(
        DateTimeOffset entryAt,
        string entryKey,
        DateTimeOffset cursorAt,
        string? cursorAfterKey,
        bool descending)
    {
        if (descending)
        {
            return entryAt < cursorAt
                || (entryAt == cursorAt && (cursorAfterKey is null || string.CompareOrdinal(entryKey, cursorAfterKey) < 0));
        }

        return entryAt > cursorAt
            || (entryAt == cursorAt && (cursorAfterKey is null || string.CompareOrdinal(entryKey, cursorAfterKey) > 0));
    }

    private static string EncodeLaneHistoryCursor(LaneHistoryEntry last)
    {
        JsonObject payload = new()
        {
            ["at"] = last.At.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            ["afterKey"] = last.DeduplicationKey(),
        };
        byte[] bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        return Base64Url.EncodeToString(bytes);
    }

    private static bool TryDecodeLaneHistoryCursor(string token, out DateTimeOffset at, out string? afterKey)
    {
        at = default;
        afterKey = null;
        try
        {
            string padded = token.Trim().Replace('-', '+').Replace('_', '/');
            int remainder = padded.Length % 4;
            if (remainder == 1)
            {
                return false;
            }

            if (remainder > 0)
            {
                padded = padded.PadRight(padded.Length + (4 - remainder), '=');
            }

            byte[] bytes = Convert.FromBase64String(padded);
            if (JsonNode.Parse(bytes) is not JsonObject obj
                || obj["at"] is not JsonValue atVal
                || !atVal.TryGetValue(out string? atText)
                || !DateTimeOffset.TryParse(atText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out at))
            {
                return false;
            }

            if (obj["afterKey"] is JsonValue keyVal && keyVal.TryGetValue(out string? keyText) && !string.IsNullOrWhiteSpace(keyText))
            {
                afterKey = keyText;
            }

            return true;
        }
        catch (Exception exception) when (exception is FormatException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }
}
