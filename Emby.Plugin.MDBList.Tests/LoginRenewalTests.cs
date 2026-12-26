using System;
using System.IO;
using System.Linq;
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
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;
using Xunit;

namespace Emby.Plugin.MDBList.Tests;

/// <summary>
/// A login is renewed when it's about to expire, but never brings back a
/// disconnected account.
/// </summary>
[Collection("Plugin")]
public sealed class LoginRenewalTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mdblist-login-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _userId = Guid.NewGuid();
    private readonly IHttpClient _client = DispatchProxy.Create<IHttpClient, HttpStub>();
    private readonly SyncStateStore _store;
    private readonly OAuthService _service;

    public LoginRenewalTests()
    {
        Directory.CreateDirectory(_directory);
        var paths = DispatchProxy.Create<IApplicationPaths, PathsStub>();
        ((PathsStub)(object)paths).Directory = _directory;
        var logs = DispatchProxy.Create<ILogManager, TwoWaySyncTests.LogStub>();
        _store = SyncStateStore.ForFile(Path.Combine(_directory, "sync_state.json"));
        _service = new OAuthService(_client, new MDBListApiClient(_client), _store, logs);
        var plugin = new Plugin(paths, DispatchProxy.Create<IXmlSerializer, SerializerStub>(), null!, _service, null!, _store, logs);

        // As the server does when it starts
        plugin.SetAttributes(typeof(Plugin).Assembly.Location, _directory, new Version(1, 0));
        plugin.SetStartupInfo(path => Directory.CreateDirectory(path));
    }

    private HttpStub Http => (HttpStub)(object)_client;

    private UserSyncConfig Link => Plugin.Instance!.Configuration.Users.Single(u => u.EmbyUserId == _userId);

    public void Dispose()
    {
        _service.Dispose();
        _store.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task ALoginAboutToExpire_IsRenewed()
    {
        await ConnectAsync();
        Assert.Equal("a", await _service.EnsureValidTokenAsync(_userId, CancellationToken.None));
        Assert.Equal(0, Http.Renewals);

        var linkId = Link.LinkId;
        (Link.ExpiresAt, Http.Reply) = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 200, Tokens("a2", "r2"));

        // Also when two ask at once: it's renewed for both
        var tokens = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => _service.EnsureValidTokenAsync(_userId, CancellationToken.None)));
        Assert.Equal(["a2", "a2"], tokens);

        // Still the same account, so its sync state is kept
        Assert.Equal(("r2", linkId, 1), (Link.RefreshToken, Link.LinkId, Http.Renewals));
        Assert.True(Link.ExpiresAt > DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3000);
    }

    [Theory]
    [InlineData("""{"error":"invalid_grant"}""")]
    [InlineData("<html>")]
    [InlineData(null)]
    public async Task ALoginThatCannotBeRenewed_IsKeptAndTriedAgain(string? reply)
    {
        await ConnectAsync();
        (Link.ExpiresAt, Http.Reply) = (1, reply);
        Assert.Equal("a", await _service.EnsureValidTokenAsync(_userId, CancellationToken.None));
        Assert.Equal("r", Link.RefreshToken);

        Http.Reply = Tokens("a2", "r2");
        Assert.Equal("a2", await _service.EnsureValidTokenAsync(_userId, CancellationToken.None));
    }

    [Fact]
    public async Task DisconnectedWhileItsLoginIsRenewed_StaysDisconnected()
    {
        await ConnectAsync();
        Link.ExpiresAt = 1;
        Http.OnRenewal = () => _service.DisconnectAsync(_userId, CancellationToken.None);

        Assert.Empty(await _service.EnsureValidTokenAsync(_userId, CancellationToken.None));
        Assert.DoesNotContain(Plugin.Instance!.Configuration.Users, u => u.EmbyUserId == _userId);
        Assert.Equal(1, Http.Renewals);
    }

    [Fact]
    public async Task AnotherAccountLinkedWhileALoginIsRenewed_IsKept()
    {
        await ConnectAsync();
        Link.ExpiresAt = 1;
        Http.OnRenewal = async () =>
        {
            await _service.DisconnectAsync(_userId, CancellationToken.None);
            Http.Reply = Tokens("other", "other-r");
            await ConnectAsync();
            Http.Reply = Tokens("a2", "r2");
        };

        Assert.Equal("other", await _service.EnsureValidTokenAsync(_userId, CancellationToken.None));
        Assert.Equal("other-r", Link.RefreshToken);
    }

    private static string Tokens(string access, string refresh) => $$"""{"access_token":"{{access}}","refresh_token":"{{refresh}}","expires_in":3600}""";

    private async Task ConnectAsync()
    {
        Assert.Equal("authorized", (await _service.PollTokenAsync(_userId, "device", CancellationToken.None)).Status);
    }

    public class HttpStub : DispatchProxy
    {
        /// <summary>Gets or sets what MDBList answers; null when it can't be reached.</summary>
        public string? Reply { get; set; } = Tokens("a", "r");

        public Func<Task>? OnRenewal { get; set; }

        public int Renewals { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            return targetMethod!.Name == "Post" ? PostAsync((HttpRequestOptions)args![0]!) : throw new NotSupportedException(targetMethod.Name);
        }

        private async Task<HttpResponseInfo> PostAsync(HttpRequestOptions request)
        {
            if ((await request.RequestHttpContent.ReadAsStringAsync()).Contains("grant_type=refresh_token", StringComparison.Ordinal))
            {
                Renewals++;
                await Task.Yield();
                await (OnRenewal?.Invoke() ?? Task.CompletedTask);
            }

            return Reply is null
                ? throw new IOException("unreachable")
                : new HttpResponseInfo { StatusCode = HttpStatusCode.OK, Content = new MemoryStream(Encoding.UTF8.GetBytes(Reply)) };
        }
    }

    public class PathsStub : DispatchProxy
    {
        public string Directory { get; set; } = string.Empty;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            return targetMethod!.ReturnType == typeof(string) ? Directory : null;
        }
    }

    public class SerializerStub : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            // No saved configuration yet: the plugin starts from defaults
            return targetMethod!.Name.StartsWith("Deserialize", StringComparison.Ordinal) ? throw new FileNotFoundException() : null;
        }
    }
}
