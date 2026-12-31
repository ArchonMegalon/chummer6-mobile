using Chummer.Play.Core.Offline;
using Chummer.Play.Core.PlayApi;
using Chummer.Play.Core.Sync;
using Chummer.Play.Web.BrowserState;

namespace Chummer.Play.Web;

public sealed class BrowserSessionEventLogStore : IPlayEventLogStore
{
    private readonly IBrowserKeyValueStore _browserStore;

    public BrowserSessionEventLogStore(IBrowserKeyValueStore browserStore)
    {
        _browserStore = browserStore;
    }

    private static async Task<T> WithLedgerLockAsync<T>(
        string sessionId, Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return await BrowserSessionOfflineCacheService.ExecuteSessionLockedAsync(sessionId, operation, cancellationToken);
    }

    public async Task<(OfflineLedgerEnvelope Ledger, int AcceptedEventCount)> AcknowledgePendingEventsAsync(
        PlaySyncRequest request, CancellationToken cancellationToken = default)
    {
        var result = await AcknowledgeQueueSnapshotAsync(request, null, cancellationToken);
        return (result.Ledger, result.AcceptedEventCount);
    }

    public Task<PlayQueueSnapshot?> GetQueueSnapshotAsync(string sessionId, CancellationToken cancellationToken = default)
        => WithLedgerLockAsync<PlayQueueSnapshot?>(sessionId, async () =>
        {
            var ledger = await GetValidatedExistingAsync(sessionId, cancellationToken);
            return ledger is null ? null : ToSnapshot(await EnsureSnapshotStateAsync(ledger, cancellationToken));
        }, cancellationToken);

    public Task<PlayQueueSnapshot?> ReadQueueSnapshotAsync(string sessionId, CancellationToken cancellationToken = default)
        => WithLedgerLockAsync<PlayQueueSnapshot?>(sessionId, async () =>
        {
            var stored = await ReadReplayStateAsync(sessionId, cancellationToken);
            return stored?.QueueSnapshotToken is null ? null : ToSnapshot(stored);
        }, cancellationToken);

    // Keep response evidence and its opaque queue identity from the same read.
    // Unlike GetQueueSnapshotAsync, this must not migrate a legacy ledger.
    internal Task<(OfflineLedgerEnvelope? Ledger, PlayQueueSnapshot? Snapshot)> ReadReplayViewAsync(
        string sessionId, CancellationToken cancellationToken = default)
        => WithLedgerLockAsync<(OfflineLedgerEnvelope?, PlayQueueSnapshot?)>(sessionId, async () =>
        {
            var stored = await ReadReplayStateAsync(sessionId, cancellationToken);
            return stored is null
                ? (await GetValidatedExistingAsync(sessionId, cancellationToken), null)
                : (stored.Ledger, stored.QueueSnapshotToken is null ? null : ToSnapshot(stored));
        }, cancellationToken);

    public Task<PlayQueueAcknowledgement> AcknowledgeQueueSnapshotAsync(
        PlaySyncRequest request, string? snapshotToken, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Cursor);
        ArgumentNullException.ThrowIfNull(request.Cursor.Session);
        ArgumentNullException.ThrowIfNull(request.PendingEvents);
        if (request.Cursor.AppliedThroughSequence < 0)
            throw new ArgumentOutOfRangeException(nameof(request));
        var pendingEvents = request.PendingEvents.ToArray();
        if (pendingEvents.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Pending events cannot contain blank values.", nameof(request));
        var snapshot = new PlaySyncRequest(request.Cursor, pendingEvents);
        var session = snapshot.Cursor.Session;

        return WithLedgerLockAsync(session.SessionId, async () =>
        {
            var current = await GetValidatedExistingAsync(session.SessionId, cancellationToken)
                ?? await GetOrCreateLockedAsync(session.SessionId, session.SceneId, session.SceneRevision,
                    session.RuntimeFingerprint, cancellationToken);
            if (!SessionLineage.IsLedgerAligned(current, session.SessionId, session.SceneId,
                session.SceneRevision, session.RuntimeFingerprint))
                throw new InvalidOperationException("Queue acknowledgement lost lineage alignment.");

            var stored = await EnsureSnapshotStateAsync(current, cancellationToken);
            if (string.IsNullOrWhiteSpace(snapshotToken)
                || !StringComparer.Ordinal.Equals(snapshotToken, stored.QueueSnapshotToken)
                || !SessionLineage.IsQueueSnapshotCurrent(snapshot, current))
                return new PlayQueueAcknowledgement(current, 0, false, ToSnapshot(stored));

            var accepted = 0;
            while (accepted < pendingEvents.Length &&
                StringComparer.Ordinal.Equals(pendingEvents[accepted], current.PendingEvents[accepted]))
                accepted++;
            if (accepted == 0)
                return new PlayQueueAcknowledgement(current, 0, pendingEvents.Length == 0, ToSnapshot(stored));

            // Comparison and trim share the lock with every ledger mutation, including
            // direct legacy appends and lineage resets, across store instances.
            var updated = await AcknowledgePendingEventsLockedAsync(session.SessionId, accepted, cancellationToken);
            return new PlayQueueAcknowledgement(updated, accepted, true,
                ToSnapshot((await ReadReplayStateAsync(session.SessionId, cancellationToken))!));
        }, cancellationToken);
    }

    public Task<OfflineLedgerEnvelope> GetOrCreateAsync(
        string sessionId, string sceneId, string sceneRevision, string runtimeFingerprint,
        CancellationToken cancellationToken = default)
        => WithLedgerLockAsync(sessionId,
            () => GetOrCreateLockedAsync(sessionId, sceneId, sceneRevision, runtimeFingerprint, cancellationToken),
            cancellationToken);

    private async Task<OfflineLedgerEnvelope> GetOrCreateLockedAsync(
        string sessionId,
        string sceneId,
        string sceneRevision,
        string runtimeFingerprint,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sceneId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sceneRevision);
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeFingerprint);
        cancellationToken.ThrowIfCancellationRequested();

        var key = PlayBrowserStateKeys.Ledger(sessionId);
        var existing = await ReadLedgerAsync(sessionId, cancellationToken);
        if (existing is not null)
        {
            if (!IsLedgerValid(existing))
            {
                throw MalformedLedger(sessionId);
            }

            if (SessionLineage.IsLedgerAligned(existing, sessionId, sceneId, sceneRevision, runtimeFingerprint))
            {
                return existing;
            }

            var reset = CreateLedger(sessionId, sceneId, sceneRevision, runtimeFingerprint);
            await SaveLedgerAsync(reset, cancellationToken, syncVersionAmbiguous: false);
            return reset;
        }

        await EnsureLedgerMissingAsync(sessionId, key, cancellationToken);
        var created = CreateLedger(sessionId, sceneId, sceneRevision, runtimeFingerprint);
        await SaveLedgerAsync(created, cancellationToken);
        return created;
    }

    public Task<OfflineLedgerEnvelope?> GetExistingAsync(
        string sessionId,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return GetValidatedExistingAsync(sessionId, cancellationToken);
    }

    public Task<OfflineLedgerEnvelope> AppendPendingEventsAsync(
        string sessionId, string sceneId, string sceneRevision, string runtimeFingerprint,
        IEnumerable<string> pendingEvents, long lastKnownSequence, CancellationToken cancellationToken = default)
        => WithLedgerLockAsync(sessionId,
            () => AppendPendingEventsLockedAsync(sessionId, sceneId, sceneRevision, runtimeFingerprint,
                pendingEvents, lastKnownSequence, cancellationToken), cancellationToken);

    private async Task<OfflineLedgerEnvelope> AppendPendingEventsLockedAsync(
        string sessionId,
        string sceneId,
        string sceneRevision,
        string runtimeFingerprint,
        IEnumerable<string> pendingEvents,
        long lastKnownSequence,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sceneId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sceneRevision);
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeFingerprint);
        ArgumentNullException.ThrowIfNull(pendingEvents);
        if (lastKnownSequence < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(lastKnownSequence), lastKnownSequence, "Last-known sequence cannot be negative.");
        }

        var pendingEventList = pendingEvents.ToArray();
        if (pendingEventList.Length == 0)
        {
            throw new ArgumentException("pending events payload cannot be empty.", nameof(pendingEvents));
        }

        for (var i = 0; i < pendingEventList.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(pendingEventList[i]))
            {
                throw new ArgumentException("pending events cannot contain blank values.", nameof(pendingEvents));
            }
        }

        var current = await GetOrCreateLockedAsync(sessionId, sceneId, sceneRevision, runtimeFingerprint, cancellationToken);
        if (lastKnownSequence < current.LastKnownSequence)
        {
            throw new InvalidOperationException(
                $"Last-known sequence {lastKnownSequence} cannot regress below stored sequence {current.LastKnownSequence} for session '{sessionId}'."
            );
        }

        var updated = current with
        {
            SceneId = sceneId,
            SceneRevision = sceneRevision,
            RuntimeFingerprint = runtimeFingerprint,
            PendingEvents = current.PendingEvents.Concat(pendingEventList).ToArray(),
            LastKnownSequence = lastKnownSequence,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        };

        // Legacy writers may append at the same sequence. Keep accepting their data,
        // but that sequence can no longer identify a snapshot for text-only settlement.
        await SaveLedgerAsync(updated, cancellationToken,
            syncVersionAmbiguous: lastKnownSequence == current.LastKnownSequence);
        return updated;
    }

    public Task<OfflineLedgerEnvelope> AcknowledgePendingEventsAsync(
        string sessionId, int acceptedEventCount, CancellationToken cancellationToken = default)
        => WithLedgerLockAsync(sessionId,
            () => AcknowledgePendingEventsLockedAsync(sessionId, acceptedEventCount, cancellationToken), cancellationToken);

    private async Task<OfflineLedgerEnvelope> AcknowledgePendingEventsLockedAsync(
        string sessionId,
        int acceptedEventCount,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (acceptedEventCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(acceptedEventCount), acceptedEventCount, "Accepted event count cannot be negative.");
        }

        var key = PlayBrowserStateKeys.Ledger(sessionId);
        var current = await ReadLedgerAsync(sessionId, cancellationToken);
        if (current is null)
        {
            await EnsureLedgerMissingAsync(sessionId, key, cancellationToken);
            throw new InvalidOperationException($"No offline ledger exists for session '{sessionId}'.");
        }

        if (!IsLedgerValid(current))
        {
            throw MalformedLedger(sessionId);
        }

        var trimCount = Math.Min(acceptedEventCount, current.PendingEvents.Count);
        var updated = current with
        {
            PendingEvents = current.PendingEvents.Skip(trimCount).ToArray(),
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            LastSyncedAtUtc = DateTimeOffset.UtcNow,
            LastAcceptedEventCount = trimCount,
        };

        await SaveLedgerAsync(updated, cancellationToken);
        return updated;
    }

    private async Task<OfflineLedgerEnvelope?> GetValidatedExistingAsync(
        string sessionId,
        CancellationToken cancellationToken
    )
    {
        var key = PlayBrowserStateKeys.Ledger(sessionId);
        var existing = await ReadLedgerAsync(sessionId, cancellationToken);
        if (existing is null)
        {
            await EnsureLedgerMissingAsync(sessionId, key, cancellationToken);
            return null;
        }

        if (!IsLedgerValid(existing))
        {
            throw MalformedLedger(sessionId);
        }

        return existing;
    }

    public async Task<OfflineLedgerEnvelope> AppendReplayBatchAsync(
        string sessionId, string sceneId, string sceneRevision, string runtimeFingerprint,
        string scope, PlayReplayBatch batch, long appliedThroughSequence, CancellationToken cancellationToken = default)
        => (await AppendReplayBatchWithOutcomeAsync(sessionId, sceneId, sceneRevision, runtimeFingerprint,
            scope, batch, appliedThroughSequence, cancellationToken)).Ledger;

    public Task<PlayReplayAppendResult> AppendReplayBatchWithOutcomeAsync(
        string sessionId, string sceneId, string sceneRevision, string runtimeFingerprint,
        string scope, PlayReplayBatch batch, long appliedThroughSequence, CancellationToken cancellationToken = default)
    {
        ValidateReplayBatch(batch);
        batch = batch with { Events = batch.Events.ToArray() };
        return WithLedgerLockAsync(sessionId,
            () => AppendReplayBatchLockedAsync(sessionId, sceneId, sceneRevision, runtimeFingerprint,
                scope, batch, appliedThroughSequence, cancellationToken), cancellationToken);
    }

    private async Task<PlayReplayAppendResult> AppendReplayBatchLockedAsync(
        string sessionId, string sceneId, string sceneRevision, string runtimeFingerprint,
        string scope, PlayReplayBatch batch, long appliedThroughSequence,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ValidateReplayBatch(batch);
        if (appliedThroughSequence < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(appliedThroughSequence));
        }

        // Never initialize or reset a ledger from a replay request. The edit must
        // carry an origin observed before submission, and rejected work stays intact.
        var current = await GetValidatedExistingAsync(sessionId, cancellationToken)
            ?? throw new InvalidOperationException("Replay requires an existing trusted session.");
        var stored = await ReadReplayStateAsync(sessionId, cancellationToken);
        var receipts = stored?.ReplayBatches ?? Array.Empty<ScopedReplayBatch>();
        var priorBatch = receipts.FirstOrDefault(item => item.Scope == scope && item.Batch.BatchId == batch.BatchId);
        if (priorBatch is not null)
        {
            if (!priorBatch.Batch.Events.SequenceEqual(batch.Events)
                || priorBatch.Batch.Continuation != batch.Continuation
                || !IsReplayOriginEqual(priorBatch.Batch.OriginCursor, batch.OriginCursor))
            {
                throw new ArgumentException("A replay batch identity cannot be reused with different events or origin.", nameof(batch));
            }

            var committed = priorBatch.Batch.CommittedAdvance;
            var retryCheckpoint = await _browserStore.GetAsync<SyncCheckpoint>(
                PlayBrowserStateKeys.Checkpoint(sessionId), cancellationToken);
            // Exact retries always settle identity. Only the original, still-current
            // timeline can authorize continuation of unsent edits.
            var canAdvance = committed is not null && retryCheckpoint is not null && retryCheckpoint.AppliedThroughSequence >= 0
                && committed.QueueSnapshot.Token == stored!.QueueSnapshotToken
                && SessionLineage.IsLedgerAligned(current, committed.ToCursor.Session.SessionId,
                    committed.ToCursor.Session.SceneId, committed.ToCursor.Session.SceneRevision,
                    committed.ToCursor.Session.RuntimeFingerprint)
                && SessionLineage.IsCheckpointAligned(retryCheckpoint, committed.ToCursor.Session)
                && committed.ToCursor.AppliedThroughSequence == current.LastKnownSequence
                && committed.ToCursor.AppliedThroughSequence == Math.Max(appliedThroughSequence, retryCheckpoint.AppliedThroughSequence);
            return new PlayReplayAppendResult(current, 0, canAdvance ? committed : null);
        }

        var knownEvents = receipts.Where(item => item.Scope == scope)
            .SelectMany(item => item.Batch.Events.Select(replayEvent => (Event: replayEvent, item.Batch.OriginCursor)))
            .GroupBy(item => item.Event.EventId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        foreach (var item in batch.Events)
        {
            if (knownEvents.TryGetValue(item.EventId, out var known)
                && (known.Event.Text != item.Text || !IsReplayOriginEqual(known.OriginCursor, batch.OriginCursor)))
            {
                throw new ArgumentException("A replay event identity cannot be reused with different text or origin.", nameof(batch));
            }
        }

        var origin = batch.OriginCursor
            ?? throw new InvalidOperationException("New identified replay requires the original observed cursor.");
        if (batch.Continuation is { } continuation)
        {
            var previous = receipts.FirstOrDefault(item => item.Scope == scope
                && item.Batch.BatchId == continuation.BatchId)?.Batch.CommittedAdvance;
            if (previous is null || previous.QueueSnapshot.Token != continuation.SnapshotToken
                || stored?.QueueSnapshotToken != continuation.SnapshotToken
                || !IsReplayOriginEqual(previous.ToCursor, origin))
                throw new InvalidOperationException("Replay continuation no longer owns the current timeline. Retain edits for review.");
        }
        if (!SessionLineage.IsLedgerAligned(current, sessionId, sceneId, sceneRevision, runtimeFingerprint)
            || !SessionLineage.IsLedgerAligned(current, origin.Session.SessionId, origin.Session.SceneId,
                origin.Session.SceneRevision, origin.Session.RuntimeFingerprint)
            || origin.AppliedThroughSequence != Math.Max(current.LastKnownSequence, appliedThroughSequence))
            throw new InvalidOperationException("Replay origin no longer matches the stored ledger.");

        var added = batch.Events.Where(item => !knownEvents.ContainsKey(item.EventId)).ToArray();
        var updated = current with
        {
            PendingEvents = current.PendingEvents.Concat(added.Select(item => item.Text)).ToArray(),
            LastKnownSequence = added.Length == 0 ? current.LastKnownSequence
                : checked(Math.Max(current.LastKnownSequence, appliedThroughSequence) + added.Length),
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };
        // Re-read checkpoint under the shared ledger/checkpoint lock, immediately before
        // committing. A queue preflight alone cannot fence a direct lineage reset.
        var checkpoint = await _browserStore.GetAsync<SyncCheckpoint>(PlayBrowserStateKeys.Checkpoint(sessionId), cancellationToken);
        if (checkpoint is null || checkpoint.AppliedThroughSequence < 0
            || !SessionLineage.IsCheckpointAligned(checkpoint, origin.Session)
            || origin.AppliedThroughSequence != Math.Max(current.LastKnownSequence, checkpoint.AppliedThroughSequence))
            throw new InvalidOperationException("Replay origin changed before commit.");
        var snapshot = new PlayQueueSnapshot(added.Length == 0 ? stored?.QueueSnapshotToken ?? NewSnapshotToken()
            : NewSnapshotToken(), updated.LastKnownSequence, updated.PendingEvents.Count);
        var advance = added.Length == batch.Events.Count
            ? new PlayReplayAdvanceReceipt(batch.BatchId, scope, origin,
                new EngineSessionCursor(origin.Session, updated.LastKnownSequence), snapshot) : null;
        await _browserStore.SetAsync(PlayBrowserStateKeys.Ledger(sessionId), new ReplayLedgerState(
            1, updated, receipts.Append(new ScopedReplayBatch(scope, batch with { CommittedAdvance = advance })).ToArray(),
                SyncVersionAmbiguous: added.Length == 0 && (stored?.SyncVersionAmbiguous ?? true),
                QueueSnapshotToken: snapshot.Token), cancellationToken);
        return new PlayReplayAppendResult(updated, added.Length, advance);
    }

    internal static void ValidateReplayBatch(PlayReplayBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.Continuation is { } continuation
            && (!IsReplayIdentity(continuation.BatchId) || !Guid.TryParseExact(continuation.SnapshotToken, "N", out _)))
            throw new ArgumentException("Replay continuation requires the original committed receipt reference.", nameof(batch));
        if (!IsReplayIdentity(batch.BatchId) || batch.Events is null || batch.Events.Count is < 1 or > 100
            || batch.Events.Any(item => item is null || !IsReplayIdentity(item.EventId) || string.IsNullOrWhiteSpace(item.Text))
            || batch.Events.Select(item => item.EventId).Distinct(StringComparer.Ordinal).Count() != batch.Events.Count)
        {
            throw new ArgumentException("Replay requires a bounded batch with unique stable event identities.", nameof(batch));
        }
        // Null remains readable only for pre-upgrade receipts; append rejects it.
        if (batch.OriginCursor is { } origin
            && (origin.Session is null || origin.AppliedThroughSequence < 0
                || string.IsNullOrWhiteSpace(origin.Session.SessionId)
                || string.IsNullOrWhiteSpace(origin.Session.SceneId)
                || string.IsNullOrWhiteSpace(origin.Session.SceneRevision)
                || string.IsNullOrWhiteSpace(origin.Session.RuntimeFingerprint)))
            throw new ArgumentException("Replay origin must contain a complete session cursor.", nameof(batch));
    }

    private static bool IsReplayOriginEqual(EngineSessionCursor? left, EngineSessionCursor? right)
        => left is null ? right is null : right is not null
            && left.AppliedThroughSequence == right.AppliedThroughSequence
            && SessionLineage.IsSessionAligned(left.Session, right.Session);

    private static bool IsReplayIdentity(string? value) => value is { Length: > 0 and <= 80 }
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private async Task<ReplayLedgerState?> ReadReplayStateAsync(string sessionId, CancellationToken cancellationToken)
    {
        var stored = await _browserStore.GetAsync<ReplayLedgerState>(PlayBrowserStateKeys.Ledger(sessionId), cancellationToken);
        if (stored is null || (stored.ReplayFormatVersion == 0 && stored.Ledger is null && stored.ReplayBatches is null))
        {
            return null; // Pre-upgrade plain ledger. Never infer IDs from its text or position.
        }

        if (stored.ReplayFormatVersion != 1 || stored.Ledger is null || !IsLedgerValid(stored.Ledger)
            || stored.Ledger.SessionId != sessionId || stored.ReplayBatches is null
            || (stored.QueueSnapshotToken is not null && !Guid.TryParseExact(stored.QueueSnapshotToken, "N", out _)))
        {
            throw MalformedLedger(sessionId);
        }

        try
        {
            var batches = new HashSet<(string, string)>();
            var events = new Dictionary<(string, string), (string Text, EngineSessionCursor? Origin)>();
            foreach (var receipt in stored.ReplayBatches)
            {
                if (receipt is null || string.IsNullOrWhiteSpace(receipt.Scope)) throw MalformedLedger(sessionId);
                ValidateReplayBatch(receipt.Batch);
                if (receipt.Batch.CommittedAdvance is { } advance
                    && (advance.BatchId != receipt.Batch.BatchId || advance.WriterScope != receipt.Scope
                        || advance.ToCursor?.Session is null || advance.FromCursor?.Session is null
                        || !IsReplayOriginEqual(advance.FromCursor, receipt.Batch.OriginCursor)
                        || !SessionLineage.IsSessionAligned(advance.FromCursor.Session, advance.ToCursor.Session)
                        || advance.ToCursor.AppliedThroughSequence < receipt.Batch.Events.Count
                        || advance.ToCursor.AppliedThroughSequence - receipt.Batch.Events.Count != advance.FromCursor.AppliedThroughSequence
                        || advance.QueueSnapshot is null || !Guid.TryParseExact(advance.QueueSnapshot.Token, "N", out _)
                        || advance.QueueSnapshot.LastKnownSequence != advance.ToCursor.AppliedThroughSequence
                        || advance.QueueSnapshot.PendingEventCount < receipt.Batch.Events.Count))
                    throw MalformedLedger(sessionId);
                if (receipt.Batch.OriginCursor is { } origin && origin.Session.SessionId != sessionId)
                    throw MalformedLedger(sessionId);
                if (!batches.Add((receipt.Scope, receipt.Batch.BatchId))) throw MalformedLedger(sessionId);
                foreach (var item in receipt.Batch.Events)
                {
                    if (events.TryGetValue((receipt.Scope, item.EventId), out var known)
                        && (known.Text != item.Text || !IsReplayOriginEqual(known.Origin, receipt.Batch.OriginCursor)))
                        throw MalformedLedger(sessionId);
                    events[(receipt.Scope, item.EventId)] = (item.Text, receipt.Batch.OriginCursor);
                }
            }
        }
        catch (ArgumentException)
        {
            throw MalformedLedger(sessionId);
        }

        return stored;
    }

    private async Task<OfflineLedgerEnvelope?> ReadLedgerAsync(string sessionId, CancellationToken cancellationToken)
    {
        var stored = await ReadReplayStateAsync(sessionId, cancellationToken);
        return stored?.Ledger ?? await _browserStore.GetAsync<OfflineLedgerEnvelope>(PlayBrowserStateKeys.Ledger(sessionId), cancellationToken);
    }

    private async Task SaveLedgerAsync(
        OfflineLedgerEnvelope ledger, CancellationToken cancellationToken, bool? syncVersionAmbiguous = null)
    {
        var stored = await ReadReplayStateAsync(ledger.SessionId, cancellationToken);
        var updated = (stored ?? new ReplayLedgerState(1, ledger, Array.Empty<ScopedReplayBatch>())) with
        {
            Ledger = ledger,
            SyncVersionAmbiguous = syncVersionAmbiguous ?? stored?.SyncVersionAmbiguous ?? true,
            QueueSnapshotToken = NewSnapshotToken()
        };
        await _browserStore.SetAsync(PlayBrowserStateKeys.Ledger(ledger.SessionId), updated, cancellationToken);
    }

    // Called only under the ledger mutation lock. Migration changes no event or
    // sync provenance and never guesses identities for pre-upgrade text.
    private async Task<ReplayLedgerState> EnsureSnapshotStateAsync(
        OfflineLedgerEnvelope ledger, CancellationToken cancellationToken)
    {
        var stored = await ReadReplayStateAsync(ledger.SessionId, cancellationToken)
            ?? new ReplayLedgerState(1, ledger, Array.Empty<ScopedReplayBatch>());
        if (stored.QueueSnapshotToken is not null) return stored;
        var upgraded = stored with { QueueSnapshotToken = NewSnapshotToken() };
        await _browserStore.SetAsync(PlayBrowserStateKeys.Ledger(ledger.SessionId), upgraded, cancellationToken);
        return upgraded;
    }

    private static string NewSnapshotToken() => Guid.NewGuid().ToString("N");

    private static PlayQueueSnapshot ToSnapshot(ReplayLedgerState stored)
        => new(stored.QueueSnapshotToken!, stored.Ledger.LastKnownSequence, stored.Ledger.PendingEvents.Count);

    private async Task EnsureLedgerMissingAsync(string sessionId, string key, CancellationToken cancellationToken)
    {
        var matchingKeys = await _browserStore.ListKeysAsync(key, cancellationToken);
        if (matchingKeys.Contains(key, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                $"An offline ledger key exists for session '{sessionId}', but no ledger was read. It has been retained; retry or recover it before creating a new ledger.");
        }
    }

    private static bool IsLedgerValid(OfflineLedgerEnvelope ledger)
    {
        if (string.IsNullOrWhiteSpace(ledger.SessionId)
            || string.IsNullOrWhiteSpace(ledger.SceneId)
            || string.IsNullOrWhiteSpace(ledger.SceneRevision)
            || string.IsNullOrWhiteSpace(ledger.RuntimeFingerprint)
            || ledger.LastKnownSequence < 0
            || ledger.LastAcceptedEventCount < 0
            || ledger.PendingEvents is null)
        {
            return false;
        }

        for (var i = 0; i < ledger.PendingEvents.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(ledger.PendingEvents[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static InvalidOperationException MalformedLedger(string sessionId)
        => new($"Stored offline ledger for session '{sessionId}' is malformed. It has been retained; recover or explicitly remove it before retrying.");

    private static OfflineLedgerEnvelope CreateLedger(
        string sessionId,
        string sceneId,
        string sceneRevision,
        string runtimeFingerprint
    ) =>
        new(
            sessionId,
            sceneId,
            sceneRevision,
            runtimeFingerprint,
            Array.Empty<string>(),
            0,
            DateTimeOffset.UtcNow,
            null,
            0
        );
}
