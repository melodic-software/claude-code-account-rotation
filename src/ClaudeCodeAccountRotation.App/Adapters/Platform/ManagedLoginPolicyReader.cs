using System.Runtime.Versioning;
using System.Security;
using System.Text.Json;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Win32;

namespace ClaudeCodeAccountRotation.App.Adapters.Platform;

internal sealed class ManagedLoginPolicyReader
{
    private const string ForceLoginOrgUuidKey = "forceLoginOrgUUID";
    private const string PolicyRegistryPath = @"SOFTWARE\Policies\ClaudeCode";
    private const string PolicyRegistryValue = "Settings";
    private const string MachineRegistrySource = @"HKLM\SOFTWARE\Policies\ClaudeCode\Settings";
    private const string UserRegistrySource = @"HKCU\SOFTWARE\Policies\ClaudeCode\Settings";

    private readonly string _managedSettingsPath;
    private readonly Func<Result<string?, string>> _machinePolicyJson;
    private readonly Func<Result<string?, string>> _userPolicyJson;

    public ManagedLoginPolicyReader(string managedSettingsPath, Func<Result<string?, string>> machinePolicyJson, Func<Result<string?, string>> userPolicyJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(managedSettingsPath);
        ArgumentNullException.ThrowIfNull(machinePolicyJson);
        ArgumentNullException.ThrowIfNull(userPolicyJson);
        _managedSettingsPath = managedSettingsPath;
        _machinePolicyJson = machinePolicyJson;
        _userPolicyJson = userPolicyJson;
    }

    public ManagedLoginPolicyReader(string managedSettingsPath, Func<string?> machinePolicyJson, Func<string?> userPolicyJson)
        : this(
            managedSettingsPath,
            machinePolicyJson is null
                ? throw new ArgumentNullException(nameof(machinePolicyJson))
                : () => Result<string?, string>.Success(machinePolicyJson()),
            userPolicyJson is null
                ? throw new ArgumentNullException(nameof(userPolicyJson))
                : () => Result<string?, string>.Success(userPolicyJson()))
    {
    }

    public static ManagedLoginPolicyReader ForCurrentMachine() => new(
        DefaultManagedSettingsPath(),
        static () => OperatingSystem.IsWindows() ? ReadRegistry(RegistryHive.LocalMachine) : Result<string?, string>.Success(null),
        static () => OperatingSystem.IsWindows() ? ReadRegistry(RegistryHive.CurrentUser) : Result<string?, string>.Success(null));

    public async Task<ManagedLoginPolicy> ReadAsync(CancellationToken cancellationToken)
    {
        // The order in which Claude Code ranks its managed sources; the user-writable HKCU value comes last:
        // https://code.claude.com/docs/en/managed-settings#how-claude-code-combines-managed-sources
        Result<string?, string> machine = _machinePolicyJson();
        if (machine.IsFailure)
        {
            return Unreadable(MachineRegistrySource, machine.Error);
        }

        if (machine.Value is string machinePolicy)
        {
            return Evaluate(machinePolicy, MachineRegistrySource);
        }

        if (File.Exists(_managedSettingsPath))
        {
            string text;
            try
            {
                text = await File.ReadAllTextAsync(_managedSettingsPath, cancellationToken);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return Unreadable(_managedSettingsPath, exception.Message);
            }

            return Evaluate(text, _managedSettingsPath);
        }

        Result<string?, string> user = _userPolicyJson();
        if (user.IsFailure)
        {
            return Unreadable(UserRegistrySource, user.Error);
        }

        if (user.Value is string userPolicy)
        {
            return Evaluate(userPolicy, UserRegistrySource);
        }

        return ManagedLoginPolicy.None;
    }

    private static ManagedLoginPolicy Evaluate(string json, string source)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Unreadable(source, "not a JSON object");
            }

            string? organization = document.RootElement.TryGetProperty(ForceLoginOrgUuidKey, out JsonElement value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
            return new ManagedLoginPolicy(string.IsNullOrWhiteSpace(organization) ? null : organization, source);
        }
        catch (JsonException exception)
        {
            return Unreadable(source, exception.Message);
        }
    }

    private static ManagedLoginPolicy Unreadable(string source, string reason) =>
        new(null, source + " (unreadable: " + reason + ")", Unreadable: true);

    private static string DefaultManagedSettingsPath()
    {
        if (OperatingSystem.IsWindows())
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ClaudeCode", "managed-settings.json");
        }

        return OperatingSystem.IsMacOS()
            ? "/Library/Application Support/ClaudeCode/managed-settings.json"
            : "/etc/claude-code/managed-settings.json";
    }

    [SupportedOSPlatform("windows")]
    private static Result<string?, string> ReadRegistry(RegistryHive hive)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using RegistryKey? key = baseKey.OpenSubKey(PolicyRegistryPath);
            object? value = key?.GetValue(PolicyRegistryValue);
            return value switch
            {
                null => Result<string?, string>.Success(null),
                string text => Result<string?, string>.Success(text),
                _ => Result<string?, string>.Failure("the value is a " + key!.GetValueKind(PolicyRegistryValue) + ", not the REG_SZ the policy is read from"),
            };
        }
        catch (Exception exception) when (exception is SecurityException or UnauthorizedAccessException)
        {
            return Result<string?, string>.Failure("access denied: " + exception.Message);
        }
        catch (IOException exception)
        {
            return Result<string?, string>.Failure(exception.Message);
        }
    }
}
