using System;
using Emby.Plugin.MDBList.Events;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Emby.Plugin.MDBList.Tests;

/// <summary>
/// Exercises <see cref="LiveSyncService.IsPlayedToCompletion"/>, which picks
/// the <c>PlaybackFinished</c> saves whose watch time moves to the finish.
/// </summary>
public class PlayedToCompletionTests
{
    [Fact]
    public void IsPlayedToCompletion_PlayedWithPositionReset_ReturnsTrue()
    {
        Assert.True(LiveSyncService.IsPlayedToCompletion(played: true, positionTicks: 0));
    }

    [Fact]
    public void IsPlayedToCompletion_StoppedPartwayThroughRewatch_ReturnsFalse()
    {
        Assert.False(LiveSyncService.IsPlayedToCompletion(played: true, positionTicks: TimeSpan.FromMinutes(20).Ticks));
    }

    [Fact]
    public void IsPlayedToCompletion_NotPlayed_ReturnsFalse()
    {
        Assert.False(LiveSyncService.IsPlayedToCompletion(played: false, positionTicks: 0));
    }

    [Theory]
    [InlineData(UserDataSaveReason.TogglePlayed, false, true)]
    [InlineData(UserDataSaveReason.PlaybackFinished, true, true)]
    [InlineData(UserDataSaveReason.PlaybackFinished, false, false)] // stopped partway
    [InlineData(UserDataSaveReason.PlaybackStart, false, false)]
    [InlineData(UserDataSaveReason.UpdateUserRating, true, false)]
    public void IsWatchedChange_TellsTheUsersOwnChanges(UserDataSaveReason reason, bool played, bool expected)
    {
        Assert.Equal(expected, LiveSyncService.IsWatchedChange(reason, played, positionTicks: 0));
    }
}
