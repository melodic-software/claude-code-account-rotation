using System.Text.Json.Nodes;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

internal interface ICliLogoutObserver
{
    void ObservePair();

    Task ObserveTokenAbsenceAsync(CancellationToken cancellationToken);
}

internal interface IPeerSyncNotifier
{
    void NotifyLocalMutation();
}

internal interface IAppEventPublisher
{
    void PublishRosterChanged(JsonObject payload);
}
