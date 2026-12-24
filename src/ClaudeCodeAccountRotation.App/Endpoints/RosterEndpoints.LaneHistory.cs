using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core.Accounts;
using Microsoft.AspNetCore.Http;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal static partial class RosterEndpoints
{
    private const int DefaultLaneHistoryPageLimit = 50;
    private const int MinLaneHistoryPageLimit = 1;
    private const int MaxLaneHistoryPageLimit = 200;

    private static async Task<IResult> ReadPagedLaneHistoryAsync(
        DateTimeOffset? since,
        int? limit,
        string? cursor,
        string? order,
        RosterFile rosterFile,
        CancellationToken cancellationToken)
    {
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
        string? nextCursor = null;
        if (hasMore && page.Count > 0)
        {
            LaneHistoryEntry last = page[^1];
            LaneHistoryBatch pageBatch = new(page, last.At, HasMore: true, EstimatedBytes: 0, NextAfterKey: last.DeduplicationKey());
            nextCursor = EncodeLaneHistoryCursor(pageBatch);
        }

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
        HashSet<string> seen = new(StringComparer.Ordinal);
        List<(LaneHistoryEntry Entry, string Key)> ordered = [];
        foreach (LaneHistoryEntry entry in entries)
        {
            string key = entry.DeduplicationKey();
            if (seen.Add(key))
            {
                ordered.Add((entry, key));
            }
        }

        ordered.Sort((left, right) =>
        {
            int atCompare = descending
                ? right.Entry.At.CompareTo(left.Entry.At)
                : left.Entry.At.CompareTo(right.Entry.At);
            if (atCompare != 0)
            {
                return atCompare;
            }

            return descending
                ? string.CompareOrdinal(right.Key, left.Key)
                : string.CompareOrdinal(left.Key, right.Key);
        });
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

    private static string? EncodeLaneHistoryCursor(LaneHistoryBatch batch)
    {
        if (batch.NextCursor is not DateTimeOffset nextAt)
        {
            return null;
        }

        JsonObject payload = new()
        {
            ["at"] = nextAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            ["afterKey"] = batch.NextAfterKey,
        };
        byte[] bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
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
