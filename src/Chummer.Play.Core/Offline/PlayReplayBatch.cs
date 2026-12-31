using System.Text.Json;
using System.Text.Json.Serialization;
using Chummer.Play.Core.PlayApi;

namespace Chummer.Play.Core.Offline;

// Transport identities belong to this queue, not to the engine event grammar.
public sealed record PlayReplayEvent(string EventId, string Text);

public sealed record PlayReplayBatch(
    string BatchId, IReadOnlyList<PlayReplayEvent> Events,
    [property: JsonConverter(typeof(ReplayOriginConverter))] EngineSessionCursor? OriginCursor = null,
    PlayReplayAdvanceReceipt? CommittedAdvance = null,
    PlayReplayContinuation? Continuation = null);

public sealed record PlayReplayContinuation(string BatchId, string SnapshotToken);

// Server-authored evidence, persisted atomically with the batch. Never accepted
// from the companion request. The snapshot fences same-sequence timeline writes.
public sealed record PlayReplayAdvanceReceipt(
    string BatchId, string WriterScope,
    [property: JsonConverter(typeof(ReplayOriginConverter))] EngineSessionCursor FromCursor,
    [property: JsonConverter(typeof(ReplayOriginConverter))] EngineSessionCursor ToCursor,
    PlayQueueSnapshot QueueSnapshot);

public sealed record PlayReplayAppendResult(OfflineLedgerEnvelope Ledger, int AppendedEventCount,
    PlayReplayAdvanceReceipt? AdvanceReceipt = null);

// Missing sequence and an explicitly observed zero must remain distinct, both
// on the POST and when a persisted receipt is read after a restart.
public sealed class ReplayOriginConverter : JsonConverter<EngineSessionCursor>
{
    private sealed record Origin([property: JsonRequired] EngineSessionEnvelope Session,
        [property: JsonRequired] long AppliedThroughSequence);

    public override EngineSessionCursor Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var origin = JsonSerializer.Deserialize<Origin>(ref reader, options);
        if (origin?.Session is null || origin.AppliedThroughSequence < 0)
            throw new JsonException("Replay requires the observed session and sequence.");
        return new EngineSessionCursor(origin.Session, origin.AppliedThroughSequence);
    }

    public override void Write(Utf8JsonWriter writer, EngineSessionCursor value, JsonSerializerOptions options)
        => JsonSerializer.Serialize(writer, new Origin(value.Session, value.AppliedThroughSequence), options);
}
