using System;
using System.Collections.Generic;
using System.Linq;
using Emby.Plugin.MDBList.Api.Models;
using Emby.Plugin.MDBList.Library;
using Emby.Plugin.MDBList.Sync;
using Xunit;

namespace Emby.Plugin.MDBList.Tests;

/// <summary>
/// The collection follows the library: a deleted item is removed from it, but
/// not one that only has other ids now (Jellyfin issue #8).
/// </summary>
public class CollectionReconcileTests
{
    [Fact]
    public void DeletedItem_IsRemoved()
    {
        var (toRemove, rekeyed) = Split([Movie(1), Movie(2)], Movie(1));

        Assert.Equal("movie:tmdb:2", Key(Assert.Single(toRemove)));
        Assert.Empty(rekeyed);
    }

    [Fact]
    public void StillCurrentUnderAnotherKey_IsNotRemoved()
    {
        var (toRemove, rekeyed) = Split(
            [new KnownSyncItem { Type = "movie", Ids = new MediaIds { Imdb = "tt1" } }],
            new KnownSyncItem { Type = "movie", Ids = new MediaIds { Imdb = "tt1", Tmdb = 1 } });

        Assert.Empty(toRemove);
        Assert.Equal(["movie:imdb:tt1"], rekeyed);
    }

    [Fact]
    public void ShowGainsATmdbId_NoEpisodeIsRemoved()
    {
        KnownSyncItem[] Episodes(MediaIds show) => Enumerable.Range(1, 40)
            .Select(n => new KnownSyncItem { Type = "episode", Ids = show, Season = 1, Episode = n }).ToArray();

        var (toRemove, rekeyed) = Split(Episodes(new MediaIds { Tvdb = 7 }), Episodes(new MediaIds { Tvdb = 7, Tmdb = 8 }));

        Assert.Empty(toRemove);
        Assert.Equal(40, rekeyed.Count);
    }

    // MDBList identifies a title by its IMDb id before its TMDb id
    [Theory]
    [InlineData("tt1", false)]
    [InlineData("tt9", true)]
    public void CorrectedMatch_RemovesTheOldTitleOnlyIfMdblistTookItForAnother(string oldImdb, bool removed)
    {
        var (toRemove, _) = Split(
            [new KnownSyncItem { Type = "movie", Ids = new MediaIds { Tmdb = 9, Imdb = oldImdb, Tvdb = 5 } }],
            new KnownSyncItem { Type = "movie", Ids = new MediaIds { Tmdb = 1, Imdb = "tt1", Tvdb = 5 } });

        Assert.Equal(removed ? 1 : 0, toRemove.Count);
    }

    private static KnownSyncItem Movie(int tmdb) => new() { Type = "movie", Ids = new MediaIds { Tmdb = tmdb } };

    private static string Key(KnownSyncItem item)
    {
        return item.Type == "movie"
            ? ItemKeys.CanonicalMovieKey(item.Ids)!
            : ItemKeys.CanonicalEpisodeKey(item.Ids, item.Season, item.Episode)!;
    }

    private static (List<KnownSyncItem> ToRemove, List<string> Rekeyed) Split(KnownSyncItem[] known, params KnownSyncItem[] library)
    {
        var snapshot = new LibrarySnapshot();
        foreach (var item in library)
        {
            snapshot.Add(new SnapshotItem { ItemId = Guid.NewGuid(), Type = item.Type, Ids = item.Ids, Season = item.Season, EpisodeNumber = item.Episode });
        }

        return SyncPayloadBuilder.SplitGone(known.ToDictionary(Key), library.ToDictionary(Key), snapshot.Find);
    }
}
