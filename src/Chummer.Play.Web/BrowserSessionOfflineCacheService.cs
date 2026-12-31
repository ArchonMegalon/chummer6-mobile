using Chummer.Play.Core.Sync;
using Chummer.Play.Core.PlayApi;
using Chummer.Play.Web.BrowserState;
using System.Collections.Concurrent;

namespace Chummer.Play.Web;

public sealed class BrowserSessionOfflineCacheService : IPlayOfflineCacheService
{
    private const int RuntimeBundleQuota = 8;
    private readonly IBrowserKeyValueStore _browserStore;
    private static readonly SemaphoreSlim RuntimeBundleQuotaLock = new(1, 1);
    // Ledger mutations also use this domain so checkpoint validation and ledger
    // commit cannot straddle a concurrent checkpoint/scene change.
    private static readonly ConcurrentDictionary<string, SessionLockEntry> RuntimeBundleSessionLocks = new(StringComparer.Ordinal);
    private static readonly object RuntimeBundleSessionLocksGate = new();

    public BrowserSessionOfflineCacheService(IBrowserKeyValueStore browserStore)
    {
        _browserStore = browserStore;
    }

    public IReadOnlyList<string> CachePolicies =>
    [
        "cache the shell and role-safe play assets",
        "cache runtime bundle metadata for reconnect",
        "cache media with bounded lifecycle rules",
    ];

    public async Task<PlayCachePressureSnapshot> CacheRuntimeBundleAsync(
        string sessionId,
        string runtimeFingerprint,
        string sceneRevision,
        string bundleTag,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeFingerprint);
        ArgumentException.ThrowIfNullOrWhiteSpace(sceneRevision);
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleTag);

        return await CacheRuntimeBundleAsync(
            new RuntimeBundleCacheEntry(
                sessionId,
                runtimeFingerprint,
                sceneRevision,
                bundleTag,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow
            ),
            cancellationToken
        );
    }

    public async Task<PlayCachePressureSnapshot> CacheRuntimeBundleAsync(
        RuntimeBundleCacheEntry entry,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(entry);
        ValidateRuntimeBundleEntry(entry);
        return await ExecuteSessionLockedAsync(
            entry.SessionId,
            () => ExecuteRuntimeBundleQuotaLockedAsync(async () =>
            {
                var evictedSessionIds = new List<string>();
                var runtimeBundleKey = PlayBrowserStateKeys.RuntimeBundle(entry.SessionId);
                var existingEntry = await _browserStore.GetAsync<RuntimeBundleCacheEntry>(runtimeBundleKey, cancellationToken);
                if (existingEntry is null)
                {
                    await RemoveIfKeyPresentAsync(runtimeBundleKey, cancellationToken);
                }
                else
                {
                    try
                    {
                        ValidateRuntimeBundleEntry(existingEntry);
                    }
                    catch (ArgumentException)
                    {
                        await _browserStore.RemoveAsync(runtimeBundleKey, cancellationToken);
                        existingEntry = null;
                    }
                }

                var runtimeBundleEntries = await GetValidatedRuntimeBundleEntriesAsync(cancellationToken);

                if (existingEntry is null && runtimeBundleEntries.Count >= RuntimeBundleQuota)
                {
                    var neededEvictions = (runtimeBundleEntries.Count - RuntimeBundleQuota) + 1;
                    foreach (var candidate in runtimeBundleEntries.OrderBy(item => item.Entry.LastValidatedAtUtc).Take(neededEvictions))
                    {
                        await _browserStore.RemoveAsync(candidate.Key, cancellationToken);
                        evictedSessionIds.Add(PlayBrowserStateKeys.SessionIdFromRuntimeBundleKey(candidate.Key));
                    }
                }

                await _browserStore.SetAsync(runtimeBundleKey, entry, cancellationToken);
                var finalEntries = await GetValidatedRuntimeBundleEntriesAsync(cancellationToken);
                return BuildPressureSnapshot(finalEntries.Count, evictedSessionIds.Count, evictedSessionIds);
            }, cancellationToken),
            cancellationToken
        );
    }

    public async Task<PlayRuntimeBundleMetadata?> GetRuntimeBundleAsync(
        string sessionId,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return await ExecuteSessionLockedAsync(
            sessionId,
            async () =>
            {
                var key = PlayBrowserStateKeys.RuntimeBundle(sessionId);
                var entry = await _browserStore.GetAsync<RuntimeBundleCacheEntry>(
                    key,
                    cancellationToken
                );
                if (entry is null)
                {
                    await RemoveIfKeyPresentAsync(key, cancellationToken);
                    return null;
                }

                try
                {
                    ValidateRuntimeBundleEntry(entry);
                }
                catch (ArgumentException)
                {
                    await _browserStore.RemoveAsync(key, cancellationToken);
                    return null;
                }

                return ToRuntimeBundleMetadata(
                    entry with
                    {
                        LastValidatedAtUtc = DateTimeOffset.UtcNow,
                    }
                );
            },
            cancellationToken
        );
    }

    public async Task SetCheckpointAsync(SyncCheckpoint checkpoint, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        ValidateCheckpoint(checkpoint);
        await ExecuteSessionLockedAsync(checkpoint.SessionId, async () =>
        {
            var previous = await GetValidatedCheckpointAsync(checkpoint.SessionId, cancellationToken);
            // Delayed same-lineage writes cannot undo a newer checkpoint. A new
            // lineage (or an explicitly removed checkpoint) starts a fresh sequence.
            if (previous is not null
                && SessionLineage.IsCheckpointAligned(previous, new(
                    checkpoint.SessionId, checkpoint.SceneId, checkpoint.SceneRevision, checkpoint.ProjectionFingerprint))
                && previous.AppliedThroughSequence > checkpoint.AppliedThroughSequence)
            {
                return previous;
            }

            await _browserStore.SetAsync(PlayBrowserStateKeys.Checkpoint(checkpoint.SessionId), checkpoint, cancellationToken);
            return checkpoint;
        }, cancellationToken);
    }

    public Task<SyncCheckpoint?> GetCheckpointAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return ExecuteSessionLockedAsync(sessionId,
            () => GetValidatedCheckpointAsync(sessionId, cancellationToken), cancellationToken);
    }

    internal Task<bool> TryAdvanceReplayCheckpointAsync(
        SyncCheckpoint checkpoint, CancellationToken cancellationToken)
    {
        ValidateCheckpoint(checkpoint);
        return ExecuteSessionLockedAsync(checkpoint.SessionId, async () =>
        {
            // Replay already committed its receipt. A later scene change or
            // removal must survive this delayed follow-up; never repair storage.
            var previous = await _browserStore.GetAsync<SyncCheckpoint>(
                PlayBrowserStateKeys.Checkpoint(checkpoint.SessionId), cancellationToken);
            if (previous is null || previous.AppliedThroughSequence < 0
                || !SessionLineage.IsCheckpointAligned(previous, new(
                    checkpoint.SessionId, checkpoint.SceneId, checkpoint.SceneRevision, checkpoint.ProjectionFingerprint))
                || previous.AppliedThroughSequence > checkpoint.AppliedThroughSequence)
                return false;

            await _browserStore.SetAsync(PlayBrowserStateKeys.Checkpoint(checkpoint.SessionId), checkpoint, cancellationToken);
            return true;
        }, cancellationToken);
    }

    public async Task<PlayCachePressureSnapshot> GetCachePressureAsync(CancellationToken cancellationToken = default)
    {
        var entries = await GetValidatedRuntimeBundleEntriesAsync(cancellationToken);
        return BuildPressureSnapshot(entries.Count, 0, Array.Empty<string>());
    }

    public static PlayRuntimeBundleMetadata ToRuntimeBundleMetadata(RuntimeBundleCacheEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return new PlayRuntimeBundleMetadata(
            entry.RuntimeFingerprint,
            entry.SceneRevision,
            entry.BundleTag,
            entry.CachedAtUtc,
            entry.LastValidatedAtUtc
        );
    }

    private static PlayCachePressureSnapshot BuildPressureSnapshot(
        int runtimeBundleCount,
        int evictedEntryCount,
        IReadOnlyList<string> evictedSessionIds
    ) =>
        new(
            runtimeBundleCount,
            RuntimeBundleQuota,
            runtimeBundleCount >= (int)Math.Ceiling(RuntimeBundleQuota * 0.75d),
            evictedEntryCount,
            evictedSessionIds,
            DateTimeOffset.UtcNow
        );

    private static void ValidateCheckpoint(SyncCheckpoint checkpoint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(checkpoint.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(checkpoint.SceneId);
        ArgumentException.ThrowIfNullOrWhiteSpace(checkpoint.SceneRevision);
        ArgumentException.ThrowIfNullOrWhiteSpace(checkpoint.ProjectionFingerprint);
        if (checkpoint.AppliedThroughSequence < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(checkpoint.AppliedThroughSequence),
                checkpoint.AppliedThroughSequence,
                "Applied-through sequence cannot be negative."
            );
        }
    }

    private static void ValidateRuntimeBundleEntry(RuntimeBundleCacheEntry entry)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.RuntimeFingerprint);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.SceneRevision);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.BundleTag);
    }

    private async Task<SyncCheckpoint?> GetValidatedCheckpointAsync(
        string sessionId,
        CancellationToken cancellationToken
    )
    {
        var key = PlayBrowserStateKeys.Checkpoint(sessionId);
        var checkpoint = await _browserStore.GetAsync<SyncCheckpoint>(key, cancellationToken);
        if (checkpoint is null)
        {
            await RemoveIfKeyPresentAsync(key, cancellationToken);
            return null;
        }

        try
        {
            ValidateCheckpoint(checkpoint);
        }
        catch (ArgumentException)
        {
            await _browserStore.RemoveAsync(key, cancellationToken);
            return null;
        }

        return checkpoint;
    }

    private async Task<IReadOnlyList<(string Key, RuntimeBundleCacheEntry Entry)>> GetValidatedRuntimeBundleEntriesAsync(
        CancellationToken cancellationToken
    )
    {
        var keys = await _browserStore.ListKeysAsync(PlayBrowserStateKeys.RuntimeBundlePrefix, cancellationToken);
        var entries = new List<(string Key, RuntimeBundleCacheEntry Entry)>(keys.Count);
        foreach (var key in keys)
        {
            var entry = await _browserStore.GetAsync<RuntimeBundleCacheEntry>(key, cancellationToken);
            if (entry is null)
            {
                await _browserStore.RemoveAsync(key, cancellationToken);
                continue;
            }

            try
            {
                ValidateRuntimeBundleEntry(entry);
            }
            catch (ArgumentException)
            {
                await _browserStore.RemoveAsync(key, cancellationToken);
                continue;
            }

            entries.Add((key, entry));
        }

        return entries;
    }

    private async Task RemoveIfKeyPresentAsync(string key, CancellationToken cancellationToken)
    {
        var matchingKeys = await _browserStore.ListKeysAsync(key, cancellationToken);
        if (matchingKeys.Contains(key, StringComparer.Ordinal))
        {
            await _browserStore.RemoveAsync(key, cancellationToken);
        }
    }

    private static async Task<T> ExecuteRuntimeBundleQuotaLockedAsync<T>(
        Func<Task<T>> action,
        CancellationToken cancellationToken
    )
    {
        await RuntimeBundleQuotaLock.WaitAsync(cancellationToken);
        try
        {
            return await action();
        }
        finally
        {
            RuntimeBundleQuotaLock.Release();
        }
    }

    internal static async Task<T> ExecuteSessionLockedAsync<T>(
        string sessionId,
        Func<Task<T>> action,
        CancellationToken cancellationToken
    )
    {
        SessionLockEntry lockEntry;
        lock (RuntimeBundleSessionLocksGate)
        {
            lockEntry = RuntimeBundleSessionLocks.GetOrAdd(sessionId, _ => new SessionLockEntry());
            lockEntry.RefCount++;
        }

        var lockAcquired = false;
        try
        {
            await lockEntry.Semaphore.WaitAsync(cancellationToken);
            lockAcquired = true;
            return await action();
        }
        finally
        {
            if (lockAcquired)
            {
                lockEntry.Semaphore.Release();
            }

            var shouldDispose = false;
            lock (RuntimeBundleSessionLocksGate)
            {
                lockEntry.RefCount--;
                if (lockEntry.RefCount == 0
                    && RuntimeBundleSessionLocks.TryGetValue(sessionId, out var currentEntry)
                    && ReferenceEquals(currentEntry, lockEntry))
                {
                    RuntimeBundleSessionLocks.TryRemove(sessionId, out _);
                    shouldDispose = true;
                }
            }

            if (shouldDispose)
            {
                lockEntry.Semaphore.Dispose();
            }
        }
    }

    private sealed class SessionLockEntry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public int RefCount { get; set; }
    }
}
