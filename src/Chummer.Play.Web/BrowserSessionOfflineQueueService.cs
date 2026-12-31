using Chummer.Play.Core.Offline;
using Chummer.Play.Core.PlayApi;
using Chummer.Play.Core.Sync;
using System.Collections.Concurrent;

namespace Chummer.Play.Web;

public sealed class BrowserSessionOfflineQueueService
    : IPlayOfflineQueueService, IPlayQueueSnapshotService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> SessionEnqueueLocks = new(StringComparer.Ordinal);
    private readonly IPlayEventLogStore _eventLogStore;
    private readonly IPlayOfflineCacheService _offlineCacheService;

    public BrowserSessionOfflineQueueService(
        IPlayEventLogStore eventLogStore,
        IPlayOfflineCacheService offlineCacheService
    )
    {
        _eventLogStore = eventLogStore;
        _offlineCacheService = offlineCacheService;
    }

    public async Task<OfflineQueueEnqueueResult> EnqueueAsync(
        EngineSessionCursor cursor,
        string queuedEvent,
        CancellationToken cancellationToken = default
    )
    {
        ValidateCursor(cursor, nameof(cursor));
        ArgumentException.ThrowIfNullOrWhiteSpace(queuedEvent);

        var session = cursor.Session;
        var enqueueLock = GetSessionLock(session.SessionId);
        await enqueueLock.WaitAsync(cancellationToken);
        try
        {
            await EnsureStoredLineageAlignedAsync(session, cancellationToken);
            var ledgerBeforeAppend = await _eventLogStore.GetOrCreateAsync(
                session.SessionId,
                session.SceneId,
                session.SceneRevision,
                session.RuntimeFingerprint,
                cancellationToken
            );
            var nextSequence = Math.Max(ledgerBeforeAppend.LastKnownSequence, cursor.AppliedThroughSequence) + 1;
            var ledger = await _eventLogStore.AppendPendingEventsAsync(
                session.SessionId,
                session.SceneId,
                session.SceneRevision,
                session.RuntimeFingerprint,
                [queuedEvent],
                nextSequence,
                cancellationToken
            );

            var checkpoint = new SyncCheckpoint(
                session.SessionId,
                session.SceneId,
                session.SceneRevision,
                session.RuntimeFingerprint,
                nextSequence,
                DateTimeOffset.UtcNow
            );
            await _offlineCacheService.SetCheckpointAsync(checkpoint, cancellationToken);

            return new OfflineQueueEnqueueResult(ledger, checkpoint, nextSequence);
        }
        finally
        {
            enqueueLock.Release();
        }
    }

    public async Task<OfflineQueueEnqueueResult> EnqueueReplayBatchAsync(
        string sessionId, string scope, PlayReplayBatch batch,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        BrowserSessionEventLogStore.ValidateReplayBatch(batch);
        batch = batch with { Events = batch.Events.ToArray() };
        if (batch.OriginCursor is { } origin && origin.Session.SessionId != sessionId)
            throw new InvalidOperationException("Replay origin belongs to another session.");
        var sessionLock = GetSessionLock(sessionId);
        await sessionLock.WaitAsync(cancellationToken);
        try
        {
            // Read only: replay must not repair/reset lineage before validating the
            // edit's original cursor. The store checks duplicates before freshness.
            var current = await _eventLogStore.GetExistingAsync(sessionId, cancellationToken)
                ?? throw new InvalidOperationException("Replay requires an existing trusted session.");
            var previousCheckpoint = await _offlineCacheService.GetCheckpointAsync(sessionId, cancellationToken);
            var appliedThroughSequence = Math.Max(current.LastKnownSequence, previousCheckpoint?.AppliedThroughSequence ?? 0);
            var result = await _eventLogStore.AppendReplayBatchWithOutcomeAsync(
                sessionId, current.SceneId, current.SceneRevision, current.RuntimeFingerprint,
                scope, batch, appliedThroughSequence, cancellationToken);
            var ledger = result.Ledger;
            bool appended = result.AppendedEventCount > 0;
            var checkpoint = !appended && previousCheckpoint is not null ? previousCheckpoint : new SyncCheckpoint(
                sessionId, ledger.SceneId, ledger.SceneRevision, ledger.RuntimeFingerprint,
                Math.Max(appliedThroughSequence, ledger.LastKnownSequence), DateTimeOffset.UtcNow);
            // A failure here leaves the committed receipt available to the identical retry.
            // An exact accepted retry does not mutate checkpoint or ledger provenance.
            var advanceReceipt = result.AdvanceReceipt;
            if (appended)
            {
                if (_offlineCacheService is BrowserSessionOfflineCacheService browserCache)
                {
                    if (!await browserCache.TryAdvanceReplayCheckpointAsync(checkpoint, cancellationToken))
                        advanceReceipt = null;
                }
                else await _offlineCacheService.SetCheckpointAsync(checkpoint, cancellationToken);
            }
            // Acknowledgement still targets the ledger version, not checkpoint high-water.
            return new OfflineQueueEnqueueResult(ledger, checkpoint, ledger.LastKnownSequence, advanceReceipt);
        }
        finally
        {
            sessionLock.Release();
        }
    }

    public async Task<OfflineQueueSyncResult> SyncReplayAsync(
        PlaySyncRequest request,
        CancellationToken cancellationToken = default
    )
        => (await SyncSnapshotAsync(request, null, cancellationToken)).Result;

    public async Task<PlayQueueSyncResult> SyncSnapshotAsync(
        PlaySyncRequest request, string? snapshotToken, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateCursor(request.Cursor, nameof(request.Cursor));
        ValidatePendingEvents(request.PendingEvents);

        var requestSession = request.Cursor.Session;
        var sessionLock = GetSessionLock(requestSession.SessionId);
        await sessionLock.WaitAsync(cancellationToken);
        try
        {
            await EnsureStoredLineageAlignedAsync(requestSession, cancellationToken);
            var acknowledgement = await _eventLogStore.AcknowledgeQueueSnapshotAsync(
                request, snapshotToken, cancellationToken);
            var acknowledgedLedger = acknowledgement.Ledger;
            var previousCheckpoint = await _offlineCacheService.GetCheckpointAsync(requestSession.SessionId, cancellationToken);
            var nextSequence = Math.Max(acknowledgedLedger.LastKnownSequence, previousCheckpoint?.AppliedThroughSequence ?? 0);
            var checkpoint = new SyncCheckpoint(
                requestSession.SessionId,
                requestSession.SceneId,
                requestSession.SceneRevision,
                requestSession.RuntimeFingerprint,
                nextSequence,
                DateTimeOffset.UtcNow
            );
            await _offlineCacheService.SetCheckpointAsync(checkpoint, cancellationToken);

            return new PlayQueueSyncResult(
                new OfflineQueueSyncResult(acknowledgedLedger, checkpoint, acknowledgedLedger.LastKnownSequence,
                    acknowledgement.AcceptedEventCount), acknowledgement.SnapshotMatched, acknowledgement.Snapshot);
        }
        finally
        {
            sessionLock.Release();
        }
    }

    internal static SemaphoreSlim GetSessionLock(string sessionId) =>
        SessionEnqueueLocks.GetOrAdd(sessionId, static _ => new SemaphoreSlim(1, 1));

    private async Task EnsureStoredLineageAlignedAsync(EngineSessionEnvelope session, CancellationToken cancellationToken)
    {
        var currentLedger = await _eventLogStore.GetExistingAsync(session.SessionId, cancellationToken);
        var checkpoint = await _offlineCacheService.GetCheckpointAsync(session.SessionId, cancellationToken);
        if (!SessionLineage.IsStoredLineageAligned(session, checkpoint, currentLedger))
        {
            throw new InvalidOperationException(
                $"Stored lineage is stale for session '{session.SessionId}'. Reconnect before mutating the offline queue."
            );
        }
    }

    private static void ValidatePendingEvents(IReadOnlyList<string>? pendingEvents)
    {
        if (pendingEvents is null)
        {
            throw new ArgumentException("pending events payload is required.", nameof(pendingEvents));
        }

        for (var i = 0; i < pendingEvents.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(pendingEvents[i]))
            {
                throw new ArgumentException("pending events cannot contain blank values.", nameof(pendingEvents));
            }
        }
    }

    private static void ValidateCursor(EngineSessionCursor cursor, string paramName)
    {
        ArgumentNullException.ThrowIfNull(cursor, paramName);
        if (cursor.AppliedThroughSequence < 0)
        {
            throw new ArgumentOutOfRangeException(paramName, cursor.AppliedThroughSequence, "Applied-through sequence cannot be negative.");
        }

        var session = cursor.Session;
        ArgumentNullException.ThrowIfNull(session, $"{paramName}.Session");
        if (string.IsNullOrWhiteSpace(session.SessionId))
        {
            throw new ArgumentException("Session id is required.", $"{paramName}.Session.SessionId");
        }

        if (string.IsNullOrWhiteSpace(session.SceneId))
        {
            throw new ArgumentException("Scene id is required.", $"{paramName}.Session.SceneId");
        }

        if (string.IsNullOrWhiteSpace(session.SceneRevision))
        {
            throw new ArgumentException("Scene revision is required.", $"{paramName}.Session.SceneRevision");
        }

        if (string.IsNullOrWhiteSpace(session.RuntimeFingerprint))
        {
            throw new ArgumentException("Runtime fingerprint is required.", $"{paramName}.Session.RuntimeFingerprint");
        }
    }
}
