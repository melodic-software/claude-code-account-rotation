using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;

namespace ClaudeCodeAccountRotation.App.Hosting;

internal sealed class DetachedWorkDrain : IHostedService
{
    private readonly ConcurrentQueue<Func<CancellationToken, Task>> _stops = new();

    public void Add(Func<CancellationToken, Task> stop) => _stops.Enqueue(stop);

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) =>
        Task.WhenAll(_stops.Select(stop => stop(cancellationToken)));
}
