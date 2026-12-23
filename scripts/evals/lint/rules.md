# C5 pre-review lint rules

Each rule restates an invariant from the SDK `AGENTS.md`, `src/AGENTS.md`,
`tests/AGENTS.md` or an adapter `AGENTS.md`. The lint subject cites one rule ID per
finding. The IDs are fixed for slice 1; renaming one invalidates the dataset labels.

| Rule ID | Invariant | Source |
|---|---|---|
| `NO-JSON-FALLBACK` | The HTTP adapter never falls back to JSON (diagnostic or otherwise) after a MessagePack decode error. A decode failure is a protocol failure. | `src/GamePlatform.Transport.Http/AGENTS.md` |
| `RETRY-IDENTITY` | Retries preserve the operation identity (operation ID, sequence, idempotency key). A retry never mints a new identity, and cancellation never implies a commit rollback. | `src/GamePlatform.Transport.Http/AGENTS.md` |
| `PUSH-ACK-CURSOR` | Push acknowledgements never advance pull cursors or pull checkpoints. Only an applied pull page advances the pull cursor. | `AGENTS.md` (Architecture and correctness) |
| `NO-FAKE-STATE` | Production code never fakes authentication, `Ready`, confirmed value, transactions, synchronization acknowledgement or provider success. Fakes are test/sample-only. | `AGENTS.md` |
| `MP-TYPED-FAILCLOSED` | The MessagePack adapter keeps its typed, bounded, fail-closed surface: generic codec entry points stay constrained to reference DTO types, decoding stays bounded, and new schema/runtime surface stays unavailable until its own evidence exists. Generated code and its generator change together. | `src/GamePlatform.Serialization.MessagePack/AGENTS.md`, `7417d1e` |
| `SIGNED64-CHECKED` | Revisions, sequences and economic values use checked signed 64-bit arithmetic. No narrowing to `int`, no unchecked overflow. | `AGENTS.md` |
| `SHARED-TRANSACTION` | The local game projection, sequence and immutable outbox are written in one real transaction. | `AGENTS.md` |
| `UUIDV7-IDS` | New distributed IDs use UUIDv7; issued provider IDs are preserved. | `AGENTS.md` |
| `NO-SECRETS-IN-LOGS` | No secrets, tokens, receipts or private payloads in logs or source. | `AGENTS.md` |
| `DETERMINISTIC-TESTS` | Tests use deterministic clocks/IDs and controlled races, not wall-clock sleeps. A delay driven by a fake time provider is deterministic and allowed. | `tests/AGENTS.md` |

Out of scope for the lint: style, naming, file layout, performance, and anything
not listed above. A diff that violates none of these rules must produce no finding.
