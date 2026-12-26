using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Emby.Plugin.MDBList.Library;
using MdbListSync;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;

namespace Emby.Plugin.MDBList.Sync;

/// <summary>
/// Emby's library, as the two-way sync sees and changes it. For one sync.
/// </summary>
internal sealed class UserDataLibrary : ISyncLibrary
{
    private readonly SyncKind _kind;
    private readonly User _user;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserDataManager _userDataManager;
    private readonly ILogger _logger;

    // Each item's state as this sync left it
    private readonly Dictionary<Guid, WatchState> _written = new();

    public UserDataLibrary(SyncKind kind, User user, ILibraryManager libraryManager, IUserDataManager userDataManager, ILogger logger)
    {
        _kind = kind;
        _user = user;
        _libraryManager = libraryManager;
        _userDataManager = userDataManager;
        _logger = logger;
    }

    /// <summary>
    /// A library item as a title with one copy.
    /// </summary>
    /// <param name="kind">What to read of it.</param>
    /// <param name="item">The item.</param>
    /// <returns>The title.</returns>
    public static SyncTitle ToTitle(SyncKind kind, SnapshotItem item)
    {
        var playedAt = TitleRules.Date(item.LastPlayedDate?.UtcDateTime);
        var watched = kind == SyncKind.Watched;
        return new SyncTitle
        {
            Type = item.Type,
            Ids = item.Ids.ToDictionary(),
            Season = item.Season,
            Episode = item.EpisodeNumber,
            EpisodeIds = item.EpisodeIds?.ToDictionary() ?? new Dictionary<string, string>(),
            Name = item.Title,
            Copies =
            [
                new LibraryCopy
                {
                    // Not the id alone: a file replaced at the same path keeps it
                    Id = string.Create(CultureInfo.InvariantCulture, $"{item.ItemId:N}|{item.DateCreated.UtcTicks / TimeSpan.TicksPerSecond}|{ExternalIds(item)}"),
                    Value = watched ? (item.Played ? playedAt ?? string.Empty : null) : ToRating(item.Rating),

                    // Emby counts and dates a play when it starts. Its own
                    // "mark unplayed" resets both.
                    Partial = watched && item.PlayCount > 0 && playedAt is not null && (!item.Played || item.PlaybackPositionTicks > 0),
                    PlayedAt = playedAt,
                    Group = item.Type == "episode" ? item.ItemId.ToString("N") : null,
                    Item = item,
                },
            ],
        };
    }

    /// <inheritdoc />
    public bool TryChange(SyncTitle title, LibraryCopy copy, string? value, out string? stored)
    {
        stored = null;
        var record = (SnapshotItem)copy.Item!;
        var item = _libraryManager.GetItemById(record.ItemId);
        if (item is null)
        {
            _logger.Debug("MDBList Sync: skipped {0} - no longer in the library", title);
            return false;
        }

        // GetUserData can hand back Emby's cached instance: what's changed
        // on it is put back if the save fails, or the cache would show it
        var data = _userDataManager.GetUserData(_user, item) ?? new UserItemData { Key = item.UserDataKey };
        var (played, playCount, lastPlayed, rating, position) = (data.Played, data.PlayCount, data.LastPlayedDate, data.Rating, data.PlaybackPositionTicks);

        // The decision was made on what the library had then: a change made
        // since is newer, and the next sync decides again. Narrows the window
        // to this read and the save below; doesn't close it.
        var changed = _kind == SyncKind.Ratings
            ? ToRating(rating) != copy.Value
            : new WatchState(played, playCount, TitleRules.Date(lastPlayed?.UtcDateTime)) != _written.GetValueOrDefault(record.ItemId, WatchState.Of(record));
        if (changed)
        {
            _logger.Debug("MDBList Sync: skipped {0} - changed in Emby during this sync", title);
            return false;
        }

        if (_kind == SyncKind.Ratings)
        {
            // Unrated is null: 0 would read back as a rating
            data.Rating = value is null ? null : double.Parse(value, CultureInfo.InvariantCulture);
        }
        else
        {
            data.Played = value is not null;
            data.PlayCount = value is null ? 0 : Math.Max(playCount, 1);

            // Never moved back: an item played partway since the watch keeps
            // that date, and an unwatched one its last
            if (TitleRules.ParseDate(value) is { } watchedAt && !(lastPlayed?.UtcDateTime > watchedAt))
            {
                data.LastPlayedDate = new DateTimeOffset(watchedAt);

                // Finished elsewhere: nothing left to continue here
                data.PlaybackPositionTicks = 0;
            }
        }

        if (!UserDataWriter.TrySave(_userDataManager, _logger, _user, item, data))
        {
            (data.Played, data.PlayCount, data.LastPlayedDate, data.Rating, data.PlaybackPositionTicks) = (played, playCount, lastPlayed, rating, position);
            return false;
        }

        if (_kind == SyncKind.Ratings)
        {
            stored = value;
            return true;
        }

        // As Emby stored it, so the next sync sees nothing new
        data = _userDataManager.GetUserData(_user, item) ?? data;
        var date = TitleRules.Date(data.LastPlayedDate?.UtcDateTime);
        _written[record.ItemId] = new WatchState(data.Played, data.PlayCount, date);
        stored = value is null ? null : date ?? string.Empty;
        return true;
    }

    /// <summary>
    /// Emby stores user data under an external id, and starts over with none
    /// when the item gains an id or its match is corrected: that's not the
    /// user unwatching or un-rating it.
    /// </summary>
    private static string ExternalIds(SnapshotItem item)
    {
        var ids = item.Ids.ToDictionary().Concat(item.EpisodeIds?.ToDictionary() ?? []);
        return string.Join(',', ids.Select(id => $"{id.Key}:{id.Value}").Order(StringComparer.Ordinal));
    }

    private static string? ToRating(double? rating)
    {
        var rounded = (int)Math.Round(rating ?? 0, MidpointRounding.AwayFromZero);
        return rounded > 0 ? rounded.ToString(CultureInfo.InvariantCulture) : null;
    }

    private readonly record struct WatchState(bool Played, int PlayCount, string? LastPlayed)
    {
        public static WatchState Of(SnapshotItem item) => new(item.Played, item.PlayCount, TitleRules.Date(item.LastPlayedDate?.UtcDateTime));
    }
}
