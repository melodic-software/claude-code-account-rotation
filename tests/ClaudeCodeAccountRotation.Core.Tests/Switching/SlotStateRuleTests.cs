using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.Core.Tests.Switching;

/// <summary>
/// One fact per row of the reconciliation table in the cross-OS rotation design
/// record (section 9.4), read from the Windows side, plus the two precedence
/// facts the table's ordering implies.
/// </summary>
public sealed class SlotStateRuleTests
{
    private static readonly DateTimeOffset _since = new(2026, 9, 20, 14, 2, 0, TimeSpan.Zero);

    private static HolderRecord Record(SideName side) =>
        new(side, RefreshTokenFingerprint.FromRefreshToken("refresh-" + side.Value), _since);

    [Fact]
    public void ASlotFileWithNoRecordIsParked()
    {
        SlotStateRule.Resolve(slotFileExists: true, record: null, SideName.Windows, transitFileExists: false)
            .ShouldBe(SlotState.Parked);
    }

    [Fact]
    public void ASlotFileWithARecordNamingThisSideIsStillParked()
    {
        SlotStateRule.Resolve(slotFileExists: true, Record(SideName.Windows), SideName.Windows, transitFileExists: false)
            .ShouldBe(SlotState.Parked);
    }

    [Fact]
    public void NoSlotFileNoRecordAndNoMailboxFileIsNeverLoggedIn()
    {
        SlotStateRule.Resolve(slotFileExists: false, record: null, SideName.Windows, transitFileExists: false)
            .ShouldBe(SlotState.NeverLoggedIn);
    }

    [Fact]
    public void ARecordNamingThisSideIsHeldHere()
    {
        SlotStateRule.Resolve(slotFileExists: false, Record(SideName.Windows), SideName.Windows, transitFileExists: false)
            .ShouldBe(SlotState.HeldHere);
    }

    [Fact]
    public void ARecordNamingAnotherSideIsHeldElsewhere()
    {
        SlotStateRule.Resolve(slotFileExists: false, Record(SideName.Wsl), SideName.Windows, transitFileExists: false)
            .ShouldBe(SlotState.HeldElsewhere);
    }

    [Fact]
    public void AMailboxFileNamingTheAccountIsInTransit()
    {
        SlotStateRule.Resolve(slotFileExists: false, record: null, SideName.Windows, transitFileExists: true)
            .ShouldBe(SlotState.InTransit);
    }

    [Fact]
    public void ASlotHoldingAPairOutranksARecordNamingAnotherSide()
    {
        SlotStateRule.Resolve(slotFileExists: true, Record(SideName.Wsl), SideName.Windows, transitFileExists: false)
            .ShouldBe(SlotState.Parked);
    }

    [Fact]
    public void ATransitFileOutranksEverything()
    {
        SlotStateRule.Resolve(slotFileExists: true, Record(SideName.Wsl), SideName.Windows, transitFileExists: true)
            .ShouldBe(SlotState.InTransit);
    }

    [Fact]
    public void ARecordNamingAnotherMachineOnSameSideIsHeldElsewhere()
    {
        MachineId desktop = MachineId.Parse("desktop-01").Value;
        MachineId laptop = MachineId.Parse("laptop-01").Value;
        HolderRecord remoteWindows = new(SideName.Windows, RefreshTokenFingerprint.FromRefreshToken("remote-win"), _since, laptop);

        SlotStateRule.Resolve(slotFileExists: false, remoteWindows, SideName.Windows, transitFileExists: false, desktop)
            .ShouldBe(SlotState.HeldElsewhere);
        SlotStateRule.Resolve(slotFileExists: false, remoteWindows, SideName.Windows, transitFileExists: false, localMachine: null)
            .ShouldBe(SlotState.HeldElsewhere);
    }

    [Fact]
    public void ARecordNamingThisMachineOnThisSideIsHeldHere()
    {
        MachineId desktop = MachineId.Parse("desktop-01").Value;
        HolderRecord localWindows = new(SideName.Windows, RefreshTokenFingerprint.FromRefreshToken("local-win"), _since, desktop);

        SlotStateRule.Resolve(slotFileExists: false, localWindows, SideName.Windows, transitFileExists: false, desktop)
            .ShouldBe(SlotState.HeldHere);
    }

    [Fact]
    public void ALegacyRecordWithoutMachineOnThisSideRemainsHeldHere()
    {
        MachineId desktop = MachineId.Parse("desktop-01").Value;

        SlotStateRule.Resolve(slotFileExists: false, Record(SideName.Windows), SideName.Windows, transitFileExists: false, desktop)
            .ShouldBe(SlotState.HeldHere);
    }

    [Fact]
    public void IsLocalMachineMatchesNullOrSameMachineAndRejectsDifferentOrUnknownLocal()
    {
        MachineId desktop = MachineId.Parse("desktop-01").Value;
        MachineId laptop = MachineId.Parse("laptop-01").Value;
        HolderRecord legacy = Record(SideName.Windows);
        HolderRecord desktopRecord = new(SideName.Windows, RefreshTokenFingerprint.FromRefreshToken("local-win"), _since, desktop);
        HolderRecord laptopRecord = new(SideName.Windows, RefreshTokenFingerprint.FromRefreshToken("remote-win"), _since, laptop);

        SlotStateRule.IsLocalMachine(legacy, desktop).ShouldBeTrue();
        SlotStateRule.IsLocalMachine(legacy, null).ShouldBeTrue();
        SlotStateRule.IsLocalMachine(desktopRecord, desktop).ShouldBeTrue();
        SlotStateRule.IsLocalMachine(laptopRecord, desktop).ShouldBeFalse();
        SlotStateRule.IsLocalMachine(laptopRecord, null).ShouldBeFalse();
    }
}
