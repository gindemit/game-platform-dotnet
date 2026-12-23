# RemoteConfig

Owns versioned config, flags and assignment-aware query caches. `RemoteConfigFeature` is stubbed. Evidence: safe default/last-known policy and full app/account/cohort/locale/version isolation (A07).

This folder contains no implementation, and the legacy `RemoteConfigFeature` facade
remains unavailable. The optional implementation is the `GamePlatform.Configuration`
evaluator (`src/GamePlatform.Configuration`) and the `GamePlatform.Configuration.Client`
lifecycle/cache (`src/GamePlatform.Configuration.Client`), excluded from the ordinary
SDK UPM export. See [implementation](../../../docs/implementation/remote-config/IMPLEMENTATION.md)
and [client](../../../docs/implementation/remote-config/CLIENT.md).
