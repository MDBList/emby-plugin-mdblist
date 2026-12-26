using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Emby.Plugin.MDBList.Api;
using Emby.Plugin.MDBList.Configuration;
using Emby.Plugin.MDBList.Sync;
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
/// The activity check does the full sync once a day, going by when the last one
/// finished. Everything the user could sync is off, so only that is seen.
/// </summary>
[Collection("Plugin")]
public sealed class DailySyncTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mdblist-daily-" + Guid.NewGuid().ToString("N"));
    private readonly User _user = new() { Id = Guid.NewGuid() };
    private readonly SyncStateStore _store;
    private readonly OAuthService _oauth;
    private readonly SyncOrchestrator _orchestrator;
    private HttpStatusCode _status = HttpStatusCode.OK;
    private bool _scanning;

    public DailySyncTests()
    {
        Directory.CreateDirectory(_directory);
        var paths = DispatchProxy.Create<IApplicationPaths, LoginRenewalTests.PathsStub>();
        ((LoginRenewalTests.PathsStub)(object)paths).Directory = _directory;
        var movie = new Movie { Id = Guid.NewGuid(), Name = "A", ProviderIds = new() { ["Tmdb"] = "603" } };
        var users = CallbackProxy<IUserManager>.Create((_, _) => _user);
        var library = CallbackProxy<ILibraryManager>.Create((_, args) =>
            ((InternalItemsQuery)args![0]!).IncludeItemTypes[0] == "Movie" ? new BaseItem[] { movie } : []);
        var userData = CallbackProxy<IUserDataManager>.Create((_, _) => null);
        var scan = CallbackProxy<IScheduledTaskWorker>.Create((method, _) => method.Name == "get_State"
            ? _scanning ? TaskState.Running : TaskState.Idle
            : CallbackProxy<IScheduledTask>.Create((_, _) => "RefreshLibrary"));
        var tasks = CallbackProxy<ITaskManager>.Create((_, _) => new[] { scan });

        var http = CallbackProxy<IHttpClient>.Create((_, _) => Task.FromResult(new HttpResponseInfo
        {
            StatusCode = _status, Content = new MemoryStream(Encoding.UTF8.GetBytes("""{"server_time":"2026-12-01T00:00:00Z"}""")),
        }));
        var logs = DispatchProxy.Create<ILogManager, TwoWaySyncTests.LogStub>();
        var client = new MDBListApiClient(http);
        _store = SyncStateStore.ForFile(Path.Combine(_directory, "sync_state.json"));
        _oauth = new OAuthService(http, client, _store, logs);
        _orchestrator = new SyncOrchestrator(users, library, userData, tasks, _oauth, client, _store, new TwoWaySync(_store, client, library, userData, logs), null!, null!, logs);

        var plugin = new Plugin(paths, DispatchProxy.Create<IXmlSerializer, LoginRenewalTests.SerializerStub>(), null!, _oauth, null!, _store, logs);
        plugin.SetAttributes(typeof(Plugin).Assembly.Location, _directory, new Version(1, 0));
        plugin.SetStartupInfo(path => Directory.CreateDirectory(path));
        Plugin.Instance!.Configuration.Users.Add(new UserSyncConfig
        {
            EmbyUserId = _user.Id, AccessToken = "a", WatchedEnabled = false, RatingsEnabled = false, CollectionEnabled = false,
        });
    }

    public void Dispose()
    {
        _orchestrator.Dispose();
        _oauth.Dispose();
        _store.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task TheCheck_DoesTheFullSync_OnceADay()
    {
        Assert.True(await CheckAsync());
        Assert.False(await CheckAsync());

        await _store.SetFullSyncAtAsync(_user.Id, DateTime.UtcNow.AddHours(-23), CancellationToken.None);
        Assert.False(await CheckAsync());
        await _store.SetFullSyncAtAsync(_user.Id, DateTime.UtcNow.AddHours(-25), CancellationToken.None);
        Assert.True(await CheckAsync());
    }

    [Fact]
    public async Task ALibraryChange_DoesNotCountAsTheDailySync()
    {
        Assert.Equal(SyncRunOutcome.Completed, await _orchestrator.RunAsync(_user.Id, allowRemovals: false, TimeSpan.Zero, CancellationToken.None));
        Assert.True(await CheckAsync());
    }

    [Fact]
    public async Task OneThatCannotRun_IsDoneByTheNextCheck()
    {
        using (_orchestrator.TryLock())
        {
            Assert.False(await CheckAsync());
        }

        _status = HttpStatusCode.InternalServerError;
        Assert.False(await CheckAsync());
        (_status, _scanning) = (HttpStatusCode.OK, true);
        Assert.False(await CheckAsync());
        _scanning = false;
        Assert.True(await CheckAsync());
    }

    [Fact]
    public async Task TheScheduledTask_WaitsForAnotherSync()
    {
        var other = _orchestrator.TryLock();
        var run = _orchestrator.RunAllLinkedUsersAsync(allowRemovals: true, CancellationToken.None);
        Assert.Equal(SyncRunOutcome.Busy, await _orchestrator.RunAsync(_user.Id, allowRemovals: true, TimeSpan.Zero, CancellationToken.None));
        Assert.False(run.IsCompleted);

        other!.Dispose();
        Assert.Equal(SyncRunOutcome.Completed, await run.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    private Task<bool> CheckAsync() => _orchestrator.CheckAllActivityAsync(CancellationToken.None);

    internal class CallbackProxy<T> : DispatchProxy
        where T : class
    {
        private Func<MethodInfo, object?[]?, object?>? _handler;

        public static T Create(Func<MethodInfo, object?[]?, object?> handler)
        {
            object proxy = Create<T, CallbackProxy<T>>();
            ((CallbackProxy<T>)proxy)._handler = handler;
            return (T)proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => _handler!(targetMethod!, args);
    }
}
