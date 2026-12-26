using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Emby.Plugin.MDBList.Sync;
using MdbListSync;
using Xunit;

namespace Emby.Plugin.MDBList.Tests;

public sealed class SyncStateStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mdblist-state-" + Guid.NewGuid().ToString("N"));

    private string FilePath => Path.Combine(_directory, "sync_state.json");

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    // Emby hands each scheduled task its own store instance (GitHub issue #7):
    // concurrent writes from two of them must neither fail on the temp file
    // nor overwrite each other's changes.
    [Fact]
    public async Task MergeKnownItems_FromTwoInstancesAtOnce_KeepsEveryWrite()
    {
        var userId = Guid.NewGuid();
        var first = SyncStateStore.ForFile(FilePath);
        var second = SyncStateStore.ForFile(FilePath);

        var writes = Enumerable.Range(0, 40).Select(i =>
        {
            var store = i % 2 == 0 ? first : second;
            var upserts = new Dictionary<string, KnownSyncItem>(StringComparer.Ordinal)
            {
                [$"movie:tmdb:{i}"] = new KnownSyncItem { Type = "movie" },
            };
            return Task.Run(() => store.MergeKnownItemsAsync(userId, SyncCategory.Collection, upserts, [], CancellationToken.None));
        });
        await Task.WhenAll(writes);

        var known = await SyncStateStore.ForFile(FilePath).GetKnownItemsAsync(userId, SyncCategory.Collection, CancellationToken.None);
        Assert.Equal(40, known.Count);
    }

    [Fact]
    public async Task Write_LeavesNoTempFileBehind()
    {
        var store = SyncStateStore.ForFile(FilePath);

        await store.SaveSyncStateAsync(Guid.NewGuid(), SyncCategory.Watched, new StateChanges { SyncedAt = "2026-11-17T00:00:00Z" }, CancellationToken.None);

        Assert.Equal(["sync_state.json"], Directory.GetFiles(_directory).Select(Path.GetFileName));
    }

    [Fact]
    public async Task UnreadableFile_FailsTheChange_AndIsNotWrittenOver()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var userId = Guid.NewGuid();
        var store = SyncStateStore.ForFile(FilePath);
        await store.SaveSyncStateAsync(userId, SyncCategory.Watched, new StateChanges { SyncedAt = "2026-11-17T00:00:00Z" }, CancellationToken.None);

        // Read as empty, the next change would be saved over what was synced
        File.SetUnixFileMode(FilePath, UnixFileMode.None);
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(() => store.SaveSyncStateAsync(Guid.NewGuid(), SyncCategory.Ratings, new StateChanges { SyncedAt = "2026-11-18T00:00:00Z" }, CancellationToken.None));
        }
        finally
        {
            File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        Assert.Equal("2026-11-17T00:00:00Z", (await store.GetSyncStateAsync(userId, SyncCategory.Watched, CancellationToken.None)).SyncedAt);
    }

    [Fact]
    public async Task StateOfAnotherLink_IsCleared()
    {
        const string SyncedAt = "2026-11-17T00:00:00Z";
        var userId = Guid.NewGuid();
        var store = SyncStateStore.ForFile(FilePath);
        Task SaveAsync() => store.SaveSyncStateAsync(userId, SyncCategory.Watched, new StateChanges { SyncedAt = SyncedAt }, CancellationToken.None);
        async Task<string?> AfterAsync(string linkId)
        {
            await store.ResetIfOtherLinkAsync(userId, linkId, CancellationToken.None);
            return (await store.GetSyncStateAsync(userId, SyncCategory.Watched, CancellationToken.None)).SyncedAt;
        }

        // Connected before links had an id
        await SaveAsync();
        Assert.Equal(SyncedAt, await AfterAsync(string.Empty));

        Assert.Null(await AfterAsync("new"));
        await SaveAsync();
        Assert.Equal(SyncedAt, await AfterAsync("new"));
    }

    [Fact]
    public async Task CorruptFile_IsKeptAside_AndSyncStartsOver()
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(FilePath, "{\"Users\": {");

        var store = SyncStateStore.ForFile(FilePath);
        Assert.Null((await store.GetSyncStateAsync(Guid.NewGuid(), SyncCategory.Watched, CancellationToken.None)).SyncedAt);

        var aside = Assert.Single(Directory.GetFiles(_directory, "sync_state.json.corrupt-*"));
        Assert.Equal("{\"Users\": {", await File.ReadAllTextAsync(aside));
    }

    [Fact]
    public async Task MissingFile_StartsEmpty()
    {
        var known = await SyncStateStore.ForFile(FilePath).GetKnownItemsAsync(Guid.NewGuid(), SyncCategory.Watched, CancellationToken.None);

        Assert.Empty(known);
    }
}
