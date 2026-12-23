using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

internal sealed class ClaudeStateFile
{
    private const string AccountPropertyName = "oauthAccount";
    private const string OnboardingPropertyName = "hasCompletedOnboarding";
    private const int MaxPatchAttempts = 5;

    private static readonly byte[] _jsonTrue = "true"u8.ToArray();

    private readonly Func<CancellationToken, Task> _beforeReplace;

    public ClaudeStateFile(string path)
        : this(path, beforeReplace: null)
    {
    }

    internal ClaudeStateFile(string path, Func<CancellationToken, Task>? beforeReplace)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Path = System.IO.Path.GetFullPath(path);
        _beforeReplace = beforeReplace ?? (static _ => Task.CompletedTask);
    }

    public string Path { get; }

    public async Task<OAuthAccountBlock?> ReadAccountBlockAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(Path))
        {
            return null;
        }

        byte[] bytes = await SharedFileReader.ReadAllBytesAsync(Path, cancellationToken);
        if (LocateRootValues(bytes, locateOnboarding: false).Account is not ValueSpan span)
        {
            return null;
        }

        try
        {
            var node = JsonNode.Parse(bytes.AsSpan(span.Start, span.Length));
            return node is JsonObject raw ? OAuthAccountBlock.FromJson(raw) : null;
        }
        catch (JsonException exception)
        {
            throw CaughtHalfWritten(exception);
        }
    }

    public Task PatchAccountBlockAsync(OAuthAccountBlock account, CancellationToken cancellationToken) =>
        PatchAccountBlockCoreAsync(account, recordCompletedOnboarding: false, cancellationToken);

    public Task PatchAccountBlockAndOnboardingAsync(OAuthAccountBlock account, CancellationToken cancellationToken) =>
        PatchAccountBlockCoreAsync(account, recordCompletedOnboarding: true, cancellationToken);

    private async Task PatchAccountBlockCoreAsync(OAuthAccountBlock account, bool recordCompletedOnboarding, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        byte[] value = JsonSerializer.SerializeToUtf8Bytes(account.Raw);

        for (int attempt = 1; attempt <= MaxPatchAttempts; attempt++)
        {
            byte[]? original = await ReadBytesOrNullAsync(cancellationToken);
            byte[] basis = original ?? Encoding.UTF8.GetBytes("{}");
            byte[] patched = BuildPatchedBytes(basis, value, recordCompletedOnboarding);

            string temporaryPath = await AtomicBytesFile.WriteTemporaryAsync(Path, patched, cancellationToken);
            try
            {
                await _beforeReplace(cancellationToken);
                byte[]? current = await ReadBytesOrNullAsync(cancellationToken);
                // Bytes, not length and mtime: a CLI rewrite can keep the length and land in the same coarse file timestamp:
                // https://docs.kernel.org/filesystems/multigrain-ts.html
                bool unchanged = original is null
                    ? current is null
                    : current is not null && current.AsSpan().SequenceEqual(original);
                if (unchanged)
                {
                    await AtomicBytesFile.MoveIntoPlaceWithRetryAsync(temporaryPath, Path, cancellationToken);
                    return;
                }
            }
            finally
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }
        }

        throw new IOException("The state file " + Path + " kept changing while the account block was being patched; the switch is journaled and completes at the next startup.");
    }

    private byte[] BuildPatchedBytes(byte[] basis, byte[] accountValue, bool recordCompletedOnboarding)
    {
        (ValueSpan? account, ValueSpan? onboarding) = LocateRootValues(basis, recordCompletedOnboarding);

        List<(int Start, int Length, byte[] Bytes)> edits = [];
        if (account is ValueSpan accountSpan)
        {
            edits.Add((accountSpan.Start, accountSpan.Length, accountValue));
        }

        if (recordCompletedOnboarding && onboarding is ValueSpan onboardingSpan && onboardingSpan.TokenType != JsonTokenType.True)
        {
            edits.Add((onboardingSpan.Start, onboardingSpan.Length, _jsonTrue));
        }

        edits.Sort(static (left, right) => right.Start.CompareTo(left.Start));
        byte[] patched = basis;
        foreach ((int start, int length, byte[] bytes) in edits)
        {
            patched = Splice(patched, start, length, bytes);
        }

        bool appendOnboarding = recordCompletedOnboarding && onboarding is null;
        if (account is null || appendOnboarding)
        {
            List<(string Name, byte[] Value)> appended = [];
            if (account is null)
            {
                appended.Add((AccountPropertyName, accountValue));
            }

            if (appendOnboarding)
            {
                appended.Add((OnboardingPropertyName, _jsonTrue));
            }

            patched = AppendProperties(patched, appended);
        }

        return patched;
    }

    private async Task<byte[]?> ReadBytesOrNullAsync(CancellationToken cancellationToken) =>
        File.Exists(Path) ? await SharedFileReader.ReadAllBytesAsync(Path, cancellationToken) : null;

    private (ValueSpan? Account, ValueSpan? Onboarding) LocateRootValues(byte[] bytes, bool locateOnboarding)
    {
        try
        {
            Utf8JsonReader reader = new(bytes, new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return (null, null);
            }

            ValueSpan? account = null;
            ValueSpan? onboarding = null;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == 0)
                {
                    if (reader.Read())
                    {
                        throw CaughtHalfWritten(cause: null);
                    }

                    return (account, onboarding);
                }

                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1)
                {
                    continue;
                }

                bool isAccount = reader.ValueTextEquals(AccountPropertyName);
                bool isOnboarding = locateOnboarding && reader.ValueTextEquals(OnboardingPropertyName);
                reader.Read();
                if (!isAccount && !isOnboarding)
                {
                    reader.TrySkip();
                    continue;
                }

                int start = checked((int)reader.TokenStartIndex);
                JsonTokenType tokenType = reader.TokenType;
                reader.TrySkip();
                int end = checked((int)reader.BytesConsumed);
                ValueSpan span = new(start, end - start, tokenType);
                if (isAccount)
                {
                    account = span;
                }

                if (isOnboarding)
                {
                    onboarding = span;
                }
            }

            return (account, onboarding);
        }
        catch (JsonException exception)
        {
            throw CaughtHalfWritten(exception);
        }
    }

    private InvalidDataException CaughtHalfWritten(JsonException? cause) =>
        new("The state file " + Path + " did not hold one whole JSON document when it was read; it was empty or only partly written. Claude Code rewrites it in place, so this is normally a read that landed mid-write.", cause);

    private static byte[] Splice(byte[] original, int start, int length, byte[] value)
    {
        byte[] result = new byte[original.Length - length + value.Length];
        original.AsSpan(0, start).CopyTo(result);
        value.CopyTo(result.AsSpan(start));
        original.AsSpan(start + length).CopyTo(result.AsSpan(start + value.Length));
        return result;
    }

    private static byte[] AppendProperties(byte[] original, List<(string Name, byte[] Value)> properties)
    {
        int closingBrace = Array.LastIndexOf(original, (byte)'}');
        if (closingBrace < 0)
        {
            throw new InvalidDataException("The state file is not a JSON object.");
        }

        bool hasProperties = original.AsSpan(0, closingBrace).IndexOf((byte)':') >= 0;
        bool separatorAlreadyPresent = HasTrailingComma(original, closingBrace);
        byte[] insertion = [];
        foreach ((string name, byte[] value) in properties)
        {
            bool needsComma = hasProperties && !separatorAlreadyPresent;
            byte[] prefix = Encoding.UTF8.GetBytes((needsComma ? "," : string.Empty) + "\n  \"" + name + "\": ");
            insertion = [.. insertion, .. prefix, .. value];
            hasProperties = true;
            separatorAlreadyPresent = false;
        }

        insertion = [.. insertion, (byte)'\n'];
        return Splice(original, closingBrace, 0, insertion);
    }

    private static bool HasTrailingComma(byte[] original, int closingBrace)
    {
        int index = closingBrace - 1;
        while (index >= 0 && IsJsonWhitespace(original[index]))
        {
            index--;
        }

        return index >= 0 && original[index] == (byte)',';
    }

    private static bool IsJsonWhitespace(byte value) =>
        value is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r';

    private readonly record struct ValueSpan(int Start, int Length, JsonTokenType TokenType);
}
