# Private companion replay identities

The normal private turn companion submits `batchId` and `identifiedEvents`
(`eventId`, `text`) to its existing replay route. IDs are generated once using
browser cryptographic randomness. A pending batch is frozen, retained for an
unconfirmed retry, and limited to 100 events. Actions added during that request
remain queued. A reply settles only IDs from that submitted batch, with a
matching `acknowledgedBatchId`, `retrySafe: true`, and explicit
`acknowledgedEventIds`. Counts alone cannot settle an identified batch.

The server stores the ledger and scoped batch receipts in one atomic value at
the existing ledger key. Replay uses the existing session mutation semaphore,
including resume initialization. The identity scope is the existing trusted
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
