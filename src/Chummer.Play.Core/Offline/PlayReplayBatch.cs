using System.Text.Json;
using System.Text.Json.Serialization;
using Chummer.Play.Core.PlayApi;

namespace Chummer.Play.Core.Offline;

// Transport identities belong to this queue, not to the engine event grammar.
public sealed record PlayReplayEvent(string EventId, string Text);

public sealed record PlayReplayBatch(
    string BatchId, IReadOnlyList<PlayReplayEvent> Events,
    [property: JsonConverter(typeof(ReplayOriginConverter))] EngineSessionCursor? OriginCursor = null);

public sealed record PlayReplayAppendResult(OfflineLedgerEnvelope Ledger, int AppendedEventCount);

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
