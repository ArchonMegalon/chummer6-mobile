const assert = require("node:assert/strict");
const { readFileSync } = require("node:fs");
const { resolve } = require("node:path");
const { test } = require("node:test");
const { webcrypto } = require("node:crypto");
const vm = require("node:vm");

const source = readFileSync(resolve(__dirname, "../src/Chummer.Play.Web/wwwroot/mobile-turn-companion.js"), "utf8");
function harness(fetch, observe = async () => {}, { elements = {}, renderSync = false, renderContinuity = false, network = { onLine: true }, onRender = () => {} } = {}) {
  const window = {
    crypto: webcrypto, addEventListener() {}, setTimeout() {},
    localStorage: { length: 0 },
  };
  const context = vm.createContext({ window, navigator: network, fetch, observe, renderSync, renderContinuity, onRender,
    document: { readyState: "loading", addEventListener() {},
      getElementById: id => elements[id] || null, querySelectorAll: () => [] } });
  // Run the real entry point and queue functions. Sync-control tests also keep
  // the real sync rendering and observation boundary. Never use real network/data.
  assert.match(source, /\}\(\)\);\s*$/);
  vm.runInContext(source.replace(/\}\(\)\);\s*$/, `
    render = function (client) {
      if (renderSync) renderSyncSurface(client);
      if (renderContinuity) renderClaimedDeviceSurface(client);
      onRender(client);
    };
    if (observe) refreshClaimedDeviceStatus = observe;
    window.replayTests = { queueLocalEvent, replayLocalQueue, clearPrivateDeviceData,
      acknowledgeServerQueue, applyServerQueueStatus, refreshNetworkSurfaces,
      renderSyncSurface, attachHandlers, claimContinuityOnThisDevice,
      adjustMetric, queueQuickActionLocally, selectAction, toggleModifier, selectAnchor, resolveAction };
  })();`), context);
  return window.replayTests;
}
function client() {
  const state = { sessionId: "synthetic-session", roleName: "player", deviceId: "synthetic-device",
    observerId: "synthetic-observer",
    localReplayQueue: [], pendingReplayBatch: null, networkBusy: false,
    queueSnapshot: null, pendingQueueAcknowledgement: null,
    projection: { history: { entries: [] }, trust: {}, sync: {} } };
  state.continuityPayload = continuityState(state);
  return state;
}
function ack(batch, ids = batch.identifiedEvents.map(item => item.eventId)) {
  return { accepted: true, retrySafe: true, acknowledgedBatchId: batch.batchId, acknowledgedEventIds: ids };
}
function response(payload) { return { ok: true, text: async () => JSON.stringify(payload) }; }
function deferred() {
  let resolve;
  const promise = new Promise(done => { resolve = done; });
  return { promise, resolve };
}

function advanceAck(batch, state, token = "a".repeat(32)) {
  const toCursor = structuredClone(batch.originCursor);
  toCursor.appliedThroughSequence += batch.identifiedEvents.length;
  const queueSnapshot = { token, lastKnownSequence: toCursor.appliedThroughSequence,
    pendingEventCount: toCursor.appliedThroughSequence };
  return { ...ack(batch), queueSnapshot, advanceReceipt: { batchId: batch.batchId,
    writerScope: `Player:${state.deviceId}`, fromCursor: batch.originCursor, toCursor, queueSnapshot } };
}

test("205 offline edits drain in bounded batches using only exact committed advances", async () => {
  const state = client();
  const bodies = [];
  let sequence = 1;
  const api = harness(async (_, request) => {
    const batch = JSON.parse(request.body);
    assert.equal(batch.originCursor.appliedThroughSequence, sequence);
    if (bodies.length) assert.equal(batch.continuation.batchId, bodies.at(-1).batchId);
    bodies.push(batch);
    sequence += batch.identifiedEvents.length;
    return response(advanceAck(batch, state, String(bodies.length).repeat(32)));
  });
  const edits = Array.from({ length: 205 }, () => api.queueLocalEvent(state, "turn:metric:ammo:-1"));
  await api.replayLocalQueue(state);
  assert.equal(state.localReplayQueue.length, 105);
  assert.equal(state.localReplayQueue[0].originCursor.appliedThroughSequence, 1);
  assert.equal(state.localReplayQueue[0].replayCursor.appliedThroughSequence, 101);
  await api.replayLocalQueue(state);
  await api.replayLocalQueue(state);
  assert.deepEqual(bodies.map(b => b.identifiedEvents.length), [100, 100, 5]);
  assert.deepEqual(bodies.flatMap(b => b.identifiedEvents.map(e => e.eventId)), edits.map(e => e.eventId));
  assert.equal(state.localReplayQueue.length, 0);
});

test("an edit during pending POST continues after the exact receipt without changing its ID or captured origin", async () => {
  const state = client();
  const pending = deferred();
  const bodies = [];
  const api = harness(async (_, request) => {
    bodies.push(JSON.parse(request.body));
    return bodies.length === 1 ? pending.promise : response(advanceAck(bodies.at(-1), state, "b".repeat(32)));
  });
  api.queueLocalEvent(state, "turn:metric:ammo:-1");
  const replay = api.replayLocalQueue(state);
  const second = api.queueLocalEvent(state, "turn:metric:ammo:-2");
  pending.resolve(response(advanceAck(bodies[0], state)));
  await replay;
  assert.equal(state.localReplayQueue[0].eventId, second.eventId);
  assert.equal(state.localReplayQueue[0].originCursor, second.originCursor);
  await api.replayLocalQueue(state);
  assert.equal(bodies[1].originCursor.appliedThroughSequence, 2);
  assert.deepEqual(bodies[1].identifiedEvents, [{ eventId: second.eventId, text: second.text }]);
  assert.equal(state.localReplayQueue.length, 0);
});

test("tap before initial observation does not mutate projection or poison later valid replay", async () => {
  const state = metricState();
  state.continuityPayload = null;
  const before = JSON.stringify(state.projection);
  const api = harness(async (_, request) => response(advanceAck(JSON.parse(request.body), state)));
  api.adjustMetric(state, "physical", 1);
  api.queueQuickActionLocally(state, "player-mark-ready");
  assert.equal(JSON.stringify(state.projection), before);
  assert.equal(state.localReplayQueue.length, 0);
  assert.match(state.statusMessage, /initial session observation/);
  state.continuityPayload = continuityState(state);
  api.adjustMetric(state, "physical", 1);
  await api.replayLocalQueue(state);
  assert.equal(state.localReplayQueue.length, 0);
});

test("unbound and legacy retained inputs cannot poison a later bound batch", async () => {
  const state = client();
  state.continuityPayload = null;
  const api = harness(async (_, request) => response(advanceAck(JSON.parse(request.body), state)));
  const unbound = api.queueLocalEvent(state, "turn:metric:ammo:-1");
  state.localReplayQueue.push("legacy uncertain receipt", null, {}, {});
  state.continuityPayload = continuityState(state);
  api.queueLocalEvent(state, "turn:metric:ammo:-2");
  await api.replayLocalQueue(state);
  assert.deepEqual(state.localReplayQueue, [unbound, "legacy uncertain receipt", null, {}, {}]);
  assert.equal(unbound.originCursor, null);
});

for (const mismatch of ["missing", "batch", "writer", "session", "scene", "revision", "runtime", "from", "to", "timeline", "malformed token", "pending count", "observed timeline", "observed advance", "partial"]) {
  test(`continuation refuses ${mismatch} receipt evidence while retaining remaining edits`, async () => {
    const state = client();
    const pending = deferred();
    let batch;
    const api = harness(async (_, request) => { batch = JSON.parse(request.body); return pending.promise; });
    api.queueLocalEvent(state, "turn:metric:ammo:-1");
    if (mismatch === "partial") api.queueLocalEvent(state, "turn:metric:ammo:-1");
    const replay = api.replayLocalQueue(state);
    const second = api.queueLocalEvent(state, "turn:metric:ammo:-2");
    const payload = structuredClone(advanceAck(batch, state));
    if (mismatch === "missing") delete payload.advanceReceipt;
    if (mismatch === "batch") payload.advanceReceipt.batchId = "foreign";
    if (mismatch === "writer") payload.advanceReceipt.writerScope = "Player:other-device";
    const key = { session: "sessionId", scene: "sceneId", revision: "sceneRevision", runtime: "runtimeFingerprint" }[mismatch];
    if (key) payload.advanceReceipt.toCursor.session[key] = "foreign";
    if (mismatch === "from") payload.advanceReceipt.fromCursor.appliedThroughSequence++;
    if (mismatch === "to") payload.advanceReceipt.toCursor.appliedThroughSequence++;
    if (mismatch === "timeline") payload.queueSnapshot = { ...payload.queueSnapshot, token: "other-timeline" };
    if (mismatch === "malformed token") payload.advanceReceipt.queueSnapshot.token = "invalid";
    if (mismatch === "pending count") payload.advanceReceipt.queueSnapshot.pendingEventCount = -1;
    if (mismatch === "observed timeline") state.queueSnapshot = { token: "other-observation" };
    if (mismatch === "observed advance") state.continuityPayload.projection.cursor.appliedThroughSequence = 99;
    if (mismatch === "partial") payload.acknowledgedEventIds = [batch.identifiedEvents[0].eventId];
    pending.resolve(response(payload));
    await replay;
    assert.equal(state.localReplayQueue.at(-1), second);
    assert.equal(state.localReplayQueue.at(-1).replayCursor, undefined);
    assert.equal(state.replayAdvance, undefined);
  });
}

test("lost continuation reply retries identical keys and accepts duplicate receipt without issuing new IDs", async () => {
  const state = client();
  const bodies = [];
  const receipts = new Map();
  const api = harness(async (_, request) => {
    bodies.push(request.body);
    const batch = JSON.parse(request.body);
    if (!receipts.has(batch.batchId)) receipts.set(batch.batchId, advanceAck(batch, state, String(bodies.length).repeat(32)));
    if (bodies.length === 2) throw new Error("committed response lost");
    return response(receipts.get(batch.batchId));
  });
  for (let i = 0; i < 101; i++) api.queueLocalEvent(state, "turn:metric:ammo:-1");
  await api.replayLocalQueue(state);
  await api.replayLocalQueue(state);
  const pendingId = state.pendingReplayBatch.batchId;
  const after = api.queueLocalEvent(state, "turn:metric:ammo:-2");
  await api.replayLocalQueue(state);
  assert.equal(bodies[1], bodies[2]);
  assert.equal(JSON.parse(bodies[2]).batchId, pendingId);
  assert.equal(state.localReplayQueue[0].eventId, after.eventId);
  await api.replayLocalQueue(state);
  assert.equal(state.localReplayQueue.length, 0);
});

for (const timing of ["before retry", "during retry"]) {
  test(`lost first reply joins edits around the committed cursor refresh ${timing}`, async () => {
    const state = client();
    state.continuityPayload.projection.cursor.appliedThroughSequence = 0;
    const retryReply = deferred();
    const bodies = [];
    let receipt;
    const api = harness(async (_, request) => {
      bodies.push(request.body);
      const batch = JSON.parse(request.body);
      if (bodies.length === 1) {
        receipt = advanceAck(batch, state);
        throw new Error("committed reply lost");
      }
      return bodies.length === 2 ? retryReply.promise : response(advanceAck(batch, state, "b".repeat(32)));
    });
    const edits = Array.from({ length: 101 }, () => api.queueLocalEvent(state, "turn:metric:ammo:-1"));
    await api.replayLocalQueue(state);
    let retry = timing === "during retry" ? api.replayLocalQueue(state) : null;
    edits.push(api.queueLocalEvent(state, "turn:metric:ammo:-1"));
    state.continuityPayload.projection.cursor.appliedThroughSequence = 100;
    api.applyServerQueueStatus(state, receipt);
    edits.push(api.queueLocalEvent(state, "turn:metric:ammo:-1"));
    assert.equal(edits.at(-1).continuation, null);
    if (!retry) retry = api.replayLocalQueue(state);
    retryReply.resolve(response(receipt));
    await retry;
    assert.equal(bodies.length, 2, "receipt must not automatically resend unsent edits");
    assert.equal(bodies[0], bodies[1]);
    assert.equal(state.localReplayQueue.length, 3);
    for (const [index, edit] of state.localReplayQueue.entries()) {
      assert.equal(edit.eventId, edits[index + 100].eventId);
      assert.equal(edit.originCursor, edits[index + 100].originCursor);
      assert.equal(edit.replayCursor.appliedThroughSequence, 100);
      assert.equal(edit.continuation.batchId, receipt.advanceReceipt.batchId);
    }
    await api.replayLocalQueue(state);
    assert.equal(state.localReplayQueue.length, 0);
    assert.deepEqual([JSON.parse(bodies[0]), JSON.parse(bodies[2])]
      .flatMap(batch => batch.identifiedEvents.map(event => event.eventId)), edits.map(event => event.eventId));
  });
}

for (const mismatch of ["writer", "snapshot", "scene", "owner", "device", "sequence", "unknown result", "missing receipt"]) {
  test(`a refreshed destination edit stays untouched with ${mismatch}`, async () => {
    const state = client();
    state.continuityPayload.projection.cursor.appliedThroughSequence = 0;
    const pending = deferred();
    let batch;
    let calls = 0;
    const api = harness(async (_, request) => {
      calls++;
      batch = JSON.parse(request.body);
      return pending.promise;
    });
    api.queueLocalEvent(state, "turn:metric:ammo:-1");
    const replay = api.replayLocalQueue(state);
    const payload = advanceAck(batch, state);
    state.continuityPayload.projection.cursor.appliedThroughSequence = mismatch === "sequence" ? 2 : 1;
    if (mismatch === "scene") state.continuityPayload.projection.cursor.session.sceneId = "other-scene";
    if (mismatch === "owner") state.roleName = "gm";
    if (mismatch === "device") state.deviceId = "other-device";
    const fresh = api.queueLocalEvent(state, "turn:metric:ammo:-2");
    state.continuityPayload = continuityState(state);
    state.roleName = "player";
    state.deviceId = "synthetic-device";
    if (mismatch === "writer") payload.advanceReceipt.writerScope = "Player:other-device";
    if (mismatch === "snapshot") state.queueSnapshot = { ...payload.queueSnapshot, token: "b".repeat(32) };
    if (mismatch === "unknown result") delete payload.retrySafe;
    if (mismatch === "missing receipt") delete payload.advanceReceipt;
    pending.resolve(response(payload));
    await replay;
    assert.equal(calls, 1);
    assert.equal(state.localReplayQueue.at(-1), fresh);
    assert.equal(fresh.replayCursor, undefined);
    assert.equal(fresh.continuation, null);
  });
}

for (const first of ["continuation", "fresh"]) {
  test(`existing mixed continuations drain when the ${first} edit is submitted first`, async () => {
    const state = client();
    state.continuityPayload.projection.cursor.appliedThroughSequence = 0;
    const bodies = [];
    const api = harness(async (_, request) => {
      const batch = JSON.parse(request.body);
      bodies.push(batch);
      return response(advanceAck(batch, state, String(bodies.length).repeat(32)));
    });
    const edits = Array.from({ length: 101 }, () => api.queueLocalEvent(state, "turn:metric:ammo:-1"));
    // Retain the untouched edit as captured by a refresh before the lost reply
    // was recovered, reproducing the mixed queue left by the previous client.
    state.continuityPayload.projection.cursor.appliedThroughSequence = 100;
    const fresh = api.queueLocalEvent(state, "turn:metric:ammo:-1");
    state.continuityPayload.projection.cursor.appliedThroughSequence = 0;
    await api.replayLocalQueue(state);
    assert.equal(state.localReplayQueue[0].eventId, edits[100].eventId);
    assert.equal(fresh.continuation, null);
    if (first === "fresh") state.localReplayQueue.reverse();
    await api.replayLocalQueue(state);
    assert.equal(bodies.length, 2);
    assert.equal(bodies[1].identifiedEvents.length, 1);
    assert.equal(state.localReplayQueue.length, 1);
    assert.equal(state.localReplayQueue[0].replayCursor.appliedThroughSequence, 101);
    await api.replayLocalQueue(state);
    assert.equal(state.localReplayQueue.length, 0);
    assert.deepEqual(bodies.flatMap(batch => batch.identifiedEvents.map(event => event.eventId)).sort(),
      [...edits, fresh].map(event => event.eventId).sort());
  });
}

test("a valid advance carries only the matching origin and writer while preserving mixed review evidence", async () => {
  const state = client();
  const pending = deferred();
  let batch;
  const api = harness(async (_, request) => { batch = JSON.parse(request.body); return pending.promise; });
  api.queueLocalEvent(state, "turn:metric:ammo:-1");
  const replay = api.replayLocalQueue(state);
  const matching = api.queueLocalEvent(state, "turn:metric:ammo:-2");
  state.continuityPayload.projection.cursor.session.sceneRevision = "other-revision";
  const mixed = api.queueLocalEvent(state, "turn:metric:ammo:-3");
  state.continuityPayload = continuityState(state);
  state.deviceId = "other-device";
  const foreign = api.queueLocalEvent(state, "turn:metric:ammo:-4");
  state.deviceId = "synthetic-device";
  pending.resolve(response(advanceAck(batch, state)));
  await replay;
  assert.equal(state.localReplayQueue[0].eventId, matching.eventId);
  assert.equal(state.localReplayQueue[0].replayCursor.appliedThroughSequence, 2);
  assert.equal(state.localReplayQueue[1], mixed);
  assert.equal(state.localReplayQueue[2], foreign);
});

test("refused continuation retains its frozen request on retry and never reissues under changed keys", async () => {
  const state = client();
  const bodies = [];
  const api = harness(async (_, request) => {
    bodies.push(request.body);
    const batch = JSON.parse(request.body);
    return response(bodies.length === 1 ? advanceAck(batch, state)
      : { accepted: false, stale: true, message: "Timeline changed. Keep edits for review." });
  });
  for (let i = 0; i < 101; i++) api.queueLocalEvent(state, "turn:metric:ammo:-1");
  await api.replayLocalQueue(state);
  const retained = state.localReplayQueue[0];
  await api.replayLocalQueue(state);
  const frozen = state.pendingReplayBatch.batchId;
  await api.replayLocalQueue(state);
  assert.equal(bodies[1], bodies[2]);
  assert.equal(state.pendingReplayBatch.batchId, frozen);
  assert.equal(state.localReplayQueue[0], retained);
  assert.match(state.statusMessage, /review/);
});

test("fresh edits after an observed queue acknowledgement do not inherit an obsolete continuation token", async () => {
  const state = client();
  const bodies = [];
  const api = harness(async (_, request) => {
    bodies.push(JSON.parse(request.body));
    return response(advanceAck(bodies.at(-1), state, String(bodies.length).repeat(32)));
  });
  api.queueLocalEvent(state, "turn:metric:ammo:-1");
  await api.replayLocalQueue(state);
  state.continuityPayload.projection.cursor.appliedThroughSequence = 2;
  api.applyServerQueueStatus(state, queueStatus("b".repeat(32), 2, 0));
  const fresh = api.queueLocalEvent(state, "turn:metric:ammo:-2");
  assert.equal(fresh.continuation, null);
  await api.replayLocalQueue(state);
  assert.equal(bodies[1].continuation, undefined);
  assert.equal(bodies[1].originCursor.appliedThroughSequence, 2);
  assert.equal(state.localReplayQueue.length, 0);
});

test("pending local edits survive settlement; accepted POST settles before a failing observation GET", async () => {
  const pending = deferred();
  let submitted;
  const state = client();
  const api = harness(async (_, request) => {
    submitted = JSON.parse(request.body);
    return pending.promise;
  }, async () => {
    assert.equal(state.localReplayQueue.length, 1);
    assert.equal(state.localReplayQueue[0].text, "turn:metric:ammo:-2");
    assert.equal(state.pendingReplayBatch, null);
    throw new Error("GET offline");
  });
  api.queueLocalEvent(state, "turn:metric:ammo:-1");
  const replay = api.replayLocalQueue(state);
  api.queueLocalEvent(state, "turn:metric:ammo:-2");
  assert.equal(submitted.identifiedEvents.length, 1);
  pending.resolve(response(ack(submitted)));
  await replay;
  assert.equal(state.localReplayQueue.length, 1);
  assert.match(state.statusMessage, /confirmed.*refresh failed/);
  assert.equal(state.networkBusy, false);
});

test("lost reply retries the identical frozen batch, preserving new same-text actions", async () => {
  const bodies = [];
  const state = client();
  const api = harness(async (_, request) => {
    bodies.push(request.body);
    if (bodies.length === 1) throw new Error("reply lost after commit");
    return response(ack(JSON.parse(request.body)));
  });
  api.queueLocalEvent(state, "quick-action:player-mark-ready");
  await api.replayLocalQueue(state);
  const firstId = state.localReplayQueue[0].eventId;
  api.queueLocalEvent(state, "quick-action:player-mark-ready");
  assert.notEqual(state.localReplayQueue[1].eventId, firstId);
  await api.replayLocalQueue(state);
  assert.equal(bodies[0], bodies[1]);
  assert.equal(state.localReplayQueue.length, 1);
  assert.notEqual(state.localReplayQueue[0].eventId, firstId);
  await api.replayLocalQueue(state);
  assert.notEqual(JSON.parse(bodies[2]).batchId, JSON.parse(bodies[0]).batchId);
  assert.equal(state.localReplayQueue.length, 0);
});

test("concurrent replay clicks send once; partial acknowledgement settles only submitted acknowledged identities", async () => {
  let calls = 0;
  let submitted;
  const pending = deferred();
  const state = client();
  const api = harness(async (_, request) => {
    calls++;
    submitted = JSON.parse(request.body);
    return pending.promise;
  });
  api.queueLocalEvent(state, "turn:metric:ammo:-1");
  api.queueLocalEvent(state, "turn:metric:ammo:-1");
  const first = api.replayLocalQueue(state);
  await api.replayLocalQueue(state);
  api.queueLocalEvent(state, "turn:metric:ammo:-1");
  pending.resolve(response(ack(submitted, [submitted.identifiedEvents[0].eventId])));
  await first;
  assert.equal(calls, 1);
  assert.equal(state.localReplayQueue.length, 2);
  assert.equal(state.localReplayQueue[0].eventId, submitted.identifiedEvents[1].eventId);
  assert.equal(state.pendingReplayBatch.batchId, submitted.batchId);
});

test("legacy text has no invented identity; count-only or wrong-batch acknowledgements cannot settle events", async () => {
  let calls = 0;
  const state = client();
  const api = harness(async (_, request) => {
    calls++;
    const batch = JSON.parse(request.body);
    return response(calls === 1 ? { accepted: true, acceptedEventCount: 1 }
      : { ...ack(batch), acknowledgedBatchId: "another-batch" });
  });
  state.localReplayQueue.push("turn:metric:ammo:-1");
  await api.replayLocalQueue(state);
  assert.equal(calls, 0);
  assert.equal(state.localReplayQueue[0], "turn:metric:ammo:-1");
  assert.match(state.statusMessage, /Legacy receipts/);
  state.localReplayQueue = [];
  api.queueLocalEvent(state, "turn:metric:ammo:-1");
  await api.replayLocalQueue(state);
  await api.replayLocalQueue(state);
  assert.equal(state.localReplayQueue.length, 1);
});

test("acknowledging an event added after submission cannot settle that event", async () => {
  const pending = deferred();
  let submitted;
  const state = client();
  const api = harness(async (_, request) => {
    submitted = JSON.parse(request.body);
    return pending.promise;
  });
  api.queueLocalEvent(state, "turn:metric:ammo:-1");
  const replay = api.replayLocalQueue(state);
  api.queueLocalEvent(state, "turn:metric:ammo:-2");
  pending.resolve(response(ack(submitted, [state.localReplayQueue[1].eventId])));
  await replay;
  assert.equal(state.localReplayQueue.length, 2);
  assert.equal(state.pendingReplayBatch.batchId, submitted.batchId);
});

test("a late reply after private clear cannot remove newer work", async () => {
  let submitted;
  const pending = deferred();
  const state = client();
  const api = harness(async (_, request) => {
    submitted = JSON.parse(request.body);
    return pending.promise;
  });
  api.queueLocalEvent(state, "turn:metric:ammo:-1");
  const replay = api.replayLocalQueue(state);
  api.clearPrivateDeviceData(state, false);
  api.queueLocalEvent(state, "turn:metric:ammo:-2");
  pending.resolve(response(ack(submitted, [state.localReplayQueue[0].eventId])));
  await replay;
  assert.equal(state.localReplayQueue.length, 1);
  assert.equal(state.pendingReplayBatch, null);
});

function queueStatus(token, sequence, count, accepted = true, stale = false) {
  return { accepted, stale, pendingQueueCount: count,
    queueSnapshot: { token, lastKnownSequence: sequence, pendingEventCount: count } };
}

function syncControls(fetch, state) {
  assert.ok(state, "Delegated handlers must close over the rendered client state");
  const network = { onLine: true };
  const button = { textContent: "Confirm server sync", disabled: false,
    getAttribute: name => name === "data-turn-kind" ? "ack-server-queue" : null };
  // Keep the real sync rendering, delegated click handler, and observation GET.
  const renderedStatuses = [];
  const api = harness(fetch, null, { elements: { "turn-ack-server-button": button }, renderSync: true, network,
    onRender: client => renderedStatuses.push(client.statusMessage) });
  const attributes = {};
  const handlers = {};
  const root = {
    getAttribute: name => attributes[name],
    setAttribute(name, value) { attributes[name] = value; },
    addEventListener(name, handler) { handlers[name] = handler; },
  };
  api.attachHandlers(root, state);
  return { api, button, network, renderedStatuses, click() {
    handlers.click.call(root, { currentTarget: root, target: { closest(selector) {
      assert.equal(selector, "[data-turn-kind]");
      return button;
    } }, preventDefault() {},
      stopPropagation() {}, stopImmediatePropagation() {} });
  } };
}

for (const initialStatus of ["failed GET", "missing snapshot", "invalid snapshot"]) {
  test(`sync control recovers from ${initialStatus} through GETs before a separate explicit ACK`, async () => {
    const state = client();
    state.projection.canMutate = true;
    state.projection.pendingQueueCount = 0;
    const requests = [];
    const statusReply = deferred();
    const ackReply = deferred();
    let statusReads = 0;
    const { api, button, click } = syncControls(async (url, request) => {
      requests.push({ url, method: request?.method || "GET", body: request?.body });
      if (url.includes("/queue-status?")) {
        assert.equal(request, undefined);
        if (++statusReads === 1) {
          if (initialStatus === "failed GET") throw new Error("synthetic first GET failure while online");
          return response({ pendingQueueCount: 0, queueSnapshot: initialStatus === "invalid snapshot"
            ? { token: "", lastKnownSequence: 1, pendingEventCount: 1 } : undefined });
        }
        return statusReply.promise;
      }
      if (url.includes("/observe/")) {
        assert.equal(request, undefined);
        return response({ sessionId: state.sessionId });
      }
      assert.match(url, /\/acknowledge\?/);
      assert.equal(request.method, "POST");
      assert.equal(request.headers["Content-Type"], "application/json");
      return ackReply.promise;
    }, state);

    await api.refreshNetworkSurfaces(state, "Initial status");
    assert.equal(state.queueSnapshot, null);
    assert.equal(button.textContent, "Refresh queue status");
    assert.equal(button.disabled, false); // An unknown queue is refreshable even at count zero.
    click();
    assert.equal(statusReads, 2);
    assert.equal(state.networkBusy, true);
    assert.equal(button.disabled, true);
    click();
    await api.acknowledgeServerQueue(state); // Also guard a call made before the UI can update.
    assert.equal(statusReads, 2);
    assert.ok(requests.every(item => item.method === "GET"));

    statusReply.resolve(response(queueStatus("snapshot-recovered", 1, 1)));
    await new Promise(setImmediate);
    assert.equal(state.networkBusy, false);
    assert.equal(state.queueSnapshot.token, "snapshot-recovered");
    assert.equal(state.pendingQueueAcknowledgement, null);
    assert.equal(button.textContent, "Confirm server sync");
    assert.equal(button.disabled, false);
    assert.equal(statusReads, 2);
    assert.equal(requests.filter(item => item.url.includes("/observe/")).length, initialStatus === "failed GET" ? 1 : 2);
    assert.ok(requests.every(item => item.method === "GET"));

    click();
    const posts = requests.filter(item => item.method === "POST");
    assert.equal(posts.length, 1);
    assert.deepEqual(JSON.parse(posts[0].body), { queueSnapshot: {
      token: "snapshot-recovered", lastKnownSequence: 1, pendingEventCount: 1 } });
    assert.equal(button.disabled, true);
    ackReply.resolve(response(queueStatus("snapshot-empty", 1, 0)));
    await new Promise(setImmediate);
    assert.equal(state.pendingQueueAcknowledgement, null);
    assert.equal(state.projection.pendingQueueCount, 0);
    assert.equal(button.disabled, true);
    assert.equal(requests.filter(item => item.method === "POST").length, 1);
  });
}

test("failed status refresh stays reachable; offline and observer controls remain disabled", async () => {
  const state = client();
  state.projection.canMutate = true;
  let calls = 0;
  const { api, button, network, click } = syncControls(async () => {
    calls++;
    throw new Error("synthetic status GET failure");
  }, state);
  api.renderSyncSurface(state);
  click();
  await new Promise(setImmediate);
  assert.equal(calls, 1);
  assert.match(state.statusMessage, /Queue status refresh failed/);
  assert.equal(state.networkBusy, false);
  assert.equal(button.disabled, false);
  assert.equal(button.textContent, "Refresh queue status");
  network.onLine = false;
  api.renderSyncSurface(state);
  assert.equal(button.disabled, true);
  click();
  await api.acknowledgeServerQueue(state);
  assert.equal(calls, 1);
  network.onLine = true;
  state.projection.canMutate = false;
  api.renderSyncSurface(state);
  assert.equal(button.disabled, true);
  click();
  assert.equal(calls, 1);
});

test("a snapshot cleared between render and click triggers refresh without ACK", async () => {
  const state = client();
  state.projection.canMutate = true;
  const requests = [];
  const { api, button, click } = syncControls(async (url, request) => {
    requests.push({ url, request });
    assert.equal(request, undefined);
    return response(url.includes("/queue-status?") ? queueStatus("snapshot-current", 1, 1) : {});
  }, state);
  await api.refreshNetworkSurfaces(state, "Initial status");
  assert.equal(button.textContent, "Confirm server sync");
  assert.equal(button.disabled, false);
  api.clearPrivateDeviceData(state, false);
  click();
  await new Promise(setImmediate);
  assert.equal(requests.filter(item => item.url.includes("/queue-status?")).length, 2);
  assert.equal(state.queueSnapshot.token, "snapshot-current");
  assert.equal(state.pendingQueueAcknowledgement, null);
  assert.equal(button.textContent, "Confirm server sync");
  assert.equal(button.disabled, false);
});

for (const observationFails of [false, true]) {
  test(`queue recovery updates status before device observation ${observationFails ? "fails" : "succeeds"}`, async () => {
    const state = client();
    state.projection.canMutate = true;
    const requests = [];
    const observationReply = deferred();
    let statusReads = 0;
    const { api, button, renderedStatuses, click } = syncControls(async (url, request) => {
      requests.push({ url, request });
      assert.equal(request, undefined);
      if (url.includes("/queue-status?")) {
        if (++statusReads === 1) throw new Error("synthetic initial GET failure");
        return response(queueStatus("snapshot-recovered", 1, 1));
      }
      assert.match(url, /\/observe\//);
      return observationReply.promise;
    }, state);
    api.queueLocalEvent(state, "turn:metric:ammo:-1");
    const queuedEvent = state.localReplayQueue[0];
    await api.refreshNetworkSurfaces(state, "Initial status");
    assert.match(state.statusMessage, /Network refresh failed/);
    click();
    await new Promise(setImmediate);
    assert.equal(state.queueSnapshot.token, "snapshot-recovered");
    assert.equal(state.networkBusy, true);
    assert.equal(button.disabled, true);
    assert.match(state.statusMessage, /^Queue status refreshed/);
    assert.doesNotMatch(state.statusMessage, /failed|Refreshing/);
    assert.equal(renderedStatuses.at(-1), state.statusMessage);
    click();
    await api.acknowledgeServerQueue(state);
    assert.equal(requests.length, 3);
    observationReply.resolve({ ...response({ sessionId: state.sessionId }), ok: !observationFails });
    await new Promise(setImmediate);
    assert.equal(state.networkBusy, false);
    assert.equal(button.textContent, "Confirm server sync");
    assert.equal(button.disabled, false);
    assert.match(state.statusMessage, /^Queue status refreshed/);
    if (observationFails) {
      assert.match(state.statusMessage, /Device-status refresh failed/);
    } else {
      assert.doesNotMatch(state.statusMessage, /failed|Refreshing/);
    }
    assert.equal(renderedStatuses.at(-1), state.statusMessage);
    assert.equal(state.pendingQueueAcknowledgement, null);
    assert.deepEqual(state.localReplayQueue, [queuedEvent]);
    assert.equal(state.pendingReplayBatch, null);
    assert.equal(requests.length, 3);
  });
}

for (const snapshot of [undefined, { token: "", lastKnownSequence: 1, pendingEventCount: 1 }]) {
  test(`a second GET with ${snapshot ? "invalid" : "missing"} snapshot keeps recovery explicit`, async () => {
    const state = client();
    state.projection.canMutate = true;
    const requests = [];
    const { api, button, click } = syncControls(async (url, request) => {
      requests.push({ url, request });
      assert.equal(request, undefined);
      return response(url.includes("/queue-status?")
        ? { pendingQueueCount: 0, queueSnapshot: snapshot, message: "Old status message" }
        : { sessionId: state.sessionId });
    }, state);
    await api.refreshNetworkSurfaces(state, "Initial status");
    click();
    await new Promise(setImmediate);
    assert.equal(state.queueSnapshot, null);
    assert.equal(state.pendingQueueAcknowledgement, null);
    assert.equal(state.networkBusy, false);
    assert.equal(button.textContent, "Refresh queue status");
    assert.equal(button.disabled, false);
    assert.match(state.statusMessage, /Queue snapshot unavailable.*Refresh queue status/);
    assert.equal(requests.length, 4);
    assert.equal(requests.filter(item => item.url.includes("/queue-status?")).length, 2);
  });
}

test("server acknowledgement retries the original POST after lost reply and refreshed B", async () => {
  const bodies = [];
  const state = client();
  const api = harness(async (url, request) => {
    assert.match(url, /\/acknowledge\?/);
    assert.equal(request.headers["Content-Type"], "application/json");
    bodies.push(request.body);
    if (bodies.length === 1) throw new Error("synthetic lost reply after A committed");
    if (bodies.length === 2) return response(queueStatus("snapshot-b", 2, 1, false, true));
    return response(queueStatus("snapshot-empty", 2, 0));
  });
  api.applyServerQueueStatus(state, queueStatus("snapshot-a", 1, 1));
  await api.acknowledgeServerQueue(state);
  assert.ok(state.pendingQueueAcknowledgement);
  api.applyServerQueueStatus(state, queueStatus("snapshot-b", 2, 1));
  await api.acknowledgeServerQueue(state);
  assert.equal(bodies[0], bodies[1]);
  assert.deepEqual(JSON.parse(bodies[1]), { queueSnapshot: {
    token: "snapshot-a", lastKnownSequence: 1, pendingEventCount: 1 } });
  assert.equal(state.projection.pendingQueueCount, 1);
  assert.equal(state.pendingQueueAcknowledgement, null);
  // Only another explicit confirmation may settle the refreshed B snapshot.
  await api.acknowledgeServerQueue(state);
  assert.equal(JSON.parse(bodies[2]).queueSnapshot.token, "snapshot-b");
  assert.equal(state.projection.pendingQueueCount, 0);
});

test("server acknowledgement serializes repeated clicks", async () => {
  let calls = 0;
  const pending = deferred();
  const state = client();
  const api = harness(async () => { calls++; return pending.promise; });
  api.applyServerQueueStatus(state, queueStatus("snapshot-a", 1, 1));
  const first = api.acknowledgeServerQueue(state);
  await api.acknowledgeServerQueue(state);
  assert.equal(calls, 1);
  pending.resolve(response(queueStatus("snapshot-empty", 1, 0)));
  await first;
  assert.equal(state.pendingQueueAcknowledgement, null);
});

test("server acknowledgement settles before observation failure and does not retry confirmed work", async () => {
  const state = client();
  const api = harness(async () => response({ ...queueStatus("snapshot-empty", 1, 0), message: "Acknowledged 1 event." }),
    async () => {
      assert.equal(state.pendingQueueAcknowledgement, null);
      assert.equal(state.projection.pendingQueueCount, 0);
      throw new Error("synthetic observation failure");
    });
  api.applyServerQueueStatus(state, queueStatus("snapshot-a", 1, 1));
  await api.acknowledgeServerQueue(state);
  assert.match(state.statusMessage, /Acknowledged.*refresh failed.*confirmed/);
  assert.equal(state.pendingQueueAcknowledgement, null);
});

test("unconfirmed server reply retains the request; private clear ignores late results", async () => {
  const state = client();
  const pending = deferred();
  let calls = 0;
  const api = harness(async () => ++calls === 1 ? response({ acceptedEventCount: 1 }) : pending.promise);
  api.applyServerQueueStatus(state, queueStatus("snapshot-a", 1, 1));
  await api.acknowledgeServerQueue(state);
  assert.equal(state.pendingQueueAcknowledgement.queueSnapshot.token, "snapshot-a");
  const retry = api.acknowledgeServerQueue(state);
  api.clearPrivateDeviceData(state, false);
  api.applyServerQueueStatus(state, queueStatus("snapshot-b", 2, 1));
  pending.resolve(response(queueStatus("snapshot-empty", 1, 0)));
  await retry;
  assert.equal(state.queueSnapshot.token, "snapshot-b");
  assert.equal(state.projection.pendingQueueCount, 1);
  assert.equal(state.pendingQueueAcknowledgement, null);
});

function continuityState(state, token = null, lineage = {}) {
  const session = { sessionId: state.sessionId, sceneId: "synthetic-scene", sceneRevision: "revision-1",
    runtimeFingerprint: "synthetic-runtime", ...lineage };
  return { sessionId: state.sessionId, projection: { cursor: { session, appliedThroughSequence: 1 } },
    checkpoint: { ...session, projectionFingerprint: session.runtimeFingerprint, appliedThroughSequence: 1 },
    continuity: token ? { observerId: state.observerId, deviceId: state.deviceId, role: state.roleName,
      observedThroughSequence: 1, continuityToken: token } : null };
}

test("edits freeze an allowlisted origin cursor and replay sends only the identified contract", async () => {
  const state = client();
  const original = state.continuityPayload;
  original.continuity = { continuityToken: "synthetic-private-claim" };
  original.projection.cursor.continuityToken = "synthetic-private-cursor";
  original.projection.cursor.session.authorization = "synthetic-private-credential";
  let submitted;
  const api = harness(async (_, request) => {
    submitted = JSON.parse(request.body);
    assert.doesNotMatch(request.body, /synthetic-private|authorization|continuityToken|replayOwner/);
    return response(ack(submitted));
  });
  const event = api.queueLocalEvent(state, "turn:metric:ammo:-1");
  assert.ok(Object.isFrozen(event));
  assert.ok(Object.isFrozen(event.originCursor));
  assert.ok(Object.isFrozen(event.originCursor.session));
  assert.ok(Object.isFrozen(event.replayOwner));
  state.continuityPayload = continuityState(state);
  original.projection.cursor.session.sceneRevision = "changed-after-edit";
  original.projection.cursor.appliedThroughSequence = 99;
  await api.replayLocalQueue(state);
  assert.deepEqual(Object.keys(submitted).sort(), ["batchId", "identifiedEvents", "originCursor"]);
  assert.deepEqual(submitted.originCursor, continuityState(state).projection.cursor);
  assert.deepEqual(submitted.identifiedEvents, [{ eventId: event.eventId, text: event.text }]);
  assert.equal(state.localReplayQueue.length, 0);
});

for (const invalid of [null, {}, { session: {} }, ...[undefined, null, -1, 1.5, "1", Number.MAX_SAFE_INTEGER + 1]
  .map(appliedThroughSequence => ({ ...continuityState(client()).projection.cursor, appliedThroughSequence }))]) {
  test(`unknown or invalid edit origin (${JSON.stringify(invalid)}) never acquires a later binding`, async () => {
    const state = client();
    state.continuityPayload.projection.cursor = invalid;
    const api = harness(() => assert.fail("Unknown edit origin must not send"));
    const event = api.queueLocalEvent(state, "turn:metric:ammo:-1");
    assert.equal(event.originCursor, null);
    state.continuityPayload = continuityState(state);
    await api.replayLocalQueue(state);
    assert.equal(state.localReplayQueue[0], event);
    assert.equal(state.pendingReplayBatch, null);
    assert.match(state.statusMessage, /origin is unknown/);
  });
}

for (const missing of ["sceneId", "sceneRevision", "runtimeFingerprint"]) {
  test(`an edit without ${missing} stays unbound after fresh observation`, async () => {
    const state = client();
    delete state.continuityPayload.projection.cursor.session[missing];
    const api = harness(() => assert.fail("Incomplete origin must not send"));
    const event = api.queueLocalEvent(state, "turn:metric:ammo:-1");
    state.continuityPayload = continuityState(state);
    await api.replayLocalQueue(state);
    assert.equal(event.originCursor, null);
    assert.equal(state.localReplayQueue[0], event);
  });
}

for (const change of ["sessionId", "sceneId", "sceneRevision", "runtimeFingerprint", "sequence", "regressed sequence", "deviceId", "roleName", "missing cursor", "foreign payload"]) {
  test(`a changed ${change} before replay retains the edit without sending`, async () => {
    const state = client();
    const api = harness(() => assert.fail("Local origin mismatch must not send"));
    const history = { queued: true };
    state.projection.history.entries.push(history);
    const event = api.queueLocalEvent(state, "turn:metric:ammo:-1", history);
    const origin = JSON.stringify(event);
    changeReplayContext(state, change);
    await api.replayLocalQueue(state);
    assert.equal(JSON.stringify(event), origin);
    assert.equal(state.localReplayQueue[0], event);
    assert.equal(state.pendingReplayBatch, null);
    assert.equal(history.queued, true);
    assert.match(state.statusMessage, /origin.*(changed|unknown)/);
  });
}

function changeReplayContext(state, change) {
  if (change === "sequence") state.continuityPayload.projection.cursor.appliedThroughSequence++;
  else if (change === "regressed sequence") state.continuityPayload.projection.cursor.appliedThroughSequence--;
  else if (change === "missing cursor") state.continuityPayload = null;
  else if (change === "foreign payload") state.continuityPayload.sessionId = "other-session";
  else if (["deviceId", "roleName"].includes(change)) state[change] = "other-" + change;
  else state.continuityPayload.projection.cursor.session[change] = "other-" + change;
}

for (const change of ["sessionId", "sceneId", "sceneRevision", "runtimeFingerprint", "regressed sequence", "deviceId", "roleName", "missing cursor"]) {
  test(`a changed ${change} during replay cannot settle edits or install queue status`, async () => {
    const state = client();
    const pending = deferred();
    let submitted;
    const api = harness(async (_, request) => {
      submitted = JSON.parse(request.body);
      return pending.promise;
    }, () => assert.fail("Mismatched confirmation must not observe or settle"));
    api.applyServerQueueStatus(state, queueStatus("original-snapshot", 1, 1));
    const history = { queued: true };
    state.projection.history.entries.push(history);
    const event = api.queueLocalEvent(state, "turn:metric:ammo:-1", history);
    const replay = api.replayLocalQueue(state);
    const frozenBatch = state.pendingReplayBatch;
    changeReplayContext(state, change);
    pending.resolve(response({ ...queueStatus("new-snapshot", 2, 2), ...ack(submitted) }));
    await replay;
    assert.equal(state.localReplayQueue[0], event);
    assert.equal(state.pendingReplayBatch, frozenBatch);
    assert.equal(history.queued, true);
    assert.equal(state.queueSnapshot.token, "original-snapshot");
    assert.equal(state.projection.pendingQueueCount, 1);
    assert.equal(state.networkBusy, false);
    assert.match(state.statusMessage, /changed during confirmation/);
  });
}

test("a server stale-origin rejection retains the frozen batch, history and original queue snapshot", async () => {
  const state = metricState();
  const bodies = [];
  const api = harness(async (_, request) => {
    bodies.push(request.body);
    return response({ ...queueStatus("diagnostic-snapshot", 9, 0, false, true),
      message: "Replay origin sequence is stale." });
  }, () => assert.fail("Rejected replay must not settle or observe"));
  api.applyServerQueueStatus(state, queueStatus("original-snapshot", 1, 1));
  api.adjustMetric(state, "physical", 1);
  const edits = JSON.stringify(state.localReplayQueue);
  const history = JSON.stringify(state.projection.history);
  await api.replayLocalQueue(state);
  await api.replayLocalQueue(state);
  assert.equal(bodies.length, 2);
  assert.equal(bodies[0], bodies[1]);
  assert.equal(JSON.stringify(state.localReplayQueue), edits);
  assert.equal(JSON.stringify(state.projection.history), history);
  assert.equal(state.queueSnapshot.token, "original-snapshot");
  assert.equal(state.projection.pendingQueueCount, 1);
  assert.match(state.statusMessage, /origin sequence is stale/);
});

for (const rejection of [{ accepted: true, stale: true }, { accepted: "true" }]) {
  test(`invalid or stale acceptance ${JSON.stringify(rejection)} cannot settle identified edits`, async () => {
    const state = client();
    const api = harness(async (_, request) => response({ ...ack(JSON.parse(request.body)), ...rejection }));
    const event = api.queueLocalEvent(state, "turn:metric:ammo:-1");
    await api.replayLocalQueue(state);
    assert.deepEqual(state.localReplayQueue, [event]);
    assert.ok(state.pendingReplayBatch);
    assert.match(state.statusMessage, /not accepted/);
  });
}

test("sequence advancement during an accepted request settles only the submitted origin", async () => {
  const state = client();
  const pending = deferred();
  let submitted;
  const api = harness(async (_, request) => {
    submitted = JSON.parse(request.body);
    return pending.promise;
  });
  const first = api.queueLocalEvent(state, "turn:metric:ammo:-1");
  const replay = api.replayLocalQueue(state);
  state.continuityPayload.projection.cursor.appliedThroughSequence = 2;
  const second = api.queueLocalEvent(state, first.text);
  pending.resolve(response(ack(submitted)));
  await replay;
  assert.deepEqual(state.localReplayQueue, [second]);
  assert.equal(submitted.originCursor.appliedThroughSequence, 1);
  assert.equal(second.originCursor.appliedThroughSequence, 2);
  assert.equal(state.pendingReplayBatch, null);
});

test("lost response reconciles the exact batch after sequence advancement and keeps newer edits separate", async () => {
  const state = client();
  const bodies = [];
  const api = harness(async (_, request) => {
    bodies.push(request.body);
    if (bodies.length === 1) throw new Error("synthetic reply lost after commit");
    return response(ack(JSON.parse(request.body)));
  });
  const old = api.queueLocalEvent(state, "turn:metric:ammo:-1");
  await api.replayLocalQueue(state);
  state.continuityPayload.projection.cursor.appliedThroughSequence = 2;
  const newer = api.queueLocalEvent(state, old.text);
  await api.replayLocalQueue(state);
  assert.equal(bodies[0], bodies[1]);
  assert.equal(JSON.parse(bodies[1]).originCursor.appliedThroughSequence, 1);
  assert.deepEqual(state.localReplayQueue, [newer]);
  await api.replayLocalQueue(state);
  assert.equal(JSON.parse(bodies[2]).originCursor.appliedThroughSequence, 2);
  assert.deepEqual(JSON.parse(bodies[2]).identifiedEvents.map(item => item.eventId), [newer.eventId]);
  assert.equal(state.localReplayQueue.length, 0);
});

test("partial acceptance retries the original batch after advancement without reattaching settled edits", async () => {
  const state = client();
  const bodies = [];
  const api = harness(async (_, request) => {
    bodies.push(request.body);
    const batch = JSON.parse(request.body);
    return response(ack(batch, bodies.length === 1 ? [batch.identifiedEvents[0].eventId] : undefined));
  });
  const first = api.queueLocalEvent(state, "turn:metric:ammo:-1");
  const second = api.queueLocalEvent(state, first.text);
  await api.replayLocalQueue(state);
  assert.deepEqual(state.localReplayQueue, [second]);
  state.continuityPayload.projection.cursor.appliedThroughSequence = 3;
  const newer = api.queueLocalEvent(state, first.text);
  await api.replayLocalQueue(state);
  assert.equal(bodies[0], bodies[1]);
  assert.deepEqual(state.localReplayQueue, [newer]);
  assert.equal(state.pendingReplayBatch, null);
});

for (const change of ["sceneId", "sequence"]) {
  test(`queued edits with a different ${change} cannot be co-batched`, async () => {
    const state = client();
    const bodies = [];
    const api = harness(async (_, request) => {
      bodies.push(JSON.parse(request.body));
      return response(ack(bodies.at(-1)));
    });
    const first = api.queueLocalEvent(state, "turn:metric:ammo:-1");
    const firstContinuity = JSON.parse(JSON.stringify(state.continuityPayload));
    changeReplayContext(state, change);
    const second = api.queueLocalEvent(state, first.text);
    const secondContinuity = state.continuityPayload;
    state.continuityPayload = firstContinuity;
    await api.replayLocalQueue(state);
    assert.deepEqual(bodies[0].identifiedEvents.map(item => item.eventId), [first.eventId]);
    assert.deepEqual(state.localReplayQueue, [second]);
    await api.replayLocalQueue(state);
    assert.equal(bodies.length, 1);
    state.continuityPayload = secondContinuity;
    await api.replayLocalQueue(state);
    assert.deepEqual(bodies[1].identifiedEvents.map(item => item.eventId), [second.eventId]);
    assert.notEqual(bodies[0].batchId, bodies[1].batchId);
    assert.equal(state.localReplayQueue.length, 0);
  });
}

test("fresh scene observed during a request retains both scene origins and blocks retry", async () => {
  const state = client();
  const pending = deferred();
  let submitted;
  let calls = 0;
  const api = harness(async (_, request) => {
    calls++;
    submitted = JSON.parse(request.body);
    return pending.promise;
  });
  const first = api.queueLocalEvent(state, "turn:metric:ammo:-1");
  const replay = api.replayLocalQueue(state);
  state.continuityPayload = continuityState(state, null, { sceneRevision: "revision-2" });
  const second = api.queueLocalEvent(state, first.text);
  pending.resolve(response(ack(submitted)));
  await replay;
  await api.replayLocalQueue(state);
  assert.equal(calls, 1);
  assert.deepEqual(state.localReplayQueue, [first, second]);
  assert.equal(first.originCursor.session.sceneRevision, "revision-1");
  assert.equal(second.originCursor.session.sceneRevision, "revision-2");
});

test("a restored queue retains its captured origin and refuses incompatible fresh lineage", async () => {
  const state = client();
  const bodies = [];
  const api = harness(async (_, request) => {
    bodies.push(JSON.parse(request.body));
    return response(ack(bodies.at(-1)));
  });
  api.queueLocalEvent(state, "turn:metric:ammo:-1");
  state.localReplayQueue = JSON.parse(JSON.stringify(state.localReplayQueue));
  const saved = JSON.stringify(state.localReplayQueue);
  state.continuityPayload = continuityState(state, null, { sceneId: "fresh-scene" });
  await api.replayLocalQueue(state);
  assert.equal(bodies.length, 0);
  assert.equal(JSON.stringify(state.localReplayQueue), saved);
  state.continuityPayload = continuityState(state);
  await api.replayLocalQueue(state);
  assert.deepEqual(bodies[0].originCursor, JSON.parse(saved)[0].originCursor);
  assert.equal(state.localReplayQueue.length, 0);
});

test("restored pending batches retry identical bytes and freeze sanitized copies before awaiting", async () => {
  const state = client();
  const bodies = [];
  const pending = deferred();
  const api = harness(async (_, request) => {
    bodies.push(request.body);
    if (bodies.length === 1) throw new Error("synthetic lost response");
    return pending.promise;
  });
  api.queueLocalEvent(state, "turn:metric:ammo:-1");
  await api.replayLocalQueue(state);
  const restored = JSON.parse(JSON.stringify(state.pendingReplayBatch));
  restored.continuityToken = "synthetic-private-batch";
  restored.originCursor.session.authorization = "synthetic-private-session";
  restored.identifiedEvents[0].continuityToken = "synthetic-private-event";
  state.pendingReplayBatch = restored;
  state.localReplayQueue = JSON.parse(JSON.stringify(state.localReplayQueue));
  state.continuityPayload.projection.cursor.appliedThroughSequence = 2;
  const replay = api.replayLocalQueue(state);
  assert.equal(bodies[0], bodies[1]);
  assert.doesNotMatch(bodies[1], /synthetic-private/);
  assert.ok(Object.isFrozen(state.pendingReplayBatch.identifiedEvents[0]));
  restored.batchId = "altered-restored-batch";
  restored.originCursor.session.sceneId = "altered-restored-scene";
  restored.identifiedEvents[0].text = "altered-restored-event";
  pending.resolve(response(ack(JSON.parse(bodies[1]))));
  await replay;
  assert.equal(state.localReplayQueue.length, 0);
});

for (const legacy of ["identified edit", "pending batch"]) {
  test(`restored ${legacy} with unknown origin is refused without migration or network`, async () => {
    const state = client();
    const api = harness(() => assert.fail("Unknown restored origin must not send"));
    api.queueLocalEvent(state, "turn:metric:ammo:-1");
    state.localReplayQueue = JSON.parse(JSON.stringify(state.localReplayQueue));
    if (legacy === "identified edit") delete state.localReplayQueue[0].originCursor;
    else state.pendingReplayBatch = { batchId: "legacy-batch", identifiedEvents: state.localReplayQueue.map(({ eventId, text }) => ({ eventId, text })) };
    const saved = JSON.stringify([state.localReplayQueue, state.pendingReplayBatch]);
    await api.replayLocalQueue(state);
    assert.equal(JSON.stringify([state.localReplayQueue, state.pendingReplayBatch]), saved);
    assert.match(state.statusMessage, /unknown/);
  });
}

for (const change of ["text", "origin", "duplicate ID"]) {
  test(`altered queued ${change} cannot be settled by an old acknowledgement or retried as a duplicate`, async () => {
    const state = client();
    const pending = deferred();
    let submitted;
    let calls = 0;
    const api = harness(async (_, request) => {
      calls++;
      submitted = JSON.parse(request.body);
      return pending.promise;
    });
    const history = { queued: true };
    state.projection.history.entries.push(history);
    api.queueLocalEvent(state, "turn:metric:ammo:-1", history);
    const replay = api.replayLocalQueue(state);
    state.localReplayQueue = JSON.parse(JSON.stringify(state.localReplayQueue));
    if (change === "text") state.localReplayQueue[0].text += "-altered";
    if (change === "origin") state.localReplayQueue[0].originCursor.appliedThroughSequence++;
    if (change === "duplicate ID") state.localReplayQueue.push(state.localReplayQueue[0]);
    const altered = JSON.stringify(state.localReplayQueue);
    pending.resolve(response(ack(submitted)));
    await replay;
    state.continuityPayload.projection.cursor.appliedThroughSequence = 2;
    await api.replayLocalQueue(state);
    assert.equal(calls, 1);
    assert.equal(JSON.stringify(state.localReplayQueue), altered);
    assert.equal(history.queued, true);
    assert.ok(state.pendingReplayBatch);
  });
}

test("observational and no-replay surfaces preserve queued edits without sending", async () => {
  for (const blocked of ["canMutate", "canReplayLocalQueue"]) {
    const state = client();
    const api = harness(() => assert.fail("Disabled replay must not send"));
    const event = api.queueLocalEvent(state, "turn:metric:ammo:-1");
    if (blocked === "canMutate") state.projection.canMutate = false;
    else state.projection.sync.canReplayLocalQueue = false;
    await api.replayLocalQueue(state);
    assert.deepEqual(state.localReplayQueue, [event]);
    assert.equal(state.pendingReplayBatch, null);
  }
});

for (const reason of ["session not bootstrapped", "session lineage changed"]) {
  for (const priorClaim of [false, true]) {
    test(`HTTP 200 claim rejection (${reason}, prior claim ${priorClaim}) never installs diagnostic continuity`, async () => {
      const state = client();
      const prior = continuityState(state, priorClaim ? "previous-valid-token" : null);
      state.continuityPayload = prior;
      const observed = continuityState(state, null, reason === "session lineage changed" ? { sceneRevision: "revision-2" } : {});
      const observation = deferred();
      const requests = [];
      const elements = { "turn-continuity-status": {}, "turn-continuity-token": {} };
      const api = harness(async (url, request) => {
        requests.push({ url, request });
        if (request) {
          assert.equal(url, "/api/play/continuity/claim");
          assert.equal(request.method, "POST");
          assert.deepEqual(JSON.parse(request.body), { cursor: prior.projection.cursor, role: state.roleName,
            deviceId: state.deviceId, observerId: state.observerId });
          return response({ ...continuityState(state, "diagnostic-token", observed.projection.cursor.session),
            accepted: false, stale: reason === "session lineage changed", reason });
        }
        assert.equal(url, "/api/play/observe/synthetic-session");
        return observation.promise;
      }, null, { elements, renderContinuity: true });
      api.queueLocalEvent(state, "quick-action:player-mark-ready");
      const event = state.localReplayQueue[0];
      const claim = api.claimContinuityOnThisDevice(state);
      await new Promise(setImmediate);
      assert.equal(state.continuityPayload, prior);
      assert.match(state.statusMessage, /Device claim rejected/);
      assert.ok(state.statusMessage.includes(reason));
      assert.equal(elements["turn-continuity-token"].textContent, priorClaim ? "previous-valid-token" : "Pending");
      assert.equal(elements["turn-continuity-status"].textContent, priorClaim ? "Claimed on this device" : "Not claimed on this device");
      observation.resolve({ ...response(observed), ok: !priorClaim });
      await claim;
      if (priorClaim) {
        assert.equal(state.continuityPayload, prior);
        assert.match(state.statusMessage, /refresh failed.*previous claim was retained/);
      } else {
        assert.equal(state.continuityPayload.projection.cursor.session.sceneRevision, observed.projection.cursor.session.sceneRevision);
        assert.equal(state.continuityPayload.continuity, null);
      }
      assert.doesNotMatch(state.statusMessage, /diagnostic-token/);
      assert.match(state.statusMessage, /Device claim rejected/);
      assert.equal(state.networkBusy, false);
      assert.deepEqual(state.localReplayQueue, [event]);
      assert.equal(state.pendingReplayBatch, null);
      assert.equal(requests.length, 2);
    });
  }
}

test("explicitly accepted current-device/current-lineage claim installs once without replay", async () => {
  const state = client();
  state.continuityPayload = continuityState(state);
  const pending = deferred();
  let calls = 0;
  const elements = { "turn-continuity-status": {}, "turn-continuity-token": {} };
  const api = harness(async (url, request) => {
    calls++;
    assert.equal(url, "/api/play/continuity/claim");
    assert.equal(request.method, "POST");
    return pending.promise;
  }, null, { elements, renderContinuity: true });
  api.queueLocalEvent(state, "quick-action:player-mark-ready");
  const event = state.localReplayQueue[0];
  const claim = api.claimContinuityOnThisDevice(state);
  await api.claimContinuityOnThisDevice(state);
  pending.resolve(response({ ...continuityState(state, "accepted-token"), accepted: true, stale: false, reason: "accepted" }));
  await claim;
  assert.equal(calls, 1);
  assert.equal(elements["turn-continuity-status"].textContent, "Claimed on this device");
  assert.equal(elements["turn-continuity-token"].textContent, "accepted-token");
  assert.deepEqual(state.localReplayQueue, [event]);
  assert.equal(state.pendingReplayBatch, null);
  assert.equal(state.networkBusy, false);
});

for (const replyOrder of ["reconnect first", "claim first"]) {
  test(`reconnect waits for a pending claim with ${replyOrder} replies and never repeats the POST`, async () => {
    const state = client();
    const prior = continuityState(state);
    state.continuityPayload = prior;
    const pendingClaim = deferred();
    const pendingQueue = deferred();
    const requests = [];
    const elements = { "turn-continuity-status": {}, "turn-continuity-token": {} };
    const api = harness(async (url, request) => {
      requests.push({ url, request });
      if (request) {
        assert.equal(url, "/api/play/continuity/claim");
        assert.equal(request.method, "POST");
        assert.deepEqual(JSON.parse(request.body), { cursor: prior.projection.cursor, role: state.roleName,
          deviceId: state.deviceId, observerId: state.observerId });
        return pendingClaim.promise;
      }
      if (url.includes("/queue-status?")) return pendingQueue.promise;
      assert.equal(url, "/api/play/observe/synthetic-session");
      assert.equal(state.continuityPayload.continuity.continuityToken, "accepted-token");
      return response(continuityState(state, "accepted-token"));
    }, null, { elements, renderContinuity: true });
    api.queueLocalEvent(state, "quick-action:player-mark-ready");
    const event = state.localReplayQueue[0];
    const claim = api.claimContinuityOnThisDevice(state);
    await api.refreshNetworkSurfaces(state, "Reconnect detected.");
    await api.refreshNetworkSurfaces(state, "Reconnect detected again.");
    assert.equal(requests.length, 1);
    assert.equal(state.continuityPayload, prior);
    assert.equal(state.networkBusy, true);
    if (replyOrder === "reconnect first") {
      pendingQueue.resolve(response(queueStatus("reconnected-queue", 1, 0)));
      await new Promise(setImmediate);
      assert.equal(requests.length, 1);
      assert.equal(state.continuityPayload, prior);
    }
    pendingClaim.resolve(response({ ...continuityState(state, "accepted-token"), accepted: true, stale: false }));
    await new Promise(setImmediate);
    assert.equal(elements["turn-continuity-token"].textContent, "accepted-token");
    if (replyOrder === "claim first") {
      assert.equal(state.networkBusy, true);
      pendingQueue.resolve(response(queueStatus("reconnected-queue", 1, 0)));
    }
    await claim;
    assert.equal(requests.length, 3);
    assert.equal(requests.filter(item => item.request).length, 1);
    assert.equal(state.continuityPayload.continuity.continuityToken, "accepted-token");
    assert.equal(elements["turn-continuity-status"].textContent, "Claimed on this device");
    assert.equal(state.queueSnapshot.token, "reconnected-queue");
    assert.equal(state.pendingContinuityClaim, null);
    assert.equal(state.networkBusy, false);
    assert.deepEqual(state.localReplayQueue, [event]);
    assert.equal(state.pendingReplayBatch, null);
  });
}

test("a reconnect already in progress prevents a concurrent claim POST", async () => {
  const state = client();
  state.continuityPayload = continuityState(state);
  const pendingQueue = deferred();
  const requests = [];
  const api = harness(async (url, request) => {
    requests.push({ url, request });
    assert.equal(request, undefined);
    if (url.includes("/queue-status?")) return pendingQueue.promise;
    assert.equal(url, "/api/play/observe/synthetic-session");
    return response(continuityState(state));
  }, null);
  const reconnect = api.refreshNetworkSurfaces(state, "Reconnect detected.");
  await api.claimContinuityOnThisDevice(state);
  pendingQueue.resolve(response(queueStatus("reconnected-queue", 1, 0)));
  await reconnect;
  assert.equal(requests.length, 2);
  assert.equal(state.continuityPayload.continuity, null);
  assert.equal(state.networkBusy, false);
});

test("clearing private state cancels reconnects deferred behind a pending claim", async () => {
  const state = client();
  state.continuityPayload = continuityState(state);
  const accepted = { ...continuityState(state, "old-reply-token"), accepted: true, stale: false };
  const pendingClaim = deferred();
  const requests = [];
  const api = harness(async (url, request) => {
    requests.push({ url, request });
    assert.equal(url, "/api/play/continuity/claim");
    assert.equal(request.method, "POST");
    return pendingClaim.promise;
  }, null);
  const claim = api.claimContinuityOnThisDevice(state);
  await api.refreshNetworkSurfaces(state, "Reconnect detected.");
  api.clearPrivateDeviceData(state, false);
  const clearedStatus = state.statusMessage;
  pendingClaim.resolve(response(accepted));
  await claim;
  assert.equal(requests.length, 1);
  assert.equal(state.continuityPayload, null);
  assert.equal(state.statusMessage, clearedStatus);
  assert.equal(state.pendingContinuityClaim, null);
  assert.equal(state.networkBusy, false);
});

for (const mismatch of ["missing acceptance", "string acceptance", "stale", "session", "device", "observer", "lineage"]) {
  test(`claim with ${mismatch} cannot authorize diagnostic continuity`, async () => {
    const state = client();
    const prior = continuityState(state, "previous-valid-token");
    state.continuityPayload = prior;
    const payload = { ...continuityState(state, "unverified-token"), accepted: true, stale: false };
    if (mismatch === "missing acceptance") delete payload.accepted;
    if (mismatch === "string acceptance") payload.accepted = "true";
    if (mismatch === "stale") payload.stale = true;
    if (mismatch === "session") payload.projection.cursor.session.sessionId = "other-session";
    if (mismatch === "device") payload.continuity.deviceId = "other-device";
    if (mismatch === "observer") payload.continuity.observerId = "other-observer";
    if (mismatch === "lineage") payload.projection.cursor.session.runtimeFingerprint = "other-runtime";
    const requests = [];
    const api = harness(async (url, request) => {
      requests.push({ url, request });
      if (request) {
        assert.equal(url, "/api/play/continuity/claim");
        return response(payload);
      }
      assert.equal(url, "/api/play/observe/synthetic-session");
      return response(prior);
    }, null);
    await api.claimContinuityOnThisDevice(state);
    assert.equal(state.continuityPayload.continuity.continuityToken, "previous-valid-token");
    assert.match(state.statusMessage, /Device claim rejected/);
    assert.equal(requests.length, 2);
  });
}

for (const change of ["session", "device", "lineage", "in-place lineage", "private clear"]) {
  for (const accepted of [true, false]) {
    test(`late ${accepted ? "accepted" : "rejected"} claim after ${change} change cannot replace current state`, async () => {
      const state = client();
      state.continuityPayload = continuityState(state);
      const pending = deferred();
      const oldReply = { ...continuityState(state, "old-reply-token"), accepted, stale: !accepted };
      let calls = 0;
      const api = harness(async () => { calls++; return pending.promise; }, null);
      const claim = api.claimContinuityOnThisDevice(state);
      if (change === "session") state.sessionId = "new-session";
      if (change === "device") state.deviceId = "new-device";
      if (change === "private clear") api.clearPrivateDeviceData(state, false);
      const current = change === "in-place lineage" ? state.continuityPayload
        : continuityState(state, "current-token", change === "lineage" ? { sceneRevision: "revision-2" } : {});
      if (change === "in-place lineage") current.projection.cursor.session.sceneRevision = "revision-2";
      state.continuityPayload = current;
      state.statusMessage = "Current session status";
      pending.resolve(response(oldReply));
      await claim;
      assert.equal(calls, 1);
      assert.equal(state.continuityPayload, current);
      assert.equal(state.statusMessage, "Current session status");
      assert.equal(state.networkBusy, false);
    });
  }
}

test("rejection observation arriving after a session change cannot replace current continuity", async () => {
  const state = client();
  state.continuityPayload = continuityState(state);
  const oldObservation = continuityState(state, "old-observed-token");
  const pending = deferred();
  const api = harness(async (url, request) => request
    ? response({ ...continuityState(state, "diagnostic-token"), accepted: false, reason: "session not bootstrapped" })
    : pending.promise, null);
  const claim = api.claimContinuityOnThisDevice(state);
  await new Promise(setImmediate);
  state.sessionId = "new-session";
  state.continuityPayload = continuityState(state, "new-observed-token");
  const current = state.continuityPayload;
  state.statusMessage = "New session status";
  pending.resolve(response(oldObservation));
  await claim;
  assert.equal(state.continuityPayload, current);
  assert.equal(state.statusMessage, "New session status");
});

function metricState() {
  const state = client();
  Object.assign(state.projection, { canMutate: true, localRevision: 7, pendingQueueCount: 0,
    now: { statCards: [{ metricId: "physical", value: 0 }], inventoryCards: [{ itemId: "stim-patch", label: "Stim patch", quantity: 0 }] } });
  return state;
}

test("minus at zero does not change counters, history, queue, revision or ledger expectations", () => {
  const state = metricState();
  const api = harness(() => assert.fail("Local adjustments must not use the network"));
  api.applyServerQueueStatus(state, queueStatus("server-ledger-100", 100, 2));
  const before = JSON.stringify(state);
  for (let i = 0; i < 3; i++) {
    api.adjustMetric(state, "physical", -1);
    api.adjustMetric(state, "inventory:stim-patch", -1);
  }
  assert.equal(JSON.stringify(state), before);
});

test("clamped metric and inventory adjustments record only the effective delta with real event IDs", () => {
  const state = metricState();
  state.projection.now.statCards[0].value = 2;
  state.projection.now.inventoryCards[0].quantity = 1;
  const api = harness(() => assert.fail("Local adjustments must not use the network"));
  api.adjustMetric(state, "physical", -5);
  api.adjustMetric(state, "inventory:stim-patch", -5);
  assert.equal(state.projection.now.statCards[0].value, 0);
  assert.equal(state.projection.now.inventoryCards[0].quantity, 0);
  assert.deepEqual(state.localReplayQueue.map(item => item.text), ["turn:metric:physical:-2", "turn:inventory:stim-patch:-1"]);
  assert.equal(state.projection.localRevision, 9);
  const [inventory, metric] = state.projection.history.entries;
  assert.match(metric.detail, /changed by -2/);
  assert.match(inventory.detail, /changed by -1/);
  assert.equal(metric.eventId, state.localReplayQueue[0].eventId);
  assert.equal(inventory.eventId, state.localReplayQueue[1].eventId);
  assert.notEqual(metric.eventId, inventory.eventId);
  assert.equal(metric.queued, true);
  assert.equal(inventory.queued, true);
});

test("partial replay clears only the acknowledged history ID among identical actions", async () => {
  const state = metricState();
  const api = harness(async (_, request) => {
    const batch = JSON.parse(request.body);
    return response({ ...queueStatus("ledger-two-events", 2, 2), ...ack(batch, [batch.identifiedEvents[0].eventId]) });
  });
  api.adjustMetric(state, "physical", 1);
  api.adjustMetric(state, "physical", 1);
  const [second, first] = state.projection.history.entries;
  assert.equal(state.localReplayQueue[0].text, state.localReplayQueue[1].text);
  assert.notEqual(first.eventId, second.eventId);
  await api.replayLocalQueue(state);
  assert.equal(first.queued, false);
  assert.equal(second.queued, true);
  assert.equal(state.projection.history.entries.length, 2);
  assert.equal(state.localReplayQueue.length, 1);
  assert.equal(state.localReplayQueue[0].eventId, second.eventId);
  assert.equal(state.projection.localRevision, 9);
  assert.equal(state.projection.pendingQueueCount, 2);
  assert.equal(state.queueSnapshot.lastKnownSequence, 2);
});

test("lost replay reply retains provisional history and ledger expectations until the identical retry confirms", async () => {
  const state = metricState();
  const bodies = [];
  const api = harness(async (_, request) => {
    bodies.push(request.body);
    if (bodies.length === 1) throw new Error("synthetic reply lost after commit");
    return response({ ...queueStatus("ledger-one-event", 101, 1), ...ack(JSON.parse(request.body)) });
  });
  api.applyServerQueueStatus(state, queueStatus("ledger-before", 100, 0));
  api.queueQuickActionLocally(state, "player-mark-ready");
  const first = state.projection.history.entries[0];
  const evidence = JSON.stringify(first);
  await api.replayLocalQueue(state);
  assert.equal(JSON.stringify(first), evidence);
  assert.equal(first.queued, true);
  assert.equal(state.queueSnapshot.lastKnownSequence, 100);
  assert.equal(state.projection.pendingQueueCount, 0);
  api.queueQuickActionLocally(state, "player-mark-ready");
  const second = state.projection.history.entries[0];
  await api.replayLocalQueue(state);
  assert.equal(bodies[0], bodies[1]);
  assert.equal(first.queued, false);
  assert.equal(second.queued, true);
  assert.equal(state.localReplayQueue[0].eventId, second.eventId);
  assert.equal(state.queueSnapshot.lastKnownSequence, 101);
  assert.equal(state.projection.localRevision, 9);
});

test("unrelated action and anchor selections cannot relabel a settled history receipt", async () => {
  const state = metricState();
  const api = harness(async (_, request) => response(ack(JSON.parse(request.body))));
  api.adjustMetric(state, "physical", 1);
  const history = state.projection.history.entries[0];
  await api.replayLocalQueue(state);
  const evidence = JSON.stringify(history);
  state.projection.act = { actions: [{ actionId: "shoot", label: "Shoot" }] };
  state.projection.runsite = { anchors: [{ anchorId: "room" }] };
  api.selectAction(state, "shoot");
  api.selectAnchor(state, "room");
  assert.equal(JSON.stringify(history), evidence);
  assert.equal(state.localReplayQueue.length, 2);
  assert.ok(state.localReplayQueue.every(event => event.eventId !== history.eventId));
});

test("modifier and manual resolution history use their own replay identities", async () => {
  const state = metricState();
  state.projection.adjust = { options: [{ modifierId: "cover", label: "Cover", diceModifier: 1, source: "synthetic" }] };
  state.projection.act = { actions: [{ actionId: "review", label: "Review", ammoCost: 0 }] };
  state.projection.resolve = { dicePool: 2 };
  state.manualHits = 1;
  const api = harness(async (_, request) => response(ack(JSON.parse(request.body))));
  api.toggleModifier(state, "cover", true);
  api.resolveAction(state, true);
  const [resolution, modifier] = state.projection.history.entries;
  assert.equal(modifier.eventId, state.localReplayQueue[0].eventId);
  assert.equal(resolution.eventId, state.localReplayQueue[1].eventId);
  assert.equal(resolution.manual, true);
  assert.equal(resolution.hits, 1);
  assert.equal(modifier.queued, true);
  assert.equal(resolution.queued, true);
  await api.replayLocalQueue(state);
  assert.equal(modifier.queued, false);
  assert.equal(resolution.queued, false);
  assert.equal(resolution.manual, true);
  assert.equal(resolution.hits, 1);
});
