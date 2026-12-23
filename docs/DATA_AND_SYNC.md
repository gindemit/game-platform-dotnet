# Data and synchronization contract

The account-scoped serialized SQLite executor allocates sequence, updates provisional projection and enqueues immutable operation bytes in one transaction. Sequences begin at one; stream IDs survive restart and new databases receive new streams. Assigned commands are never rewritten. Terminal rejection finalizes ordering without becoming success; transient errors do not finalize.

Initial provisioning stages every page at one boundary and marks Ready only after atomic install. Pull reads complete committed groups to a fixed high watermark. Visibility-generation changes and retention expiry require reset/snapshot handling that preserves pending work. Durable state, outbox, receipts and checkpoints are not TTL caches. The portable SQLite/sync implementations and focused tests cover these mechanics; live host, Unity and device evidence remain separate acceptance boundaries.

## Restored-server stream recovery (deviation from BE-002 R2.7)

R2.7 asks the client to inspect the stream when it suspects a server restore. On the regressed-boundary path described here, `PrivateSyncCoordinator` does not call the recovery inspection or rotation operations. When a bootstrap boundary's `finalizedThrough` is below local terminal state, `PrivateSyncCoordinator` looks up the receipt of every local terminal command above it (`getReceipt`):

- A found receipt means the boundary is stale, so the bootstrap restarts once. A second stale boundary, or a found receipt whose outcome disagrees with the local one, blocks with `StreamRecoveryRequired`.
- An absent receipt allows replay only when its authoritative `observedFinalizedThrough` equals the boundary. Otherwise the boundary is treated as stale.
- A `409` conflict from the lookup (`operation_identity_conflict`, `stream_sequence_conflict`) blocks with `StreamRecoveryRequired`. Other lookup failures return `RemoteFailure` and are retried.
- When every receipt is absent, the commands return to `pending` on the same stream with their original identity and last terminal result, and the local finalized sequence drops to the boundary. They are replayed in order, and the replayed outcome overwrites the stored result.

On this path the stream is not rotated. Rotating before the replay would abandon the lost accepted commands, and R2.9 forbids losing accepted value. No wire change is involved.

Explicit account-owned recovery is separate: `CommandStreamRecoveryCoordinator` inspects the prior stream (`InspectAsync`) and, when recovery is required, rotates to a new UUIDv7 successor stream through `RecoverAsync` with a durable recovery journal, then bootstraps the successor. See the [stream recovery implementation](work/stream-recovery-2026-10-11/IMPLEMENTATION.md).
