using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.Core;
using Microsoft.AspNetCore.Builder;

Result<StartupArguments, string> parsed = StartupArguments.Parse(args);
if (parsed.IsFailure)
{
    await Console.Error.WriteLineAsync(parsed.Error);
    return 2;
}

if (parsed.Value.ShowHelp)
{
    await Console.Out.WriteLineAsync(StartupArguments.Usage);
    return 0;
}

if (parsed.Value.ShowVersion)
{
    await Console.Out.WriteLineAsync(AppComposition.Version);
    return 0;
}

// The host watches appsettings.json in the content root (reloadOnChange), a watch that stalled startup from a 9P
// mount, so the root is the binary's directory: https://learn.microsoft.com/aspnet/core/fundamentals/configuration/
WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});
Result<bool, string> composed = await AppComposition.ComposeAsync(builder, parsed.Value, args, CancellationToken.None);
if (composed.IsFailure)
{
    await Console.Error.WriteLineAsync(composed.Error);
    return 1;
}

if (!composed.Value)
{
    return Environment.ExitCode;
}

WebApplication app = builder.Build();
AppComposition.MapRoutes(app);
AppComposition.AnnounceDashboard(app, parsed.Value.Open);
await app.RunAsync();
return Environment.ExitCode;
