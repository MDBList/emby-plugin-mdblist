using System;
using Emby.Plugin.MDBList.Sync;
using Xunit;

namespace Emby.Plugin.MDBList.Tests;

/// <summary>
/// Exercises <see cref="WatchedSync.ShouldApplyRemoteWatched"/>, the
/// last-write-wins matrix behind pull-side conflict resolution: local newer
/// / remote newer / exact tie / missing timestamps, crossed with add vs
/// remove. Uses <see cref="DateTimeOffset"/> (not <see cref="DateTime"/>
/// like the Jellyfin sibling's test) since that's the real type
/// <c>UserItemData.LastPlayedDate</c> uses here, confirmed by reflection.
/// </summary>
public class WatchedConflictResolutionTests
{
    private static readonly DateTimeOffset Earlier = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Later = new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Add_RemoteNewerThanLocal_Applies()
    {
        Assert.True(WatchedSync.ShouldApplyRemoteWatched(removed: false, localWatched: true, localTs: Earlier, remoteTs: Later));
    }

    [Fact]
    public void Add_LocalNewerThanRemote_DoesNotApply()
    {
        Assert.False(WatchedSync.ShouldApplyRemoteWatched(removed: false, localWatched: true, localTs: Later, remoteTs: Earlier));
    }

    [Fact]
    public void Add_ExactTie_RemoteWins()
    {
        Assert.True(WatchedSync.ShouldApplyRemoteWatched(removed: false, localWatched: true, localTs: Earlier, remoteTs: Earlier));
    }

    [Fact]
    public void Add_LocalNotYetWatched_AlwaysApplies()
    {
        // Not watched here: no local watch to conflict with, whatever localTs
        // holds -- e.g. a play started after the remote watch and stopped
        // partway, which Emby counts and dates but doesn't mark played
        Assert.True(WatchedSync.ShouldApplyRemoteWatched(removed: false, localWatched: false, localTs: Later, remoteTs: Earlier));
    }

    [Fact]
    public void Remove_ItemPlayedPartwayOnly_IsAlreadyUnwatched()
    {
        // A partial play leaves a play count and a newer date, but nothing to unwatch
        Assert.False(WatchedSync.ShouldApplyRemoteWatched(removed: true, localWatched: false, localTs: Later, remoteTs: Earlier));
    }

    [Theory]
    [InlineData("2026-01-02", "2026-01-01", "2026-01-02")]
    [InlineData("2026-01-01", "2026-01-02", "2026-01-02")]
    [InlineData(null, "2026-01-02", "2026-01-02")]
    [InlineData("2026-01-01", null, "2026-01-01")]
    [InlineData(null, null, null)]
    public void LaterOf_TakesTheNewerDate(string? a, string? b, string? expected)
    {
        static DateTimeOffset? Parse(string? value) => value is null ? null : DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture);

        Assert.Equal(Parse(expected), WatchedSync.LaterOf(Parse(a), Parse(b)));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(null, "2026-01-01")]
    [InlineData("2026-01-01", null)]
    public void Add_MissingTimestampOnEitherSide_Applies(string? localTsRaw, string? remoteTsRaw)
    {
        var localTs = localTsRaw is null ? (DateTimeOffset?)null : DateTimeOffset.Parse(localTsRaw, System.Globalization.CultureInfo.InvariantCulture);
        var remoteTs = remoteTsRaw is null ? (DateTimeOffset?)null : DateTimeOffset.Parse(remoteTsRaw, System.Globalization.CultureInfo.InvariantCulture);

        Assert.True(WatchedSync.ShouldApplyRemoteWatched(removed: false, localWatched: true, localTs, remoteTs));
    }

    [Fact]
    public void Remove_RemoteNewerThanLocal_Applies()
    {
        Assert.True(WatchedSync.ShouldApplyRemoteWatched(removed: true, localWatched: true, localTs: Earlier, remoteTs: Later));
    }

    [Fact]
    public void Remove_LocalNewerThanRemote_DoesNotApply()
    {
        Assert.False(WatchedSync.ShouldApplyRemoteWatched(removed: true, localWatched: true, localTs: Later, remoteTs: Earlier));
    }

    [Fact]
    public void Remove_ExactTie_RemoteWins()
    {
        Assert.True(WatchedSync.ShouldApplyRemoteWatched(removed: true, localWatched: true, localTs: Earlier, remoteTs: Earlier));
    }

    [Fact]
    public void Remove_AlreadyUnwatchedLocally_IsNoOp()
    {
        Assert.False(WatchedSync.ShouldApplyRemoteWatched(removed: true, localWatched: false, localTs: null, remoteTs: Later));
    }

    [Fact]
    public void Remove_MissingRemoteTimestamp_Applies()
    {
        Assert.True(WatchedSync.ShouldApplyRemoteWatched(removed: true, localWatched: true, localTs: Earlier, remoteTs: null));
    }

    [Fact]
    public void AlreadyWatchedAt_SameSecond_IsNoOp()
    {
        Assert.True(WatchedSync.IsAlreadyWatchedAt(localWatched: true, localTs: Earlier.AddMilliseconds(400), remoteTs: Earlier));
    }

    [Fact]
    public void AlreadyWatchedAt_SameInstantDifferentOffset_IsNoOp()
    {
        Assert.True(WatchedSync.IsAlreadyWatchedAt(localWatched: true, localTs: Earlier.ToOffset(TimeSpan.FromHours(3)), remoteTs: Earlier));
    }

    [Fact]
    public void AlreadyWatchedAt_DifferentTimestamp_IsNotNoOp()
    {
        Assert.False(WatchedSync.IsAlreadyWatchedAt(localWatched: true, localTs: Earlier, remoteTs: Earlier.AddSeconds(1)));
    }

    [Fact]
    public void AlreadyWatchedAt_NotWatchedLocally_IsNotNoOp()
    {
        Assert.False(WatchedSync.IsAlreadyWatchedAt(localWatched: false, localTs: Earlier, remoteTs: Earlier));
    }

    [Fact]
    public void AlreadyWatchedAt_MissingTimestamp_IsNotNoOp()
    {
        Assert.False(WatchedSync.IsAlreadyWatchedAt(localWatched: true, localTs: null, remoteTs: Earlier));
    }
}
