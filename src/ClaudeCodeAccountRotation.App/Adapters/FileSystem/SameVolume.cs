using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using ClaudeCodeAccountRotation.Core;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

internal sealed record VolumeCalls(Func<string, long?> DeviceId, Func<string, string, int>? Rename = null)
{
    public static VolumeCalls Platform { get; } = new(SameVolume.DeviceId);
}

internal static partial class SameVolume
{
    private const int UnixErrorNoEntry = 2;

    // EXDEV, which rename also answers between two mounts of one filesystem, where the device ids are equal:
    // https://man7.org/linux/man-pages/man2/rename.2.html
    public const int CrossDeviceError = 18;

    private const int AtCurrentDirectory = -100;
    private const uint RenameNoReplace = 1;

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

    public static bool WindowsPathRootsMatch(string? leftRoot, string? rightRoot) =>
        string.Equals(leftRoot, rightRoot, StringComparison.OrdinalIgnoreCase);

    public static long? DeviceId(string path)
    {
        if (!OperatingSystem.IsLinux()
            || RuntimeInformation.OSArchitecture is not (Architecture.X64 or Architecture.Arm64))
        {
            return null;
        }

        return DeviceIdLinux(path);
    }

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

        // Not File.Move: across volumes it copies and then deletes, which leaves two holders of one refresh token:
        // https://learn.microsoft.com/en-us/dotnet/api/system.io.file.move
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

    // glibc's struct stat starts with the 8-byte st_dev and has 144 bytes on x86_64:
    // https://github.com/bminor/glibc/blob/master/sysdeps/unix/sysv/linux/x86/bits/struct_stat.h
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
