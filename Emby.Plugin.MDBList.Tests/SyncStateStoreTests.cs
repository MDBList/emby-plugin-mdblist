using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Emby.Plugin.MDBList.Sync;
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
            return Task.Run(() => store.MergeKnownItemsAsync(userId, SyncCategory.Watched, upserts, [], CancellationToken.None));
        });
        await Task.WhenAll(writes);

        var known = await SyncStateStore.ForFile(FilePath).GetKnownItemsAsync(userId, SyncCategory.Watched, CancellationToken.None);
        Assert.Equal(40, known.Count);
    }

    [Fact]
    public async Task Write_LeavesNoTempFileBehind()
    {
        var store = SyncStateStore.ForFile(FilePath);

        await store.SetSyncedAtAsync(Guid.NewGuid(), SyncCategory.Watched, "2026-11-17T00:00:00Z", CancellationToken.None);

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
        await store.SetSyncedAtAsync(userId, SyncCategory.Watched, "2026-11-17T00:00:00Z", CancellationToken.None);

        // Read as empty, the next change would be saved over what was synced
        File.SetUnixFileMode(FilePath, UnixFileMode.None);
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(() => store.SetSyncedAtAsync(Guid.NewGuid(), SyncCategory.Ratings, "2026-11-18T00:00:00Z", CancellationToken.None));
        }
        finally
        {
            File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        Assert.Equal("2026-11-17T00:00:00Z", await store.GetSyncedAtAsync(userId, SyncCategory.Watched, CancellationToken.None));
    }

    [Fact]
    public async Task CorruptFile_IsKeptAside_AndSyncStartsOver()
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(FilePath, "{\"Users\": {");

        var store = SyncStateStore.ForFile(FilePath);
        Assert.Null(await store.GetSyncedAtAsync(Guid.NewGuid(), SyncCategory.Watched, CancellationToken.None));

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
