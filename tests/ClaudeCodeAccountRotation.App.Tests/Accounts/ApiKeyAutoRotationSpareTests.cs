using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.Extensions.DependencyInjection;

namespace ClaudeCodeAccountRotation.App.Tests.Accounts;

public sealed partial class ApiKeyAutoRotationTests
{
    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public async Task ATopRankedSpareWithoutAUsableStoredKeyGivesWayToTheNextOne(string? storedKey)
    {
        (AppFactory factory, _, ScriptedSecretWriter secretWriter, _, _, _, TestClock clock) = await StartWithSwitchAsync("true", creditLeft: false, withSpare: true);
        await using AppFactory app = factory;
        AccountEmail first = Email("first@example.com");
        await factory.Services.GetRequiredService<RosterFile>().UpdateAsync(
            roster => roster.With(new RosterEntry(first)
            {
                ConsoleApiKeySetOn = new DateOnly(2026, 12, 1),
                CostSettingsConfirmedOn = new DateOnly(2026, 12, 1),
                ApiCreditResetDay = 10,
            }),
            Token);
        RecordExtraUsage(factory, first.Value, _extraOff, clock.GetUtcNow());
        if (storedKey is not null)
        {
            await factory.Services.GetRequiredService<ISecretStore>().WriteAsync(SecretKind.ConsoleApiKey, first, storedKey, Token);
        }

        ApiKeyAutoRotationPassResult pass = await factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>().RunPassAsync(Token);

        pass.RolesRotated.ShouldBe(1);
        secretWriter.Writes.ShouldHaveSingleItem().Value.ShouldBe("sk-ant-spare@example.com");
    }

    [Fact]
    public async Task ASpareWhoseExtraUsageTurnsOnWhileItsKeyIsReadIsNotUsed()
    {
        (AppFactory factory, _, ScriptedSecretWriter secretWriter, _, Dictionary<string, string> switches, _, TestClock clock) = await StartWithSwitchAsync("true", creditLeft: false, withSpare: true);
        await using AppFactory app = factory;
        MemorySecretStore secretStore = factory.Services.GetRequiredService<ISecretStore>().ShouldBeOfType<MemorySecretStore>();
        List<AccountEmail> keysRead = [];
        secretStore.OnRead = email =>
        {
            keysRead.Add(email);
            RecordExtraUsage(factory, email.Value, _extraOn, clock.GetUtcNow().AddSeconds(1));
        };

        ApiKeyAutoRotationPassResult pass = await factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>().RunPassAsync(Token);

        keysRead.ShouldHaveSingleItem().ShouldBe(Email("spare@example.com"));
        pass.RolesRotated.ShouldBe(0);
        pass.OrganizationsDisabled.ShouldBe(1);
        secretWriter.Writes.ShouldBeEmpty();
        switches[Metered].ShouldBe("false");
    }

    [Fact]
    public async Task TogglingAvoidLocalLiveHoldersAtRuntimeControlsWhetherLiveHeldSpareIsSelected()
    {
        (AppFactory factory, _, ScriptedSecretWriter secretWriter, _, Dictionary<string, string> switches, _, _) =
            await StartWithSwitchAsync("true", creditLeft: false, withSpare: true);
        await using AppFactory app = factory;
        await factory.WriteStateFileAsync("spare@example.com", Token);

        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
        ApiKeyAutoRotationPassResult blocked = await coordinator.RunPassAsync(Token);
        blocked.RolesRotated.ShouldBe(0);
        secretWriter.Writes.ShouldBeEmpty();
        switches[Metered].ShouldBe("false");

        App.Fleet.FleetRuntimeConfig runtimeConfig = factory.Services.GetRequiredService<App.Fleet.FleetRuntimeConfig>();
        (await runtimeConfig.UpdateCiAutomationAsync(runtimeConfig.CiAutomation with { AvoidLocalLiveHolders = false }, Token))
            .IsSuccess.ShouldBeTrue();

        ApiKeyAutoRotationPassResult allowed = await coordinator.RunPassAsync(Token);
        allowed.RolesRotated.ShouldBe(1);
        secretWriter.Writes.ShouldHaveSingleItem().Value.ShouldBe("sk-ant-spare@example.com");
        switches[Metered].ShouldBe("true");
    }

    private sealed partial class MemorySecretStore
    {
        public Action<AccountEmail>? OnRead { get; set; }

        private string? ReadStored(SecretKind kind, AccountEmail email)
        {
            OnRead?.Invoke(email);
            return Stored.GetValueOrDefault((kind, email));
        }
    }
}
