using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Tests.Quota;
using ClaudeCodeAccountRotation.App.Tests.Switching;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

internal sealed class FollowerAppFactory : WebApplicationFactory<Program>
{
    private readonly bool _stateFileWatcher;

    public FollowerAppFactory(bool stateFileWatcher = false)
    {
        _stateFileWatcher = stateFileWatcher;
        ConfigPath = Roots.WriteConfig();
    }

    public FollowerRoots Roots { get; } = new();

    public string ConfigPath { get; }

    public AppFactory.LogSink Logs { get; } = new();

    public ScriptedUsage Usage { get; } = new();

    public ScriptedLiveUsage LiveUsage { get; } = new();

    public HttpClient CreateMutatingClient()
    {
        HttpClient client = CreateClient();
        client.DefaultRequestHeaders.Add(SameOriginMutationFilter.HeaderName, "1");
        return client;
    }

    public HttpClient CreateAnonymousClient()
    {
        HttpClient client = CreateClient();
        client.DefaultRequestHeaders.Authorization = null;
        return client;
    }

    protected override void ConfigureClient(HttpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        base.ConfigureClient(client);
        AppFactory.InitializeClient(client, Services);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ClaudeCodeAccountRotation:ConfigPath", ConfigPath);
        builder.ConfigureTestServices(services =>
        {
            AppFactory.ConfigureHostServices(services, Logs, _stateFileWatcher);
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(Roots.Clock));
            services.Replace(ServiceDescriptor.Singleton<IUsageEndpointClient>(Usage));
            services.Replace(ServiceDescriptor.Singleton<ILiveUsageReader>(LiveUsage));
        });
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        Roots.Dispose();
    }
}
