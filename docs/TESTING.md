# Testing and acceptance

The current repository gate is:

```sh
python3 scripts/validate.py
python3 src/GamePlatform.Serialization.MessagePack/generate-schema.py --check
python3 -m unittest discover -s scripts -p 'test_*.py'
dotnet restore GamePlatform.sln --locked-mode
dotnet format GamePlatform.sln whitespace --verify-no-changes --no-restore --exclude src/GamePlatform.Storage.Sqlite/Vendor/SQLite.cs
dotnet build GamePlatform.sln -c Release --no-restore
dotnet test GamePlatform.sln -c Release --no-build --no-restore
python3 scripts/package-sdk.py
```

This matches the CI build job order. `generate-schema.py --check` verifies schema pins and that `QualificationSchemas.g.cs` matches the reviewed contracts.

Additional generated-payload checks are run by the release job or locally; they are not part of the CI build job: `python3 src/GamePlatform.Serialization.MessagePack/generate-dto-mapper.py --check`, `python3 scripts/build-upm-package.py --verify` (verifies the existing `--output` tree, default `upm/com.gindemit.game-platform`; generation without `--verify` needs `artifacts/sdk` from `package-sdk.py`; CI's release job generates then verifies with `--package-version`) and `python3 scripts/package-ui-kernel.py --check` (navigation UPM; currently needs the local `rtk` wrapper).

`scripts/validate.py` checks topology, JSON, targets/references, feature catalog/readmes and contract hashes for the main `contracts/snapshot.json` plus the Friends and Profiles manifests. Schema pins from the Teams, Leaderboards, Daily and Native Purchases manifests are verified by `generate-schema.py --check` (CI). The pinned fixtures `leaderboards/fixtures.json` and `native-purchases/fixtures.json` have no automated hash check, and `teams/fixtures.json` is not pinned (`teams/snapshot.json` pins only the schema and uses key `version`, not `contractVersion`). The xUnit suites cover portable contracts, codecs, HTTP, SQLite, synchronization and bounded feature services. Packaging is deterministic and unpublished; it does not deploy or publish anything.

Cross-repository planning checks run from the [workspace CLI](https://github.com/gindemit/game-platform-workspace/blob/main/README.md). They are not required to build or validate this SDK. The local manifest contains SDK-only evidence; the full original integration ledger and its tests live in the workspace.

Exact Unity import, IL2CPP, device, browser, PostgreSQL peer and hosted-service results are separate evidence. The current qualified and open boundaries are summarized in [IMPLEMENTATION_STATUS.md](IMPLEMENTATION_STATUS.md) and the campaign checkpoint. Never infer a runtime pass from source/.NET success or report skipped/unrun environments as passing. Older P1/P2 reproduction scripts and their outputs remain dated evidence under `docs/implementation/evidence/`.
