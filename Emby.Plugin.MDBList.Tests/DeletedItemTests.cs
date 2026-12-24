using System;
using System.Collections.Generic;
using System.Linq;
using Emby.Plugin.MDBList.Api.Models;
using Emby.Plugin.MDBList.Library;
using Emby.Plugin.MDBList.Sync;
using Xunit;

namespace Emby.Plugin.MDBList.Tests;

/// <summary>
/// Deleting a file doesn't undo having watched or rated it: watched and ratings
/// only mark the item missing, and only an item still in the library and cleared
/// there is removed from MDBList.
/// </summary>
public class DeletedItemTests
{
    private static readonly MediaIds Show = new() { Tmdb = 1399 };
    private static readonly DateTime Now = new(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void OnlyItemsClearedInTheLibraryAreRemoved()
    {
        // Movie 1 and episode 1 were deleted; movie 2 and episode 2 are there, unwatched
        var (snapshot, watched) = Library((Movie(2), false), (Episode(2), false), (Movie(3), true));

        var missing = SyncPayloadBuilder.SplitMissing(
            Known(Movie(1), Movie(2), Movie(3), Episode(1), Episode(2)), watched, snapshot.Find, keepDeleted: true, Now);

        Assert.Equal(["episode:tmdb:1399:1:2", "movie:tmdb:2"], missing.ToRemove.Select(Key).Order());
        Assert.Equal(["episode:tmdb:1399:1:1", "movie:tmdb:1"], missing.Marked.Where(m => m.Value.MissingSince is not null).Select(m => m.Key).Order());
        Assert.Equal(2, missing.RecentlyGone);
        Assert.Empty(missing.Rekeyed);
    }

    // A title that gains a TMDb id changes key (Jellyfin issue #8)
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StillCurrentUnderAnotherKey_IsNotRemoved(bool keepDeleted)
    {
        var before = new KnownSyncItem { Type = "movie", Ids = new MediaIds { Imdb = "tt1" } };
        var after = new KnownSyncItem { Type = "movie", Ids = new MediaIds { Imdb = "tt1", Tmdb = 1 } };
        var (snapshot, watched) = Library((after, true));

        var missing = SyncPayloadBuilder.SplitMissing(Known(before), watched, snapshot.Find, keepDeleted, Now);

        Assert.Empty(missing.ToRemove);
        Assert.Empty(missing.Marked);
        Assert.Equal(["movie:imdb:tt1"], missing.Rekeyed);
    }

    [Fact]
    public void MissingItemThatReturns_IsNeitherSentAgainNorRemoved()
    {
        var gone = Movie(1).WithMarks("2026-12-01T00:00:00Z", false);

        var (snapshot, watched) = Library((Movie(1), true));
        var unchanged = SyncPayloadBuilder.SplitMissing(Known(gone), watched, snapshot.Find, keepDeleted: true, Now);
        Assert.Null(unchanged.Marked["movie:tmdb:1"].MissingSince);
        Assert.Empty(unchanged.ToRemove);

        (snapshot, watched) = Library((Movie(1), false));
        var unwatched = SyncPayloadBuilder.SplitMissing(Known(gone), watched, snapshot.Find, keepDeleted: true, Now);
        Assert.Equal(["movie:tmdb:1"], unwatched.Forget);
        Assert.Empty(unwatched.ToRemove);
    }

    [Fact]
    public void UnwatchedThenDeleted_IsStillRemoved()
    {
        var (snapshot, watched) = Library((Movie(1), false));
        var first = SyncPayloadBuilder.SplitMissing(Known(Movie(1)), watched, snapshot.Find, keepDeleted: true, Now);
        Assert.True(first.Marked["movie:tmdb:1"].RemovalPending);

        (snapshot, watched) = Library();
        var second = SyncPayloadBuilder.SplitMissing(first.Marked, watched, snapshot.Find, keepDeleted: true, Now);
        Assert.Single(second.ToRemove);
    }

    [Fact]
    public void LongGoneItems_StopCountingAsAnOutage()
    {
        var (snapshot, watched) = Library();
        var known = Known(Movie(1).WithMarks("2026-12-01T00:00:00Z", false), Movie(2).WithMarks("2026-12-24T00:00:00Z", false));

        var missing = SyncPayloadBuilder.SplitMissing(known, watched, snapshot.Find, keepDeleted: true, Now);

        Assert.Equal((1, 1, 0), (missing.RecentlyGone, missing.LongGone, missing.NewlyGone));
    }

    // MDBList identifies a title by its IMDb id before its TMDb id
    [Theory]
    [InlineData("tt1", false)]
    [InlineData("tt9", true)]
    public void CorrectedMatch_RemovesTheOldTitleOnlyIfMdblistTookItForAnother(string oldImdb, bool removed)
    {
        var before = new KnownSyncItem { Type = "movie", Ids = new MediaIds { Tmdb = 9, Imdb = oldImdb, Tvdb = 5 } };
        var (snapshot, watched) = Library((new KnownSyncItem { Type = "movie", Ids = new MediaIds { Tmdb = 1, Imdb = "tt1", Tvdb = 5 } }, true));

        var missing = SyncPayloadBuilder.SplitMissing(Known(before), watched, snapshot.Find, keepDeleted: true, Now);

        Assert.Equal(removed ? 1 : 0, missing.ToRemove.Count);
    }

    [Fact]
    public void Collection_DeletedItemIsStillRemoved()
    {
        var (snapshot, collected) = Library((Movie(1), true));

        var missing = SyncPayloadBuilder.SplitMissing(Known(Movie(1), Movie(2)), collected, snapshot.Find, keepDeleted: false, Now);

        Assert.Equal("movie:tmdb:2", Key(Assert.Single(missing.ToRemove)));
        Assert.Empty(missing.Marked);
        Assert.Empty(missing.Rekeyed);
    }

    private static KnownSyncItem Movie(int tmdb) => new() { Type = "movie", Ids = new MediaIds { Tmdb = tmdb } };

    private static KnownSyncItem Episode(int number) => new() { Type = "episode", Ids = Show, Season = 1, Episode = number };

    private static Dictionary<string, KnownSyncItem> Known(params KnownSyncItem[] items) => items.ToDictionary(Key);

    private static string Key(KnownSyncItem item)
    {
        return item.Type == "movie"
            ? ItemKeys.CanonicalMovieKey(item.Ids)!
            : ItemKeys.CanonicalEpisodeKey(item.Ids, item.Season, item.Episode)!;
    }

    // The library, and the items in it that are watched
    private static (LibrarySnapshot Snapshot, Dictionary<string, KnownSyncItem> Watched) Library(params (KnownSyncItem Item, bool Watched)[] items)
    {
        var snapshot = new LibrarySnapshot();
        foreach (var (item, watched) in items)
        {
            snapshot.AddForTests(new SnapshotItem
            {
                ItemId = Guid.NewGuid(), Type = item.Type, Ids = item.Ids, Season = item.Season, EpisodeNumber = item.Episode, Played = watched,
            });
        }

        return (snapshot, Known(items.Where(i => i.Watched).Select(i => i.Item).ToArray()));
    }
}
