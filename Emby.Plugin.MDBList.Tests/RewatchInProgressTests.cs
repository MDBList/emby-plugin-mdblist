using System;
using System.Collections.Generic;
using Emby.Plugin.MDBList.Api.Models;
using Emby.Plugin.MDBList.Library;
using Emby.Plugin.MDBList.Sync;
using Xunit;

namespace Emby.Plugin.MDBList.Tests;

/// <summary>
/// A title MDBList has as watched that's started again and not finished is
/// neither a new watch (Emby dates a play when it starts) nor an unwatch: the
/// push keeps the watch it last synced.
/// </summary>
public class RewatchInProgressTests
{
    private const string SyncedWatch = "2026-01-01T20:00:00";
    private static readonly DateTimeOffset Watched = new(2026, 1, 1, 20, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset RewatchStarted = new(2026, 1, 5, 21, 0, 0, TimeSpan.Zero);

    private static SnapshotItem Movie(bool played, int playCount, DateTimeOffset? lastPlayed, long position = 0)
    {
        return new SnapshotItem
        {
            Type = "movie",
            ItemId = Guid.NewGuid(),
            Title = "Movie 77",
            Ids = new MediaIds { Tmdb = 77 },
            Played = played,
            PlayCount = playCount,
            LastPlayedDate = lastPlayed,
            PlaybackPositionTicks = position,
        };
    }

    private static KnownSyncItem Known(string? watchedAt = SyncedWatch)
    {
        return new KnownSyncItem { Type = "movie", Ids = new MediaIds { Tmdb = 77 }, WatchedAt = watchedAt };
    }

    [Fact]
    public void EmbyRewatchStoppedPartway_KeepsTheSyncedWatch()
    {
        // Emby leaves the played flag set, counts the play and dates it when it started
        Assert.True(WatchedSync.IsRewatchInProgress(Movie(true, 2, RewatchStarted, position: 600_000_000), Known()));
    }

    [Fact]
    public void JellyfinRewatchStarted_KeepsTheSyncedWatch()
    {
        // Jellyfin clears the played flag when any play starts
        Assert.True(WatchedSync.IsRewatchInProgress(Movie(false, 2, RewatchStarted), Known()));
    }

    [Fact]
    public void RewatchFinished_IsANewWatch()
    {
        Assert.False(WatchedSync.IsRewatchInProgress(Movie(true, 2, RewatchStarted), Known()));
    }

    [Fact]
    public void MarkedUnplayed_IsAnUnwatch()
    {
        // "Mark unplayed" resets the play count and the date
        Assert.False(WatchedSync.IsRewatchInProgress(Movie(false, 0, null), Known()));
    }

    [Fact]
    public void PlayedFlagClearedWithoutANewPlay_IsAnUnwatch()
    {
        // e.g. a client that only clears the flag: no play since the synced watch
        Assert.False(WatchedSync.IsRewatchInProgress(Movie(false, 1, Watched), Known()));
    }

    [Fact]
    public void NeverSynced_IsDecidedByThePlayedFlagAlone()
    {
        // A first play stopped partway isn't a watch
        Assert.False(WatchedSync.IsRewatchInProgress(Movie(false, 1, RewatchStarted), known: null));
    }

    [Fact]
    public void CurrentWatchedItems_KeepTheSyncedWatchOfARewatchInProgress()
    {
        var snapshot = new LibrarySnapshot();
        snapshot.AddForTests(Movie(false, 2, RewatchStarted));
        var known = new Dictionary<string, KnownSyncItem> { ["movie:tmdb:77"] = Known() };

        var current = WatchedSync.CurrentWatchedItems(snapshot, known);

        // Unchanged from what was synced: the push neither removes it nor sends a new date
        Assert.Same(known["movie:tmdb:77"], current["movie:tmdb:77"]);
    }

    [Fact]
    public void CurrentWatchedItems_LeaveOutAFirstPlayStoppedPartway()
    {
        var snapshot = new LibrarySnapshot();
        snapshot.AddForTests(Movie(false, 1, RewatchStarted, position: 600_000_000));

        Assert.Empty(WatchedSync.CurrentWatchedItems(snapshot, new Dictionary<string, KnownSyncItem>()));
    }
}
