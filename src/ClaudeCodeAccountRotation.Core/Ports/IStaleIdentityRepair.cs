namespace ClaudeCodeAccountRotation.Core.Ports;

public enum IdentityRepair
{
    NotNeeded,

    Repatched,

    Busy,

    NoProfileBlock,
}

public interface IStaleIdentityRepair
{
    Task<IdentityRepair> RepairStaleIdentityAsync(CancellationToken cancellationToken);

    Task<IdentityRepair> RepairStaleIdentityAsync(TimeSpan gateWait, CancellationToken cancellationToken);
}
