const assert = require("node:assert/strict");
const { readFileSync } = require("node:fs");
const { resolve } = require("node:path");
const { test } = require("node:test");
const { webcrypto } = require("node:crypto");
const vm = require("node:vm");

const source = readFileSync(resolve(__dirname, "../src/Chummer.Play.Web/wwwroot/mobile-turn-companion.js"), "utf8");
function harness(fetch, observe = async () => {}, { elements = {}, renderSync = false, network = { onLine: true }, onRender = () => {} } = {}) {
  const window = {
    crypto: webcrypto, addEventListener() {}, setTimeout() {},
    localStorage: { length: 0 },
  };
  const context = vm.createContext({ window, navigator: network, fetch, observe, renderSync, onRender,
    document: { readyState: "loading", addEventListener() {},
      getElementById: id => elements[id] || null, querySelectorAll: () => [] } });
  // Run the real entry point and queue functions. Sync-control tests also keep
  // the real sync rendering and observation boundary. Never use real network/data.
  assert.match(source, /\}\(\)\);\s*$/);
  vm.runInContext(source.replace(/\}\(\)\);\s*$/, `
    render = function (client) {
      if (renderSync) renderSyncSurface(client);
      onRender(client);
    };
    if (observe) refreshClaimedDeviceStatus = observe;
    window.replayTests = { queueLocalEvent, replayLocalQueue, clearPrivateDeviceData,
      acknowledgeServerQueue, applyServerQueueStatus, refreshNetworkSurfaces,
      renderSyncSurface, attachHandlers };
  })();`), context);
  return window.replayTests;
}
function client() {
  return { sessionId: "synthetic-session", roleName: "player", deviceId: "synthetic-device",
    localReplayQueue: [], pendingReplayBatch: null, networkBusy: false,
    queueSnapshot: null, pendingQueueAcknowledgement: null,
    projection: { history: { entries: [] }, trust: {}, sync: {} } };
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
