using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using Microsoft.Extensions.Hosting;

namespace ClaudeCodeAccountRotation.App.Hosting;

internal sealed class InstanceLockHolder(InstanceLock instanceLock) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken)
    {
        instanceLock.Dispose();
        return Task.CompletedTask;
    }
}
