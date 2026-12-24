using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

internal static class HolderRecordFile
{
    public const string FileName = "holder.json";

    public static string PathIn(string folderPath) =>
        Path.Combine(folderPath, FileName);

    public static Task<HolderRecord?> ReadAsync(string folderPath, CancellationToken cancellationToken) =>
        HolderRecordJson.ReadAsync(folderPath, FileName, cancellationToken);

    public static Task WriteAsync(string folderPath, HolderRecord record, CancellationToken cancellationToken) =>
        HolderRecordJson.WriteAsync(folderPath, FileName, record, cancellationToken);

    public static Task DeleteAsync(string folderPath, CancellationToken cancellationToken) =>
        HolderRecordJson.DeleteAsync(folderPath, FileName, cancellationToken);
}
