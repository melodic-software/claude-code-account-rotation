using System.Reflection;
using System.Text.RegularExpressions;
using ClaudeCodeAccountRotation.App.Adapters.Http;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ClaudeCodeAccountRotation.App.Tests;

public sealed partial class PostureContractTests
{
    private static readonly string[] _disallowedInferencePaths =
    [
        "/v1/messages",
        "/v1/complete",
        "/v1/responses",
    ];

    private static readonly string[] _disallowedSpoofedUserAgents =
    [
        "claude-cli",
        "anthropic-typescript",
        "claude-code/",
    ];

    private static readonly Type[] _switchingServices =
    [
        typeof(LiveDirectorySwitch),
        typeof(WslSwitch),
    ];

    private static readonly Type[] _secretMutationServices =
    [
        typeof(ICiSecretWriter),
        typeof(AssignJobs),
        typeof(ICiTokenSessionRunner),
    ];

    [Fact]
    public void AnthropicEndpointsExposesOnlyDocumentedNonInferenceUrls()
    {
        FieldInfo[] urlFields = typeof(AnthropicEndpoints)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(static field => field.IsLiteral && field.FieldType == typeof(string) && field.Name.EndsWith("Url", StringComparison.Ordinal))
            .ToArray();

        string[] fieldNames = [.. urlFields.Select(static field => field.Name).Order(StringComparer.Ordinal)];
        fieldNames.ShouldBe(["AdminApiKeysUrl", "HomeUrl", "TokenUrl", "UsageUrl"]);

        foreach (FieldInfo field in urlFields)
        {
            string value = (string)field.GetRawConstantValue()!;
            foreach (string disallowed in _disallowedInferencePaths)
            {
                value.ShouldNotContain(disallowed, Case.Insensitive);
            }
        }
    }

    [Fact]
    public void ProductionSourceContainsNoUnauthorizedAnthropicUrlsOrModelInferenceEndpoints()
    {
        string sourceRoot = Path.Combine(LocateRepositoryRoot(), "src");
        string[] files = Directory.GetFiles(sourceRoot, "*.cs", SearchOption.AllDirectories);
        files.ShouldNotBeEmpty();

        List<string> violations = [];
        foreach (string file in files)
        {
            string relative = Path.GetRelativePath(sourceRoot, file).Replace('\\', '/');
            bool isEndpointRegistry = relative.EndsWith("/Adapters/Http/AnthropicEndpoints.cs", StringComparison.Ordinal);

            string[] lines = File.ReadAllLines(file);
            for (int index = 0; index < lines.Length; index++)
            {
                string trimmed = lines[index].TrimStart();
                if (trimmed.StartsWith("//", StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (string disallowed in _disallowedInferencePaths)
                {
                    if (trimmed.Contains(disallowed, StringComparison.OrdinalIgnoreCase))
                    {
                        violations.Add($"{relative}:{index + 1} references disallowed model API path '{disallowed}'");
                    }
                }

                if (!isEndpointRegistry && AnthropicApiHostPattern().IsMatch(trimmed))
                {
                    violations.Add($"{relative}:{index + 1} hardcodes an Anthropic host outside AnthropicEndpoints.cs");
                }
            }
        }

        violations.ShouldBeEmpty();
    }

    [Fact]
    public void ProductionSourceMovesCredentialsWithoutCallingFileCopy()
    {
        string sourceRoot = Path.Combine(LocateRepositoryRoot(), "src");
        string[] files = Directory.GetFiles(sourceRoot, "*.cs", SearchOption.AllDirectories);

        List<string> violations = [];
        foreach (string file in files)
        {
            string relative = Path.GetRelativePath(sourceRoot, file).Replace('\\', '/');
            string[] lines = File.ReadAllLines(file);
            for (int index = 0; index < lines.Length; index++)
            {
                string trimmed = lines[index].TrimStart();
                if (trimmed.StartsWith("//", StringComparison.Ordinal))
                {
                    continue;
                }

                if (FileCopyCallPattern().IsMatch(trimmed))
                {
                    violations.Add($"{relative}:{index + 1} calls File.Copy");
                }
            }
        }

        violations.ShouldBeEmpty();
    }

    [Fact]
    public void DefaultUserAgentIdentifiesToolHonestlyWithoutSpoofingCli()
    {
        string userAgent = AnthropicEndpoints.UserAgent(ConfigurationDefaults.ProductToken, "3.3.4+abc1234");
        userAgent.ShouldStartWith(ConfigurationDefaults.ProductToken + "/3.3.4 ");
        userAgent.ShouldContain(AnthropicEndpoints.HomeUrl);

        foreach (string spoof in _disallowedSpoofedUserAgents)
        {
            userAgent.ShouldNotContain(spoof, Case.Insensitive);
        }
    }

    [Fact]
    public void BackgroundHostedServicesNeverDependOnSwitchingOrSecretMutationServices()
    {
        Type[] hostedServices = typeof(AppComposition).Assembly
            .GetTypes()
            .Where(static type => !type.IsAbstract && !type.IsInterface && typeof(IHostedService).IsAssignableFrom(type))
            .ToArray();

        hostedServices.ShouldNotBeEmpty();

        typeof(StartupReconciliation).IsAssignableTo(typeof(BackgroundService)).ShouldBeFalse();

        List<string> violations = [];
        foreach (Type hostedService in hostedServices)
        {
            bool allowStartupRecoverySwitch = hostedService == typeof(StartupReconciliation);
            foreach (ConstructorInfo constructor in hostedService.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                foreach (ParameterInfo parameter in constructor.GetParameters())
                {
                    if (_secretMutationServices.Any(disallowed => disallowed.IsAssignableFrom(parameter.ParameterType)))
                    {
                        violations.Add($"{hostedService.Name} depends on {parameter.ParameterType.Name}");
                    }

                    if (!allowStartupRecoverySwitch && _switchingServices.Any(disallowed => disallowed.IsAssignableFrom(parameter.ParameterType)))
                    {
                        violations.Add($"{hostedService.Name} depends on {parameter.ParameterType.Name}");
                    }
                }
            }
        }

        violations.ShouldBeEmpty();
    }

    [Fact]
    public void UsageReadsRemainBoundedByDefaultBudgetAndScheduleInterval()
    {
        TestClock clock = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        RefreshBudget budget = new(clock);
        AccountEmail account = AccountEmail.Parse("a@example.com").Value;

        budget.TryReserve(account).ShouldBeTrue();
        budget.TryReserve(account).ShouldBeFalse();
        budget.GapRemaining(account).ShouldBe(TimeSpan.FromSeconds(60));

        clock.Advance(TimeSpan.FromSeconds(59));
        budget.TryReserve(account).ShouldBeFalse();

        clock.Advance(TimeSpan.FromSeconds(1));
        budget.TryReserve(account).ShouldBeTrue();

        CiUsageSchedule.Interval.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMinutes(15));
    }

    [Fact]
    public void OutboundHttpClientCompositionRegistersOnlyAllowlistedClients()
    {
        ServiceCollection leaderServices = new();
        AppComposition.AddOutboundClients(leaderServices, AnthropicEndpoints.UserAgent(ConfigurationDefaults.ProductToken, "3.3.4"));
        leaderServices.Any(static d => d.ServiceType == typeof(IUsageEndpointClient)).ShouldBeTrue();
        leaderServices.Any(static d => d.ServiceType == typeof(ITokenRefreshClient)).ShouldBeTrue();
        leaderServices.Any(static d => d.ServiceType == typeof(IAdminApiKeysClient)).ShouldBeTrue();

        ServiceCollection followerServices = new();
        AppComposition.AddUsageClient(followerServices, AnthropicEndpoints.UserAgent(ConfigurationDefaults.ProductToken, "3.3.4"));
        followerServices.Any(static d => d.ServiceType == typeof(IUsageEndpointClient)).ShouldBeTrue();
        followerServices.Any(static d => d.ServiceType == typeof(ITokenRefreshClient)).ShouldBeFalse();
        followerServices.Any(static d => d.ServiceType == typeof(IAdminApiKeysClient)).ShouldBeFalse();
    }

    private static string LocateRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ClaudeCodeAccountRotation.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root containing ClaudeCodeAccountRotation.slnx.");
    }

    [GeneratedRegex(@"\b(?:api\.anthropic\.com|platform\.claude\.com)\b", RegexOptions.IgnoreCase)]
    private static partial Regex AnthropicApiHostPattern();

    [GeneratedRegex(@"\bFile\.Copy\s*\(")]
    private static partial Regex FileCopyCallPattern();
}
