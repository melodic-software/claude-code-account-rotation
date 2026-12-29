namespace ClaudeCodeAccountRotation.Core.Ports;

public sealed record VariableVisibility(string Kind, IReadOnlyList<long> SelectedRepositoryIds);

public interface IGhVariableWriter
{
    static string Flag(bool value) => value ? "true" : "false";

    bool IsAvailable => true;

    Task<Result<Unit, GhApiFailure>> SetOrganizationVariableAsync(string organization, string name, string value, VariableVisibility visibility, CancellationToken cancellationToken);
}
