using Chummer.Play.Core.Application;
using Chummer.Play.Core.Offline;
using Chummer.Play.Core.PlayApi;
using Chummer.Play.Core.Sync;
using Chummer.Play.Web;
using Chummer.Play.Web.BrowserState;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Text;
using System.Text.Json;

internal static class CompanionAcknowledgementChecks
{
    private const string Session = "synthetic-acknowledgement-session";
    private const string Scope = "Player:owner-a";
    private const string Text = "turn:metric:ammo:-1";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task RunAsync()
    {
        await CheckAsync("DelayedAcknowledgementKeepsSameTextEvent", root => DelayedAcknowledgementAsync(root, Text));
        await CheckAsync("DelayedAcknowledgementKeepsDistinctTextEvent", root => DelayedAcknowledgementAsync(root, "turn:metric:ammo:-2"));
        await CheckAsync(nameof(PartialAcknowledgementAsync), PartialAcknowledgementAsync);
        await CheckAsync(nameof(UnversionedLegacyAppendAsync), UnversionedLegacyAppendAsync);
        await CheckAsync(nameof(FutureSnapshotAsync), FutureSnapshotAsync);
        await CheckAsync(nameof(CompanionUsesLedgerVersionAsync), CompanionUsesLedgerVersionAsync);
        await CheckAsync(nameof(CheckpointMonotonicityAndResetAsync), CheckpointMonotonicityAndResetAsync);
        await CheckAsync(nameof(ConcurrentLedgerMutationAsync), ConcurrentLedgerMutationAsync);
        await CheckAsync(nameof(FailedAcknowledgementAsync), FailedAcknowledgementAsync);
        await CheckAsync(nameof(EndpointRetriesOriginalSnapshotAsync), EndpointRetriesOriginalSnapshotAsync);
        await CheckAsync("PlainLegacyDiskHistory", root => LegacyDiskHistoryAsync(root, false));
        await CheckAsync("WrappedLegacyDiskHistory", root => LegacyDiskHistoryAsync(root, true));
        await CheckAsync(nameof(SyncEndpointReportsAuthoritativeVersionAsync), SyncEndpointReportsAuthoritativeVersionAsync);
        await CheckAsync(nameof(ApiClientCarriesOriginalReferenceAsync), ApiClientCarriesOriginalReferenceAsync);
        await CheckAsync(nameof(AcknowledgementCheckpointFailureAsync), AcknowledgementCheckpointFailureAsync);
    }

    private static async Task DelayedAcknowledgementAsync(string root, string nextText)
    {
        var firstBatch = await BoundAsync(root, new PlayReplayBatch("batch-a", [new("event-a", Text)]));
        var first = await Create(root).Queue.EnqueueReplayBatchAsync(Session, Scope, firstBatch);
        var oldSnapshot = await ConfirmAsync(root, first.Ledger);
        var settled = await SyncAsync(root, oldSnapshot);
        Assert(settled.AcceptedEventCount == 1 && settled.Ledger.PendingEvents.Count == 0, "setup must settle A");

        var nextBatch = await BoundAsync(root, new PlayReplayBatch("batch-b", [new("event-b", nextText)]));
        var next = await Create(root).Queue.EnqueueReplayBatchAsync(Session, Scope, nextBatch);
        Assert(first.AppliedThroughSequence == 1 && next.AppliedThroughSequence == 2, "distinct batches must advance the version");
        var delayed = await SyncAsync(root, oldSnapshot);
        Assert(delayed.AcceptedEventCount == 0 && delayed.AppliedThroughSequence == 2,
            "a delayed snapshot must not acknowledge a newer batch, regardless of text");
        var reopened = await AssertPendingAsync(root, nextText);
        Assert(reopened.LastKnownSequence == 2 && reopened.UpdatedAtUtc == next.Ledger.UpdatedAtUtc &&
            reopened.LastSyncedAtUtc == next.Ledger.LastSyncedAtUtc, "rejected acknowledgement must retain ledger provenance");
        var retry = await Create(root).Queue.EnqueueReplayBatchAsync(Session, Scope, nextBatch);
        Assert(retry.Ledger.PendingEvents.SequenceEqual([nextText]) && retry.AppliedThroughSequence == 2,
            "retrying B must preserve its pending event without duplication");
        var fresh = await SyncAsync(root, await ConfirmAsync(root, retry.Ledger));
        Assert(fresh.AcceptedEventCount == 1 && fresh.Ledger.PendingEvents.Count == 0, "a fresh snapshot must settle B");
        var retryAfterAck = await Create(root).Queue.EnqueueReplayBatchAsync(Session, Scope, nextBatch);
        Assert(retryAfterAck.Ledger.PendingEvents.Count == 0 && retryAfterAck.AppliedThroughSequence == 2,
            "B's durable receipt must survive valid acknowledgement");
    }

    private static async Task PartialAcknowledgementAsync(string root)
    {
        var batch = await BoundAsync(root, new PlayReplayBatch("partial-batch",
            [new("event-1", Text), new("event-2", Text), new("event-3", "tail")]));
        var queued = await Create(root).Queue.EnqueueReplayBatchAsync(Session, Scope, batch);
        var incomplete = await SyncAsync(root, await ConfirmAsync(root, queued.Ledger, [Text]));
        Assert(incomplete.AcceptedEventCount == 0 && incomplete.Ledger.PendingEvents.Count == 3,
            "a text-only subset cannot identify which repeated action was submitted");
        var partialSnapshot = await ConfirmAsync(root, queued.Ledger, [Text, "unmatched", "tail"]);
        var partial = await SyncAsync(root, partialSnapshot);
        Assert(partial.AcceptedEventCount == 1 && partial.Ledger.PendingEvents.SequenceEqual([Text, "tail"]),
            "a current complete snapshot must acknowledge only its matching prefix");
        Assert(partial.Ledger.LastAcceptedEventCount == 1 && partial.Ledger.LastSyncedAtUtc is not null,
            "partial acknowledgement must retain its exact provenance");
        Assert((await SyncAsync(root, partialSnapshot)).AcceptedEventCount == 0,
            "partial acknowledgement retry must not consume the next same-text action");
        await AssertPendingAsync(root, Text, "tail");
        var retry = await Create(root).Queue.EnqueueReplayBatchAsync(Session, Scope, batch);
        Assert(retry.Ledger.PendingEvents.SequenceEqual([Text, "tail"]), "batch retry must not resurrect its acknowledged prefix");
        var fresh = await SyncAsync(root, await ConfirmAsync(root, retry.Ledger));
        Assert(fresh.AcceptedEventCount == 2 && fresh.Ledger.PendingEvents.Count == 0,
            "a refreshed suffix must remain acknowledgeable at the same append sequence");
    }

    private static async Task UnversionedLegacyAppendAsync(string root)
    {
        var first = await Create(root).Ledger.AppendPendingEventsAsync(Session, "scene", "revision", "runtime", [Text], 1);
        var snapshot = await ConfirmAsync(root, first);
        Assert((await SyncAsync(root, snapshot)).AcceptedEventCount == 1,
            "a confirmed snapshot must remain acknowledgeable");
        await Create(root).Ledger.AppendPendingEventsAsync(Session, "scene", "revision", "runtime", [Text], 1);
        var delayed = await SyncAsync(root, snapshot);
        Assert(delayed.AcceptedEventCount == 0, "same-sequence legacy append must persist an ambiguity fence across reopen");
        await AssertPendingAsync(root, Text);
        Assert((await Create(root).Queue.SyncReplayAsync(Snapshot(delayed.Ledger))).AcceptedEventCount == 0,
            "rereading legacy text without a token must not invent settlement authority");
        var status = await Create(root).Service.AcknowledgePendingQueueAsync(Session, PlaySurfaceRole.Player);
        Assert(!status.Accepted && status.Stale && status.PendingQueueCount == 1,
            "companion must expose rejected settlement while retaining ambiguous legacy work");
        var advanced = await Create(root).Queue.EnqueueAsync(snapshot.Request.Cursor, "next-action");
        Assert(advanced.AppliedThroughSequence == 2, "normal queue append must establish a new version");
        Assert((await SyncAsync(root, await ConfirmAsync(root, advanced.Ledger))).AcceptedEventCount == 2,
            "a complete snapshot at a new version may settle retained legacy data");
        await AssertPendingAsync(root);
    }

    private static async Task FutureSnapshotAsync(string root)
    {
        var queued = await Create(root).Queue.EnqueueReplayBatchAsync(Session, Scope,
            await BoundAsync(root, new PlayReplayBatch("future-batch", [new("future-event", Text)])));
        var future = new PlaySyncRequest(new EngineSessionCursor(Snapshot(queued.Ledger).Cursor.Session, 100), [Text]);
        var confirmed = await ConfirmAsync(root, queued.Ledger);
        var rejected = await SyncAsync(root, confirmed with { Request = future });
        Assert(rejected.AcceptedEventCount == 0 && rejected.AppliedThroughSequence == 1,
            "an unobserved future version must not acknowledge events or advance the checkpoint");
        await AssertPendingAsync(root, Text);
    }

    private static async Task ConcurrentLedgerMutationAsync(string root)
    {
        var queued = await Create(root).Queue.EnqueueReplayBatchAsync(Session, Scope,
            await BoundAsync(root, new PlayReplayBatch("race-batch", [new("race-event", Text)])));
        TaskCompletionSource beforeCommit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new BrowserSessionEventLogStore(new FileSystemBrowserKeyValueStore(root, async _ =>
        {
            beforeCommit.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }));
        var ledger = queued.Ledger;
        var confirmed = await ConfirmAsync(root, ledger);
        var append = writer.AppendPendingEventsAsync(Session, ledger.SceneId, ledger.SceneRevision,
            ledger.RuntimeFingerprint, ["newer-action"], 2);
        Task<PlayQueueAcknowledgement>? acknowledgement = null;
        try
        {
            await beforeCommit.Task.WaitAsync(TimeSpan.FromSeconds(10));
            acknowledgement = Create(root).Ledger.AcknowledgeQueueSnapshotAsync(confirmed.Request, confirmed.Reference.Token);
            Assert(!acknowledgement.IsCompleted, "guarded acknowledgement must share the mutation lock across store instances");
        }
        finally
        {
            release.TrySetResult();
            await append;
        }
        Assert((await acknowledgement!.WaitAsync(TimeSpan.FromSeconds(10))).AcceptedEventCount == 0,
            "version comparison must observe the committed competing append before trimming");
        await AssertPendingAsync(root, Text, "newer-action");
    }

    private static async Task CompanionUsesLedgerVersionAsync(string root)
    {
        var batch = await BoundAsync(root, new PlayReplayBatch("checkpoint-batch", [new("checkpoint-event", Text)]));
        var queued = await Create(root).Queue.EnqueueReplayBatchAsync(Session, Scope, batch);
        var ledger = queued.Ledger;
        var cache = new BrowserSessionOfflineCacheService(new FileSystemBrowserKeyValueStore(root));
        await cache.SetCheckpointAsync(new SyncCheckpoint(Session, ledger.SceneId, ledger.SceneRevision,
            ledger.RuntimeFingerprint, 100, DateTimeOffset.UtcNow));
        var retry = await Create(root).Queue.EnqueueReplayBatchAsync(Session, Scope, batch);
        Assert(retry.Checkpoint.AppliedThroughSequence == 100 && retry.AppliedThroughSequence == 1
            && retry.Ledger.LastKnownSequence == 1 && retry.Ledger.PendingEvents.SequenceEqual([Text]),
            "duplicate retry before acknowledgement must retain checkpoint 100 and ledger version 1 without duplicating work");
        var restartedCache = new BrowserSessionOfflineCacheService(new FileSystemBrowserKeyValueStore(root));
        Assert((await restartedCache.GetCheckpointAsync(Session))!.AppliedThroughSequence == 100
            && (await AssertPendingAsync(root, Text)).LastKnownSequence == 1,
            "checkpoint 100 and ledger version 1 must survive a fresh service/store instance");
        var status = await Create(root).Service.GetQueueStatusAsync(Session, PlaySurfaceRole.Player);
        Assert(status.QueueSnapshot!.LastKnownSequence == 1, "queue acknowledgement must still review ledger version 1");
        var result = await Create(root).Service.AcknowledgePendingQueueAsync(Session, PlaySurfaceRole.Player,
            request: new(status.QueueSnapshot));
        Assert(result.Accepted && !result.Stale && result.AcceptedEventCount == 1,
            "companion must bind acknowledgement to the ledger version even when the checkpoint is ahead");
        Assert((await cache.GetCheckpointAsync(Session))!.AppliedThroughSequence == 100,
            "valid acknowledgement must preserve the checkpoint high-water mark");
        await AssertPendingAsync(root);
        var next = await Create(root).Queue.EnqueueReplayBatchAsync(Session, Scope,
            await BoundAsync(root, new PlayReplayBatch("checkpoint-next-batch", [new("checkpoint-next-event", Text)])));
        Assert(next.AppliedThroughSequence == 101 && next.Checkpoint.AppliedThroughSequence == 101
            && (await AssertPendingAsync(root, Text)).LastKnownSequence == 101,
            "the next distinct event must advance from checkpoint 100 to 101");
    }

    private static async Task CheckpointMonotonicityAndResetAsync(string root)
    {
        var store = new FileSystemBrowserKeyValueStore(root);
        var cache = new BrowserSessionOfflineCacheService(store);
        var high = new SyncCheckpoint(Session, "scene", "revision", "runtime", 100, DateTimeOffset.UtcNow);
        await cache.SetCheckpointAsync(high);
        await new BrowserSessionOfflineCacheService(new FileSystemBrowserKeyValueStore(root))
            .SetCheckpointAsync(high with { AppliedThroughSequence = 1 });
        Assert(await cache.GetCheckpointAsync(Session) == high,
            "a delayed same-lineage write must preserve the checkpoint and its provenance");
        foreach (var reset in new[]
        {
            high with { SceneId = "other-scene", AppliedThroughSequence = 0 },
            high with { SceneRevision = "other-revision", AppliedThroughSequence = 0 },
            high with { ProjectionFingerprint = "other-runtime", AppliedThroughSequence = 0 }
        })
        {
            await cache.SetCheckpointAsync(high);
            await cache.SetCheckpointAsync(reset);
            Assert(await cache.GetCheckpointAsync(Session) == reset, "changed lineage must allow a fresh checkpoint");
        }
        await cache.SetCheckpointAsync(high);
        var otherSession = high with { SessionId = "another-session", AppliedThroughSequence = 0 };
        await cache.SetCheckpointAsync(otherSession);
        Assert(await cache.GetCheckpointAsync(Session) == high
            && await cache.GetCheckpointAsync(otherSession.SessionId) == otherSession,
            "checkpoint high-water must remain session-scoped");
        await store.RemoveAsync(PlayBrowserStateKeys.Checkpoint(Session));
        var cleared = high with { AppliedThroughSequence = 0 };
        await cache.SetCheckpointAsync(cleared);
        Assert(await cache.GetCheckpointAsync(Session) == cleared, "explicit removal must retain its reset boundary");
    }

    private static async Task FailedAcknowledgementAsync(string root)
    {
        var batch = await BoundAsync(root, new PlayReplayBatch("failure-batch", [new("failure-event", Text)]));
        var queued = await Create(root).Queue.EnqueueReplayBatchAsync(Session, Scope, batch);
        var snapshot = await ConfirmAsync(root, queued.Ledger);
        var failing = new BrowserSessionEventLogStore(new FileSystemBrowserKeyValueStore(root,
            _ => throw new IOException("synthetic acknowledgement failure")));
        try
        {
            await failing.AcknowledgeQueueSnapshotAsync(snapshot.Request, snapshot.Reference.Token);
            throw new InvalidOperationException("Expected acknowledgement commit failure");
        }
        catch (IOException) { }
        await AssertPendingAsync(root, Text);
        Assert((await SyncAsync(root, snapshot)).AcceptedEventCount == 1,
            "retry after failed commit must acknowledge the original snapshot");
        Assert((await SyncAsync(root, snapshot)).AcceptedEventCount == 0,
            "retry after successful commit must be a no-op");
        Assert((await Create(root).Queue.EnqueueReplayBatchAsync(Session, Scope, batch)).Ledger.PendingEvents.Count == 0,
            "acknowledgement failure and recovery must preserve durable replay receipts");
    }

    private static async Task<EngineSessionCursor> OriginAsync(string root)
    {
        var store = new FileSystemBrowserKeyValueStore(root);
        var resume = await PlayWebApplication.ResolveResumeStateAsync(Session,
            new BrowserSessionEventLogStore(store), new BrowserSessionOfflineCacheService(store), default);
        return new EngineSessionCursor(resume.Session, Math.Max(resume.Ledger.LastKnownSequence,
            resume.Checkpoint?.AppliedThroughSequence ?? 0));
    }

    private static async Task<PlayReplayBatch> BoundAsync(string root, PlayReplayBatch batch)
        => batch with { OriginCursor = await OriginAsync(root) };

    private sealed record ConfirmedRequest(PlaySyncRequest Request, PlayQueueSnapshot Reference);

    private static async Task EndpointRetriesOriginalSnapshotAsync(string root)
    {
        await using var app = BuildEndpointApp(root);
        var service = app.Services.GetRequiredService<PlayTurnCompanionService>();
        var batchA = new PlayTurnCompanionReplayRequest(BatchId: "post-a", IdentifiedEvents: [new("post-event-a", Text)], OriginCursor: await OriginAsync(root));
        await service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player, batchA, "owner-a");
        var status = (await EndpointAsync(app, "GET", "/api/play/turn-companion/{sessionId}/queue-status"))
            .Deserialize<PlayTurnCompanionQueueStatusResponse>(JsonOptions)!;
        var request = new PlayTurnCompanionAcknowledgementRequest(status.QueueSnapshot);
        var first = (await EndpointAsync(app, "POST", "/api/play/turn-companion/{sessionId}/acknowledge", request))
            .Deserialize<PlayTurnCompanionQueueStatusResponse>(JsonOptions)!;
        Assert(first.Accepted && first.AcceptedEventCount == 1, "mapped POST must acknowledge the confirmed A snapshot");
        // Lose the first reply. B arrives before the identical POST is retried.
        var batchB = new PlayTurnCompanionReplayRequest(BatchId: "post-b", IdentifiedEvents: [new("post-event-b", Text)], OriginCursor: await OriginAsync(root));
        await service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player, batchB, "owner-a");
        var retry = (await EndpointAsync(app, "POST", "/api/play/turn-companion/{sessionId}/acknowledge", request))
            .Deserialize<PlayTurnCompanionQueueStatusResponse>(JsonOptions)!;
        Assert(!retry.Accepted && retry.Stale && retry.AcceptedEventCount == 0 && retry.PendingQueueCount == 1,
            "identical POST must not resnapshot and settle B");
        await AssertPendingAsync(root, Text);
        var missing = (await EndpointAsync(app, "POST", "/api/play/turn-companion/{sessionId}/acknowledge"))
            .Deserialize<PlayTurnCompanionQueueStatusResponse>(JsonOptions)!;
        Assert(!missing.Accepted && missing.Stale && missing.QueueSnapshot is not null,
            "bodyless legacy POST must retain work and return a refresh reference");
        Assert(!missing.Message.Contains(Session, StringComparison.Ordinal)
            && !missing.Message.Contains(missing.QueueSnapshot!.Token, StringComparison.Ordinal),
            "diagnostics must not expose private session identifiers or snapshot tokens");
        var observer = (await EndpointAsync(app, "POST", "/api/play/turn-companion/{sessionId}/acknowledge",
            new PlayTurnCompanionAcknowledgementRequest(missing.QueueSnapshot), role: "Observer"))
            .Deserialize<PlayTurnCompanionQueueStatusResponse>(JsonOptions)!;
        Assert(!observer.Accepted && observer.QueueSnapshot is null, "observer must neither settle nor receive a mutation reference");
        var fresh = (await EndpointAsync(app, "POST", "/api/play/turn-companion/{sessionId}/acknowledge",
            new PlayTurnCompanionAcknowledgementRequest(missing.QueueSnapshot)))
            .Deserialize<PlayTurnCompanionQueueStatusResponse>(JsonOptions)!;
        Assert(fresh.Accepted && fresh.AcceptedEventCount == 1, "explicitly refreshed B snapshot must settle");
        await service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player, batchA, "owner-a");
        await service.ReplayClientQueueAsync(Session, PlaySurfaceRole.Player, batchB, "owner-a");
        await AssertPendingAsync(root);
    }

    private static async Task LegacyDiskHistoryAsync(string root, bool wrapped)
    {
        // Actual old on-disk JSON: A was acknowledged, then identical B appended
        // at the SAME sequence before upgrade. Neither new field exists.
        const string ledgerJson = """
            {"sessionId":"synthetic-acknowledgement-session","sceneId":"scene","sceneRevision":"revision",
             "runtimeFingerprint":"runtime","pendingEvents":["turn:metric:ammo:-1"],"lastKnownSequence":1,
             "updatedAtUtc":"2026-01-02T00:00:00Z","lastSyncedAtUtc":"2026-01-01T00:00:00Z","lastAcceptedEventCount":1}
            """;
        var json = wrapped ? """
            {"replayFormatVersion":1,"ledger":
            """ + ledgerJson + """
            ,"replayBatches":[{"scope":"Player:owner-a","batch":{"batchId":"old-a","events":[{"eventId":"old-event-a","text":"turn:metric:ammo:-1"}]}},
                             {"scope":"Player:owner-a","batch":{"batchId":"old-b","events":[{"eventId":"old-event-b","text":"turn:metric:ammo:-1"}]}}]}
            """ : ledgerJson;
        using var document = JsonDocument.Parse(json);
        await new FileSystemBrowserKeyValueStore(root).SetAsync(PlayBrowserStateKeys.Ledger(Session), document.RootElement);
        var before = (await Create(root).Ledger.GetExistingAsync(Session))!;
        var failedMigration = new BrowserSessionEventLogStore(new FileSystemBrowserKeyValueStore(root,
            _ => throw new IOException("synthetic migration failure")));
        try
        {
            await failedMigration.GetQueueSnapshotAsync(Session);
            throw new InvalidOperationException("Expected synthetic migration failure");
        }
        catch (IOException) { }
        var originalJson = await new FileSystemBrowserKeyValueStore(root).GetAsync<JsonElement>(PlayBrowserStateKeys.Ledger(Session));
        Assert(!originalJson.TryGetProperty("queueSnapshotToken", out _), "failed upgrade must not publish a phantom reference");
        await AssertPendingAsync(root, Text);
        var oldRequest = Snapshot(before);
        var delayed = await Create(root).Queue.SyncReplayAsync(oldRequest);
        Assert(delayed.AcceptedEventCount == 0, "pre-upgrade A request must never consume same-text B");
        var retained = await AssertPendingAsync(root, Text);
        Assert(retained.UpdatedAtUtc == before.UpdatedAtUtc && retained.LastSyncedAtUtc == before.LastSyncedAtUtc
            && retained.LastAcceptedEventCount == before.LastAcceptedEventCount && retained.LastKnownSequence == 1,
            "migration must preserve exact legacy ledger provenance");
        var status = await Create(root).Service.GetQueueStatusAsync(Session, PlaySurfaceRole.Player);
        var reference = status.QueueSnapshot!;
        Assert(reference == await Create(root).Ledger.GetQueueSnapshotAsync(Session), "clean refresh identity must survive reopen");
        var migrated = await new FileSystemBrowserKeyValueStore(root).GetAsync<JsonElement>(PlayBrowserStateKeys.Ledger(Session));
        Assert(migrated.GetProperty("syncVersionAmbiguous").GetBoolean(), "missing legacy ambiguity flag must default to fenced");
        Assert(migrated.GetProperty("replayBatches").GetArrayLength() == (wrapped ? 2 : 0),
            "migration must preserve existing receipts without inventing event identities");
        Assert((await Create(root).Queue.SyncReplayAsync(oldRequest)).AcceptedEventCount == 0,
            "legacy retry remains fenced even after a clean refresh");
        var fresh = await Create(root).Service.AcknowledgePendingQueueAsync(Session, PlaySurfaceRole.Player,
            request: new(reference));
        Assert(fresh.Accepted && fresh.AcceptedEventCount == 1, "durably refreshed legacy B must be usable without an extra append");
        if (wrapped)
        {
            await Create(root).Queue.EnqueueReplayBatchAsync(Session, Scope, new("old-a", [new("old-event-a", Text)]));
            await Create(root).Queue.EnqueueReplayBatchAsync(Session, Scope, new("old-b", [new("old-event-b", Text)]));
        }
        await AssertPendingAsync(root);
    }

    private static async Task SyncEndpointReportsAuthoritativeVersionAsync(string root)
    {
        await using var app = BuildEndpointApp(root);
        var queued = await Create(root).Queue.EnqueueReplayBatchAsync(Session, Scope, await BoundAsync(root, new("sync-a", [new("sync-event-a", Text)])));
        var cache = new BrowserSessionOfflineCacheService(new FileSystemBrowserKeyValueStore(root));
        var ledger = queued.Ledger;
        await cache.SetCheckpointAsync(new(Session, ledger.SceneId, ledger.SceneRevision, ledger.RuntimeFingerprint, 100, DateTimeOffset.UtcNow));
        var original = Snapshot(ledger);
        var rejectedJson = await EndpointAsync(app, "POST", PlayApiRoutes.Sync, original);
        var rejected = rejectedJson.Deserialize<PlaySyncResponse>(JsonOptions)!;
        var reference = rejectedJson.GetProperty("queueSnapshot").Deserialize<PlayQueueSnapshot>(JsonOptions)!;
        Assert(!rejected.Accepted && rejected.Stale && rejected.AcceptedEventCount == 0,
            "sync endpoint must propagate missing-identity rejection");
        Assert(rejected.Projection.Cursor.AppliedThroughSequence == 1 && reference.LastKnownSequence == 1
            && rejected.Checkpoint!.AppliedThroughSequence == 100,
            "refresh must expose the usable ledger version separately from checkpoint high-water");
        var future = new PlaySyncRequest(new(original.Cursor.Session, 100), [Text]);
        var futureResponse = (await EndpointAsync(app, "POST", PlayApiRoutes.Sync, future, reference.Token))
            .Deserialize<PlaySyncResponse>(JsonOptions)!;
        Assert(!futureResponse.Accepted && futureResponse.Stale, "an ahead-of-ledger cursor must be rejected even with a token");
        var unmatched = (await EndpointAsync(app, "POST", PlayApiRoutes.Sync,
            new PlaySyncRequest(original.Cursor, ["unmatched-event"]), reference.Token)).Deserialize<PlaySyncResponse>(JsonOptions)!;
        Assert(!unmatched.Accepted && unmatched.Stale && unmatched.AcceptedEventCount == 0,
            "a current version with no matching prefix must propagate rejection");
        var accepted = (await EndpointAsync(app, "POST", PlayApiRoutes.Sync,
            new PlaySyncRequest(rejected.Projection.Cursor, [Text]), reference.Token)).Deserialize<PlaySyncResponse>(JsonOptions)!;
        Assert(accepted.Accepted && !accepted.Stale && accepted.AcceptedEventCount == 1,
            "mapped header and authoritative cursor must allow a refreshed sync");
        await Create(root).Queue.EnqueueReplayBatchAsync(Session, Scope, await BoundAsync(root, new("sync-b", [new("sync-event-b", Text)])));
        var delayed = (await EndpointAsync(app, "POST", PlayApiRoutes.Sync, original, reference.Token))
            .Deserialize<PlaySyncResponse>(JsonOptions)!;
        Assert(!delayed.Accepted && delayed.Stale && delayed.AcceptedEventCount == 0, "sync POST retry must report stale and preserve B");
        await AssertPendingAsync(root, Text);
    }

    private static async Task ApiClientCarriesOriginalReferenceAsync(string root)
    {
        await using var app = BuildEndpointApp(root);
        var handler = new EndpointHttpHandler(app);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://synthetic.invalid") };
        var client = new BrowserSessionApiClient(http);
        var queued = await Create(root).Queue.EnqueueReplayBatchAsync(Session, Scope, await BoundAsync(root, new("client-a", [new("client-event-a", Text)])));
        var request = Snapshot(queued.Ledger);
        var status = await client.GetQueueStatusAsync(Session, PlaySurfaceRole.Player, "owner-a");
        Assert(handler.Reads == 1 && handler.Writes == 0 && status.QueueSnapshot?.PendingEventCount == 1,
            "review must obtain a reference without attempting a sync");
        var legacy = await client.SyncAsync(request);
        Assert(!legacy.Accepted && legacy.Stale && legacy.AcceptedEventCount == 0,
            "the legacy client must never silently acknowledge the current queue");
        await AssertPendingAsync(root, Text);
        var refresh = await client.SyncQueueSnapshotAsync(request, null);
        Assert(!refresh.Response.Accepted && refresh.Response.Stale && refresh.QueueSnapshot is not null,
            "owned client must expose the rejected response's refresh reference");
        Assert(status.QueueSnapshot == refresh.QueueSnapshot, "a refused sync must leave the reviewed queue unchanged");
        var first = await client.SyncQueueSnapshotAsync(request, status.QueueSnapshot);
        Assert(first.Response.Accepted && first.Response.AcceptedEventCount == 1, "owned client must transmit the confirmed reference header");
        await Create(root).Queue.EnqueueReplayBatchAsync(Session, Scope, await BoundAsync(root, new("client-b", [new("client-event-b", Text)])));
        var retry = await client.SyncQueueSnapshotAsync(request, status.QueueSnapshot);
        Assert(handler.Reads == 1 && handler.Writes == 4, "the typed client must not refresh or replay a write automatically");
        Assert(!retry.Response.Accepted && retry.Response.Stale && retry.Response.AcceptedEventCount == 0,
            "owned client retry must retain its originally supplied identity");
        await AssertPendingAsync(root, Text);
    }

    private sealed class EndpointHttpHandler(WebApplication app) : HttpMessageHandler
    {
        public int Reads { get; private set; }
        public int Writes { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken cancellationToken)
        {
            if (message.Method == HttpMethod.Get)
            {
                const string route = "/api/play/turn-companion/{sessionId}/queue-status";
                Assert(message.RequestUri!.PathAndQuery == route.Replace("{sessionId}", Session) + "?role=Player&deviceId=owner-a",
                    "the typed status query must address the selected session, role and device");
                Reads++;
                var status = await EndpointAsync(app, "GET", route);
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(status.GetRawText(), Encoding.UTF8, "application/json")
                };
            }
            Writes++;
            Assert(message.Method == HttpMethod.Post && message.RequestUri!.AbsolutePath == PlayApiRoutes.Sync,
                "synthetic client must only call the sync endpoint");
            var request = JsonSerializer.Deserialize<PlaySyncRequest>(await message.Content!.ReadAsStringAsync(cancellationToken), JsonOptions)!;
            var token = message.Headers.TryGetValues("X-Play-Queue-Snapshot", out var values) ? values.Single() : null;
            var json = await EndpointAsync(app, "POST", PlayApiRoutes.Sync, request, token);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(json.GetRawText(), Encoding.UTF8, "application/json")
            };
        }
    }

    private static async Task AcknowledgementCheckpointFailureAsync(string root)
    {
        var batch = await BoundAsync(root, new PlayReplayBatch("checkpoint-ack-a", [new("checkpoint-ack-event-a", Text)]));
        await Create(root).Queue.EnqueueReplayBatchAsync(Session, Scope, batch);
        var status = await Create(root).Service.GetQueueStatusAsync(Session, PlaySurfaceRole.Player);
        var request = new PlayTurnCompanionAcknowledgementRequest(status.QueueSnapshot);
        var failing = new FailAcknowledgementCheckpointStore(new FileSystemBrowserKeyValueStore(root));
        var eventLog = new BrowserSessionEventLogStore(failing);
        var cache = new BrowserSessionOfflineCacheService(failing);
        var service = new PlayTurnCompanionService(failing, eventLog, cache, new BrowserSessionOfflineQueueService(eventLog, cache));
        try
        {
            await service.AcknowledgePendingQueueAsync(Session, PlaySurfaceRole.Player, request: request);
            throw new InvalidOperationException("Expected synthetic checkpoint failure");
        }
        catch (IOException) { }
        await AssertPendingAsync(root);
        var after = await Create(root).Ledger.GetQueueSnapshotAsync(Session);
        Assert(after!.Token != status.QueueSnapshot!.Token, "ledger acknowledgement must durably rotate its identity before checkpoint failure");
        var retry = await Create(root).Service.AcknowledgePendingQueueAsync(Session, PlaySurfaceRole.Player, request: request);
        Assert(!retry.Accepted && retry.Stale && retry.AcceptedEventCount == 0, "retry must expose already changed snapshot without replay");
        await Create(root).Queue.EnqueueReplayBatchAsync(Session, Scope, batch);
        await AssertPendingAsync(root);
        await Create(root).Queue.EnqueueReplayBatchAsync(Session, Scope, await BoundAsync(root, new("checkpoint-ack-b", [new("checkpoint-ack-event-b", Text)])));
        var delayed = await Create(root).Service.AcknowledgePendingQueueAsync(Session, PlaySurfaceRole.Player, request: request);
        Assert(!delayed.Accepted && delayed.Stale, "checkpoint failure retry must not consume later B");
        await AssertPendingAsync(root, Text);
        var fresh = await Create(root).Service.AcknowledgePendingQueueAsync(Session, PlaySurfaceRole.Player,
            request: new(delayed.QueueSnapshot));
        Assert(fresh.Accepted && fresh.AcceptedEventCount == 1, "checkpoint recovery must leave B settleable");
    }

    private sealed class FailAcknowledgementCheckpointStore(IBrowserKeyValueStore inner) : IBrowserKeyValueStore
    {
        private int _writes;
        public Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default) => inner.GetAsync<T>(key, cancellationToken);
        public Task SetAsync<T>(string key, T value, CancellationToken cancellationToken = default)
            => key == PlayBrowserStateKeys.Checkpoint(Session) && Interlocked.Increment(ref _writes) == 2
                ? throw new IOException("synthetic checkpoint failure") : inner.SetAsync(key, value, cancellationToken);
        public Task RemoveAsync(string key, CancellationToken cancellationToken = default) => inner.RemoveAsync(key, cancellationToken);
        public Task<IReadOnlyList<string>> ListKeysAsync(string prefix, CancellationToken cancellationToken = default) => inner.ListKeysAsync(prefix, cancellationToken);
    }

    private static WebApplication BuildEndpointApp(string root)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Development", ApplicationName = typeof(PlayWebApplication).Assembly.GetName().Name
        });
        builder.Logging.ClearProviders();
        PlayWebApplication.ConfigureServices(builder.Services, builder.Configuration, builder.Environment);
        builder.Services.AddSingleton<IBrowserKeyValueStore>(new FileSystemBrowserKeyValueStore(root));
        var app = builder.Build();
        PlayWebApplication.Configure(app);
        return app;
    }

    // Execute the real mapped handler/binder without sockets, accounts or credentials.
    // Existing boundary regressions separately exercise the authorization middleware.
    private static async Task<JsonElement> EndpointAsync(WebApplication app, string method, string route,
        object? body = null, string? snapshotToken = null, string role = "Player")
    {
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>().Single(item => item.RoutePattern.RawText == route
                && item.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains(method));
        var context = new DefaultHttpContext { RequestServices = app.Services };
        context.Request.Method = method;
        context.Request.Path = route.Replace("{sessionId}", Session);
        context.Request.RouteValues["sessionId"] = Session;
        context.Request.QueryString = new QueryString($"?role={role}&deviceId=owner-a");
        context.Response.Body = new MemoryStream();
        context.SetEndpoint(endpoint);
        if (snapshotToken is not null) context.Request.Headers["X-Play-Queue-Snapshot"] = snapshotToken;
        context.Features.Set<IHttpRequestBodyDetectionFeature>(new BodyDetection(body is not null));
        if (body is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body, JsonOptions));
            context.Request.Body = new MemoryStream(bytes);
            context.Request.ContentLength = bytes.Length;
            context.Request.ContentType = "application/json";
        }
        await endpoint.RequestDelegate!(context);
        Assert(context.Response.StatusCode == 200, "synthetic mapped request must return a JSON result");
        context.Response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(context.Response.Body);
        return json.RootElement.Clone();
    }

    private sealed class BodyDetection(bool canHaveBody) : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => canHaveBody;
    }

    private static async Task<ConfirmedRequest> ConfirmAsync(string root, OfflineLedgerEnvelope ledger, IReadOnlyList<string>? events = null)
        => new(Snapshot(ledger, events), (await Create(root).Ledger.GetQueueSnapshotAsync(Session))!);

    private static async Task<OfflineQueueSyncResult> SyncAsync(string root, ConfirmedRequest confirmed)
        => (await Create(root).Queue.SyncSnapshotAsync(confirmed.Request, confirmed.Reference.Token)).Result;

    private static PlaySyncRequest Snapshot(OfflineLedgerEnvelope ledger, IReadOnlyList<string>? events = null)
        => new(new EngineSessionCursor(new EngineSessionEnvelope(ledger.SessionId, ledger.SceneId,
            ledger.SceneRevision, ledger.RuntimeFingerprint), ledger.LastKnownSequence), events ?? ledger.PendingEvents);

    private static (BrowserSessionEventLogStore Ledger, BrowserSessionOfflineQueueService Queue, PlayTurnCompanionService Service) Create(string root)
    {
        var store = new FileSystemBrowserKeyValueStore(root);
        var ledger = new BrowserSessionEventLogStore(store);
        var cache = new BrowserSessionOfflineCacheService(store);
        var queue = new BrowserSessionOfflineQueueService(ledger, cache);
        return (ledger, queue, new PlayTurnCompanionService(store, ledger, cache, queue));
    }

    private static async Task<OfflineLedgerEnvelope> AssertPendingAsync(string root, params string[] expected)
    {
        var ledger = (await Create(root).Ledger.GetExistingAsync(Session))!;
        Assert(ledger.PendingEvents.SequenceEqual(expected), "pending events must survive reopen in exact order");
        return ledger;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task CheckAsync(string name, Func<string, Task> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "chummer-acknowledgement-checks", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try { await check(root); Console.WriteLine($"PASS {name}"); }
        finally { Directory.Delete(root, true); }
    }
}
