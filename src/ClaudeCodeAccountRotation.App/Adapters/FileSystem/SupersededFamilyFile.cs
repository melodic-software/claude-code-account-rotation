using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

internal static class SupersededFamilyFile
{
    public const string FileName = "superseded.json";

    public static string PathIn(string folderPath) =>
        Path.Combine(folderPath, FileName);

    public static Task<HolderRecord?> ReadAsync(string folderPath, CancellationToken cancellationToken) =>
        HolderRecordJson.ReadAsync(folderPath, FileName, cancellationToken);

    public static Task WriteAsync(string folderPath, HolderRecord record, CancellationToken cancellationToken) =>
        HolderRecordJson.WriteAsync(folderPath, FileName, record, cancellationToken);

    public static Task DeleteAsync(string folderPath, CancellationToken cancellationToken) =>
        HolderRecordJson.DeleteAsync(folderPath, FileName, cancellationToken);
}
