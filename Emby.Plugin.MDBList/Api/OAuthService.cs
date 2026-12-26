using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Emby.Plugin.MDBList.Api.Models;
using Emby.Plugin.MDBList.Configuration;
using Emby.Plugin.MDBList.Sync;
using MediaBrowser.Common.Net;
using MediaBrowser.Model.Logging;
using HttpRequestOptions = MediaBrowser.Common.Net.HttpRequestOptions;

namespace Emby.Plugin.MDBList.Api;

/// <summary>
/// MDBList OAuth device-code flow -- port of the Kodi addon's oauth.py /
/// jellyfin-plugin-mdblist's OAuthService.cs, same endpoints and grant
/// types, against an Emby-specific client id.
/// </summary>
public class OAuthService : IDisposable
{
    private const string ClientId = "CjE9RaNzEPdJUe5pHScEcFnzfUi5yoJstAOSb08S";
    private const string DeviceAuthUrl = "https://api.mdblist.com/oauth/device-authorization/";
    private const string TokenUrl = "https://api.mdblist.com/oauth/token/";
    private const string RevokeUrl = "https://api.mdblist.com/oauth/revoke_token/";
    private const string DeviceGrantType = "urn:ietf:params:oauth:grant-type:device_code";

    // Serializes every read-modify-write of PluginConfiguration.Users -- the
    // dashboard's own "Save" button does a full config replace, so token
    // writes from the auth flow and refreshes must not race it or each other.
    // Static, like SyncStateStore's lock: Emby builds a separate instance of
    // this class for each task and service (GitHub issue #7). Never disposed.
    private static readonly SemaphoreSlim _configLock = new(1, 1);

    // One token refresh at a time across every instance. The refresh token
    // may be single-use, so two callers refreshing at once (a live push and
    // the scheduled sync) would leave one of them with a rejected token.
    // Separate from _configLock, which SaveTokensAsync takes inside it.
    private static readonly SemaphoreSlim _refreshLock = new(1, 1);

    private readonly IHttpClient _httpClient;
    private readonly MDBListApiClient _apiClient;
    private readonly SyncStateStore _stateStore;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="OAuthService"/> class.
    /// </summary>
    /// <param name="httpClient">Instance of the <see cref="IHttpClient"/> interface.</param>
    /// <param name="apiClient">Instance of the <see cref="MDBListApiClient"/>.</param>
    /// <param name="stateStore">Instance of the <see cref="SyncStateStore"/>.</param>
    /// <param name="logManager">Instance of the <see cref="ILogManager"/> interface.</param>
    public OAuthService(IHttpClient httpClient, MDBListApiClient apiClient, SyncStateStore stateStore, ILogManager logManager)
    {
        _httpClient = httpClient;
        _apiClient = apiClient;
        _stateStore = stateStore;
        _logger = logManager.GetLogger("MDBList.OAuth");
    }

    /// <summary>
    /// Starts a device-authorization flow.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The device/user codes and verification URI.</returns>
    public async Task<DeviceCodeResult> StartDeviceAuthorizationAsync(CancellationToken cancellationToken)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = ClientId,
            ["scope"] = "write",
        });

        var body = await PostAsync(DeviceAuthUrl, content, cancellationToken).ConfigureAwait(false);

        DeviceAuthorizationResponse? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<DeviceAuthorizationResponse>(body);
        }
        catch (JsonException ex)
        {
            throw new MDBListApiException("Malformed device authorization response", ex);
        }

        if (parsed is null || string.IsNullOrEmpty(parsed.DeviceCode))
        {
            var message = parsed?.ErrorDescription ?? parsed?.Error ?? "Unknown error starting device authorization";
            throw new MDBListApiException(message);
        }

        var verificationUri = parsed.VerificationUri ?? "https://mdblist.com/oauth/device/";
        var verificationUriComplete = parsed.VerificationUriComplete
            ?? $"{verificationUri}?user_code={parsed.UserCode}";

        return new DeviceCodeResult
        {
            DeviceCode = parsed.DeviceCode,
            UserCode = parsed.UserCode ?? string.Empty,
            VerificationUri = verificationUri,
            VerificationUriComplete = verificationUriComplete,
            Interval = parsed.Interval,
            ExpiresIn = parsed.ExpiresIn,
        };
    }

    /// <summary>
    /// Makes one poll attempt against the token endpoint. On success, saves
    /// the tokens for <paramref name="embyUserId"/>.
    /// </summary>
    /// <param name="embyUserId">The Emby user to link the tokens to.</param>
    /// <param name="deviceCode">The device code from <see cref="StartDeviceAuthorizationAsync"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The poll status.</returns>
    public async Task<PollResult> PollTokenAsync(Guid embyUserId, string deviceCode, CancellationToken cancellationToken)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = DeviceGrantType,
            ["device_code"] = deviceCode,
            ["client_id"] = ClientId,
        });

        TokenResponse? token;
        try
        {
            var body = await PostAsync(TokenUrl, content, cancellationToken).ConfigureAwait(false);
            token = JsonSerializer.Deserialize<TokenResponse>(body);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException)
        {
            // A single failed poll attempt isn't fatal -- the browser retries on
            // its own interval, same as oauth.py's poll loop swallowing a
            // request exception and continuing rather than aborting the flow.
            _logger.Debug("MDBList token poll attempt failed, will retry: {0}", ex.Message);
            return new PollResult { Status = "pending" };
        }

        if (token is null)
        {
            return new PollResult { Status = "pending" };
        }

        if (!string.IsNullOrEmpty(token.AccessToken))
        {
            // A new link, maybe to another MDBList account: whatever sync state
            // is still there (a disconnect that couldn't clear it) belongs to
            // the old one. Before the tokens are saved, so nothing syncs
            // against it, and if it fails the user stays disconnected.
            await _stateStore.ResetUserAsync(embyUserId, cancellationToken).ConfigureAwait(false);
            await SaveTokensAsync(embyUserId, token, cancellationToken).ConfigureAwait(false);
            return new PollResult { Status = "authorized" };
        }

        return token.Error switch
        {
            "slow_down" => new PollResult { Status = "slow_down" },
            "expired_token" => new PollResult { Status = "expired", Message = "Authorization expired. Please try again." },
            "access_denied" => new PollResult { Status = "denied", Message = "Authorization was denied." },
            _ => new PollResult { Status = "pending" },
        };
    }

    /// <summary>
    /// Returns a valid access token for the given user, refreshing it first
    /// if it's within 5 minutes of expiry. Returns an empty string if the
    /// user isn't connected.
    /// </summary>
    /// <param name="embyUserId">The linked Emby user.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A valid access token, or an empty string.</returns>
    public async Task<string> EnsureValidTokenAsync(Guid embyUserId, CancellationToken cancellationToken)
    {
        var config = FindUserConfig(embyUserId);
        if (config is null || string.IsNullOrEmpty(config.AccessToken))
        {
            return string.Empty;
        }

        if (IsNearExpiry(config))
        {
            await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // Another caller may have refreshed while this one waited:
                // re-read, and only spend the refresh token if still needed.
                config = FindUserConfig(embyUserId);
                if (config is not null && IsNearExpiry(config))
                {
                    await RefreshAsync(embyUserId, config.RefreshToken, cancellationToken).ConfigureAwait(false);

                    // The user may have disconnected, or linked another account, meanwhile
                    config = FindUserConfig(embyUserId);
                }
            }
            finally
            {
                _refreshLock.Release();
            }
        }

        return config?.AccessToken ?? string.Empty;
    }

    private static bool IsNearExpiry(UserSyncConfig config)
    {
        return config.ExpiresAt != 0 && DateTimeOffset.UtcNow.ToUnixTimeSeconds() > config.ExpiresAt - 300;
    }

    /// <summary>
    /// Revokes the stored token (best-effort) and clears it for the given user.
    /// </summary>
    /// <param name="embyUserId">The linked Emby user.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public async Task DisconnectAsync(Guid embyUserId, CancellationToken cancellationToken)
    {
        var config = FindUserConfig(embyUserId);
        if (config is not null && !string.IsNullOrEmpty(config.AccessToken))
        {
            try
            {
                using var content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["token"] = config.AccessToken,
                    ["client_id"] = ClientId,
                });
                await PostAsync(RevokeUrl, content, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                _logger.Warn("MDBList token revoke failed, clearing local tokens anyway: {0}", ex.Message);
            }
        }

        await _configLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var plugin = Plugin.Instance ?? throw new InvalidOperationException("Plugin not initialized");
            var existing = plugin.Configuration.Users.FirstOrDefault(u => u.EmbyUserId == embyUserId);
            if (existing is not null)
            {
                plugin.Configuration.Users.Remove(existing);
            }

            plugin.SaveConfiguration();
        }
        finally
        {
            _configLock.Release();
        }

        // A reconnect (same or different MDBList account) must not resume
        // against the previous account's cursors/known-items -- wipe this
        // user's sync bookkeeping so the next run is a clean full resync.
        try
        {
            await _stateStore.ResetUserAsync(embyUserId, cancellationToken).ConfigureAwait(false);
            _logger.Info("MDBList Sync: cleared sync state for user {0} on disconnect", embyUserId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // E.g. the file is locked. The account is disconnected either way,
            // and connecting one clears the state first (see PollTokenAsync).
            _logger.Warn("MDBList Sync: sync state for user {0} not cleared on disconnect, it will be on the next connect: {1}", embyUserId, ex.Message);
        }
    }

    /// <summary>
    /// Calls /sync/last_activities to confirm the stored token actually works.
    /// </summary>
    /// <param name="embyUserId">The linked Emby user.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The server's own watermark timestamp.</returns>
    public async Task<string> TestConnectionAsync(Guid embyUserId, CancellationToken cancellationToken)
    {
        var accessToken = await EnsureValidTokenAsync(embyUserId, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(accessToken))
        {
            throw new MDBListApiException("Not connected to MDBList");
        }

        var activities = await _apiClient.FetchLastActivitiesAsync(accessToken, cancellationToken).ConfigureAwait(false);
        return activities.ServerTime ?? string.Empty;
    }

    private async Task RefreshAsync(Guid embyUserId, string refreshToken, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(refreshToken))
        {
            return;
        }

        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = ClientId,
        });

        try
        {
            var body = await PostAsync(TokenUrl, content, cancellationToken).ConfigureAwait(false);
            var token = JsonSerializer.Deserialize<TokenResponse>(body);

            if (token is not null && !string.IsNullOrEmpty(token.AccessToken))
            {
                token.RefreshToken ??= refreshToken;
                await SaveTokensAsync(embyUserId, token, cancellationToken, renews: refreshToken).ConfigureAwait(false);
            }
            else
            {
                // Kept, as changes not sent yet are for this account
                _logger.Error("MDBList didn't renew the login of user {0} ({1}). If this goes on, disconnect and connect again", embyUserId, token?.Error);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException)
        {
            _logger.ErrorException("MDBList token refresh failed", ex);
        }
    }

    // Renewed ones only while the account they're for is still the linked one:
    // the user can disconnect while they're asked for
    private async Task SaveTokensAsync(Guid embyUserId, TokenResponse token, CancellationToken cancellationToken, string? renews = null)
    {
        await _configLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var plugin = Plugin.Instance ?? throw new InvalidOperationException("Plugin not initialized");
            var config = plugin.Configuration.Users.FirstOrDefault(u => u.EmbyUserId == embyUserId);
            if (renews is not null && config?.RefreshToken != renews)
            {
                return;
            }

            if (config is null)
            {
                config = new UserSyncConfig { EmbyUserId = embyUserId };
                plugin.Configuration.Users.Add(config);
            }

            if (renews is null)
            {
                config.LinkId = Guid.NewGuid().ToString("N");
            }

            config.AccessToken = token.AccessToken ?? string.Empty;
            config.RefreshToken = token.RefreshToken ?? config.RefreshToken;
            config.ExpiresAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + token.ExpiresIn;

            plugin.SaveConfiguration();
        }
        finally
        {
            _configLock.Release();
        }
    }

    private static UserSyncConfig? FindUserConfig(Guid embyUserId)
    {
        return Plugin.Instance?.Configuration.Users.FirstOrDefault(u => u.EmbyUserId == embyUserId);
    }

    /// <summary>
    /// Posts a form body via Emby's <see cref="IHttpClient"/> abstraction
    /// and returns the response body as a string. Emby has no
    /// HttpClient/IHttpClientFactory of its own -- confirmed by reflecting
    /// over the real assemblies (see the plan) -- this is its equivalent.
    /// </summary>
    private async Task<string> PostAsync(string url, HttpContent content, CancellationToken cancellationToken)
    {
        var options = new HttpRequestOptions
        {
            Url = url,
            RequestHttpContent = content,
            CancellationToken = cancellationToken,
            ThrowOnErrorResponse = false,
        };

        try
        {
            using var response = await _httpClient.Post(options).ConfigureAwait(false);
            using var reader = new StreamReader(response.Content);
            return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Emby's client is closed source: whatever it throws, a timeout too,
            // is a request that failed
            throw new HttpRequestException(ex.Message, ex);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Releases the resources used by this instance.
    /// </summary>
    /// <param name="disposing">Whether managed resources should be released.</param>
    protected virtual void Dispose(bool disposing)
    {
        // Nothing to release: the locks are static and shared by every instance.
    }
}
