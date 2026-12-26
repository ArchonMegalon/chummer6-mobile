using Chummer.Play.Core.PlayApi;
using Chummer.Play.Core.Sync;

namespace Chummer.Play.Core.Offline;

// Mobile-owned references; the shared engine cursor remains a separate high-water mark.
public sealed record PlayQueueSnapshot(string Token, long LastKnownSequence, int PendingEventCount);

public sealed record PlayQueueAcknowledgement(
    OfflineLedgerEnvelope Ledger, int AcceptedEventCount, bool SnapshotMatched, PlayQueueSnapshot Snapshot);

public sealed record PlayQueueSyncResult(
    OfflineQueueSyncResult Result, bool SnapshotMatched, PlayQueueSnapshot Snapshot);

public interface IPlayQueueSnapshotService
{
    Task<PlayQueueSyncResult> SyncSnapshotAsync(
        PlaySyncRequest request, string? snapshotToken, CancellationToken cancellationToken = default);
}
