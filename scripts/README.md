# Repository tooling

- `validate.py`: topology, allowlist, feature/readme and contract-pin checks.
- `test_validation.py`: validator self-tests for topology, references, package policy, feature evidence and contract pins.
- `sync-contracts.py`: explicit copy from a reviewed backend root.
- `pin-contracts.py`: verify pins; `--write` is an explicit reviewed action.
- `fetch-source-docs.py`: read a path at the pinned Unity commit without modifying it.
- `package-sdk.py`: create and verify the unpublished CL-015 managed/transitive/native bundle, notices, importer metadata and AOT inventory; never publishes it or claims Unity/device execution.
- `verify-package-reproducibility.py`: clone a pinned revision twice into independent temporary checkouts, vary origin metadata, build fresh bundles, verify them, and archive complete hash/MVID/PDB comparisons.
- `build-upm-package.py`: generate the Git UPM payload under `upm/com.gindemit.game-platform` from `artifacts/sdk` (`--bundle`, `--output`, `--package-version`); `--verify` checks an existing payload tree, and `--validation-only` generates only into a new absolute external output without replacing the committed delivery. CI's release job and the provider `upm` check use it.
- `package-ui-kernel.py`: generate `upm/com.gindemit.game-platform-navigation` from `src/GamePlatform.Navigation.Kernel` at `--revision <sha>`, or `--check` it against canonical source; currently invokes git through the local `rtk proxy` wrapper.
- `compare-upm-provenance.py`: read-only comparison of a committed and a reproduced UPM tree; requires `--committed`, `--reproduced`, `--source-commit` and `--package-version`.
- `package-inspector/`: `PackageInspector.csproj`, a .NET assembly metadata inspector built and invoked by `package-sdk.py`; for configuration staging run `dotnet run --project scripts/package-inspector -- <dll>` (bin/obj outputs are ignored).
- `validate-g3-schema.py`: historical `0.4.0-g3-schema-checkpoint.1` mirror and carrier-mapping validator; it exits 1 on the current 0.5.0 mirror and is not a current check.
- `test_*.py`: suites run by `python3 -m unittest discover -s scripts -p 'test_*.py'` (validation, packaging, UPM package/provenance/validation output, contract sync, analyzer policy and configuration staging).

Schema-pin and generated-schema drift checking lives outside this folder:
`python3 src/GamePlatform.Serialization.MessagePack/generate-schema.py --check`.
