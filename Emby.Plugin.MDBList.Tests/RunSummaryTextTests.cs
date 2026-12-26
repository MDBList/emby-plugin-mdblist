using System.Globalization;
using Emby.Plugin.MDBList.Sync;
using Xunit;

namespace Emby.Plugin.MDBList.Tests;

public class RunSummaryTextTests
{
    [Theory]
    [InlineData("en", false, "watched push +1/-2 pull 3 (full), ratings skipped, collection push +4/-0 (5 skipped), resume points 6")]
    [InlineData("en", true, "activity check: watched push +1/-2 pull 3 (full), ratings skipped, collection push +4/-0 (5 skipped), resume points 6")]
    [InlineData("zh-CN", false, "观看 推送 +1/-2 拉取 3（全量），评分同步已跳过，合集 推送 +4/-0（跳过 5 项），续播位置 6")]
    public void Format_ShowsWhatWasSyncedBothWays(string culture, bool activityCheck, string expected)
    {
        var summary = new RunSummary
        {
            IsActivityCheck = activityCheck,
            Watched = new CategoryRunSummary { PushedAdd = 1, PushedRemove = 2, PulledApplied = 3, Mode = "full" },
            Ratings = new CategoryRunSummary { Skipped = true },
            Collection = new CategoryRunSummary { PushedAdd = 4, PushedRemove = 0, PushSkippedRemove = 5 },
            ResumePoints = new CategoryRunSummary { PulledApplied = 6 },
        };

        Assert.Equal(expected, RunSummaryText.Format(summary, CultureInfo.GetCultureInfo(culture)));
    }
}
