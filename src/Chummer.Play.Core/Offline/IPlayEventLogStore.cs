using Chummer.Play.Core.PlayApi;

namespace Chummer.Play.Core.Offline;

public interface IPlayEventLogStore
{
    // Replay responses must not migrate or replace queue references on rejection/retry.
    Task<PlayQueueSnapshot?> ReadQueueSnapshotAsync(string sessionId, CancellationToken cancellationToken = default)
        => Task.FromResult<PlayQueueSnapshot?>(null);

    Task<PlayQueueSnapshot?> GetQueueSnapshotAsync(string sessionId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This ledger does not support durable queue snapshots.");

    Task<PlayQueueAcknowledgement> AcknowledgeQueueSnapshotAsync(
        PlaySyncRequest request, string? snapshotToken, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This ledger does not support durable queue snapshots.");

    // Legacy callers lack the opaque reference and cannot authorize settlement.
    // Use AcknowledgeQueueSnapshotAsync with an originally confirmed reference.
    Task<(OfflineLedgerEnvelope Ledger, int AcceptedEventCount)> AcknowledgePendingEventsAsync(
        PlaySyncRequest request,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This ledger does not support version-checked queue acknowledgement.");

    Task<PlayReplayAppendResult> AppendReplayBatchWithOutcomeAsync(
        string sessionId, string sceneId, string sceneRevision, string runtimeFingerprint,
        string scope, PlayReplayBatch batch, long appliedThroughSequence,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This ledger does not support origin-bound replay outcomes.");

    Task<OfflineLedgerEnvelope> AppendReplayBatchAsync(
        string sessionId, string sceneId, string sceneRevision, string runtimeFingerprint,
        string scope, PlayReplayBatch batch, long appliedThroughSequence,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This ledger does not support durable replay identities.");

    Task<OfflineLedgerEnvelope> GetOrCreateAsync(
        string sessionId,
        string sceneId,
        string sceneRevision,
        string runtimeFingerprint,
        CancellationToken cancellationToken = default
    );

    Task<OfflineLedgerEnvelope?> GetExistingAsync(
        string sessionId,
        CancellationToken cancellationToken = default
    );

    Task<OfflineLedgerEnvelope> AppendPendingEventsAsync(
        string sessionId,
        string sceneId,
        string sceneRevision,
        string runtimeFingerprint,
        IEnumerable<string> pendingEvents,
        long lastKnownSequence,
        CancellationToken cancellationToken = default
    );

    Task<OfflineLedgerEnvelope> AcknowledgePendingEventsAsync(
        string sessionId,
        int acceptedEventCount,
        CancellationToken cancellationToken = default
    );
}
