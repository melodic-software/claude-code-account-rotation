using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

internal static class HolderRecordJson
{
    public static async Task<HolderRecord?> ReadAsync(string folderPath, string fileName, CancellationToken cancellationToken)
    {
        string path = Path.Combine(folderPath, fileName);
        if (!File.Exists(path))
        {
            return null;
        }

        JsonObject? raw;
        try
        {
            raw = JsonNode.Parse(await SharedFileReader.ReadAllBytesAsync(path, cancellationToken)) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }

        if (JsonText.NonBlank(raw, "side") is not string side
            || JsonText.NonBlank(raw, "fingerprint") is not string fingerprint
            || JsonText.NonBlank(raw, "since") is not string since
            || !DateTimeOffset.TryParse(since, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset at))
        {
            return null;
        }

        MachineId? machine = null;
        if (raw!.TryGetPropertyValue("machine", out JsonNode? machineNode) && machineNode is not null)
        {
            if (machineNode is not JsonValue machineValue
                || !machineValue.TryGetValue(out string? machineText)
                || MachineId.Parse(machineText) is not { IsSuccess: true } parsedMachine)
            {
                return null;
            }

            machine = parsedMachine.Value;
        }

        SessionFamilyId? sessionFamily = null;
        if (raw.TryGetPropertyValue("sessionFamily", out JsonNode? familyNode) && familyNode is not null)
        {
            if (familyNode is not JsonValue familyValue
                || !familyValue.TryGetValue(out string? familyText)
                || SessionFamilyId.Parse(familyText) is not { IsSuccess: true } parsedFamily)
            {
                return null;
            }

            sessionFamily = parsedFamily.Value;
        }

        return new HolderRecord(new SideName(side), new RefreshTokenFingerprint(fingerprint), at, machine, sessionFamily);
    }

    public static Task WriteAsync(string folderPath, string fileName, HolderRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        Directory.CreateDirectory(folderPath);
        JsonObject json = new()
        {
            ["side"] = record.Side.Value,
            ["fingerprint"] = record.Fingerprint.Sha256Hex,
            ["since"] = record.Since.ToString("O", CultureInfo.InvariantCulture),
        };
        if (record.Machine is MachineId machine)
        {
            json["machine"] = machine.Value;
        }

        if (record.SessionFamily is SessionFamilyId family && !family.IsDefault)
        {
            json["sessionFamily"] = family.Value;
        }

        return AtomicJsonFile.WriteAsync(
            Path.Combine(folderPath, fileName),
            json,
            cancellationToken);
    }

    public static Task DeleteAsync(string folderPath, string fileName, CancellationToken cancellationToken)
    {
        string path = Path.Combine(folderPath, fileName);
        return File.Exists(path) ? AtomicBytesFile.DeleteWithRetryAsync(path, cancellationToken) : Task.CompletedTask;
    }
}
