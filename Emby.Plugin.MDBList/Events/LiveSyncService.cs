using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Emby.Plugin.MDBList.Api;
using Emby.Plugin.MDBList.Library;
using Emby.Plugin.MDBList.Sync;
using MdbListSync;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;

namespace Emby.Plugin.MDBList.Events;

/// <summary>
/// Sends what a user marks, unmarks, watches or rates in Emby right away.
/// It's queued first: should sending fail, the next sync does it.
///
/// Unlike Jellyfin, Emby saves every rating with the reason
/// <c>UpdateUserRating</c>, its thumbs button's and other apps' alike: they
/// are told apart by the rating only.
/// </summary>
public class LiveSyncService
{
    // Longer than any sync should take -- a push still waiting after this is
    // left to the next full run
    private static readonly TimeSpan LockWaitTimeout = TimeSpan.FromMinutes(30);

    private readonly IUserDataManager _userDataManager;
    private readonly OAuthService _oauthService;
    private readonly LiveQueue _edits = new();
    private readonly TwoWaySync _twoWaySync;
    private readonly SyncOrchestrator _orchestrator;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="LiveSyncService"/> class.
    /// </summary>
    /// <param name="userDataManager">Instance of the <see cref="IUserDataManager"/> interface.</param>
    /// <param name="oauthService">Instance of the <see cref="OAuthService"/>.</param>
    /// <param name="twoWaySync">Instance of the <see cref="TwoWaySync"/>.</param>
    /// <param name="orchestrator">Instance of the <see cref="SyncOrchestrator"/>.</param>
    /// <param name="logManager">Instance of the <see cref="ILogManager"/> interface.</param>
    public LiveSyncService(IUserDataManager userDataManager, OAuthService oauthService, TwoWaySync twoWaySync, SyncOrchestrator orchestrator, ILogManager logManager)
    {
        _userDataManager = userDataManager;
        _oauthService = oauthService;
        _twoWaySync = twoWaySync;
        _orchestrator = orchestrator;
        _logger = logManager.GetLogger("MDBList.LiveSync");
    }

    /// <summary>
    /// Entry point from <see cref="MDBListEntryPoint"/>. Filters down to
    /// relevant events synchronously, then hands off to a background task --
    /// the save event fires synchronously on the caller's own thread, so
    /// awaiting an HTTP push here would block it.
    /// </summary>
    /// <param name="e">The event args.</param>
    public void HandleUserDataSaved(UserDataSaveEventArgs e)
    {
        if (e.SaveReason == UserDataSaveReason.Import)
        {
            // Our own write of a change on MDBList
            return;
        }

        if (e.Item is not (Movie or Episode))
        {
            return;
        }

        var linkedUserConfig = Plugin.Instance?.Configuration.Users.FirstOrDefault(u => u.EmbyUserId == e.User.Id);
        if (linkedUserConfig is null)
        {
            return;
        }

        // Taken now, not in the background task, which may run later
        var savedAt = DateTimeOffset.UtcNow;
        if (linkedUserConfig.WatchedEnabled && IsWatchedChange(e.SaveReason, e.UserData.Played, e.UserData.PlaybackPositionTicks))
        {
            var finished = e.SaveReason == UserDataSaveReason.PlaybackFinished;
            _ = HandleAsync(SyncKind.Watched, e.User, e.Item, e.UserData, savedAt, finished: finished);
        }

        // The thumbs button always writes exactly 10 or 1, whatever the user
        // means by it: sent as a real rating, that would overwrite (or invent)
        // one. Any other rating isn't a thumb, nor is clearing one.
        if (linkedUserConfig.RatingsEnabled && e.SaveReason == UserDataSaveReason.UpdateUserRating)
        {
            _ = HandleAsync(SyncKind.Ratings, e.User, e.Item, e.UserData, savedAt, linkedUserConfig.IgnoreThumbRatings);
        }
    }

    /// <summary>
    /// Whether the user marked the item watched or unwatched with this save, or
    /// played it to the end.
    /// </summary>
    /// <param name="reason">Why the user data was saved.</param>
    /// <param name="played">The item's saved played flag.</param>
    /// <param name="positionTicks">The item's saved resume position.</param>
    /// <returns>True for a watch or an unwatch.</returns>
    internal static bool IsWatchedChange(UserDataSaveReason reason, bool played, long positionTicks)
    {
        return reason == UserDataSaveReason.TogglePlayed
            || (reason == UserDataSaveReason.PlaybackFinished && IsPlayedToCompletion(played, positionTicks));
    }

    /// <summary>
    /// Whether a <c>PlaybackFinished</c> save is a play to completion:
    /// Emby resets the resume position to 0 and marks the item played then,
    /// while a stop partway through keeps the position.
    /// </summary>
    /// <param name="played">The item's saved played flag.</param>
    /// <param name="positionTicks">The item's saved resume position.</param>
    /// <returns>True when the playback ran to completion.</returns>
    internal static bool IsPlayedToCompletion(bool played, long positionTicks)
    {
        return played && positionTicks == 0;
    }

    private async Task HandleAsync(SyncKind kind, User user, BaseItem item, UserItemData userData, DateTimeOffset savedAt, bool ignoreThumbs = false, bool finished = false)
    {
        try
        {
            // The host may reuse its user data object on the next save.
            var snapshot = LibrarySnapshot.Records(item, userData);
            var queued = await _edits.EnqueueAsync(user.Id, () =>
            {
                var records = finished
                    ? LibrarySnapshot.Records(item, StampFinishedAt(user, item, userData, savedAt))
                    : snapshot;
                return _twoWaySync.QueueAsync(kind, user.Id, records, true, savedAt.UtcDateTime, ignoreThumbs);
            }).ConfigureAwait(false);
            if (queued.Count == 0)
            {
                return;
            }

            // Not while a sync runs: that may be sending it already
            using var handle = await _orchestrator.WaitLockAsync(LockWaitTimeout).ConfigureAwait(false);
            if (handle is null)
            {
                return;
            }

            var accessToken = await _oauthService.EnsureValidTokenAsync(user.Id, CancellationToken.None).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(accessToken))
            {
                await _twoWaySync.SendAsync(kind, user.Id, accessToken, queued, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (MDBListApiException ex)
        {
            _logger.Debug("MDBList live push for {0} failed, the next sync sends it: {1}", item.Name, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The sync state couldn't be read or saved
            _logger.Warn("MDBList live push for {0} failed: {1}", item.Name, ex.Message);
        }
        catch (ObjectDisposedException)
        {
            // Emby is shutting down
        }
    }

    /// <summary>
    /// Emby sets <c>LastPlayedDate</c> when playback starts and leaves it
    /// there when it finishes, so the watch would land on MDBList at the
    /// start time. It's moved to when the playback finished, in Emby too:
    /// the full sync pushes <c>LastPlayedDate</c>, and a push of the start
    /// time after this one would read as a second, earlier play.
    /// </summary>
    /// <param name="user">The Emby user.</param>
    /// <param name="item">The item that finished playing.</param>
    /// <param name="userData">The item's user data as saved.</param>
    /// <param name="finishedAt">When the playback finished.</param>
    /// <returns>The item's user data with the finish time, as Emby stored it.</returns>
    private UserItemData StampFinishedAt(User user, BaseItem item, UserItemData userData, DateTimeOffset finishedAt)
    {
        // The current data, which can be Emby's cached instance -- and the
        // same object as userData
        var data = _userDataManager.GetUserData(user, item) ?? userData;

        // Whole seconds, MDBList's precision, so the stored value and the
        // pushed one compare equal on the next full sync
        finishedAt = DateTimeOffset.FromUnixTimeSeconds(finishedAt.ToUnixTimeSeconds());
        if (!IsPlayedToCompletion(data.Played, data.PlaybackPositionTicks))
        {
            // Started again already: it was watched all the same
            return new UserItemData { Key = item.UserDataKey, Played = true, PlayCount = 1, LastPlayedDate = finishedAt };
        }

        var startedAt = data.LastPlayedDate;
        data.LastPlayedDate = finishedAt;

        // Saved as Import, which this service ignores above, so it doesn't
        // come back here as another push. If Emby can't save it (logged), the
        // start time is put back and pushed, as before.
        if (!UserDataWriter.TrySave(_userDataManager, _logger, user, item, data))
        {
            data.LastPlayedDate = startedAt;
            return data;
        }

        return _userDataManager.GetUserData(user, item) ?? data;
    }
}
