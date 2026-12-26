using System;
using System.Collections.Generic;

namespace Emby.Plugin.MDBList.Sync;

/// <summary>
/// One Emby user's full persisted sync state.
/// </summary>
public class UserSyncState
{
    /// <summary>
    /// Gets or sets which link to an MDBList account this is of, see
    /// <see cref="Configuration.UserSyncConfig.LinkId"/>.
    /// </summary>
    public string LinkId { get; set; } = string.Empty;

    /// <summary>
    /// Gets the watched-status sync state.
    /// </summary>
    public CategoryState Watched { get; } = new();

    /// <summary>
    /// Gets the ratings sync state.
    /// </summary>
    public CategoryState Ratings { get; } = new();

    /// <summary>
    /// Gets the collection sync state.
    /// </summary>
    public CategoryState Collection { get; } = new();

    /// <summary>
    /// Gets the last /sync/last_activities snapshot this user's account was
    /// checked against -- gates the cheap incremental-pull check.
    /// </summary>
    public Dictionary<string, string> LastActivitiesSeen { get; } = new();

    /// <summary>
    /// Gets or sets when the last full sync that may also remove titles from
    /// the collection finished. Null before the first one.
    /// </summary>
    public DateTime? FullSyncAt { get; set; }

    /// <summary>
    /// Gets or sets the structured summary of the most recent sync run (full
    /// or activity-triggered), rendered for display on the config page using
    /// the requesting client's language at display time. Null until the first
    /// run completes.
    /// </summary>
    public RunSummary? LastRun { get; set; }
}
