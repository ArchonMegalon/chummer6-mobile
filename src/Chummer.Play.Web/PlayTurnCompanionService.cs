using Chummer.Play.Core.Application;
using Chummer.Play.Core.Offline;
using Chummer.Play.Core.PlayApi;
using Chummer.Play.Core.Sync;
using Chummer.Play.Gm.TacticalShell;
using Chummer.Play.Player.PlayerShell;
using Chummer.Play.Web.BrowserState;

namespace Chummer.Play.Web;

public sealed record PlayTurnCompanionReplayRequest(
    IReadOnlyList<string>? Events = null,
    string? BatchId = null,
    IReadOnlyList<PlayReplayEvent>? IdentifiedEvents = null,
    [property: System.Text.Json.Serialization.JsonConverter(typeof(ReplayOriginConverter))] EngineSessionCursor? OriginCursor = null,
    PlayReplayContinuation? Continuation = null
);

public sealed record PlayTurnCompanionAcknowledgementRequest(PlayQueueSnapshot? QueueSnapshot = null);

public sealed record PlayTurnCompanionQueueStatusResponse(
    bool Accepted,
    bool Stale,
    string Message,
    int AcceptedEventCount,
    int PendingQueueCount,
    string CurrentSceneSummary,
    PlayTurnTrustSurface Trust,
    PlayTurnSyncSurface Sync,
    bool RetrySafe = false,
    string? AcknowledgedBatchId = null,
    IReadOnlyList<string>? AcknowledgedEventIds = null,
    PlayQueueSnapshot? QueueSnapshot = null,
    PlayReplayAdvanceReceipt? AdvanceReceipt = null
);

public sealed class PlayTurnCompanionService
{
    private readonly IBrowserKeyValueStore _browserStore;
    private readonly IPlayEventLogStore _eventLogStore;
    private readonly IPlayOfflineCacheService _offlineCacheService;
    private readonly IPlayOfflineQueueService _offlineQueueService;

    public PlayTurnCompanionService(
        IBrowserKeyValueStore browserStore,
        IPlayEventLogStore eventLogStore,
        IPlayOfflineCacheService offlineCacheService,
        IPlayOfflineQueueService offlineQueueService)
    {
        _browserStore = browserStore;
        _eventLogStore = eventLogStore;
        _offlineCacheService = offlineCacheService;
        _offlineQueueService = offlineQueueService;
    }

    public async Task<PlayTurnCompanionProjection> GetProjectionAsync(
        string sessionId,
        PlaySurfaceRole role,
        string? deviceId = null,
        CancellationToken cancellationToken = default)
    {
        PlayTurnCompanionContext context = await BuildContextAsync(sessionId, role, deviceId, cancellationToken);
        PlayTurnCompanionState state = await GetOrCreateStateAsync(sessionId, role, deviceId, cancellationToken);
        return PlayTurnCompanionProjector.Project(context, state);
    }

    public async Task<PlayTurnCompanionProjection> SelectActionAsync(
        string sessionId,
        PlaySurfaceRole role,
        string actionId,
        string? deviceId = null,
        CancellationToken cancellationToken = default)
    {
        PlayTurnCompanionState state = await GetOrCreateStateAsync(sessionId, role, deviceId, cancellationToken);
        if (role == PlaySurfaceRole.Observer)
        {
            return await GetProjectionAsync(sessionId, role, deviceId, cancellationToken);
        }

        PlayTurnCompanionState updated = PlayTurnCompanionProjector.SelectAction(state, role, actionId);
        await SaveStateAsync(sessionId, role, deviceId, updated, cancellationToken);
        return await GetProjectionAsync(sessionId, role, deviceId, cancellationToken);
    }

    public async Task<PlayTurnCompanionProjection> SelectAnchorAsync(
        string sessionId,
        PlaySurfaceRole role,
        string? anchorId,
        string? deviceId = null,
        CancellationToken cancellationToken = default)
    {
        PlayTurnCompanionState state = await GetOrCreateStateAsync(sessionId, role, deviceId, cancellationToken);
        if (role == PlaySurfaceRole.Observer)
        {
            return await GetProjectionAsync(sessionId, role, deviceId, cancellationToken);
        }

        PlayTurnCompanionState updated = PlayTurnCompanionProjector.SelectAnchor(state, anchorId);
        await SaveStateAsync(sessionId, role, deviceId, updated, cancellationToken);
        return await GetProjectionAsync(sessionId, role, deviceId, cancellationToken);
    }

    public async Task<PlayTurnCompanionProjection> ToggleModifierAsync(
        string sessionId,
        PlaySurfaceRole role,
        string modifierId,
        bool enabled,
        string? deviceId = null,
        CancellationToken cancellationToken = default)
    {
        PlayTurnCompanionState state = await GetOrCreateStateAsync(sessionId, role, deviceId, cancellationToken);
        if (role == PlaySurfaceRole.Observer)
        {
            return await GetProjectionAsync(sessionId, role, deviceId, cancellationToken);
        }

        PlayTurnCompanionState updated = PlayTurnCompanionProjector.ToggleModifier(state, modifierId, enabled);
        await SaveStateAsync(sessionId, role, deviceId, updated, cancellationToken);
        return await GetProjectionAsync(sessionId, role, deviceId, cancellationToken);
    }

    public async Task<PlayTurnCompanionProjection> AdjustMetricAsync(
        string sessionId,
        PlaySurfaceRole role,
        string metricId,
        int delta,
        string? deviceId = null,
        CancellationToken cancellationToken = default)
    {
        PlayTurnCompanionState state = await GetOrCreateStateAsync(sessionId, role, deviceId, cancellationToken);
        if (role == PlaySurfaceRole.Observer)
        {
            return await GetProjectionAsync(sessionId, role, deviceId, cancellationToken);
        }

        PlayTurnCompanionState updated = PlayTurnCompanionProjector.AdjustMetric(state, metricId, delta);
        await SaveStateAsync(sessionId, role, deviceId, updated, cancellationToken);
        return await GetProjectionAsync(sessionId, role, deviceId, cancellationToken);
    }

    public async Task<PlayTurnCompanionProjection> ResolveActionAsync(
        string sessionId,
        PlaySurfaceRole role,
        PlayTurnResolveRequest request,
        string? deviceId = null,
        CancellationToken cancellationToken = default)
    {
        PlayTurnCompanionState state = await GetOrCreateStateAsync(sessionId, role, deviceId, cancellationToken);
        if (role == PlaySurfaceRole.Observer)
        {
            return await GetProjectionAsync(sessionId, role, deviceId, cancellationToken);
        }

        PlayTurnCompanionContext context = await BuildContextAsync(sessionId, role, deviceId, cancellationToken);
        PlayTurnCompanionState updated = PlayTurnCompanionProjector.ResolveAction(context, state, request);
        await SaveStateAsync(sessionId, role, deviceId, updated, cancellationToken);
        return PlayTurnCompanionProjector.Project(context, updated);
    }

    public Task<PlayTurnCompanionQueueStatusResponse> GetQueueStatusAsync(
        string sessionId,
        PlaySurfaceRole role,
        string? deviceId = null,
        CancellationToken cancellationToken = default)
        => BuildQueueStatusResponseAsync(
            sessionId,
            role,
            accepted: true,
            stale: false,
            message: "Queue status refreshed.",
            acceptedEventCount: 0,
            deviceId,
            cancellationToken);

    // Compatibility for pre-upgrade callers: text-only events cannot be deduplicated.
    public Task<PlayTurnCompanionQueueStatusResponse> ReplayClientQueueAsync(
        string sessionId, PlaySurfaceRole role, IReadOnlyList<string> queuedEvents,
        string? deviceId = null, CancellationToken cancellationToken = default)
        => ReplayClientQueueAsync(sessionId, role, new PlayTurnCompanionReplayRequest(queuedEvents), deviceId, cancellationToken);

    public async Task<PlayTurnCompanionQueueStatusResponse> ReplayClientQueueAsync(
        string sessionId, PlaySurfaceRole role, PlayTurnCompanionReplayRequest request,
        string? deviceId = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (role == PlaySurfaceRole.Observer)
        {
            return await BuildQueueStatusResponseAsync(
                sessionId,
                role,
                accepted: false,
                stale: false,
                message: "Observer lane must stay read-only; replay belongs to the player or GM shell.",
                acceptedEventCount: 0,
                deviceId,
                cancellationToken);
        }

        PlayReplayBatch? batch = null;
        IReadOnlyList<string> normalizedEvents;
        if (request.BatchId is not null || request.IdentifiedEvents is not null || request.OriginCursor is not null || request.Continuation is not null)
        {
            if (request.Events is { Count: > 0 })
                throw new ArgumentException("Do not mix legacy and identified replay events.", nameof(request));
            batch = new PlayReplayBatch(request.BatchId!, request.IdentifiedEvents?.ToArray()!, request.OriginCursor,
                Continuation: request.Continuation);
            BrowserSessionEventLogStore.ValidateReplayBatch(batch);
            normalizedEvents = NormalizeReplayEvents(role, batch.Events.Select(item => item.Text).ToArray());
            // Identified receipts bind exact text. Never normalize an altered retry into a duplicate.
            if (!batch.Events.Select(item => item.Text).SequenceEqual(normalizedEvents))
                throw new ArgumentException("Identified replay text must already use the bounded event grammar.", nameof(request));
        }
        else
        {
            normalizedEvents = NormalizeReplayEvents(role, request.Events ?? Array.Empty<string>());
        }
        if (normalizedEvents.Count == 0)
        {
            return await BuildQueueStatusResponseAsync(
                sessionId,
                role,
                accepted: true,
                stale: false,
                message: "No local replay receipts were queued on this device.",
                acceptedEventCount: 0,
                deviceId,
                cancellationToken);
        }

        try
        {
            PlayReplayAdvanceReceipt? advanceReceipt = null;
            if (batch is not null)
            {
                // Same owner route boundary as TurnCompanion state; device IDs are not authentication.
                string scope = $"{role}:{(string.IsNullOrWhiteSpace(deviceId) ? "unclaimed" : deviceId.Trim())}";
                var result = await _offlineQueueService.EnqueueReplayBatchAsync(sessionId, scope, batch, cancellationToken);
                advanceReceipt = result.AdvanceReceipt;
            }
            else
            {
                PlayResumeState resumeState = await PlayWebApplication.ResolveResumeStateAsync(
                    sessionId, _eventLogStore, _offlineCacheService, cancellationToken);
                long appliedThroughSequence = Math.Max(
                    resumeState.Ledger.LastKnownSequence, resumeState.Checkpoint?.AppliedThroughSequence ?? 0);
                foreach (string queuedEvent in normalizedEvents)
                {
                    OfflineQueueEnqueueResult result = await _offlineQueueService.EnqueueAsync(
                        new EngineSessionCursor(resumeState.Session, appliedThroughSequence), queuedEvent, cancellationToken);
                    appliedThroughSequence = result.AppliedThroughSequence;
                }
            }

            var response = await BuildQueueStatusResponseAsync(
                sessionId,
                role,
                accepted: true,
                stale: false,
                message: batch is null
                    ? $"Replayed {normalizedEvents.Count} legacy receipt(s). Identity unavailable; do not automatically retry a lost reply."
                    : $"Confirmed {normalizedEvents.Count} identified local receipt(s) in the server ledger.",
                acceptedEventCount: normalizedEvents.Count,
                deviceId,
                cancellationToken,
                preserveQueue: batch is not null,
                advanceReceipt: advanceReceipt);
            return batch is null ? response : response with
            {
                RetrySafe = true,
                AcknowledgedBatchId = batch.BatchId,
                AcknowledgedEventIds = batch.Events.Select(item => item.EventId).ToArray()
            };
        }
        catch (InvalidOperationException)
        {
            return await BuildQueueStatusResponseAsync(
                sessionId,
                role,
                accepted: false,
                stale: true,
                message: "Replay origin is missing or stale. Keep the original edits for review; do not rebind them to refreshed trust.",
                acceptedEventCount: 0,
                deviceId,
                cancellationToken,
                preserveQueue: batch is not null);
        }
    }

    public async Task<PlayTurnCompanionQueueStatusResponse> AcknowledgePendingQueueAsync(
        string sessionId,
        PlaySurfaceRole role,
        string? deviceId = null,
        CancellationToken cancellationToken = default,
        PlayTurnCompanionAcknowledgementRequest? request = null)
    {
        if (role == PlaySurfaceRole.Observer)
        {
            return await BuildQueueStatusResponseAsync(
                sessionId,
                role,
                accepted: false,
                stale: false,
                message: "Observer lane must stay read-only; queue acknowledgement belongs to the player or GM shell.",
                acceptedEventCount: 0,
                deviceId,
                cancellationToken);
        }

        try
        {
            PlayResumeState resumeState = await PlayWebApplication.ResolveResumeStateAsync(
                sessionId,
                _eventLogStore,
                _offlineCacheService,
                cancellationToken);
            if (request?.QueueSnapshot is null || string.IsNullOrWhiteSpace(request.QueueSnapshot.Token)
                || request.QueueSnapshot.LastKnownSequence < 0 || request.QueueSnapshot.PendingEventCount < 0
                || _offlineQueueService is not IPlayQueueSnapshotService snapshotQueue)
            {
                return await BuildQueueStatusResponseAsync(
                    sessionId,
                    role,
                    accepted: false,
                    stale: true,
                    message: "Queue acknowledgement requires a confirmed snapshot. Refresh queue status before confirming sync.",
                    acceptedEventCount: 0,
                    deviceId,
                    cancellationToken);
            }

            var reference = request.QueueSnapshot;
            if (reference.PendingEventCount != resumeState.Ledger.PendingEvents.Count)
                return await BuildQueueStatusResponseAsync(sessionId, role, false, true,
                    "Queue snapshot changed. Pending work was retained; refresh before confirming sync.",
                    0, deviceId, cancellationToken);

            PlayQueueSyncResult sync = await snapshotQueue.SyncSnapshotAsync(
                new PlaySyncRequest(
                    new EngineSessionCursor(resumeState.Session, reference.LastKnownSequence),
                    resumeState.Ledger.PendingEvents),
                reference.Token,
                cancellationToken);
            OfflineQueueSyncResult result = sync.Result;
            bool snapshotRejected = !sync.SnapshotMatched;

            return await BuildQueueStatusResponseAsync(
                sessionId,
                role,
                accepted: !snapshotRejected,
                stale: snapshotRejected,
                message: snapshotRejected
                    ? "Queue acknowledgement could not identify this pending snapshot. Pending work was retained; refresh before confirming sync."
                    : $"Acknowledged {result.AcceptedEventCount} queued server event(s) after reconnect confirmation.",
                acceptedEventCount: result.AcceptedEventCount,
                deviceId,
                cancellationToken);
        }
        catch (InvalidOperationException)
        {
            return await BuildQueueStatusResponseAsync(
                sessionId,
                role,
                accepted: false,
                stale: true,
                message: "Queue acknowledgement lost lineage alignment. Refresh the current owner route before confirming sync.",
                acceptedEventCount: 0,
                deviceId,
                cancellationToken);
        }
    }

    private async Task<PlayTurnCompanionContext> BuildContextAsync(
        string sessionId,
        PlaySurfaceRole role,
        string? deviceId,
        CancellationToken cancellationToken,
        PlayResumeState? resumeState = null)
    {
        resumeState ??= await PlayWebApplication.ResolveResumeStateAsync(
            sessionId,
            _eventLogStore,
            _offlineCacheService,
            cancellationToken);

        PlaySessionProjection projection = PlayRouteHandlers.BuildProjection(
            resumeState.Session,
            resumeState.Ledger.LastKnownSequence,
            resumeState.Ledger.PendingEvents);

        IReadOnlyList<string> roleCapabilities = role switch
        {
            PlaySurfaceRole.GameMaster => PlayRouteHandlers.ResolveRoleCapabilities(PlayRouteHandlers.ToSnapshot(GmTacticalShellModule.CreateDescriptor())),
            PlaySurfaceRole.Observer => ["play.session.read"],
            _ => PlayRouteHandlers.ResolveRoleCapabilities(PlayRouteHandlers.ToSnapshot(PlayerShellModule.CreateDescriptor()))
        };
        IReadOnlyList<PlayQuickAction> quickActions = PlayRouteHandlers.BuildQuickActions(role, roleCapabilities);
        PlayCachePressureSnapshot cachePressure = await _offlineCacheService.GetCachePressureAsync(cancellationToken);

        return new PlayTurnCompanionContext(
            sessionId,
            role,
            resumeState.Session,
            resumeState.Checkpoint,
            resumeState.RuntimeBundle,
            cachePressure,
            projection.Timeline,
            quickActions,
            PlayRouteHandlers.BuildMobileOwnerRoute(sessionId, role, deviceId),
            resumeState.Ledger.PendingEvents.Count
        );
    }

    private async Task<(PlayResumeState State, PlayQueueSnapshot? Snapshot)> ReadReplayResumeStateAsync(
        string sessionId, CancellationToken cancellationToken)
    {
        OfflineLedgerEnvelope? ledger;
        PlayQueueSnapshot? snapshot;
        if (_eventLogStore is BrowserSessionEventLogStore browserLedger)
            (ledger, snapshot) = await browserLedger.ReadReplayViewAsync(sessionId, cancellationToken);
        else
        {
            ledger = await _eventLogStore.GetExistingAsync(sessionId, cancellationToken);
            snapshot = await _eventLogStore.ReadQueueSnapshotAsync(sessionId, cancellationToken);
        }
        // Replay response reads must not prune a missing or invalid checkpoint.
        var checkpoint = await _browserStore.GetAsync<SyncCheckpoint>(PlayBrowserStateKeys.Checkpoint(sessionId), cancellationToken);
        var runtimeBundle = await _offlineCacheService.GetRuntimeBundleAsync(sessionId, cancellationToken);
        // An unavailable view is never persisted and cannot authorize a new append.
        ledger ??= new OfflineLedgerEnvelope(sessionId, "unavailable", "unavailable", "unavailable",
            Array.Empty<string>(), 0, DateTimeOffset.UtcNow, null, 0);
        return (new PlayResumeState(new EngineSessionEnvelope(ledger.SessionId, ledger.SceneId,
            ledger.SceneRevision, ledger.RuntimeFingerprint), ledger, checkpoint, runtimeBundle), snapshot);
    }

    private async Task<PlayTurnCompanionState> GetOrCreateStateAsync(
        string sessionId,
        PlaySurfaceRole role,
        string? deviceId,
        CancellationToken cancellationToken,
        bool persist = true)
    {
        string scopedKey = PlayBrowserStateKeys.TurnCompanion(sessionId, role, deviceId);
        PlayTurnCompanionState? state = await _browserStore.GetAsync<PlayTurnCompanionState>(
            scopedKey,
            cancellationToken);

        if (state is not null)
        {
            return state;
        }

        PlayTurnCompanionState? legacyState = await _browserStore.GetAsync<PlayTurnCompanionState>(
            PlayBrowserStateKeys.TurnCompanion(sessionId),
            cancellationToken);
        if (legacyState is not null)
        {
            if (persist) await SaveStateAsync(sessionId, role, deviceId, legacyState, cancellationToken);
            return legacyState;
        }

        PlayTurnCompanionState seeded = PlayTurnCompanionProjector.CreateDefaultState(role);
        if (persist) await SaveStateAsync(sessionId, role, deviceId, seeded, cancellationToken);
        return seeded;
    }

    private Task SaveStateAsync(
        string sessionId,
        PlaySurfaceRole role,
        string? deviceId,
        PlayTurnCompanionState state,
        CancellationToken cancellationToken)
        => _browserStore.SetAsync(PlayBrowserStateKeys.TurnCompanion(sessionId, role, deviceId), state, cancellationToken);

    private async Task<PlayTurnCompanionQueueStatusResponse> BuildQueueStatusResponseAsync(
        string sessionId,
        PlaySurfaceRole role,
        bool accepted,
        bool stale,
        string message,
        int acceptedEventCount,
        string? deviceId,
        CancellationToken cancellationToken,
        bool preserveQueue = false,
        PlayReplayAdvanceReceipt? advanceReceipt = null)
    {
        PlayResumeState? replayState = null;
        PlayQueueSnapshot? observedSnapshot = null;
        if (preserveQueue)
            (replayState, observedSnapshot) = await ReadReplayResumeStateAsync(sessionId, cancellationToken);
        PlayTurnCompanionContext context = await BuildContextAsync(sessionId, role, deviceId, cancellationToken, replayState);
        PlayTurnCompanionProjection projection = PlayTurnCompanionProjector.Project(
            context,
            await GetOrCreateStateAsync(sessionId, role, deviceId, cancellationToken, persist: !preserveQueue));
        var snapshot = role == PlaySurfaceRole.Observer ? null
            : preserveQueue ? await _eventLogStore.ReadQueueSnapshotAsync(sessionId, cancellationToken)
            : await _eventLogStore.GetQueueSnapshotAsync(sessionId, cancellationToken);
        // Continuation must agree with the evidence used for this response, even if
        // a checkpoint changed after enqueue completed without changing the ledger.
        bool canContinue = advanceReceipt is not null
            && observedSnapshot == advanceReceipt.QueueSnapshot
            && snapshot == advanceReceipt.QueueSnapshot
            && context.Session == advanceReceipt.ToCursor.Session
            && replayState?.Ledger.LastKnownSequence == advanceReceipt.ToCursor.AppliedThroughSequence
            && context.PendingQueueCount == advanceReceipt.QueueSnapshot.PendingEventCount
            && context.Checkpoint is { } checkpoint
            && SessionLineage.IsCheckpointAligned(checkpoint, advanceReceipt.ToCursor.Session)
            && checkpoint.AppliedThroughSequence == advanceReceipt.ToCursor.AppliedThroughSequence;
        return new PlayTurnCompanionQueueStatusResponse(
            accepted,
            stale,
            message,
            acceptedEventCount,
            snapshot?.PendingEventCount ?? context.PendingQueueCount,
            projection.CurrentSceneSummary,
            projection.Trust,
            projection.Sync,
            QueueSnapshot: snapshot,
            AdvanceReceipt: canContinue ? advanceReceipt : null);
    }

    private static IReadOnlyList<string> NormalizeReplayEvents(
        PlaySurfaceRole role,
        IReadOnlyList<string> queuedEvents)
    {
        if (queuedEvents.Count == 0)
        {
            return Array.Empty<string>();
        }

        HashSet<string> allowedQuickActions = GetAllowedQuickActionIds(role);
        List<string> normalized = new(queuedEvents.Count);
        foreach (string queuedEvent in queuedEvents)
        {
            if (string.IsNullOrWhiteSpace(queuedEvent))
            {
                continue;
            }

            string candidate = queuedEvent.Trim();
            if (candidate.Length > 160 || !candidate.All(IsReplayEventCharacterAllowed))
            {
                throw new ArgumentException($"Replay event '{candidate}' is outside the bounded event grammar.", nameof(queuedEvents));
            }

            if (candidate.StartsWith("quick-action:", StringComparison.Ordinal))
            {
                string actionId = candidate["quick-action:".Length..];
                if (!allowedQuickActions.Contains(actionId))
                {
                    throw new ArgumentException($"Quick action '{actionId}' is not permitted for role '{role}'.", nameof(queuedEvents));
                }

                normalized.Add(candidate);
                continue;
            }

            if (candidate.StartsWith("turn:", StringComparison.Ordinal)
                && IsTurnReplayEventPrefixAllowed(candidate))
            {
                normalized.Add(candidate);
                continue;
            }

            throw new ArgumentException($"Replay event '{candidate}' is not permitted for the mobile turn companion queue.", nameof(queuedEvents));
        }

        return normalized;
    }

    private static bool IsReplayEventCharacterAllowed(char value)
        => char.IsAsciiLetterOrDigit(value)
           || value is ':' or '-' or '_' or '+';

    private static bool IsTurnReplayEventPrefixAllowed(string candidate)
        => candidate.StartsWith("turn:metric:", StringComparison.Ordinal)
           || candidate.StartsWith("turn:inventory:", StringComparison.Ordinal)
           || candidate.StartsWith("turn:modifier:", StringComparison.Ordinal)
           || candidate.StartsWith("turn:action:", StringComparison.Ordinal)
           || candidate.StartsWith("turn:anchor:", StringComparison.Ordinal)
           || candidate.StartsWith("turn:resolve:", StringComparison.Ordinal);

    private static HashSet<string> GetAllowedQuickActionIds(PlaySurfaceRole role)
    {
        IReadOnlyList<string> roleCapabilities = role switch
        {
            PlaySurfaceRole.GameMaster => PlayRouteHandlers.ResolveRoleCapabilities(PlayRouteHandlers.ToSnapshot(GmTacticalShellModule.CreateDescriptor())),
            PlaySurfaceRole.Observer => ["play.session.read"],
            _ => PlayRouteHandlers.ResolveRoleCapabilities(PlayRouteHandlers.ToSnapshot(PlayerShellModule.CreateDescriptor()))
        };

        return PlayRouteHandlers.BuildQuickActions(role, roleCapabilities)
            .Select(action => action.ActionId)
            .ToHashSet(StringComparer.Ordinal);
    }
}
