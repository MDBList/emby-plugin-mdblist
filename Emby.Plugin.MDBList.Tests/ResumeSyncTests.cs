using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Emby.Plugin.MDBList.Api;
using Emby.Plugin.MDBList.Api.Models;
using Emby.Plugin.MDBList.Configuration;
using Emby.Plugin.MDBList.Library;
using Emby.Plugin.MDBList.Sync;
using MdbListSync;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;
using Xunit;

namespace Emby.Plugin.MDBList.Tests;

/// <summary>
/// Resume points pulled from MDBList: which positions are set, and when it's
/// asked for them.
/// </summary>
[Collection("Plugin")]
public sealed class ResumeSyncTests : IDisposable
{
    private const string MovieRow = """{"type":"movie","progress":"40.00","paused_at":"2026-12-10T12:00:00Z","movie":{"ids":{"tmdb":603}},"episode":null,"show":null}""";
    private const string EpisodeRow = """{"type":"episode","progress":40,"paused_at":"2026-12-10T12:00:00.123456Z","movie":null,"episode":{"season":1,"number":2,"ids":{"tmdb":null,"tvdb":7}},"show":{"ids":{"tmdb":1399}}}""";
    private static readonly DateTime PausedAt = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly long RunTime = TimeSpan.FromMinutes(100).Ticks;

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mdblist-resume-" + Guid.NewGuid().ToString("N"));
    private readonly User _user = new() { Id = Guid.NewGuid() };
    private readonly Movie _item = new() { Id = Guid.NewGuid(), Name = "A", ProviderIds = new() { ["Tmdb"] = "603" }, RunTimeTicks = RunTime };
    private readonly UserItemData _data = new() { Key = "a" };
    private readonly UserSyncConfig _config;
    private readonly ILibraryManager _library;
    private readonly IUserDataManager _userData;
    private readonly ILogManager _logs = DispatchProxy.Create<ILogManager, TwoWaySyncTests.LogStub>();
    private readonly SyncStateStore _store;
    private readonly OAuthService _oauth;
    private readonly ResumeSync _resume;
    private readonly SyncOrchestrator _orchestrator;
    private Exception? _saveFailure;
    private int _saved;
    private int _asked;
    private string _playback = "[]";
    private string _pausedAt = "2026-12-10T12:00:00Z";

    public ResumeSyncTests()
    {
        MDBListApiClient.ForgetLimits();
        Directory.CreateDirectory(_directory);
        var paths = DispatchProxy.Create<IApplicationPaths, LoginRenewalTests.PathsStub>();
        ((LoginRenewalTests.PathsStub)(object)paths).Directory = _directory;
        var users = DailySyncTests.CallbackProxy<IUserManager>.Create((_, _) => _user);
        _library = DailySyncTests.CallbackProxy<ILibraryManager>.Create((method, args) => method.Name != "GetItemList" ? _item
            : ((InternalItemsQuery)args![0]!).IncludeItemTypes[0] == "Movie" ? new BaseItem[] { _item } : []);
        _userData = DailySyncTests.CallbackProxy<IUserDataManager>.Create((method, _) => method.Name == "GetUserData" ? _data : Save());
        var tasks = DailySyncTests.CallbackProxy<ITaskManager>.Create((_, _) => Array.Empty<IScheduledTaskWorker>());
        var http = DailySyncTests.CallbackProxy<IHttpClient>.Create((_, args) =>
        {
            var playback = ((HttpRequestOptions)args![0]!).Url.Contains("/sync/playback", StringComparison.Ordinal);
            _asked += playback ? 1 : 0;
            var body = playback ? _playback : $$"""{"server_time":"2026-12-12T00:00:00Z","paused_at":"{{_pausedAt}}"}""";
            return Task.FromResult(new HttpResponseInfo { StatusCode = HttpStatusCode.OK, Content = new MemoryStream(Encoding.UTF8.GetBytes(body)) });
        });

        var client = new MDBListApiClient(http);
        _store = SyncStateStore.ForFile(Path.Combine(_directory, "sync_state.json"));
        _oauth = new OAuthService(http, client, _store, _logs);
        _resume = new ResumeSync(client, _library, _userData, _logs);
        _orchestrator = new SyncOrchestrator(
            users, _library, _userData, tasks, _oauth, client, _store, new TwoWaySync(_store, client, _library, _userData, _logs), null!, _resume, _logs);

        var plugin = new Plugin(paths, DispatchProxy.Create<IXmlSerializer, LoginRenewalTests.SerializerStub>(), null!, _oauth, null!, _store, _logs);
        plugin.SetAttributes(typeof(Plugin).Assembly.Location, _directory, new Version(1, 0));
        plugin.SetStartupInfo(path => Directory.CreateDirectory(path));
        _config = new UserSyncConfig { EmbyUserId = _user.Id, AccessToken = "a", WatchedEnabled = false, RatingsEnabled = false, CollectionEnabled = false };
        Plugin.Instance!.Configuration.Users.Add(_config);
    }

    private object? Save()
    {
        _saved++;
        return _saveFailure is null ? null : throw _saveFailure;
    }

    public void Dispose()
    {
        _orchestrator.Dispose();
        _oauth.Dispose();
        _store.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task APause_SetsOnlyThePositionAndDate()
    {
        (_data.LastPlayedDate, _data.PlayCount, _data.Rating) = (PausedAt.AddHours(-1), 2, 8);

        Assert.Equal(1, await PullAsync(MovieRow, MovieRecord()));

        Assert.Equal(1, _saved);
        Assert.Equal(RunTime * 4 / 10, _data.PlaybackPositionTicks);
        Assert.Equal((false, 2, 8d, (DateTimeOffset?)PausedAt), (_data.Played, _data.PlayCount, _data.Rating, _data.LastPlayedDate));
    }

    [Theory]
    [InlineData("watched here")]
    [InlineData("played here since")]
    [InlineData("this server's own pause")]
    [InlineData("a short video")]
    [InlineData("unknown length")]
    [InlineData("only sampled")]
    [InlineData("no pause time")]
    [InlineData("another title")]
    public async Task APause_IsLeftAlone_When(string reason)
    {
        var (json, position) = (MovieRow, 0L);
        switch (reason)
        {
            case "watched here": _data.Played = true; break;
            case "played here since": _data.LastPlayedDate = PausedAt.AddMinutes(1); break;
            case "this server's own pause": position = _data.PlaybackPositionTicks = RunTime * 405 / 1000; break;
            case "a short video": _item.RunTimeTicks = TimeSpan.FromMinutes(4).Ticks; break;
            case "unknown length": _item.RunTimeTicks = null; break;
            case "only sampled": json = MovieRow.Replace("40.00", "4.90"); break;
            case "no pause time": json = MovieRow.Replace("\"2026-12-10T12:00:00Z\"", "null"); break;
            case "another title": json = MovieRow.Replace("603", "604"); break;
        }

        Assert.Equal(0, await PullAsync(json, MovieRecord()));
        Assert.Equal(0, _saved);
        Assert.Equal(position, _data.PlaybackPositionTicks);
    }

    [Fact]
    public async Task AnEpisode_IsFoundByItsShowAndNumbers()
    {
        Assert.Equal(1, await PullAsync(EpisodeRow, EpisodeRecord(2)));
        Assert.Equal(0, await PullAsync(EpisodeRow, EpisodeRecord(3)));
    }

    [Fact]
    public async Task AFileWithSeveralEpisodes_IsLeftAlone()
    {
        Assert.Equal(0, await PullAsync(EpisodeRow, EpisodeRecord(1), EpisodeRecord(2)));
    }

    [Fact]
    public async Task AnItemThatCannotBeSaved_KeepsItsPosition()
    {
        _saveFailure = new InvalidOperationException("duplicate key");
        Assert.Equal(0, await PullAsync(MovieRow, MovieRecord()));
        Assert.Equal(0, _data.PlaybackPositionTicks);
        Assert.Null(_data.LastPlayedDate);
    }

    [Fact]
    public async Task TheCheck_AsksOnlyWhenOnAndSomethingChanged()
    {
        await _store.SetFullSyncAtAsync(_user.Id, DateTime.UtcNow, CancellationToken.None);
        _playback = $"[{MovieRow}]";
        Assert.False(await CheckAsync());
        Assert.Equal(0, _asked);

        // Just turned on: also what was paused before
        _config.ResumePointsEnabled = true;
        Assert.True(await CheckAsync());
        Assert.Equal((1, RunTime * 4 / 10), (_asked, _data.PlaybackPositionTicks));

        Assert.False(await CheckAsync());
        _pausedAt = "2026-12-11T00:00:00Z";
        Assert.True(await CheckAsync());
        Assert.False(await CheckAsync());
        Assert.Equal(2, _asked);
    }

    [Theory]
    [InlineData("oops")]
    [InlineData("null")]
    [InlineData("{}")]
    public async Task WhenMdblistFails_TheSyncCompletes_AndTheNextCheckTriesAgain(string answer)
    {
        (_config.ResumePointsEnabled, _playback) = (true, answer);
        Assert.Equal(SyncRunOutcome.Completed, await _orchestrator.RunAsync(_user.Id, allowRemovals: true, TimeSpan.Zero, CancellationToken.None));
        await CheckAsync();
        _playback = $"[{MovieRow}]";
        await CheckAsync();
        Assert.Equal((3, RunTime * 4 / 10), (_asked, _data.PlaybackPositionTicks));
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(1, 1000)]
    public void AWatchFromMdblist_ClearsThePositionUnlessPlayedHereSince(int playedHoursAfterTheWatch, long expected)
    {
        (_data.PlayCount, _data.PlaybackPositionTicks, _data.LastPlayedDate) = (1, 1000, PausedAt.AddHours(playedHoursAfterTheWatch));
        var record = new SnapshotItem { Type = "movie", ItemId = _item.Id, Ids = new MediaIds { Tmdb = 603 }, PlayCount = 1, LastPlayedDate = _data.LastPlayedDate };
        var title = UserDataLibrary.ToTitle(SyncKind.Watched, record);

        Assert.True(new UserDataLibrary(SyncKind.Watched, _user, _library, _userData, _logs.GetLogger("a")).TryChange(title, title.Copies[0], TitleRules.Date(PausedAt), out _));

        Assert.Equal((true, expected), (_data.Played, _data.PlaybackPositionTicks));
    }

    private async Task<int?> PullAsync(string json, params SnapshotItem[] records)
    {
        _playback = $"[{json}]";
        var snapshot = new LibrarySnapshot();
        records.ToList().ForEach(snapshot.Add);
        return await _resume.PullAsync(_user, "a", snapshot, CancellationToken.None);
    }

    private Task<bool> CheckAsync() => _orchestrator.CheckAllActivityAsync(CancellationToken.None);

    private SnapshotItem MovieRecord() => new() { Type = "movie", ItemId = _item.Id, Ids = new MediaIds { Tmdb = 603 } };

    private SnapshotItem EpisodeRecord(int number) => new() { Type = "episode", ItemId = _item.Id, Ids = new MediaIds { Tmdb = 1399 }, Season = 1, EpisodeNumber = number };
}
