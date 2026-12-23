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
    private static readonly MachineId _desktop = MachineId.Parse("desktop-01").Value;
    private static readonly MachineId _laptop = MachineId.Parse("laptop-01").Value;

    private static HolderRecord Record(SideName side, MachineId? machine = null) =>
        new(side, RefreshTokenFingerprint.FromRefreshToken("refresh-" + side.Value), _since, machine);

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
        HolderRecord remoteWindows = Record(SideName.Windows, _laptop);

        SlotStateRule.Resolve(slotFileExists: false, remoteWindows, SideName.Windows, transitFileExists: false, _desktop)
            .ShouldBe(SlotState.HeldElsewhere);
        SlotStateRule.Resolve(slotFileExists: false, remoteWindows, SideName.Windows, transitFileExists: false, localMachine: null)
            .ShouldBe(SlotState.HeldElsewhere);
    }

    [Fact]
    public void ARecordNamingThisMachineOnThisSideIsHeldHere()
    {
        HolderRecord localWindows = Record(SideName.Windows, _desktop);

        SlotStateRule.Resolve(slotFileExists: false, localWindows, SideName.Windows, transitFileExists: false, _desktop)
            .ShouldBe(SlotState.HeldHere);
    }

    [Fact]
    public void ALegacyRecordWithoutMachineOnThisSideRemainsHeldHere()
    {
        SlotStateRule.Resolve(slotFileExists: false, Record(SideName.Windows), SideName.Windows, transitFileExists: false, _desktop)
            .ShouldBe(SlotState.HeldHere);
    }

    [Fact]
    public void IsLocalMachineMatchesNullOrSameMachineAndRejectsDifferentOrUnknownLocal()
    {
        HolderRecord legacy = Record(SideName.Windows);
        HolderRecord desktopRecord = Record(SideName.Windows, _desktop);
        HolderRecord laptopRecord = Record(SideName.Windows, _laptop);

        SlotStateRule.IsLocalMachine(legacy, _desktop).ShouldBeTrue();
        SlotStateRule.IsLocalMachine(legacy, null).ShouldBeTrue();
        SlotStateRule.IsLocalMachine(desktopRecord, _desktop).ShouldBeTrue();
        SlotStateRule.IsLocalMachine(laptopRecord, _desktop).ShouldBeFalse();
        SlotStateRule.IsLocalMachine(laptopRecord, null).ShouldBeFalse();
    }
}
