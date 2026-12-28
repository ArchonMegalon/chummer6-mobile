using Chummer.Play.Core.Application;
using Chummer.Play.Core.Offline;
using Chummer.Play.Core.PlayApi;
using Chummer.Play.Core.Sync;
using System.Text.Json;
using Chummer.Play.Web;
using Chummer.Play.Web.BrowserState;

internal static class CompanionReplayChecks
{
    private const string Session = "synthetic-replay-session";
    private const string Text = "turn:metric:ammo:-1";

    public static async Task RunAsync()
    {
        await CheckAsync(nameof(LostReplySurvivesRestartAndAcknowledgementAsync), LostReplySurvivesRestartAndAcknowledgementAsync);
        await CheckAsync(nameof(ConcurrentRetryAndScopeSeparationAsync), ConcurrentRetryAndScopeSeparationAsync);
        await CheckAsync(nameof(LegacyAndIdentityConflictsAsync), LegacyAndIdentityConflictsAsync);
        await CheckAsync(nameof(FailedAtomicCommitRetainsLegacyLedgerAsync), FailedAtomicCommitRetainsLegacyLedgerAsync);
        await CheckAsync(nameof(CheckpointFailureAfterCommitIsRetryableAsync), CheckpointFailureAfterCommitIsRetryableAsync);
        await CheckAsync(nameof(MissingOriginCannotInitializeOrRebindAsync), MissingOriginCannotInitializeOrRebindAsync);
        await CheckAsync(nameof(StaleOriginsRetainStoredWorkAsync), StaleOriginsRetainStoredWorkAsync);
        await CheckAsync(nameof(CommitRechecksOriginAsync), CommitRechecksOriginAsync);
        await CheckAsync(nameof(ExactRetryAfterAdvanceAsync), ExactRetryAfterAdvanceAsync);
        await CompanionAcknowledgementChecks.RunAsync();
    }

    private static async Task LostReplySurvivesRestartAndAcknowledgementAsync(string root)
    {
        var first = Create(root);
        var request = Batch(await OriginAsync(root), "batch-1", "event-1", "event-2");
        var posted = await first.Service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player, request, "owner-a");
        AssertAck(posted, request);
        Assert(posted.PendingQueueCount == 2, "separate actions with identical text must both append");
        // Ignore the original reply and retry through entirely new service/store instances.
        var restarted = Create(root);
        var retry = await restarted.Service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player, request, "owner-a");
        AssertAck(retry, request);
        Assert(retry.PendingQueueCount == 2, "lost reply retry must not append again after restart");
        await restarted.Service.AcknowledgePendingQueueAsync(Session, PlaySurfaceRole.Player, "owner-a",
            request: new(retry.QueueSnapshot));
        var afterAcknowledgement = await Create(root).Service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player, request, "owner-a");
        AssertAck(afterAcknowledgement, request);
        Assert(afterAcknowledgement.PendingQueueCount == 0, "deduplication must survive pending-event trimming");
        var fresh = await Create(root).Service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player, Batch(await OriginAsync(root), "batch-2", "event-3"), "owner-a");
        Assert(fresh.PendingQueueCount == 1, "same text with a fresh identity remains a distinct action");
        var ledger = await Create(root).Ledger.GetExistingAsync(Session);
        Assert(ledger!.LastKnownSequence == 3, "retry must not advance sequence ownership");
    }

    private static async Task ConcurrentRetryAndScopeSeparationAsync(string root)
    {
        var request = Batch(await OriginAsync(root), "shared-batch", "shared-event");
        // A trusted cursor was observed at edit time before concurrent submissions.
        var batch = new PlayReplayBatch(request.BatchId!, request.IdentifiedEvents!, request.OriginCursor);
        var initialized = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            Create(root).Queue.EnqueueReplayBatchAsync(Session, "Player:owner-a", batch)));
        foreach (var result in initialized)
            Assert(result.Ledger.PendingEvents.Count == 1 && result.AppliedThroughSequence == 1,
                "concurrent identified submissions must append only once");
        // The private page normally initializes its projection before replay.
        // Exercise full concurrent service replies with that existing state.
        await Create(root).Service.GetProjectionAsync(Session, PlaySurfaceRole.Player, "owner-a");
        var replies = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            Create(root).Service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player, request, "owner-a")));
        foreach (var reply in replies) AssertAck(reply, request);
        var same = await Create(root).Ledger.GetExistingAsync(Session);
        Assert(same!.PendingEvents.Count == 1 && same.LastKnownSequence == 1, "concurrent identical batches must append once");
        await Create(root).Service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player, request with { OriginCursor = await OriginAsync(root) }, "owner-b");
        await Create(root).Service.ReplayClientQueueAsync(Session, PlaySurfaceRole.GameMaster, request with { OriginCursor = await OriginAsync(root) }, "owner-a");
        var scoped = await Create(root).Ledger.GetExistingAsync(Session);
        Assert(scoped!.PendingEvents.Count == 3, "device and role owner scopes must not consume each other's identities");
        await Create(root).Service.ReplayClientQueueAsync("another-session", PlaySurfaceRole.Player, request with { OriginCursor = await OriginAsync(root, "another-session") }, "owner-a");
        Assert((await Create(root).Ledger.GetExistingAsync("another-session"))!.PendingEvents.Count == 1,
            "another session must not share deduplication receipts");
        var observer = await Create(root).Service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Observer, request, "owner-a");
        Assert(!observer.Accepted && observer.AcknowledgedEventIds is null, "observer lane must never acknowledge a mutation");
    }

    private static async Task LegacyAndIdentityConflictsAsync(string root)
    {
        var stores = Create(root);
        // Old clients retain the text-only contract. No stable identity can be inferred.
        var legacy = await stores.Service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player, new[] { Text }, "owner-a");
        Assert(legacy.Accepted && !legacy.RetrySafe && legacy.AcknowledgedEventIds is null && legacy.AcknowledgedBatchId is null,
            "legacy acknowledgement must explicitly lack a retry-safe identity");
        var request = Batch(await OriginAsync(root), "new-batch", "new-event");
        await stores.Service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player, request, "owner-a");
        Assert((await stores.Ledger.GetExistingAsync(Session))!.PendingEvents.Count == 2,
            "pre-upgrade persisted text must not be mistaken for a new identified action");
        await ThrowsAsync<ArgumentException>(() => stores.Service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player,
            Batch(request.OriginCursor!, "new-batch", "different-event"), "owner-a"));
        await ThrowsAsync<ArgumentException>(() => stores.Service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player,
            new PlayTurnCompanionReplayRequest(BatchId: "another-batch", IdentifiedEvents: [new("new-event", "turn:metric:ammo:-2")], OriginCursor: request.OriginCursor), "owner-a"));
        await ThrowsAsync<ArgumentException>(() => stores.Service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player,
            Batch(request.OriginCursor!, "duplicate-ids", "duplicate", "duplicate"), "owner-a"));
        var regrouped = await stores.Service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player,
            request with { BatchId = "regrouped" }, "owner-a");
        Assert(!regrouped.Accepted && regrouped.Stale && regrouped.PendingQueueCount == 2,
            "a new batch must not bypass origin freshness by regrouping accepted events");
        // Legacy append after migration and acknowledgement must preserve durable identities.
        await stores.Service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player, new[] { Text }, "owner-a");
        var retry = await Create(root).Service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player, request, "owner-a");
        Assert(retry.PendingQueueCount == 3, "legacy writes after migration must preserve identified receipts");
    }

    private static async Task FailedAtomicCommitRetainsLegacyLedgerAsync(string root)
    {
        var seeded = Create(root);
        await seeded.Service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player, new[] { Text }, "owner-a");
        var original = (await seeded.Ledger.GetExistingAsync(Session))!;
        var failing = new BrowserSessionEventLogStore(new FileSystemBrowserKeyValueStore(root,
            _ => throw new IOException("synthetic before-commit failure")));
        var batch = new PlayReplayBatch("atomic-batch", [new("atomic-event", Text)], await OriginAsync(root));
        await ThrowsAsync<IOException>(() => failing.AppendReplayBatchAsync(Session, original.SceneId,
            original.SceneRevision, original.RuntimeFingerprint, "Player:owner-a", batch, original.LastKnownSequence));
        Assert((await Create(root).Ledger.GetExistingAsync(Session))!.PendingEvents.Count == 1,
            "failed migration must preserve the pre-upgrade pending event");
        var request = new PlayTurnCompanionReplayRequest(BatchId: batch.BatchId, IdentifiedEvents: batch.Events, OriginCursor: batch.OriginCursor);
        var retry = await Create(root).Service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player, request, "owner-a");
        AssertAck(retry, request);
        Assert(retry.PendingQueueCount == 2, "failed commit must not leave a phantom deduplication receipt");
    }

    private static async Task CheckpointFailureAfterCommitIsRetryableAsync(string root)
    {
        await Create(root).Service.GetProjectionAsync(Session, PlaySurfaceRole.Player);
        var backing = new FileSystemBrowserKeyValueStore(root);
        var store = new FailCheckpointStore(backing);
        var stores = Create(store);
        var request = Batch(await OriginAsync(root), "checkpoint-batch", "checkpoint-event");
        await ThrowsAsync<IOException>(() => stores.Service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player, request, "owner-a"));
        Assert((await Create(root).Ledger.GetExistingAsync(Session))!.PendingEvents.Count == 1,
            "ledger and replay receipt must commit before checkpoint failure");
        var retry = await Create(root).Service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player, request, "owner-a");
        AssertAck(retry, request);
        Assert(retry.PendingQueueCount == 1, "post-commit failure must be recoverable without duplication");
    }

    private static async Task MissingOriginCannotInitializeOrRebindAsync(string root)
    {
        var store = new FileSystemBrowserKeyValueStore(root);
        var invented = Batch(new EngineSessionCursor(new EngineSessionEnvelope(Session,
            "scene-main", "scene-r1", "runtime-local"), 0), "invented", "invented-event");
        AssertRejected(await Create(root).Service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player, invented));
        Assert(await Create(root).Ledger.GetExistingAsync(Session) is null
            && await new BrowserSessionOfflineCacheService(store).GetCheckpointAsync(Session) is null,
            "an unobserved request must not initialize a trusted cursor");

        var origin = await OriginAsync(root);
        var unstamped = Batch(origin, "unstamped", "unstamped-event") with { OriginCursor = null };
        var before = await StoredQueueAsync(root);
        AssertRejected(await Create(root).Service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player, unstamped));
        Assert(await StoredQueueAsync(root) == before, "missing origin must not be rebound or mutate stored work");
        await ThrowsAsync<ArgumentException>(() => Create(root).Service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player,
            invented with { Events = [Text] }));
        await ThrowsAsync<ArgumentException>(() => Create(root).Service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player,
            invented with { OriginCursor = new EngineSessionCursor(origin.Session, -1) }));
    }

    private static async Task StaleOriginsRetainStoredWorkAsync(string root)
    {
        foreach (var change in new[] { "scene", "revision", "runtime", "sequence", "future", "session", "checkpoint" })
        {
            var caseRoot = Path.Combine(root, change);
            var origin = await OriginAsync(caseRoot);
            var request = Batch(origin, "stale-batch", "stale-event");
            var session = origin.Session;
            var ledger = Create(caseRoot).Ledger;
            var cache = new BrowserSessionOfflineCacheService(new FileSystemBrowserKeyValueStore(caseRoot));
            if (change == "future") request = request with { OriginCursor = new EngineSessionCursor(session, 1) };
            else if (change == "session") request = request with
            {
                OriginCursor = new EngineSessionCursor(new EngineSessionEnvelope("other-session", session.SceneId,
                    session.SceneRevision, session.RuntimeFingerprint), 0)
            };
            else if (change == "checkpoint")
                await cache.SetCheckpointAsync(new SyncCheckpoint(Session, session.SceneId, session.SceneRevision,
                    session.RuntimeFingerprint, 1, DateTimeOffset.UtcNow));
            else
            {
                var updated = new EngineSessionEnvelope(Session, change == "scene" ? "next-scene" : session.SceneId,
                    change == "revision" ? "next-revision" : session.SceneRevision,
                    change == "runtime" ? "next-runtime" : session.RuntimeFingerprint);
                await ledger.AppendPendingEventsAsync(Session, updated.SceneId, updated.SceneRevision,
                    updated.RuntimeFingerprint, ["retained-work"], 1);
                await cache.SetCheckpointAsync(new SyncCheckpoint(Session, updated.SceneId, updated.SceneRevision,
                    updated.RuntimeFingerprint, 1, DateTimeOffset.UtcNow));
            }
            var before = await StoredQueueAsync(caseRoot);
            AssertRejected(await Create(caseRoot).Service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player, request));
            Assert(await StoredQueueAsync(caseRoot) == before,
                "stale origin must preserve exact ledger, receipts, snapshot and checkpoint bytes for " + change);
        }
    }

    private static async Task CommitRechecksOriginAsync(string root)
    {
        foreach (var change in new[] { "scene", "revision", "sequence", "checkpoint" })
        {
            var caseRoot = Path.Combine(root, change);
            var origin = await OriginAsync(caseRoot);
            var store = new FileSystemBrowserKeyValueStore(caseRoot);
            var inner = new BrowserSessionEventLogStore(store);
            var cache = new BrowserSessionOfflineCacheService(store);
            (string Ledger, string Checkpoint) afterMutation = default;
            var racing = new BeforeReplayAppendStore(inner, async () =>
            {
                var session = origin.Session;
                var updated = new EngineSessionEnvelope(Session, change == "scene" ? "next-scene" : session.SceneId,
                    change == "revision" ? "next-revision" : session.SceneRevision, session.RuntimeFingerprint);
                if (change != "checkpoint")
                    await inner.AppendPendingEventsAsync(Session, updated.SceneId, updated.SceneRevision,
                        updated.RuntimeFingerprint, ["competing-work"], 1);
                await cache.SetCheckpointAsync(new SyncCheckpoint(Session, updated.SceneId, updated.SceneRevision,
                    updated.RuntimeFingerprint, 1, DateTimeOffset.UtcNow));
                afterMutation = await StoredQueueAsync(caseRoot);
            });
            var queue = new BrowserSessionOfflineQueueService(racing, cache);
            await ThrowsAsync<InvalidOperationException>(() => queue.EnqueueReplayBatchAsync(Session, "Player:owner-a",
                new PlayReplayBatch("racing-batch", [new("racing-event", Text)], origin)));
            Assert(await StoredQueueAsync(caseRoot) == afterMutation,
                "the append boundary must recheck " + change + " after preflight without resetting competing work");
        }
    }

    private static async Task ExactRetryAfterAdvanceAsync(string root)
    {
        var request = Batch(await OriginAsync(root), "original", "first-event", "second-event");
        AssertAck(await Create(root).Service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player, request, "owner-a"), request);
        var freshOrigin = await OriginAsync(root);
        var next = Batch(freshOrigin, "next", "next-event");
        AssertAck(await Create(root).Service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player, next, "owner-a"), next);
        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var wire = JsonSerializer.Serialize(request, jsonOptions);
        var payload = JsonSerializer.Deserialize<JsonElement>(wire);
        Assert(payload.GetProperty("originCursor").GetProperty("session").GetProperty("sessionId").GetString() == Session
            && payload.GetProperty("originCursor").GetProperty("appliedThroughSequence").GetInt64() == 0,
            "identified wire must carry the original continuity cursor shape");
        var incomplete = System.Text.Json.Nodes.JsonNode.Parse(wire)!;
        Assert(incomplete["originCursor"]!.AsObject().Remove("appliedThroughSequence"),
            "fixture must omit only the observed sequence");
        await ThrowsAsync<JsonException>(() => Task.FromResult(
            incomplete.Deserialize<PlayTurnCompanionReplayRequest>(jsonOptions)));
        await ThrowsAsync<JsonException>(() => Task.FromResult(
            incomplete.Deserialize<PlayReplayBatch>(jsonOptions)));
        var restored = JsonSerializer.Deserialize<PlayTurnCompanionReplayRequest>(wire, jsonOptions)!;
        var before = await StoredQueueAsync(root);
        AssertAck(await Create(root).Service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player, restored, "owner-a"), restored);
        Assert(await StoredQueueAsync(root) == before, "exact retry after restart/advance must not write ledger or checkpoint");
        foreach (var altered in new[]
        {
            restored with { OriginCursor = freshOrigin },
            restored with { OriginCursor = null },
            restored with { OriginCursor = new EngineSessionCursor(new EngineSessionEnvelope(Session, "altered-scene",
                request.OriginCursor!.Session.SceneRevision, request.OriginCursor.Session.RuntimeFingerprint), 0) },
            restored with { OriginCursor = new EngineSessionCursor(new EngineSessionEnvelope(Session,
                request.OriginCursor!.Session.SceneId, "altered-revision", request.OriginCursor.Session.RuntimeFingerprint), 0) },
            restored with { OriginCursor = new EngineSessionCursor(new EngineSessionEnvelope(Session,
                request.OriginCursor!.Session.SceneId, request.OriginCursor.Session.SceneRevision, "altered-runtime"), 0) },
            restored with { IdentifiedEvents = [new("first-event", "turn:metric:ammo:-2"), restored.IdentifiedEvents![1]] },
            restored with { IdentifiedEvents = [new("first-event", " " + Text), restored.IdentifiedEvents![1]] },
            restored with { IdentifiedEvents = restored.IdentifiedEvents!.Reverse().ToArray() },
            restored with { IdentifiedEvents = [new("different-event", Text), restored.IdentifiedEvents![1]] }
        })
            await ThrowsAsync<ArgumentException>(() => Create(root).Service.ReplayClientQueueAsync(Session,
                PlaySurfaceRole.Player, altered, "owner-a"));
        Assert(await StoredQueueAsync(root) == before, "altered retries must preserve stored bytes after restart");
        // A batch cannot combine an accepted event from one observed sequence with a new action at another.
        var mixed = Batch(await OriginAsync(root), "mixed", "first-event", "new-event");
        var afterObservation = await StoredQueueAsync(root);
        await ThrowsAsync<ArgumentException>(() => Create(root).Service.ReplayClientQueueAsync(Session,
            PlaySurfaceRole.Player, mixed, "owner-a"));
        Assert(await StoredQueueAsync(root) == afterObservation, "altered identity and mixed origins must not mutate receipts");
    }

    private static void AssertRejected(PlayTurnCompanionQueueStatusResponse response)
        => Assert(!response.Accepted && response.Stale && !response.RetrySafe
            && response.AcceptedEventCount == 0 && response.AcknowledgedEventIds is null && response.AcknowledgedBatchId is null,
            "stale or unknown origin must remain unacknowledged for review");

    private static async Task<(string Ledger, string Checkpoint)> StoredQueueAsync(string root)
    {
        var store = new FileSystemBrowserKeyValueStore(root);
        return ((await store.GetAsync<JsonElement>(PlayBrowserStateKeys.Ledger(Session))).GetRawText(),
            (await store.GetAsync<JsonElement>(PlayBrowserStateKeys.Checkpoint(Session))).GetRawText());
    }

    private sealed class BeforeReplayAppendStore(IPlayEventLogStore inner, Func<Task> beforeAppend) : IPlayEventLogStore
    {
        public async Task<PlayReplayAppendResult> AppendReplayBatchWithOutcomeAsync(string sessionId, string sceneId, string sceneRevision,
            string runtimeFingerprint, string scope, PlayReplayBatch batch, long appliedThroughSequence, CancellationToken cancellationToken = default)
        {
            await beforeAppend();
            return await inner.AppendReplayBatchWithOutcomeAsync(sessionId, sceneId, sceneRevision, runtimeFingerprint,
                scope, batch, appliedThroughSequence, cancellationToken);
        }
        public Task<OfflineLedgerEnvelope?> GetExistingAsync(string sessionId, CancellationToken cancellationToken = default)
            => inner.GetExistingAsync(sessionId, cancellationToken);
        public Task<OfflineLedgerEnvelope> GetOrCreateAsync(string sessionId, string sceneId, string sceneRevision,
            string runtimeFingerprint, CancellationToken cancellationToken = default)
            => inner.GetOrCreateAsync(sessionId, sceneId, sceneRevision, runtimeFingerprint, cancellationToken);
        public Task<OfflineLedgerEnvelope> AppendPendingEventsAsync(string sessionId, string sceneId, string sceneRevision,
            string runtimeFingerprint, IEnumerable<string> pendingEvents, long lastKnownSequence, CancellationToken cancellationToken = default)
            => inner.AppendPendingEventsAsync(sessionId, sceneId, sceneRevision, runtimeFingerprint, pendingEvents, lastKnownSequence, cancellationToken);
        public Task<OfflineLedgerEnvelope> AcknowledgePendingEventsAsync(string sessionId, int acceptedEventCount,
            CancellationToken cancellationToken = default) => inner.AcknowledgePendingEventsAsync(sessionId, acceptedEventCount, cancellationToken);
    }

    private static PlayTurnCompanionReplayRequest Batch(EngineSessionCursor origin, string batchId, params string[] ids)
        => new(BatchId: batchId, IdentifiedEvents: ids.Select(id => new PlayReplayEvent(id, Text)).ToArray(), OriginCursor: origin);

    private static async Task<EngineSessionCursor> OriginAsync(string root, string sessionId = Session)
    {
        var store = new FileSystemBrowserKeyValueStore(root);
        var resume = await PlayWebApplication.ResolveResumeStateAsync(sessionId,
            new BrowserSessionEventLogStore(store), new BrowserSessionOfflineCacheService(store), default);
        return new EngineSessionCursor(resume.Session, Math.Max(resume.Ledger.LastKnownSequence,
            resume.Checkpoint?.AppliedThroughSequence ?? 0));
    }

    private static (PlayTurnCompanionService Service, BrowserSessionEventLogStore Ledger, BrowserSessionOfflineQueueService Queue) Create(string root)
        => Create(new FileSystemBrowserKeyValueStore(root));

    private static (PlayTurnCompanionService Service, BrowserSessionEventLogStore Ledger, BrowserSessionOfflineQueueService Queue) Create(IBrowserKeyValueStore store)
    {
        var ledger = new BrowserSessionEventLogStore(store);
        var cache = new BrowserSessionOfflineCacheService(store);
        var queue = new BrowserSessionOfflineQueueService(ledger, cache);
        return (new PlayTurnCompanionService(store, ledger, cache, queue), ledger, queue);
    }

    private static void AssertAck(PlayTurnCompanionQueueStatusResponse response, PlayTurnCompanionReplayRequest request)
        => Assert(response.Accepted && response.RetrySafe && response.AcknowledgedBatchId == request.BatchId
            && response.AcknowledgedEventIds!.SequenceEqual(request.IdentifiedEvents!.Select(item => item.EventId)),
            "only the submitted stable identities may be acknowledged");

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static async Task CheckAsync(string name, Func<string, Task> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "chummer-replay-checks", Guid.NewGuid().ToString("N"));
        try { await check(root); Console.WriteLine($"PASS {name}"); }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    private sealed class FailCheckpointStore(IBrowserKeyValueStore inner) : IBrowserKeyValueStore
    {
        private int _checkpointWrites;
        public Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default) => inner.GetAsync<T>(key, cancellationToken);
        public Task SetAsync<T>(string key, T value, CancellationToken cancellationToken = default)
            => key == PlayBrowserStateKeys.Checkpoint(Session) && Interlocked.Increment(ref _checkpointWrites) == 1
                ? throw new IOException("synthetic checkpoint failure") : inner.SetAsync(key, value, cancellationToken);
        public Task RemoveAsync(string key, CancellationToken cancellationToken = default) => inner.RemoveAsync(key, cancellationToken);
        public Task<IReadOnlyList<string>> ListKeysAsync(string prefix, CancellationToken cancellationToken = default) => inner.ListKeysAsync(prefix, cancellationToken);
    }
}
