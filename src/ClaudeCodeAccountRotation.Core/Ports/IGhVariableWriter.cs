namespace ClaudeCodeAccountRotation.Core.Ports;

public sealed record VariableVisibility(string Kind, IReadOnlyList<long> SelectedRepositoryIds);

public interface IGhVariableWriter
{
    static string Flag(bool value) => value ? "true" : "false";

    bool IsAvailable => true;

    Task<Result<Unit, GhApiFailure>> SetOrganizationVariableAsync(string organization, string name, string value, VariableVisibility visibility, CancellationToken cancellationToken);
}

public static class GhVariableWriterExtensions
{
    public static Task<Result<Unit, GhApiFailure>> SetOrganizationVariableAsync(
        this IGhVariableWriter writer,
        string organization,
        string name,
        bool value,
        VariableVisibility visibility,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        return writer.SetOrganizationVariableAsync(organization, name, IGhVariableWriter.Flag(value), visibility, cancellationToken);
    }
}
