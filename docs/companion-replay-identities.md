# Private companion replay identities

## 31 December continuation and initial-input repair

An accepted identified POST may also return `advanceReceipt`: the committed
batch ID, writer scope (`Player:<device>` or `GameMaster:<device>`), exact
`fromCursor` and `toCursor`, and the committed `queueSnapshot`. This evidence
is stored with the batch in the same atomic ledger value. The sequence delta
must equal the complete submitted batch length. A count, a later observation,
or a successful identity acknowledgement alone cannot authorize continuation.

After **full** acknowledgement, the browser may carry matching **unsent** edits
to that cursor. Their event IDs, text, and captured `originCursor` remain intact;
`replayCursor`, `continuation`, and retained advance receipts record the explicit
transition. Only the same session, scene, revision, runtime fingerprint, device,
writer, prior cursor, and continuation can participate. Other origins stay in
the tab for review. Batches remain bounded to 100, allowing 205 edits to replay
as 100, 100, and 5, and allowing an edit made during a pending POST to follow it.

The next POST includes `continuation: { batchId, snapshotToken }` referencing
the prior server receipt, together with the effective `originCursor`. Under the
ledger lock, the server verifies the reference in the same writer scope, its
exact committed destination, and the current opaque timeline token. A legacy
append at the same sequence, queue acknowledgement, checkpoint advance, lineage
change, different device/writer, or stale receipt cannot authorize that POST.
The pending batch freezes this reference too: a lost response retries the same
batch ID, ordered event IDs, text, origin, and continuation. It never falls back
to a fresh batch or drops the reference after refusal.

Exact duplicate acknowledgements still settle already committed identities.
They return continuation evidence only while the original receipt's timeline
is current. Receipt-free old server records remain retryable without gaining
invented continuation authority. Partial acknowledgement cannot advance unsent
work. Browser checks also reject a receipt whose snapshot differs from its
response or from an intervening local observation.

Mutation taps before a complete initial observation leave counters, selections,
history, and the queue unchanged and ask the player to refresh trust. Previously
retained unbound or identityless entries remain available for reconciliation but
do not block a separate valid batch. The sync surface includes an expandable
**Review retained local edits** panel with copyable IDs, text, captured/effective
cursors, and continuation references. Keep the tab open and reconcile refused
entries with the owner; refresh never stamps unknown origins or silently rebases
them. This is memory-only recovery, with no browser persistence or automatic
resubmission under replacement identities.

Maintained checks cover 205 edits, a second edit during POST, early taps, retained
unbound inputs, exact duplicate retries, partial and malformed receipts, lineage,
writer and timeline refusal. `CompanionReplayChecks` additionally covers durable
restart, more than 100 server events, altered continuation keys, same-sequence
writers, acknowledgement and checkpoint changes. Node checks run locally;
compiled checks and browser/server integration remain the controller's checks.

## Base identified replay contract

The identified replay route accepts `batchId`, `identifiedEvents` (`eventId`,
`text`), and `originCursor` from the existing continuity `projection.cursor`.
IDs are generated once using
browser cryptographic randomness. A pending batch is frozen, retained for an
unconfirmed retry, and limited to 100 events. Actions added during that request
remain queued. A reply settles only IDs from that submitted batch, with a
matching `acknowledgedBatchId`, `retrySafe: true`, and explicit
`acknowledgedEventIds`. Counts alone cannot settle an identified batch.

The server stores the ledger and scoped batch receipts in one atomic value at
the existing ledger key. Replay uses the existing session mutation semaphore
and requires a previously established ledger and checkpoint. The identity scope is the existing trusted
session / role / device route; a device ID is not authentication. Matching
retries return the original identities without advancing the sequence or
appending again. Reusing an ID with different content is rejected. Different
IDs with identical text remain distinct actions. Receipts survive pending-queue
acknowledgement, legacy appends, and service restart.

Server settlement is durable before the POST response. The client settles its
open-tab queue before the separate device-status GET, whose failure is reported
as an observation failure. The existing privacy policy still forbids durable
private browser storage: `persistClientState` remains a no-op, private queues
are discarded on page close/reload, and legacy browser keys are still purged.
This change does not claim recovery of unsubmitted events after a browser
restart. No public bridge, install shell, service worker, or access gate is
opened by this protocol.

Pre-upgrade server ledgers remain readable. Their text entries receive no
invented IDs and are preserved on the first atomic migration to the versioned
ledger wrapper. Older clients may still submit `events: string[]`; replies
explicitly have `retrySafe: false`, no acknowledged identities, and a warning
against automatic retry after a lost reply. Text-only actions cannot be
deduplicated reliably. The new client retains any identityless in-memory
receipts for owner reconciliation instead of assigning fresh IDs to possibly
submitted actions. Malformed or unknown stored replay formats fail closed and
are retained for recovery. Receipts are retained for the ledger's lifetime;
an older server binary cannot safely read the new wrapper, so rollback must
retain the upgraded reader or use an explicitly reviewed recovery procedure.

## Origin-bound identified replay (managed wire contract)

The additive request field uses the package cursor shape, with no new shared
package contract or event grammar:

```json
{
  "batchId": "synthetic-batch",
  "identifiedEvents": [{ "eventId": "synthetic-event", "text": "turn:metric:ammo:-1" }],
  "originCursor": {
    "session": {
      "sessionId": "synthetic-session",
      "sceneId": "synthetic-scene",
      "sceneRevision": "synthetic-revision",
      "runtimeFingerprint": "synthetic-runtime"
    },
    "appliedThroughSequence": 12
  }
}
```

The browser must copy the trusted cursor **when each edit is made**, then retain
that copy with its identity. Refresh, reconnect, status observation, and retry
must never replace it. The receipt-backed effective cursor described above is
separate from that original evidence. A submitted batch has one origin: only edits with the
same session, scene, revision, runtime fingerprint, and observed sequence may
share it. Unknown legacy origins require owner review; refresh cannot stamp
them retroactively. Copy the cursor only, never the containing continuity
payload, continuity token, grant, cookie, or credential. Browser capture and
grouping use allowlisted cursor fields and retain the memory-only lifecycle.

For a new identified batch the server checks all four lineage fields and exact
observed sequence against the stored ledger and checkpoint high-water mark
(`max(ledger.lastKnownSequence, checkpoint.appliedThroughSequence)`). A cursor
ahead of or behind that value is stale. Missing origins and missing persisted
session state cannot initialize or rebind a replay. The queue holds the server
session lock. The event store compares against the current ledger under its
mutation lock, and rereads the checkpoint immediately before the atomic ledger /
receipt write. It never uses replay to reset a newer ledger. Rejected identified
responses are stale, acknowledge no identities, and retain the original server
bytes and client edits for review. Their response construction does not repair
lineage or migrate queue snapshot tokens.

An already accepted **exact batch** is checked before current-origin freshness.
Its ordered IDs, exact text, and original lineage/sequence must match its durable
receipt. It can therefore reconcile after a lost response, sequence advancement,
acknowledgement, or restart without appending or rewriting the checkpoint. The
store returns an explicit append count so a competing ledger advance cannot be
mistaken for this retry's mutation. Altered origin, IDs, order, or text is an
identity conflict; whitespace is not normalized into an accepted duplicate.
Reusing an event ID in another batch cannot change its origin. Regrouping old
events under a fresh batch ID is subject to new-batch freshness checks.

Version-1 receipts without `originCursor` remain readable. Only their exact
already accepted batch can reconcile with the same absent origin; attaching a
new cursor is an identity conflict. New originless identified submissions fail
closed. Explicit text-only `events` compatibility remains non-idempotent with
`retrySafe: false`; upgraded clients must never use it as a fallback for stale or
unknown identified edits. Existing acknowledgement snapshot checks, observer
gating, private browser storage restrictions, and role/device scope remain.

Limits: a plain cursor is a concurrency precondition, not a credential or proof
of edit time. The server cannot detect a client falsely labelling entirely new
events with one cursor; browser per-edit capture and grouping are essential.
The session and ledger locks coordinate this process only. Checkpoint and ledger
storage remain separate: this adds a final checkpoint read, not a distributed
transaction or protection from out-of-process/raw-store writers after that read.
Rollback must retain this origin-aware reader and append validation; older
binaries ignore the new field and cannot safely enforce the binding.

Managed regression additions cover absent/invented origins, changed scenes and
same-session revisions, runtime changes, future/behind/checkpoint sequence
mismatches, changes between preflight and append, unchanged stored bytes on
rejection, wire round-trip, exact retries after restart and advancement, altered
content/origin/order, and mixed known-event origins. Existing acknowledgement
fixtures now capture an origin once per new batch and keep it for retries;
legacy tokenless receipt fixtures remain unchanged.

This worker executed 17 existing local static privacy/install contract checks
(two JavaScript-executing cases deselected) and `git diff --check`, all passing.
Managed regression cases, package compilation, browser integration, and native
tests were **not executed**. The controller owns pinned-package builds and
integration; the historical verification notes below do not validate this change.

## Server acknowledgement snapshots (M01)

Queue status and replay responses now include a mobile-owned `queueSnapshot`:
`token`, `lastKnownSequence`, and `pendingEventCount`. The opaque random token
identifies the exact ordered pending queue, including its lineage. It contains
no session, device, event text, or account information and grants no authority.
The existing trusted route and role checks still apply; observers cannot
acknowledge or obtain a mutation reference.

The companion acknowledgement POST carries `{ "queueSnapshot": ... }` from the
last confirmed status. The browser freezes that body until a definite response;
a lost reply and an intervening status refresh never replace it. Repeated clicks
send once while a request is active. If A was acknowledged and B subsequently
arrived, retrying A's POST returns rejected/stale and retains B. Missing, invalid,
or stale references require refresh and a new explicit confirmation. Without a
snapshot, the browser's sync control becomes a read-only status refresh (disabled
offline or in flight); ACK requires another explicit action after refresh. The
server never substitutes a newly observed reference for a submitted one. The browser
applies the POST result before the separate device observation GET, so an
observation failure cannot turn confirmed settlement into a replay attempt.

The token, ledger, and replay receipts occupy one atomic stored value. Every
pending-queue mutation rotates the token, including partial acknowledgement,
same-sequence legacy append, and lineage reset. An identified replay retry that
adds nothing preserves the existing reference. Version comparison and prefix
trimming share the ledger mutation lock across store instances. Sequence and
complete pending count must also match; only the contiguous matching prefix is
trimmed. Old prefix requests cannot consume a repeated-text suffix. Rejected
requests preserve pending events and ledger sync provenance.

Both legacy plain ledgers and version-1 wrappers without a token are treated as
unconfirmed, including histories where A was acknowledged and same-text B was
appended at the same sequence before upgrade. A missing `syncVersionAmbiguous`
flag defaults to true. Refresh durably adds a new opaque snapshot token while
preserving all pending work, existing receipts, sequence, and sync timestamps.
It never reconstructs event identities. That reference survives reopening and
allows an explicit acknowledgement without inventing another action to advance
the sequence. Tokenless legacy requests remain fenced after refresh. A failed
migration leaves the old stored value available for recovery.

The shared `PlaySyncRequest` and `PlaySyncResponse` package contracts are unchanged.
The owned `/api/play/sync` handler accepts the token in the
`X-Play-Queue-Snapshot` header and adds `queueSnapshot` to its response alongside
the existing fields. `Accepted` and `Stale` reflect the actual store result.
Its projection cursor and snapshot sequence identify the ledger version; the
checkpoint retains its separate high-water mark, even when it is ahead. A
rejected response thus provides a usable version for an explicit refreshed
request. Call `BrowserSessionApiClient.GetQueueStatusAsync` to review the current
queue using only a GET. Keep that response's snapshot with the user's decision.
After confirmation, `BrowserSessionApiClient.SyncQueueSnapshotAsync` carries the supplied
reference and returns both the package response and owned snapshot metadata.
It never fetches a replacement identity during retry. External clients using
only the package DTOs must retain this owned metadata and submit the header;
legacy tokenless sync calls fail closed. No package version change is required
for this server extension; a shared cross-repo typed API requires owner coordination.

Ledger acknowledgement commits before checkpoint persistence. If checkpoint
writing fails, the rotated reference and replay receipts remain durable. A retry
of the old reference is rejected without consuming subsequent work or restoring
acknowledged events. Refresh exposes the remaining queue for confirmation.
Receipt retention, privacy rules, observer gating, and lineage authority remain
in force. Private browser queue references are memory-only and cleared with
private device state. Diagnostics use fixed text rather than identifiers or
tokens. The mutation lock coordinates one process; this does not add distributed
ledger transactions.

`CompanionAcknowledgementChecks` remains wired into `--companion-replay-only`
and the normal regression entry point. Existing cases retain delayed same-text
and distinct-text acknowledgement, partial prefixes, future versions, competing
writes, reopen, and failed commits. Additional cases execute the real mapped
endpoint/binder without network sockets or accounts, retry the same POST, load
both genuine legacy JSON formats, verify refresh identity persistence, preserve
observer restrictions, separate checkpoint and ledger versions, and inject
checkpoint failure after successful acknowledgement. Assertions and fixtures
use synthetic identifiers. The JavaScript suite executes the actual entry-point
functions and covers frozen acknowledgement retries, missing identities,
concurrent clicks, malformed replies, observation failure, and private clear.

For this M01 follow-up, only the scoped `git diff --check` was executed. The
JavaScript and C# behavioral tests and managed builds were **not executed**;
the controller owns validation. Earlier results below describe the preceding
replay-identity work, not validation of the current changes.

## Local verification and controller handoff

Historical checks from the preceding replay-identity worker:

```sh
node --test --experimental-test-isolation=none tests/mobile_turn_companion_replay.test.cjs
node --check src/Chummer.Play.Web/wwwroot/mobile-turn-companion.js
python3 -m pytest -q tests/test_mobile_private_data_lifecycle_contract.py tests/test_pwa_install_identity_contract.py
git diff --check
```

That earlier revision passed six JavaScript regressions and two Python modules. The
Node isolation option exposes individual case output in this worker; the default
`node --test tests/mobile_turn_companion_replay.test.cjs` invocation also passes.
There were no existing JavaScript test files in this checkout; this adds a
Node regression file around the actual private companion entry point.

The added `CompanionReplayChecks` cases and the existing C# ledger checks are
**not executed by this worker**. In the controller's serialized local package
slot, retain its approved package-feed environment and use the existing runner:

```sh
bash scripts/ai/with-package-plane.sh build src/Chummer.Play.RegressionChecks/Chummer.Play.RegressionChecks.csproj --nologo
bash scripts/ai/with-package-plane.sh run --project src/Chummer.Play.RegressionChecks/Chummer.Play.RegressionChecks.csproj --no-build -- --companion-replay-only
bash scripts/ai/with-package-plane.sh run --project src/Chummer.Play.RegressionChecks/Chummer.Play.RegressionChecks.csproj --no-build -- --file-backed-ledger-only
```

The focused C# cases cover file-backed restart/lost reply, distinct same-text
actions, concurrent retry, session/role/device scope separation, observer
rejection, old-client and pre-upgrade ledger behavior, conflicting IDs, atomic
write failure, and checkpoint failure after ledger commit. The normal regression
entry point also includes these cases. Package compilation and these C# checks
remain prerequisites for accepting the server change. No live probes, heavy
builds, publication, or production closure are claimed here.
