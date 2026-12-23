using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Emby.Plugin.MDBList.Api;
using Emby.Plugin.MDBList.Api.Models;
using Emby.Plugin.MDBList.Configuration;
using Emby.Plugin.MDBList.Library;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;

namespace Emby.Plugin.MDBList.Sync;

/// <summary>
/// Single-flight coordination plus the periodic full-run and cheap
/// activity-gated pull -- port of jellyfin-plugin-mdblist's
/// SyncOrchestrator.cs.
///
/// Confirmed live in Phase 0 that Emby's own DI container resolves plain,
/// unregistered concrete classes automatically (no IPluginServiceRegistrator
/// equivalent exists or is needed), so this and every other service below
/// it are constructor-injected directly, exactly like the Jellyfin sibling.
/// </summary>
public sealed class SyncOrchestrator : IDisposable
{
    private const string LibraryScanTaskKey = "RefreshLibrary";

    private static readonly string[] WatchedActivityKeys = ["watched_at", "season_watched_at", "episode_watched_at"];
    private static readonly string[] RatingActivityKeys = ["rated_at"];
    private static readonly SyncCategory[] AllCategories = [SyncCategory.Watched, SyncCategory.Ratings, SyncCategory.Collection];

    // How long the scheduled full sync waits for another run to finish.
    private static readonly TimeSpan ScheduledRunLockWait = TimeSpan.FromMinutes(30);

    // Static: Emby gives the scheduled tasks, the API service, the config
    // page and the event handlers their own instances of this class, and an
    // instance gate let a full sync, an activity check and a live push run
    // at once -- colliding on the state file and letting one run push a
    // removal from a snapshot another had already made stale (GitHub issue
    // #7). One gate per process serializes them all. Never disposed.
    private static readonly SemaphoreSlim _gate = new(1, 1);

    private readonly IUserManager _userManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserDataManager _userDataManager;
    private readonly ITaskManager _taskManager;
    private readonly OAuthService _oauthService;
    private readonly MDBListApiClient _apiClient;
    private readonly SyncStateStore _stateStore;
    private readonly WatchedSync _watchedSync;
    private readonly RatingsSync _ratingsSync;
    private readonly CollectionSync _collectionSync;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SyncOrchestrator"/> class.
    /// </summary>
    /// <param name="userManager">Instance of the <see cref="IUserManager"/> interface.</param>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="userDataManager">Instance of the <see cref="IUserDataManager"/> interface.</param>
    /// <param name="taskManager">Instance of the <see cref="ITaskManager"/> interface.</param>
    /// <param name="oauthService">Instance of the <see cref="OAuthService"/>.</param>
    /// <param name="apiClient">Instance of the <see cref="MDBListApiClient"/>.</param>
    /// <param name="stateStore">Instance of the <see cref="SyncStateStore"/>.</param>
    /// <param name="watchedSync">Instance of the <see cref="WatchedSync"/>.</param>
    /// <param name="ratingsSync">Instance of the <see cref="RatingsSync"/>.</param>
    /// <param name="collectionSync">Instance of the <see cref="CollectionSync"/>.</param>
    /// <param name="logManager">Instance of the <see cref="ILogManager"/> interface.</param>
    public SyncOrchestrator(
        IUserManager userManager,
        ILibraryManager libraryManager,
        IUserDataManager userDataManager,
        ITaskManager taskManager,
        OAuthService oauthService,
        MDBListApiClient apiClient,
        SyncStateStore stateStore,
        WatchedSync watchedSync,
        RatingsSync ratingsSync,
        CollectionSync collectionSync,
        ILogManager logManager)
    {
        _userManager = userManager;
        _libraryManager = libraryManager;
        _userDataManager = userDataManager;
        _taskManager = taskManager;
        _oauthService = oauthService;
        _apiClient = apiClient;
        _stateStore = stateStore;
        _watchedSync = watchedSync;
        _ratingsSync = ratingsSync;
        _collectionSync = collectionSync;
        _logger = logManager.GetLogger("MDBList.Sync");
    }

    /// <summary>
    /// Attempts to acquire the sync lock without blocking.
    /// </summary>
    /// <returns>
    /// A disposable that releases the lock when acquired; null if a sync is
    /// already in progress. Dispose the non-null result when done -- it
    /// holds the lock for the caller's whole operation, not just the check.
    /// </returns>
    public IDisposable? TryLock()
    {
        return _gate.Wait(0) ? new Releaser(_gate) : null;
    }

    /// <summary>
    /// Waits for the sync lock -- for a live push that arrives while a sync
    /// holds it, which would otherwise be lost until the next full run.
    /// </summary>
    /// <param name="timeout">How long to wait before giving up.</param>
    /// <returns>
    /// A disposable that releases the lock; null if it wasn't free in time.
    /// </returns>
    public async Task<IDisposable?> WaitLockAsync(TimeSpan timeout)
    {
        return await _gate.WaitAsync(timeout).ConfigureAwait(false) ? new Releaser(_gate) : null;
    }

    /// <summary>
    /// Full run for one linked user: rebuilds the library snapshot
    /// unconditionally and does push-then-pull for every enabled category.
    /// Safe to call from multiple trigger points; overlapping calls (for
    /// this user or any other) are skipped rather than queued.
    /// </summary>
    /// <param name="userId">The linked Emby user to sync.</param>
    /// <param name="allowRemovals">
    /// Gates whether this run may push removals at all -- required, not
    /// defaulted, so every call site has to consciously pick a trust tier.
    /// Only a deliberate periodic timer or manual "Sync now" should pass
    /// true; anything triggered by a library change/scan event should pass
    /// false. See <see cref="SyncPayloadBuilder.DiffAndReconcileAsync"/> and
    /// removal_safety_pattern.md.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>How the run ended.</returns>
    public async Task<SyncRunOutcome> RunAsync(Guid userId, bool allowRemovals, CancellationToken cancellationToken)
    {
        using var handle = TryLock();
        if (handle is null)
        {
            _logger.Debug("MDBList Sync: run already in progress, skipping");
            return SyncRunOutcome.Busy;
        }

        var linked = ResolveLinkedUser(userId);
        if (linked is null)
        {
            return SyncRunOutcome.Skipped;
        }

        return await RunForUserAsync(linked.Value.User, linked.Value.Config, allowRemovals, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Full run for every linked user in turn, one at a time under a single
    /// hold of the sync lock -- the scheduled-task equivalent of calling
    /// <see cref="RunAsync"/> once per user.
    /// </summary>
    /// <param name="allowRemovals">See <see cref="RunAsync"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// Failed if any user's run failed (the others still run), else
    /// Completed if any ran, else Skipped.
    /// </returns>
    public async Task<SyncRunOutcome> RunAllLinkedUsersAsync(bool allowRemovals, CancellationToken cancellationToken)
    {
        // Wait rather than skip: with one gate for every instance, a short
        // activity check or live push holding it would otherwise make the
        // daily reconciliation silently skip a whole day.
        if (!await _gate.WaitAsync(ScheduledRunLockWait, cancellationToken).ConfigureAwait(false))
        {
            _logger.Info("MDBList Sync: another sync is still running after {0} minutes, skipping this run", ScheduledRunLockWait.TotalMinutes);
            return SyncRunOutcome.Busy;
        }

        using var handle = new Releaser(_gate);
        var result = SyncRunOutcome.Skipped;
        foreach (var config in LinkedUserConfigs())
        {
            var user = _userManager.GetUserById(config.EmbyUserId);
            if (user is null)
            {
                continue;
            }

            SyncRunOutcome outcome;
            try
            {
                outcome = await RunForUserAsync(user, config, allowRemovals, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Not an API error (those are handled inside), e.g. the state
                // file can't be written -- still let the other users sync.
                _logger.ErrorException("MDBList Sync: run failed for user {0}", ex, user.Name);
                outcome = SyncRunOutcome.Failed;
            }

            // Ordered Skipped < Completed < Failed: the worst outcome wins.
            if (outcome > result)
            {
                result = outcome;
            }
        }

        return result;
    }

    private async Task<SyncRunOutcome> RunForUserAsync(User user, UserSyncConfig config, bool allowRemovals, CancellationToken cancellationToken)
    {
        var accessToken = await _oauthService.EnsureValidTokenAsync(user.Id, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(accessToken))
        {
            return SyncRunOutcome.Skipped;
        }

        try
        {
            // Snapshot build and server_time fetch live inside this try: a
            // failed query must abort the whole run rather than let
            // diff-based reconciliation treat an incomplete snapshot as "the
            // library is empty" and push bulk removals.
            var snapshot = LibrarySnapshot.Build(_libraryManager, _userDataManager, user);
            foreach (var range in snapshot.SuspectEpisodeRanges)
            {
                _logger.Warn("MDBList Sync: implausible multi-episode range on {0}, syncing it as a single episode -- check the file name", range);
            }

            // Companion guard to the removal circuit-breaker in
            // SyncPayloadBuilder: a successful-but-empty library query isn't
            // an MDBListApiException, so it isn't caught by the catch below
            // -- but a totally empty library next to remembered known-items
            // is never a real user action. Treat it the same as a fetch
            // failure: abort the whole run rather than let any category
            // (including pull(), which the circuit-breaker doesn't cover)
            // read it as authoritative.
            var hasLocalMedia = snapshot.Movies.Count > 0 || snapshot.Episodes.Count > 0;
            if (!hasLocalMedia && await AnyCategoryHasKnownItemsAsync(user.Id, cancellationToken).ConfigureAwait(false))
            {
                _logger.Error(
                    "MDBList Sync: run aborted - library snapshot is empty but remote state is not; "
                        + "treating as an unreliable read rather than a real removal");
                await _stateStore.SetLastRunAsync(user.Id, new RunSummary { SkippedEmptyLibrary = true }, cancellationToken).ConfigureAwait(false);
                return SyncRunOutcome.Skipped;
            }

            // A library scan mid-flight can make a query legitimately,
            // successfully return an incomplete result -- downgrade to
            // read+add-only for this run rather than let a transient
            // mount/scan hiccup be read as a real mass removal.
            var scanRunning = _taskManager.ScheduledTasks.Any(t => t.ScheduledTask.Key == LibraryScanTaskKey && t.State == TaskState.Running);
            var effectiveAllowRemovals = allowRemovals && !scanRunning;
            if (allowRemovals && scanRunning)
            {
                _logger.Info("MDBList Sync: library scan in progress -- this run will not push removals");
            }

            var activities = await _apiClient.FetchLastActivitiesAsync(accessToken, cancellationToken).ConfigureAwait(false);

            var watchedSummary = new CategoryRunSummary { Skipped = true };
            if (config.WatchedEnabled)
            {
                PushResult watchedPush;
                PullResult watchedPull;
                var watchedCursor = await _stateStore.GetSyncedAtAsync(user.Id, SyncCategory.Watched, cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrEmpty(watchedCursor))
                {
                    // First sync: pull first so the push only sends what MDBList
                    // doesn't already have -- see WatchedSync.SeedPullAsync. Keyed
                    // on the cursor alone, not known items: a live push before
                    // the first sync already adds a known item, and skipping the
                    // seed then would push the whole local history. The seed
                    // pull sets the cursor, so it only runs once. The push diffs
                    // LastPlayedDate too, so it needs the snapshot re-read after
                    // the pull wrote to user data.
                    watchedPull = await _watchedSync.SeedPullAsync(user.Id, accessToken, user, snapshot, activities.ServerTime, cancellationToken).ConfigureAwait(false);
                    snapshot = LibrarySnapshot.Build(_libraryManager, _userDataManager, user);
                    watchedPush = await _watchedSync.PushAsync(user.Id, accessToken, snapshot, effectiveAllowRemovals, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    watchedPush = await _watchedSync.PushAsync(user.Id, accessToken, snapshot, effectiveAllowRemovals, cancellationToken).ConfigureAwait(false);
                    watchedPull = await _watchedSync.PullAsync(user.Id, accessToken, user, snapshot, activities.ServerTime, effectiveAllowRemovals, cancellationToken)
                        .ConfigureAwait(false);
                }

                watchedSummary = new CategoryRunSummary
                {
                    PushedAdd = watchedPush.PushedAdd,
                    PushedRemove = watchedPush.PushedRemove,
                    PushSkippedRemove = watchedPush.SkippedRemove,
                    PulledApplied = watchedPull.PulledApplied,
                    PullSkippedRemove = watchedPull.SkippedRemove,
                    Mode = watchedPull.Mode,
                };
            }

            var ratingsSummary = new CategoryRunSummary { Skipped = true };
            if (config.RatingsEnabled)
            {
                var ratingsPush = await _ratingsSync.PushAsync(user.Id, accessToken, snapshot, effectiveAllowRemovals, cancellationToken).ConfigureAwait(false);
                var ratingsPull = await _ratingsSync.PullAsync(user.Id, accessToken, user, snapshot, activities.ServerTime, cancellationToken)
                    .ConfigureAwait(false);
                ratingsSummary = new CategoryRunSummary
                {
                    PushedAdd = ratingsPush.PushedAdd,
                    PushedRemove = ratingsPush.PushedRemove,
                    PushSkippedRemove = ratingsPush.SkippedRemove,
                    PulledApplied = ratingsPull.PulledApplied,
                    Mode = ratingsPull.Mode,
                };
            }

            var collectionSummary = new CategoryRunSummary { Skipped = true };
            if (config.CollectionEnabled)
            {
                var collectionPush = await _collectionSync.PushAsync(user.Id, accessToken, snapshot, effectiveAllowRemovals, config.CollectionMediaInfoEnabled, cancellationToken).ConfigureAwait(false);
                collectionSummary = new CategoryRunSummary
                {
                    PushedAdd = collectionPush.PushedAdd,
                    PushedRemove = collectionPush.PushedRemove,
                    PushSkippedRemove = collectionPush.SkippedRemove,
                };
            }

            var summary = new RunSummary
            {
                Watched = watchedSummary,
                Ratings = ratingsSummary,
                Collection = collectionSummary,
            };
            _logger.Info("MDBList Sync: run complete - {0}", RunSummaryText.Format(summary, CultureInfo.InvariantCulture));
            await _stateStore.SetLastRunAsync(user.Id, summary, cancellationToken).ConfigureAwait(false);

            return SyncRunOutcome.Completed;
        }
        catch (MDBListApiException ex)
        {
            _logger.ErrorException("MDBList Sync: run failed", ex);
            await _stateStore.SetLastRunAsync(user.Id, new RunSummary { FailedMessage = ex.Message }, cancellationToken).ConfigureAwait(false);
            return SyncRunOutcome.Failed;
        }
    }

    /// <summary>
    /// True if any of the three sync categories carries a known-items
    /// baseline for this user -- used by the empty-snapshot abort guard.
    /// </summary>
    private async Task<bool> AnyCategoryHasKnownItemsAsync(Guid userId, CancellationToken cancellationToken)
    {
        foreach (var category in AllCategories)
        {
            var known = await _stateStore.GetKnownItemsAsync(userId, category, cancellationToken).ConfigureAwait(false);
            if (known.Count > 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Cheap poll for one linked user: checks /sync/last_activities (a
    /// single lightweight GET) and only pays for a library snapshot
    /// rebuild + pull when a relevant bucket actually advanced since the
    /// last check.
    /// </summary>
    /// <param name="userId">The linked Emby user to check.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if a pull actually ran.</returns>
    public async Task<bool> CheckActivityAsync(Guid userId, CancellationToken cancellationToken)
    {
        using var handle = TryLock();
        if (handle is null)
        {
            _logger.Debug("MDBList Sync: activity check skipped, a run is already in progress");
            return false;
        }

        var linked = ResolveLinkedUser(userId);
        if (linked is null)
        {
            return false;
        }

        return await CheckActivityForUserAsync(linked.Value.User, linked.Value.Config, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Cheap poll for every linked user in turn, one at a time under a
    /// single hold of the sync lock -- the scheduled-task equivalent of
    /// calling <see cref="CheckActivityAsync"/> once per user.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if at least one user's pull actually ran.</returns>
    public async Task<bool> CheckAllActivityAsync(CancellationToken cancellationToken)
    {
        using var handle = TryLock();
        if (handle is null)
        {
            _logger.Debug("MDBList Sync: activity check skipped, a run is already in progress");
            return false;
        }

        var anyRan = false;
        foreach (var config in LinkedUserConfigs())
        {
            var user = _userManager.GetUserById(config.EmbyUserId);
            if (user is null)
            {
                continue;
            }

            try
            {
                anyRan |= await CheckActivityForUserAsync(user, config, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // E.g. the state file can't be read -- still check the other users
                _logger.ErrorException("MDBList Sync: activity check failed for user {0}", ex, user.Name);
            }
        }

        return anyRan;
    }

    private async Task<bool> CheckActivityForUserAsync(User user, UserSyncConfig config, CancellationToken cancellationToken)
    {
        var accessToken = await _oauthService.EnsureValidTokenAsync(user.Id, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(accessToken))
        {
            return false;
        }

        LastActivities activities;
        try
        {
            activities = await _apiClient.FetchLastActivitiesAsync(accessToken, cancellationToken).ConfigureAwait(false);
        }
        catch (MDBListApiException ex)
        {
            _logger.Debug("MDBList Sync: activity check failed: {0}", ex.Message);
            return false;
        }

        var seen = await _stateStore.GetLastActivitiesSeenAsync(user.Id, cancellationToken).ConfigureAwait(false);
        var current = ToDictionary(activities);

        // journal_at covers removals (it doesn't say which category) --
        // confirmed against api.mdblist's removal endpoints, which only
        // clear per-item state and separately bump journal_at. Without
        // checking it too, an unwatch/unrate never trips this gate.
        var journalAdvanced = AnyBucketAdvanced(seen, current, "journal_at");
        var watchedChanged = config.WatchedEnabled && (journalAdvanced || AnyBucketAdvanced(seen, current, WatchedActivityKeys));
        var ratingsChanged = config.RatingsEnabled && (journalAdvanced || AnyBucketAdvanced(seen, current, RatingActivityKeys));

        if (!watchedChanged && !ratingsChanged)
        {
            // Advance the watermark only when there's nothing to follow up
            // on. If a pull below fails, the watermark must stay put so
            // this gets retried on the next check instead of silently
            // marked "seen" -- see the matching comment further down.
            await _stateStore.SetLastActivitiesSeenAsync(user.Id, current, cancellationToken).ConfigureAwait(false);
            _logger.Debug("MDBList Sync: activity check found nothing new");
            return false;
        }

        var snapshot = LibrarySnapshot.Build(_libraryManager, _userDataManager, user);
        var summary = new RunSummary { IsActivityCheck = true };

        try
        {
            if (watchedChanged)
            {
                // trusted: false -- this is the frequent activity poll, not
                // the deliberate reconciliation backstop -- per
                // removal_safety_pattern.md's Trusted Runs section it must
                // never remove, only apply adds/updates.
                var watchedPull = await _watchedSync.PullAsync(user.Id, accessToken, user, snapshot, activities.ServerTime, trusted: false, cancellationToken)
                    .ConfigureAwait(false);
                summary.Watched = new CategoryRunSummary
                {
                    PulledApplied = watchedPull.PulledApplied,
                    PullSkippedRemove = watchedPull.SkippedRemove,
                    Mode = watchedPull.Mode,
                };
            }

            if (ratingsChanged)
            {
                var ratingsPull = await _ratingsSync.PullAsync(user.Id, accessToken, user, snapshot, activities.ServerTime, cancellationToken)
                    .ConfigureAwait(false);
                summary.Ratings = new CategoryRunSummary
                {
                    PulledApplied = ratingsPull.PulledApplied,
                    PullSkippedRemove = ratingsPull.SkippedRemove,
                    Mode = ratingsPull.Mode,
                };
            }
        }
        catch (MDBListApiException ex)
        {
            _logger.ErrorException("MDBList Sync: activity-triggered pull failed", ex);
            return false;
        }

        _logger.Info("MDBList Sync: {0}", RunSummaryText.Format(summary, CultureInfo.InvariantCulture));
        await _stateStore.SetLastRunAsync(user.Id, summary, cancellationToken).ConfigureAwait(false);

        // Only reached on success, so a failed pull above leaves the
        // watermark where it was.
        await _stateStore.SetLastActivitiesSeenAsync(user.Id, current, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // Nothing to release: the gate is static and shared by every instance.
    }

    private (User User, UserSyncConfig Config)? ResolveLinkedUser(Guid userId)
    {
        var linkedUserConfig = Plugin.Instance?.Configuration.Users.FirstOrDefault(u => u.EmbyUserId == userId);
        if (linkedUserConfig is null)
        {
            return null;
        }

        var user = _userManager.GetUserById(linkedUserConfig.EmbyUserId);
        return user is null ? null : (user, linkedUserConfig);
    }

    /// <summary>
    /// Snapshots the currently-linked users, so a slow per-user run can't
    /// be affected by a config save that adds/removes an entry mid-loop.
    /// </summary>
    private static List<UserSyncConfig> LinkedUserConfigs()
    {
        return Plugin.Instance?.Configuration.Users.ToList() ?? [];
    }

    private static bool AnyBucketAdvanced(Dictionary<string, string> seen, Dictionary<string, string> current, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (current.TryGetValue(key, out var currentValue)
                && !string.IsNullOrEmpty(currentValue)
                && (!seen.TryGetValue(key, out var seenValue) || seenValue != currentValue))
            {
                return true;
            }
        }

        return false;
    }

    private static Dictionary<string, string> ToDictionary(LastActivities activities)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        AddIfPresent(dict, "watchlisted_at", activities.WatchlistedAt);
        AddIfPresent(dict, "watched_at", activities.WatchedAt);
        AddIfPresent(dict, "season_watched_at", activities.SeasonWatchedAt);
        AddIfPresent(dict, "episode_watched_at", activities.EpisodeWatchedAt);
        AddIfPresent(dict, "rated_at", activities.RatedAt);
        AddIfPresent(dict, "journal_at", activities.JournalAt);
        AddIfPresent(dict, "collected_at", activities.CollectedAt);
        AddIfPresent(dict, "dropped_at", activities.DroppedAt);
        AddIfPresent(dict, "server_time", activities.ServerTime);
        return dict;
    }

    private static void AddIfPresent(Dictionary<string, string> dict, string key, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            dict[key] = value;
        }
    }

    private sealed class Releaser : IDisposable
    {
        private readonly SemaphoreSlim _semaphore;

        public Releaser(SemaphoreSlim semaphore)
        {
            _semaphore = semaphore;
        }

        public void Dispose()
        {
            _semaphore.Release();
        }
    }
}
