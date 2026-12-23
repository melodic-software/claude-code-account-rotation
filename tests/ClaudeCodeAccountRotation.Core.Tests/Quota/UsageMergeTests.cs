using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.Core.Tests.Quota;

/// <summary>
/// Pins the rule that decides which figure a card shows for each window. Two
/// sources carry overlapping but unequal sets of buckets, so a merge that picked
/// a whole snapshot instead of merging per bucket would blank whatever the
/// newest writer happens not to know about; and a card whose rows came from one
/// rule while a decision about that account came from another could show the
/// operator a number nothing acted on.
/// </summary>
public sealed class UsageMergeTests
{
    private static readonly DateTimeOffset _noon = new(2026, 9, 7, 12, 0, 0, TimeSpan.Zero);
    private static readonly AccountEmail _account = new("dev.a@example.com");

    private static UsageLimit Session(double percent) =>
        new("session", LimitKind.Session, Group: null, percent, Severity: null, ResetsAt: null, ScopeDisplayName: null, IsActive: true);

    private static UsageLimit Weekly(double percent) =>
        new("weekly_all", LimitKind.WeeklyAll, Group: null, percent, Severity: null, ResetsAt: null, ScopeDisplayName: null, IsActive: true);

    private static UsageSnapshot Snapshot(DateTimeOffset capturedAt, QuotaSource source, params UsageLimit[] limits) =>
        new(_account, capturedAt, source, limits, ExtraUsage: null);

    private static UsageLimit Row(MergedUsage merged, LimitKind kind) =>
        merged.Rows.Single(row => row.Limit.Kind == kind).Limit;

    [Fact]
    public void TheNewestSourceWinsPerBucket()
    {
        MergedUsage? merged = UsageMerge.Merge(
        [
            Snapshot(_noon.AddMinutes(-30), QuotaSource.Cached, Session(10)),
            Snapshot(_noon, QuotaSource.StatuslineSnapshot, Session(80)),
        ]);

        Row(merged.ShouldNotBeNull(), LimitKind.Session).Percent.ShouldBe(80);
    }

    [Fact]
    public void ASourceThatCarriesFewerBucketsDoesNotBlankTheOthers()
    {
        UsageSnapshot read = new(
            _account,
            _noon.AddMinutes(-30),
            QuotaSource.OnDemandRefresh,
            [Session(10), Weekly(42)],
            new ExtraUsageState(IsEnabled: true, DisabledReason: null, SpendLimitReached: false));

        MergedUsage merged = UsageMerge.Merge([read, Snapshot(_noon, QuotaSource.StatuslineSnapshot, Session(80))]).ShouldNotBeNull();

        Row(merged, LimitKind.WeeklyAll).Percent.ShouldBe(42);
        merged.Rows.Single(row => row.Limit.Kind == LimitKind.WeeklyAll).Source.ShouldBeSameAs(read);
        merged.Merged.ExtraUsage.ShouldBe(read.ExtraUsage);
    }

    [Fact]
    public void TheMergedSnapshotNamesTheNewestContributingSource()
    {
        UsageSnapshot read = Snapshot(_noon.AddMinutes(-30), QuotaSource.OnDemandRefresh, Session(10));

        MergedUsage merged = UsageMerge.Merge([read, Snapshot(_noon, QuotaSource.StatuslineSnapshot)]).ShouldNotBeNull();

        merged.Card.ShouldBeSameAs(read);
        merged.Merged.CapturedAt.ShouldBe(read.CapturedAt);
        merged.Merged.Source.ShouldBe(QuotaSource.OnDemandRefresh);
    }

    [Fact]
    public void NoSourcesMergeToNothing()
    {
        UsageMerge.Merge([]).ShouldBeNull();
    }

    [Fact]
    public void ASourceWithTheSameCaptureInstantDoesNotStealTheRow()
    {
        UsageSnapshot first = Snapshot(_noon, QuotaSource.OnDemandRefresh, Session(10));

        MergedUsage merged = UsageMerge.Merge([first, Snapshot(_noon, QuotaSource.StatuslineSnapshot, Session(80))]).ShouldNotBeNull();

        Row(merged, LimitKind.Session).Percent.ShouldBe(10);
        merged.Card.ShouldBeSameAs(first);
        merged.SessionlessRead.ShouldBeNull();
    }

    [Fact]
    public void AFullReadWithNoFiveHourWindowDropsAnOlderSessionRow()
    {
        UsageSnapshot read = Snapshot(_noon, QuotaSource.OnDemandRefresh, Weekly(0));

        MergedUsage merged = UsageMerge.Merge([Snapshot(_noon.AddMinutes(-10), QuotaSource.StatuslineSnapshot, Session(100)), read]).ShouldNotBeNull();

        merged.Rows.ShouldNotContain(row => row.Limit.Kind == LimitKind.Session);
        merged.Merged.Limits.ShouldNotContain(limit => limit.Kind == LimitKind.Session);
        merged.SessionlessRead.ShouldBeSameAs(read);
    }

    [Fact]
    public void ACachedReadWithNoFiveHourWindowSaysNothingAboutThePlan()
    {
        UsageSnapshot statusline = Snapshot(_noon.AddMinutes(-10), QuotaSource.StatuslineSnapshot, Session(100));

        MergedUsage merged = UsageMerge.Merge([statusline, Snapshot(_noon, QuotaSource.Cached, Weekly(0))]).ShouldNotBeNull();

        Row(merged, LimitKind.Session).Percent.ShouldBe(100);
        merged.Rows.Single(row => row.Limit.Kind == LimitKind.Session).Source.ShouldBeSameAs(statusline);
        merged.SessionlessRead.ShouldBeNull();
    }

    [Fact]
    public void ASessionRowTakenAfterTheSessionlessReadStands()
    {
        UsageSnapshot read = Snapshot(_noon.AddMinutes(-10), QuotaSource.OnDemandRefresh, Weekly(0));

        MergedUsage merged = UsageMerge.Merge([Snapshot(_noon, QuotaSource.StatuslineSnapshot, Session(80)), read]).ShouldNotBeNull();

        Row(merged, LimitKind.Session).Percent.ShouldBe(80);
        merged.SessionlessRead.ShouldBeNull();
    }

    [Fact]
    public void AStatuslineSnapshotWithNoFiveHourWindowSaysNothingAboutThePlan()
    {
        MergedUsage merged = UsageMerge.Merge([Snapshot(_noon, QuotaSource.StatuslineSnapshot, Weekly(10))]).ShouldNotBeNull();

        merged.SessionlessRead.ShouldBeNull();
    }

    [Fact]
    public void ALimitsOwnCaptureTimeOutranksItsSnapshots()
    {
        UsageLimit older = Weekly(10) with { CapturedAt = _noon.AddHours(-2) };
        UsageLimit newer = Weekly(80) with { CapturedAt = _noon.AddHours(-1) };

        MergedUsage merged = UsageMerge.Merge(
        [
            Snapshot(_noon, QuotaSource.OnDemandRefresh, older),
            Snapshot(_noon.AddMinutes(-90), QuotaSource.Cached, newer),
        ]).ShouldNotBeNull();

        Row(merged, LimitKind.WeeklyAll).Percent.ShouldBe(80);
    }

    [Fact]
    public void ASessionlessReadDropsASessionRowWhoseOwnCaptureTimeIsOlder()
    {
        UsageLimit staleSession = Session(40) with { CapturedAt = _noon.AddHours(-1) };
        UsageSnapshot read = Snapshot(_noon, QuotaSource.OnDemandRefresh, Weekly(10));

        MergedUsage merged = UsageMerge.Merge(
            [read, Snapshot(_noon.AddMinutes(5), QuotaSource.Cached, staleSession)]).ShouldNotBeNull();

        merged.Rows.ShouldNotContain(static row => row.Limit.Kind == LimitKind.Session);
        merged.SessionlessRead.ShouldBeSameAs(read);
    }
}
