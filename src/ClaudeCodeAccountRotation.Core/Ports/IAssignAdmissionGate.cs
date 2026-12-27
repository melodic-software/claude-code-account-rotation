namespace ClaudeCodeAccountRotation.Core.Ports;

public interface IAssignAdmissionGate
{
    bool TryCloseAdmission();

    void ReopenAdmission();
}
