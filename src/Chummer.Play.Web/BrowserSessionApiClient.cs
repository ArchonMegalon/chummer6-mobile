using System.Net.Http.Json;
using System.Net;
using System.Text.Json;
using Chummer.Play.Core.Application;
using Chummer.Play.Core.Offline;
using Chummer.Play.Core.PlayApi;
using Chummer.Play.Core.Sync;

namespace Chummer.Play.Web;

public sealed record PlayQueueSyncResponse(PlaySyncResponse Response, PlayQueueSnapshot? QueueSnapshot);

public sealed class BrowserSessionApiClient
{
    private readonly HttpClient _httpClient;

    public BrowserSessionApiClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<PlayBootstrapResponse> BootstrapAsync(
        PlayBootstrapRequest request,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(request);

        var query = $"?sessionId={Uri.EscapeDataString(request.Session.SessionId)}&role={Uri.EscapeDataString(request.Role.ToString())}&sceneId={Uri.EscapeDataString(request.Session.SceneId)}&sceneRevision={Uri.EscapeDataString(request.Session.SceneRevision)}&runtimeFingerprint={Uri.EscapeDataString(request.Session.RuntimeFingerprint)}";
        return await _httpClient.GetFromJsonAsync<PlayBootstrapResponse>(PlayApiRoutes.Bootstrap + query, cancellationToken)
            ?? throw new InvalidOperationException("Play bootstrap response was empty.");
    }

    public async Task<PlaySessionProjection> GetProjectionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return await _httpClient.GetFromJsonAsync<PlaySessionProjection>(
                PlayApiRoutes.Projection.Replace("{sessionId}", Uri.EscapeDataString(sessionId)),
                cancellationToken
            )
            ?? throw new InvalidOperationException("Play projection response was empty.");
    }

    public async Task<PlayReconnectResponse> ReconnectAsync(
        PlayReconnectRequest request,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(request);

        using var response = await _httpClient.PostAsJsonAsync(PlayApiRoutes.Reconnect, request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            var stalePayload = await response.Content.ReadFromJsonAsync<ReconnectConflictPayload>(cancellationToken: cancellationToken);
            if (stalePayload is null)
            {
                throw new InvalidOperationException("Play reconnect stale response was empty.");
            }

            throw new PlayReconnectStaleException(
                stalePayload.Error,
                stalePayload.Projection,
                stalePayload.Checkpoint
            );
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<PlayReconnectResponse>(cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException("Play reconnect response was empty.");
    }

    public async Task<PlayContinuityClaimResponse> ClaimContinuityAsync(
        PlayContinuityClaimRequest request,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(request);

        using var response = await _httpClient.PostAsJsonAsync(PlayApiRoutes.ContinuityClaim, request, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<PlayContinuityClaimResponse>(cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException("Play continuity-claim response was empty.");
    }

    public async Task<PlayObserveResponse> ObserveAsync(
        string sessionId,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var route = PlayApiRoutes.Observe.Replace("{sessionId}", Uri.EscapeDataString(sessionId));
        return await _httpClient.GetFromJsonAsync<PlayObserveResponse>(route, cancellationToken)
            ?? throw new InvalidOperationException("Play observe response was empty.");
    }

    public async Task<PlayTurnCompanionQueueStatusResponse> GetQueueStatusAsync(
        string sessionId, PlaySurfaceRole role, string? deviceId = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var route = $"/api/play/turn-companion/{Uri.EscapeDataString(sessionId)}/queue-status?role={Uri.EscapeDataString(role.ToString())}";
        if (deviceId is not null)
            route += $"&deviceId={Uri.EscapeDataString(deviceId)}";
        return await _httpClient.GetFromJsonAsync<PlayTurnCompanionQueueStatusResponse>(route, cancellationToken)
            ?? throw new InvalidOperationException("Companion queue status was empty.");
    }

    /// <summary>
    /// A legacy request has no queue identity. An unconfirmed write returns a stale response.
    /// Use GetQueueStatusAsync for review and SyncQueueSnapshotAsync for an explicit acknowledgement.
    /// </summary>
    public async Task<PlaySyncResponse> SyncAsync(PlaySyncRequest request, CancellationToken cancellationToken = default)
        => (await SyncQueueSnapshotAsync(request, null, cancellationToken)).Response;

    public async Task<PlayQueueSyncResponse> SyncQueueSnapshotAsync(
        PlaySyncRequest request, PlayQueueSnapshot? snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var message = new HttpRequestMessage(HttpMethod.Post, PlayApiRoutes.Sync) { Content = JsonContent.Create(request) };
        if (snapshot is not null) message.Headers.Add("X-Play-Queue-Snapshot", snapshot.Token);
        using var response = await _httpClient.SendAsync(message, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var json = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException("Play sync response was empty.");
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var result = json.RootElement.Deserialize<PlaySyncResponse>(options)
            ?? throw new InvalidOperationException("Play sync response was empty.");
        var reference = json.RootElement.TryGetProperty("queueSnapshot", out var value)
            ? value.Deserialize<PlayQueueSnapshot>(options) : null;
        return new PlayQueueSyncResponse(result, reference);
    }

    public async Task<PlayQuickActionResponse> ExecuteQuickActionAsync(
        PlayQuickActionRequest request,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(request);

        using var response = await _httpClient.PostAsJsonAsync(PlayApiRoutes.QuickAction, request, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<PlayQuickActionResponse>(cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException("Play quick-action response was empty.");
    }

    public async Task<PlayResumeResponse> ResumeAsync(
        string sessionId,
        PlaySurfaceRole role,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var route = PlayApiRoutes.Resume.Replace("{sessionId}", Uri.EscapeDataString(sessionId));
        var query = $"?role={Uri.EscapeDataString(role.ToString())}";
        return await _httpClient.GetFromJsonAsync<PlayResumeResponse>(route + query, cancellationToken)
            ?? throw new InvalidOperationException("Play resume response was empty.");
    }

    public async Task<PlayCachePressureSnapshot> GetCachePressureAsync(
        string sessionId,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var route = PlayApiRoutes.CachePressure.Replace("{sessionId}", Uri.EscapeDataString(sessionId));
        using var response = await _httpClient.GetAsync(route, cancellationToken);
        response.EnsureSuccessStatusCode();
        var payload = await response.Content.ReadFromJsonAsync<PlayCachePressureSnapshot>(cancellationToken: cancellationToken);
        return payload ?? throw new InvalidOperationException("Play cache-pressure response was empty.");
    }

    private sealed record ReconnectConflictPayload(
        string Error,
        bool Stale,
        PlaySessionProjection Projection,
        SyncCheckpoint Checkpoint
    );
}

public sealed class PlayReconnectStaleException : Exception
{
    public PlayReconnectStaleException(
        string message,
        PlaySessionProjection projection,
        SyncCheckpoint checkpoint
    )
        : base(message)
    {
        Projection = projection;
        Checkpoint = checkpoint;
    }

    public PlaySessionProjection Projection { get; }

    public SyncCheckpoint Checkpoint { get; }
}
