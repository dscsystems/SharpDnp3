# SharpDnp3

A DNP3 (IEEE Std 1815-2012) master and outstation in C#, with no third-party
native dependencies.

DNP3 is the protocol most of the electric utility industry uses between a SCADA
system and the equipment in a substation. This library implements both ends of
it: the **master** that polls, receives events and issues controls, and the
**outstation** that holds measurements, answers polls and executes those
controls. Both run over TCP, TLS, UDP, serial or an in-process pipe.

```console
$ dotnet add package SharpDnp3
```

.NET 10 or newer. One assembly, `SharpDnp3.dll`. The only package reference is
`System.IO.Ports`, and it is reached only from `SerialChannel`.

**Status: pre-1.0.** The version is `0.10.0` and the API is not stable yet. Pin a
version. Nothing here is a certified conformance claim — see
[before you put it in a substation](docs/user-guide.md#before-you-put-it-in-a-substation).

---

## A master in twenty lines

```csharp
using SharpDnp3;
using SharpDnp3.Channels;
using SharpDnp3.Master;

var handler = new ChannelHandler();

var master = new MasterSession(new MasterConfig
{
    LocalAddr = 1,    // this master's link address
    RemoteAddr = 10,  // the outstation's
    IntegrityOnStartup = true,
}, handler);

using var cts = new CancellationTokenSource();
using var channel = new TcpClientChannel("127.0.0.1:20000", Retry.Default);

var session = master.RunAsync(channel, cts.Token);   // runs until cancelled
await master.AddPeriodicScanAsync(TimeSpan.FromSeconds(5), Class.Class123, cts.Token);

await foreach (var u in handler.Updates.ReadAllAsync(cts.Token))
{
    Console.WriteLine($"{u.Type} {u.Index} = {u.Analog.Value} {u.Analog.Flags}");
}
```

## And the outstation it talks to

```csharp
using SharpDnp3;
using SharpDnp3.Channels;
using SharpDnp3.Outstation;

var outstation = new OutstationSession(new OutstationConfig
{
    LocalAddr = 10,
    RemoteAddr = 1,
    Database = new DatabaseConfig { Binary = 8, Analog = 4, DefaultClass = Class.Class1 },
});

using var channel = new TcpServerChannel(":20000");
var session = outstation.RunAsync(channel, cts.Token);

outstation.Update(db => db.UpdateAnalog(
    0, new Analog(11.2, Flags.Online, Timestamp.Now(DateTimeOffset.UtcNow))));
```

## Try it without any hardware

`Pipe.Create()` connects a real master to a real outstation in memory — the
actual link, transport, application and object layers, with no socket and no
device. Every integration test in this repository runs over it.

```csharp
var (masterSide, outstationSide) = Pipe.Create();
```

Or point the terminal explorer at its own built-in simulated substation:

```console
$ dotnet run --project src/SharpDnp3.Tools.Explorer -- -demo
```

---

## Downloads

The four command-line tools are built for every platform .NET 10 runs on and
attached to each [release](https://github.com/dscsystems/SharpDnp3/releases).
They are self-contained: **nothing needs to be installed, not even .NET.**

| Platform | Archive |
| --- | --- |
| Linux x64 · arm64 · arm32 (glibc) | `SharpDnp3-tools-<version>-linux-{x64,arm64,arm}.tar.gz` |
| Alpine and other musl systems | `SharpDnp3-tools-<version>-linux-musl-{x64,arm64,arm}.tar.gz` |
| Windows x64 · arm64 · x86 | `SharpDnp3-tools-<version>-win-{x64,arm64,x86}.zip` |
| macOS Apple silicon · Intel | `SharpDnp3-tools-<version>-osx-{arm64,x64}.tar.gz` |

One archive holds all four tools — `dnp3-explorer`, `dnp3-master`,
`dnp3-outstation` and `dnp3-decode` — sharing a single copy of the runtime:

```console
$ tar xzf SharpDnp3-tools-0.10.0-linux-x64.tar.gz
$ cd SharpDnp3-0.10.0-linux-x64
$ ./dnp3-outstation            # a simulated substation on :20000
$ ./dnp3-explorer -host 127.0.0.1:20000
```

Every release also carries `SHA256SUMS.txt`:

```console
$ sha256sum -c SHA256SUMS.txt --ignore-missing
```

The macOS binaries are not signed or notarised, so Gatekeeper will refuse them
until the quarantine attribute is cleared:

```console
$ xattr -dr com.apple.quarantine SharpDnp3-0.10.0-osx-arm64/
```

Building the tools yourself is `dotnet publish` away — see [building and
testing](#building-and-testing).

---

## What is implemented

| | |
| --- | --- |
| **Roles** | Master and outstation, both complete sessions with their own task scheduling |
| **Multi-master** | One outstation session serving several concurrent masters, each with its own event queue, sequence numbers and reservations |
| **Transports** | TCP client and server, TLS (mutually authenticated), UDP, serial, in-process pipe |
| **Reads** | Integrity polls, class polls, range scans, periodic scans |
| **Events** | Class 1/2/3 assignment, deadbands, confirmation-backed event buffer, unsolicited reporting |
| **Controls** | CROB and analog output setpoints, direct operate, select-before-operate, no-reply operate |
| **Time** | LAN and serial (delay-measured) synchronisation, `NEED_TIME` handling, relative-time (CTO) objects |
| **Files** | Group 70 transfer: read, write, delete, directory listing, file info, with a rooted directory handler and optional `AUTHENTICATE_FILE` |
| **Attributes** | Group 70's counterpart — group 0 device attributes, derived point counts included, and same-type writes to the ones you mark writable |
| **Freezes** | `IMMED_FREEZE`, `FREEZE_CLEAR` and scheduled `FREEZE_AT_TIME` for counters and analogs, with independent frozen-analog storage |
| **Command events** | Operated controls recorded as group 13/43 events in the class each output names |
| **Extended services** | Indexed time-and-interval objects, virtual terminals, datasets (groups 85–88), application/configuration function codes 15–19 and `ACTIVATE_CONFIG`, self-address discovery |
| **Secure Authentication** | A symmetric SAv5 subset (locally provisioned AES update keys, RFC 3394 session keys, SHA-256 HMAC, challenge/reply for every state-changing request) with security statistics |
| **Security reporting** | Structured events, connection and traffic limits, IP and link-address admission, peer identity, and application policy. See [connection hardening and security events](docs/security.md). |
| **Multidrop** | Several sessions sharing one serial line, with half-duplex turn taking and a bus registry |
| **Objects** | Groups 0, 1–4, 10–13, 20–23, 30–34, 40–43, 50–52, 60, 70, 80, 85–91, 110–113, 120–122, generated from a declarative spec |
| **Tooling** | Structured protocol decoder, four working command-line programs |

Not implemented: Secure Authentication aggressive mode, remote user and update-key
management and any MAC but SHA-256/16 (see the
[user guide](docs/user-guide.md#extended-services) for exactly what the subset
covers), automatic dataset prototype expansion, and typed dataset element
controls. The symmetric subset is independent of TLS and is **not** a certified
SAv5 profile.

---

## Repository layout

| Path | What it is |
| --- | --- |
| `SharpDnp3.sln` | All ten projects, grouped into `src`, `tests`, `conformance` and `build` folders |
| `src/SharpDnp3/` | The library — the only thing that ships as a package |
| `src/SharpDnp3.Tools.Explorer/` | `dnp3-explorer`, a terminal browser for one outstation |
| `src/SharpDnp3.Tools.Master/` | `dnp3-master`, a poller, recorder and control tool |
| `src/SharpDnp3.Tools.Outstation/` | `dnp3-outstation`, a simulated RTU with plant behind it |
| `src/SharpDnp3.Tools.Decode/` | `dnp3-decode`, an offline frame decoder |
| `tests/SharpDnp3.Tests/` | Unit and in-memory integration tests |
| `tests/SharpDnp3.Conformance.Tests/` | Hand-built fragments checked against what the standard requires |
| `tests/SharpDnp3.Interop.Tests/` | Runs against go-dnp3, opendnp3 and the otfabric/dnp3-interop reference images; skips when they are absent |
| `conformance/dnp3c/` | Runs Step Function I/O's dnp3c certification procedures against the outstation |
| `build/SharpDnp3.Generator/` | Generates the object codec table from the YAML spec |
| `docs/` | The reference documentation |

Inside the library, one directory per protocol layer: `Link/`, `Transport/`,
`App/`, `Objects/`, then `Master/`, `Outstation/`, `Channel/`, `Decoder/` and
`Multidrop/`.

---

## Documentation

- **[User guide](docs/user-guide.md)** — how to build a master, an outstation,
  or a tool that reads DNP3 traffic. Start here.
- **[API reference](docs/api.md)** — every public type and member, namespace by
  namespace.
- **[SKILL.md](SKILL.md)** — the same ground condensed for AI coding agents:
  the patterns, the gotchas that bite, and the commands to verify with.
- **[The example tools](src/README.md)** — four working programs, each with its
  own README.

New to DNP3 itself? [DNP3 in five
minutes](docs/user-guide.md#dnp3-in-five-minutes) covers the things that
surprise people arriving from Modbus.

---

## Building and testing

`SharpDnp3.sln` covers all ten projects — the library, the four tools, the
three test suites, the dnp3c device under test and the generator:

```console
$ dotnet build SharpDnp3.sln
$ dotnet test  SharpDnp3.sln
```

Or work on one project at a time:

```console
$ dotnet build src/SharpDnp3/SharpDnp3.csproj
$ dotnet test  tests/SharpDnp3.Tests/SharpDnp3.Tests.csproj
$ dotnet test  tests/SharpDnp3.Conformance.Tests/SharpDnp3.Conformance.Tests.csproj
```

Warnings are errors (`Directory.Build.props`), so a build that warns does not
pass.

The interop suite runs this stack against other implementations. It **skips**
rather than fails when they are not present, because an interop test that could
not reach its peer has proved nothing:

```console
$ GO_DNP3_BIN=/path/to/go-dnp3/bin OPENDNP3_BIN=/path/to/opendnp3/build/bin \
    dotnet test tests/SharpDnp3.Interop.Tests/SharpDnp3.Interop.Tests.csproj
```

`GO_DNP3_BIN` holds go-dnp3's `dnp3-master` and `dnp3-outstation`, and `gopeer`,
a small master/outstation built on go-dnp3's public packages that reaches the
extended services the stock binaries do not (Secure Authentication, datasets,
frozen analogs, command events, file authentication, time intervals, virtual
terminals, the management function codes). The same script builds the fourth
peer, `goprobe`, for Go master reads of device attributes and files.

```console
$ testdata/interop/gopeer/build.sh /path/to/go-dnp3 /tmp/go-dnp3-bin
$ GO_DNP3_BIN=/tmp/go-dnp3-bin dotnet test tests/SharpDnp3.Interop.Tests
```

Each extended service is exercised in both directions: our master against the go
outstation, and the go master against our outstation.

### otfabric/dnp3-interop

[otfabric/dnp3-interop](https://github.com/otfabric/dnp3-interop) publishes
reference outstations and masters as Docker images (opendnp3, DSC go-dnp3 and,
built locally, Step Function I/O dnp3), all with the same command line and
result documents. `tests/SharpDnp3.Interop.Tests/Otfabric/` runs this stack
against them in both directions, using that repository's `baseline` fixture
and following its `tests/cases.tsv`:

- `MasterTests`: our master against each reference outstation (integrity and
  range reads, direct and select-before-operate controls, restarts, time sync,
  freezes), asserting on what the outstation reports having received.
- `OutstationTests`: each reference master against our outstation, loaded with
  the same fixture (reads, controls, restarts, time sync, unsolicited reports,
  freezes), asserting on the master's result document and on what reached our
  command handler and application.

It needs Docker. The images are pulled on first use; a missing Docker or image
**skips** the test:

```console
$ dotnet test tests/SharpDnp3.Interop.Tests --filter "FullyQualifiedName~Otfabric"
```

| Variable | Meaning |
| --- | --- |
| `DNP3_INTEROP_TAG` | Release of the images, default `v0.5.1` |
| `DNP3_INTEROP_ADAPTERS` | Adapters to run, default `opendnp3,dscsystems,stepfunc` |
| `DNP3_INTEROP_IMAGE_PREFIX` | Default `ghcr.io/otfabric/dnp3-interop-` |
| `DNP3_INTEROP_NO_PULL` | Set to use only the images already present |

The stepfunc image is not published, because the licence of the Step Function
I/O crate forbids it. To include it, build it from the dnp3-interop checkout of
the same tag (`make image-stepfunc VERSION=v0.5.1`); it is skipped until then.
The `Interop` workflow builds the stepfunc image on its runner (never pushing
it) and runs all three weekly and on changes to the library or these tests.

### dnp3c conformance

[dnp3c](https://github.com/stepfunc/dnp3c) is an independent implementation of
the DNP Users Group's IED certification procedures, 3.1 rev 1 and 2.7.
`conformance/dnp3c/` runs it against the outstation; it needs Java 17 and Maven,
or Docker:

```console
$ KEEP_GOING=1 conformance/dnp3c/run.sh 3.1r1    # about an hour
$ KEEP_GOING=1 conformance/dnp3c/run.sh 2.7
```

The `Conformance` workflow runs both weekly and on demand. See
[its README](conformance/dnp3c/README.md) for how the harness fits together and
what the last run found.

### The generated object table

`src/SharpDnp3/Objects/Generated.*.cs` and `src/SharpDnp3/App/Generated.Sizes.cs`
are produced from `src/SharpDnp3/Objects/Spec/dnp3_objects.yaml`, the single
source of truth for every group, variation, size and field layout. **Do not edit
them by hand.** Change the spec and regenerate:

```console
$ dotnet run --project build/SharpDnp3.Generator -- -root .
$ dotnet run --project build/SharpDnp3.Generator -- -root . -check   # verify, don't write
```

The output is committed, so nobody consuming the library ever runs the
generator.

---

## Licence

GPL-3.0-or-later. See [LICENSE](LICENSE).

This is strong copyleft, and it is a library: **a program that links it must be
released under the GPL too.** That is the intended effect. If you need to link
from something proprietary, this is not the right licence for you, and no
exception is offered.

Copyright © 2026 Ricardo Olsen / DSC Systems.
