using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using ClaudeCodeAccountRotation.Core;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

/// <summary>
/// Whether two paths are on one volume, so a credential rename stays a rename.
/// <see cref="File.Move"/> across volumes copies the file and then deletes it,
/// and that window is a second holder of the refresh token.
/// </summary>
/// <remarks>
/// Windows compares drive roots, ordinal-ignore-case, which is what
/// <see cref="Path.GetPathRoot"/> can actually tell apart there. On Unix a
/// path root is <c>/</c> for every absolute path, including two different
/// mounts, so the check reads device ids instead. The id comes from an
/// injected function in tests and from <see cref="DeviceId"/> in production.
/// A missing id is not the same volume: the move is refused. Equal device
/// ids are not proof that <c>rename</c> can do it: a bind mount of one
/// filesystem, or two btrfs subvolumes, can share <c>st_dev</c> while
/// <c>rename</c> still returns <c>EXDEV</c> (Linux <c>rename(2)</c>). The
/// move itself is <c>renameat2</c> with <c>RENAME_NOREPLACE</c>, and
/// <c>EXDEV</c> is a refusal. <see cref="File.Move"/> is not used on Linux,
/// because across volumes it copies the file and then deletes the source.
/// Both paths are resolved through <see cref="DirectoryLinks"/> first:
/// <see cref="Path.GetFullPath"/> does not follow a junction, so a Windows
/// drive-root comparison of the unresolved path would call two volumes one.
/// </remarks>
internal static partial class SameVolume
{
    private const int UnixErrorNoEntry = 2;

    /// <summary><c>EXDEV</c> from <c>rename(2)</c>: the paths are not one mounted filesystem.</summary>
    public const int CrossDeviceError = 18;

    private const int AtCurrentDirectory = -100;
    private const uint RenameNoReplace = 1;

    /// <summary>
    /// Whether <paramref name="first"/> and <paramref name="second"/> are on
    /// one volume. On Windows the <paramref name="deviceId"/> function is not
    /// consulted. On Unix both ids must be present and equal.
    /// </summary>
    public static bool OnOneVolume(string first, string second, Func<string, long?> deviceId)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        if (!TryCanonical(first, out string left) || !TryCanonical(second, out string right))
        {
            return false;
        }

        return OperatingSystem.IsWindows()
            ? WindowsPathRootsMatch(Path.GetPathRoot(left), Path.GetPathRoot(right))
            : UnixDevicesMatch(left, right, deviceId);
    }

    /// <summary>
    /// The Windows comparison, separated from path parsing so a test can state
    /// the ordinal-ignore-case rule without a Windows path parser. Drive
    /// letters are what <see cref="Path.GetPathRoot"/> returns on Windows.
    /// </summary>
    public static bool WindowsPathRootsMatch(string? leftRoot, string? rightRoot) =>
        string.Equals(leftRoot, rightRoot, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The device id of <paramref name="path"/> on linux-x64 or linux-arm64, or of
    /// the nearest existing ancestor when the path is not there yet (a rename's
    /// destination). Null when the id cannot be read, including on every Unix this
    /// layout does not describe, so the caller refuses the move.
    /// </summary>
    public static long? DeviceId(string path)
    {
        if (!OperatingSystem.IsLinux()
            || RuntimeInformation.OSArchitecture is not (Architecture.X64 or Architecture.Arm64))
        {
            return null;
        }

        return DeviceIdLinux(path);
    }

    /// <summary>
    /// Renames <paramref name="source"/> onto <paramref name="destination"/>
    /// without copying. On Linux this is <c>renameat2</c> with
    /// <c>RENAME_NOREPLACE</c>, or <paramref name="rename"/> in a test. The
    /// return is 0 or an errno; <see cref="CrossDeviceError"/> means the
    /// caller must leave the source where it is. On Windows
    /// <paramref name="rename"/> is not consulted and <see cref="File.Move"/>
    /// runs after the drive-root check the caller already made.
    /// </summary>
    public static int MoveByRename(string source, string destination, Func<string, string, int>? rename)
    {
        if (OperatingSystem.IsWindows())
        {
            File.Move(source, destination);
            return 0;
        }

        if (!OperatingSystem.IsLinux())
        {
            return CrossDeviceError;
        }

        return rename is null ? RenameNoReplaceLinux(source, destination) : rename(source, destination);
    }

    private static bool TryCanonical(string path, out string canonical)
    {
        Result<DirectoryLinks.CanonicalPath, string> resolved = DirectoryLinks.Canonicalize(path);
        if (resolved.IsFailure || resolved.Value.TargetMissing)
        {
            canonical = string.Empty;
            return false;
        }

        canonical = resolved.Value.Path;
        return true;
    }

    private static bool UnixDevicesMatch(string first, string second, Func<string, long?> deviceId)
    {
        long? left = deviceId(first);
        long? right = deviceId(second);
        return left is long leftId && right is long rightId && leftId == rightId;
    }

    [SupportedOSPlatform("linux")]
    private static long? DeviceIdLinux(string path)
    {
        try
        {
            string? current = Path.GetFullPath(path);
            while (!string.IsNullOrEmpty(current))
            {
                if (StatLinux(current, out LinuxStat stat) == 0)
                {
                    return unchecked((long)stat.StDev);
                }

                if (Marshal.GetLastPInvokeError() != UnixErrorNoEntry)
                {
                    return null;
                }

                string? parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
                {
                    return null;
                }

                current = parent;
            }
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException)
        {
            return null;
        }

        return null;
    }

    /// <summary>
    /// glibc <c>struct stat</c> on linux-x64 and linux-arm64, only as far as <c>st_dev</c>.
    /// Measured on glibc 2.39: <c>sizeof(struct stat)</c> is 144 on x86_64 and 128 on
    /// aarch64, with 8-byte <c>st_dev</c> at offset 0 on both. The 144-byte buffer fits
    /// either layout so <c>stat</c> never writes past it. <c>stat</c> follows a symlink,
    /// which is the device a directory names and the device a file created through it
    /// lands on.
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct LinuxStat
    {
        [FieldOffset(0)]
        public ulong StDev;
    }

    [LibraryImport("libc", EntryPoint = "renameat2", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [SupportedOSPlatform("linux")]
    private static partial int RenameAt2(int oldDirectory, string oldPath, int newDirectory, string newPath, uint flags);

    [SupportedOSPlatform("linux")]
    private static int RenameNoReplaceLinux(string source, string destination)
    {
        if (RenameAt2(AtCurrentDirectory, source, AtCurrentDirectory, destination, RenameNoReplace) == 0)
        {
            return 0;
        }

        return Marshal.GetLastPInvokeError();
    }

    [LibraryImport("libc", EntryPoint = "stat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [SupportedOSPlatform("linux")]
    private static partial int StatLinux(string path, out LinuxStat buffer);
}
