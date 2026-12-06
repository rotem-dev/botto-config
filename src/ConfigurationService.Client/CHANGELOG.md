# Changelog

All notable changes to the `Botto.Config.Client` package (C# namespace and assembly: `ConfigurationService.Client`) are listed here.
The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/). Versions follow [Semantic Versioning](https://semver.org/).
While the major version is 0, a minor version (0.x.0) may contain breaking changes.

## [Unreleased]

### Changed

- Package id changed to `Botto.Config.Client`; namespace unchanged (`ConfigurationService.Client`). The old id belongs to someone else on nuget.org.

### Added

- Package metadata for a public release: license (MIT), repository link, SourceLink, symbol package (snupkg), tags.

## [0.2.0]

First version described here. It is not yet published to any feed.

### Added

- Loads the settings of one application and tenant pair into `IConfiguration`, and keeps them current (change notifications with a conditional snapshot read).
- Typed options (`IOptionsMonitor<T>`) and `OnChange` callbacks.
- Several named pairs in one host, each fully isolated.
- Keeps the last valid snapshot during an outage and recovers by itself.
- Health checks and metrics for each pair.
- Client secret reload: a running application picks up a new client secret from a configuration source that reloads (secret file, mounted Kubernetes secret, Key Vault provider with a reload interval), without a restart.
- Targets `net10.0`.

### Changed

- Version 0.1.0 plus client secret reload (design: ADR-0004).
