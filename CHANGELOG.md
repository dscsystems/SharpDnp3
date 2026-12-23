# Changelog

The API is not stable yet: a minor version may change it. Pin a version.

## 0.11.0 — 2026-12-22

Brings the library to parity with go-dnp3's changes after 0.9.1.

### Added

- Master: `ScanAllAsync`, `FreezeAsync`, `AssignClassAsync`,
  `InitializeDataAsync`, `InitializeApplicationAsync`, `StartApplicationAsync`,
  `StopApplicationAsync`, `SaveConfigurationAsync`,
  `ActivateConfigurationAsync` and `AppendFileAsync`.
- Master: `ITimeAndIntervalHandler`, `IDeadbandHandler` (g34) and
  `ISecurityStatisticHandler` (g121/g122).
- Outstation: gapped point indexes (`DatabaseConfig.Indexes`),
  `ClockConfig.Synchronized`, `DatabaseConfig.FrozenEventsOnChange`,
  `ILinkStatusObserver`, `IBroadcastObserver` and reads of analog deadbands
  (group 34).
- `IFileAborter`, which a file write stream implements to discard a write that
  did not complete, and `NoPeerException`.

### Changed

- **Command results are checked against the request.** A command the echo does
  not account for is `Undefined` and the request fails; no OPERATE follows such
  a SELECT.
- **Cancelling a request now withdraws it.** It is not sent if still queued, and
  no later step of it is sent. A transmitted command still cannot be recalled.
- **`WriteFileAsync` and `AppendFileAsync` read exactly the declared size.** A
  source that ends early is an error and the transfer is aborted.
- File responses must match the request identifier, handle and block.
- `FreezeAtTimeAsync` and `FreezeAsync` reject an interval that is not a whole
  number of milliseconds.
- Requests naming missing points (deadbands, virtual terminals, freezes, class
  assignments, time-and-interval) set `PARAMETER_ERROR` or `OBJECT_UNKNOWN`.
- `DEVICE_RESTART` is cleared only by writing zero to index 7 of g80v1; other
  indication writes, and NaN, infinite or negative deadbands, are refused.
- A selection may be operated only by the master that made it.
- GET_FILE_INFO answers with the requested name.

### Fixed

- UDP replies follow the latest sender when no peer is configured and `PinPeer`
  is off, and an outstation with no peer yet no longer reconnects in a loop.
- SAv5: the master answers challenges with fewer than 32 octets of challenge
  data; the outstation refuses aggressive mode requests with error 4.
- A confirmed link no longer rejects the next request while the previous frame
  is unacknowledged.
- Events sent but not confirmed are offered again after a reconnect.
- Unsolicited and authentication responses wait for a busy link.
- Long attribute reads are split across fragments.
- Attribute lists of 128 entries or more can be parsed.
- `dnp3-master` records frozen analogs and virtual terminals.
- The tools and generator use YamlDotNet 18.1.2, clearing the NU1903
  high severity advisory against 16.3.0.

### Migrating

- Code that passed `WriteFileAsync` a size larger than its source must pass the
  true size.
