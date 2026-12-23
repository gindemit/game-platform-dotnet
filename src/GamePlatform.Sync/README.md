# GamePlatform.Sync

Owns portable ordering, retry and reconciliation policy over backend/storage ports. Excludes timers tied to Unity Update and codec/storage implementations. The bounded CL-009 sender leases only the next contiguous durable command, preserves immutable identity under retry/uncertainty, and persists terminal acceptance or rejection before advancing.

`OrderedCommandSender.RunCycleAsync` also returns the failure. It reports `Blocked`
when the command cannot be encoded, needs an upgrade, or got a 400 or 409 whose
valid protocol error says `retryable: false`; a gateway page never blocks: the command stays durable and pending at the head of its stream, later
commands wait behind it, and this sender does not send it again. A new sender, or
`AllowBlockedRetry`, gives it one more attempt; stream recovery can still read it.
`RunOnceAsync` keeps its original results by failure kind: a blocked validation
error is `Retryable`; a blocked conflict, protocol or upgrade error is
`OutcomeUncertain`.

`SyncCycleRunner` runs one bounded push-then-pull cycle and returns the delay to
the next one from `SyncRetryBackoff`. The host still owns the timer, cancellation,
threading and connectivity signals.

The bounded CL-010 coordinator consumes an injected private-sync remote, resumes durable bootstrap pages, installs only a complete final-page snapshot, pulls one fixed-watermark page at a time, and routes reset responses back through snapshot replacement. It does not claim a live HTTP provider or backend success. Gates: A03–A05, A07.
