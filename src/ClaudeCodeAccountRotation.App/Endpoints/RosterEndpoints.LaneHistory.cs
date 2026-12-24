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
        RosterFile rosterFile,
        CancellationToken cancellationToken)
    {
        if (limit is int requested && (requested < MinLaneHistoryPageLimit || requested > MaxLaneHistoryPageLimit))
        {
            return Results.BadRequest(new { error = "limit must be between 1 and 200" });
        }

        int pageLimit = limit ?? DefaultLaneHistoryPageLimit;
        DateTimeOffset? effectiveSince = since;
        string? effectiveAfterKey = null;

        if (!string.IsNullOrWhiteSpace(cursor))
        {
            if (!TryDecodeLaneHistoryCursor(cursor, out DateTimeOffset cursorAt, out string? cursorAfterKey))
            {
                return Results.BadRequest(new { error = "cursor is invalid" });
            }

            if (effectiveSince is null || cursorAt >= effectiveSince.Value)
            {
                effectiveSince = cursorAt;
                effectiveAfterKey = cursorAfterKey;
            }
        }

        LaneHistoryBatch batch = await rosterFile.History.ReadSinceAsync(
            effectiveSince,
            maxBytes: int.MaxValue / 2,
            cancellationToken,
            afterKey: effectiveAfterKey);

        bool hasMore = batch.HasMore || batch.Entries.Count > pageLimit;
        List<LaneHistoryEntry> page = [.. batch.Entries.Take(pageLimit)];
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
