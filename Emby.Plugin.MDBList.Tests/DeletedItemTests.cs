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
/// only forget the item, and only an item still in the library and cleared
/// there is removed from MDBList.
/// </summary>
public class DeletedItemTests
{
    private static readonly MediaIds Show = new() { Tmdb = 1399 };

    [Fact]
    public void OnlyItemsClearedInTheLibraryAreRemoved()
    {
        // Movie 1 and episode 1 were deleted; movie 2 and episode 2 are there, unwatched
        var (snapshot, watched) = Library((Movie(2), false), (Episode(2), false), (Movie(3), true));

        var (toRemove, gone, rekeyed) = SyncPayloadBuilder.SplitMissing(
            Known(Movie(1), Movie(2), Movie(3), Episode(1), Episode(2)), watched, snapshot.Find, keepDeleted: true);

        Assert.Equal(["episode:tmdb:1399:1:2", "movie:tmdb:2"], toRemove.Select(Key).Order());
        Assert.Equal(["episode:tmdb:1399:1:1", "movie:tmdb:1"], gone.Order());
        Assert.Empty(rekeyed);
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

        var (toRemove, gone, rekeyed) = SyncPayloadBuilder.SplitMissing(Known(before), watched, snapshot.Find, keepDeleted);

        Assert.Empty(toRemove);
        Assert.Empty(gone);
        Assert.Equal(["movie:imdb:tt1"], rekeyed);
    }

    [Fact]
    public void Collection_DeletedItemIsStillRemoved()
    {
        var (snapshot, collected) = Library((Movie(1), true));

        var (toRemove, gone, rekeyed) = SyncPayloadBuilder.SplitMissing(Known(Movie(1), Movie(2)), collected, snapshot.Find, keepDeleted: false);

        Assert.Equal("movie:tmdb:2", Key(Assert.Single(toRemove)));
        Assert.Empty(gone);
        Assert.Empty(rekeyed);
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
