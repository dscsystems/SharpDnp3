# SharpDnp3 user guide

How to build a DNP3 master, an outstation, or a tool that reads DNP3 traffic,
using this library.

For the exhaustive list of types and signatures, see the
[API reference](api.md).

**Contents**

- [Install](#install)
- [DNP3 in five minutes](#dnp3-in-five-minutes)
- [Building a master](#building-a-master)
- [Building an outstation](#building-an-outstation)
- [Transports](#transports)
- [Variations and precision](#variations-and-precision)
- [Events, classes and deadbands](#events-classes-and-deadbands)
- [Controls](#controls)
- [Time synchronisation](#time-synchronisation)
- [Device attributes](#device-attributes)
- [File transfer](#file-transfer)
- [Multidrop: several sessions on one line](#multidrop-several-sessions-on-one-line)
- [Testing without hardware](#testing-without-hardware)
- [Decoding traffic](#decoding-traffic)
- [The example tools](#the-example-tools)
- [Logging and observability](#logging-and-observability)
- [Troubleshooting](#troubleshooting)
- [Before you put it in a substation](#before-you-put-it-in-a-substation)

---

## Install

```console
$ dotnet add package SharpDnp3
```

.NET 10 or newer. The library depends on the base class library plus
`System.IO.Ports`, which is reached only from `SerialChannel`.

**Licence: GPLv3 or later.** This is strong copyleft, and it is a library: a
program that links it must be released under the GPL too. That is the intended
effect. If you need to link from something proprietary, this is not the right
licence for you and no exception is offered.

---

## DNP3 in five minutes

If you have used Modbus, the things that will surprise you are here.

**Two roles.** A *master* polls; an *outstation* answers. An outstation is the
device in the field — an RTU, a relay, a meter. The master is the SCADA system.
This library implements both.

**Link addresses, not IP.** Every station has a 16-bit link address, and it is
independent of the IP address or the serial port. A master at address 1 talks to
an outstation at address 10 over a socket that knows nothing about either. Both
ends must agree, and getting them wrong produces silence rather than an error —
frames addressed to nobody are simply dropped. This is the single most common
commissioning problem.

**Points are typed and indexed.** Binary inputs, analog inputs, counters, binary
outputs, analog outputs, each independently indexed from zero. Binary input 3 and
analog input 3 are different points. There is no shared register space.

**Static values and events are different things.** A *static* read returns the
point's present value. An *event* is a record that the value changed, queued by
the outstation when it changed and delivered later. A master that only reads
static values sees the current state but misses everything that happened between
polls — which is the entire point of a sequence-of-events record. Events are how
you learn that a breaker opened and reclosed while you were not looking.

**Classes are how you ask for events.** Every point is assigned to event class 1,
2 or 3 (or to none, suppressing its events). Class 0 is not an event class at
all: it means "all static data". So:

- an **integrity poll** is class 0+1+2+3 — everything, static and queued events,
  which re-baselines the master's whole picture (`Class.All`);
- a **routine event poll** is class 1+2+3 (`Class.Class123`);
- conventionally class 1 is the urgent data and class 3 the least urgent, but
  nothing in the protocol enforces that. It is a configuration convention.

**Unsolicited responses** are the outstation pushing events without being asked.
They have to be enabled at both ends: the outstation must be built with
unsolicited capability, and the master must send ENABLE_UNSOLICITED for the
classes it wants.

**Quality flags travel with every value.** The `Online` bit is the one that
matters most: cleared, the value beside it is not trustworthy. A value of zero
with `Online` clear does not mean the measurement is zero.

**Internal indications (IIN)** are two octets on every response — the outstation's
running health report. `DEVICE_RESTART` means it has restarted and its event
history is gone, so nothing short of an integrity poll will make the master's
picture correct again. `EVENT_BUFFER_OVERFLOW` means events were lost.
`NEED_TIME` means the clock wants setting.

**Confirmation is a real protocol step.** When an outstation sends events it asks
the master to confirm; the events are held until it does, and re-sent if it does
not. This library gets that right on both ends, and it is why events survive a
dropped connection.

---

## Building a master

### The smallest useful master

```csharp
using SharpDnp3;
using SharpDnp3.Channels;
using SharpDnp3.Master;

// Receives everything the master decodes. Deriving from NopHandler means we
// implement only the methods we care about.
internal sealed class PrintingHandler : NopHandler
{
    public override void HandleBinary(HeaderInfo info, IReadOnlyList<Indexed<Binary>> values)
    {
        foreach (var v in values)
        {
            Console.WriteLine(
                $"BI {v.Index} = {v.Value.Value}  " +
                $"{v.Value.Flags.StringFor(PointType.Binary)}  " +
                $"{(info.IsEvent ? "event" : "static")}  {v.Value.Time}");
        }
    }

    public override void HandleAnalog(HeaderInfo info, IReadOnlyList<Indexed<Analog>> values)
    {
        foreach (var v in values)
        {
            Console.WriteLine($"AI {v.Index} = {v.Value.Value}  " +
                              $"{v.Value.Flags.StringFor(PointType.Analog)}");
        }
    }
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

var master = new MasterSession(new MasterConfig
{
    LocalAddr = 1,   // our link address
    RemoteAddr = 10, // the outstation's

    // The standard startup sequence: turn unsolicited reporting off, re-baseline
    // with an integrity poll, then turn on the classes we want.
    DisableUnsolOnStartup = true,
    IntegrityOnStartup = true,
    UnsolClassMask = Class.Class123,

    ResponseTimeout = TimeSpan.FromSeconds(5),
    KeepAlive = TimeSpan.FromSeconds(30),
}, new PrintingHandler());

using var channel = new TcpClientChannel("127.0.0.1:20000", Retry.Default);

// RunAsync owns the session loop. It completes when the token is cancelled.
var session = master.RunAsync(channel, cts.Token);

// Poll events every five seconds and re-baseline every five minutes. These
// return as soon as the scan is queued.
await master.AddPeriodicScanAsync(TimeSpan.FromSeconds(5), Class.Class123, cts.Token);
await master.AddPeriodicScanAsync(TimeSpan.FromMinutes(5), Class.All, cts.Token);

try
{
    await session;
}
catch (OperationCanceledException)
{
    // Ctrl-C is how this ends.
}
```

Three things to notice.

`RunAsync` runs until cancelled, so hold the `Task` and cancel the token to stop
it. It reconnects on its own: a dropped socket is not an error you need to
handle, it is the `Retry` policy doing its job. There is no `Stop`, `Close` or
`Dispose` on the session — **cancellation is the shutdown path**.

**Every request method is safe to call from any thread.** `IntegrityPollAsync`,
`ScanRangeAsync`, `DirectOperateAsync` and the rest submit a task to the session
loop and await it, so an ASP.NET endpoint can call them directly. They complete
when the outstation answers, or throw.

**Handler methods run on the session loop.** A handler that writes to a slow
database delays the next poll. If your consumer can be slow, use `ChannelHandler`
instead.

### Consuming updates from a channel

```csharp
var handler = new ChannelHandler(1024);
var master = new MasterSession(config, handler);
var session = master.RunAsync(channel, cts.Token);

await foreach (var u in handler.Updates.ReadAllAsync(cts.Token))
{
    switch (u.Type)
    {
        case PointType.Binary:
            Save(u.Index, u.Binary.Value, u.Binary.Time);
            break;
        case PointType.Analog:
            Save(u.Index, u.Analog.Value, u.Analog.Time);
            break;
        case PointType.Counter:
            Save(u.Index, u.Counter.Value, u.Counter.Time);
            break;
    }
}
```

The session never blocks on this channel. When the consumer falls behind, updates
are **dropped** and counted — a stalled UI must not stall the protocol. If a
complete record matters to you, size the buffer generously and watch
`handler.Dropped`.

### One-off requests

```csharp
// Re-baseline now.
await master.IntegrityPollAsync(ct);

// Read one group over one index range. Variation zero lets the outstation choose
// its default encoding, which is usually what you want.
await master.ScanRangeAsync(30, 0, 0, 15, ct); // analog inputs 0..15

// Only class 1 and 2.
await master.ScanClassesAsync(Class.Class1 | Class.Class2, ct);
```

### Classifying failures

```csharp
try
{
    await master.IntegrityPollAsync(ct);
}
catch (Dnp3TimeoutException)
{
    // the outstation did not answer within ResponseTimeout
}
catch (TaskFailedException)
{
    // retries exhausted
}
catch (OperationCanceledException)
{
    // we gave up, not the device
}
```

Everything the library raises derives from `Dnp3Exception`, so one `catch
(Dnp3Exception)` covers the protocol failures without swallowing programming
errors.

### Watching the session's health

```csharp
var st = master.Stats;
Console.WriteLine($"connected={master.Connected} tasks={st.TasksRun} " +
                  $"failed={st.TasksFailed} timeouts={st.ResponseTimeouts} " +
                  $"restarts={st.RestartsSeen}");

var iin = master.LastIin;
if (iin.HasError())
{
    Console.WriteLine($"outstation reports: {iin}");
}
```

`RestartsSeen` climbing steadily means a device that keeps rebooting — worth an
alarm, because each restart throws away its event buffer.

---

## Building an outstation

An outstation is a database plus two hooks: an `IOutstationApplication` for the
things the stack cannot decide (the clock, restarts) and an `ICommandHandler` for
controls.

```csharp
using SharpDnp3;
using SharpDnp3.Channels;
using SharpDnp3.Outstation;

// Executes controls. It holds the session so that operating an output can also
// update the database, which is what makes the plant appear to react.
internal sealed class Commands : ICommandHandler
{
    public OutstationSession? Session { get; set; }

    // SelectCrob must not operate anything. It answers whether we *would* accept.
    public CommandStatus SelectCrob(ushort index, ControlRelayOutputBlock c) =>
        index >= 4 ? CommandStatus.NotSupported : CommandStatus.Success;

    public CommandStatus OperateCrob(ushort index, ControlRelayOutputBlock c, OperateType op)
    {
        if (index >= 4)
        {
            return CommandStatus.NotSupported;
        }

        var on = c.Code.IsClose() || c.Code.OpType() == ControlCode.LatchOn;
        var now = Timestamp.Now(DateTimeOffset.UtcNow);

        // Close the loop: the output moves, and so does the status point the
        // master reads back. Both changes in one Update, so they are reported as
        // one consistent set.
        Session!.Update(db =>
        {
            db.UpdateBinaryOutputStatus(index, new BinaryOutputStatus(on, Flags.Online, now));
            db.UpdateBinary(index, new Binary(on, Flags.Online, now));
        });
        return CommandStatus.Success;
    }

    public CommandStatus SelectAnalog(ushort index, AnalogOutputCommand v) =>
        index >= 2 ? CommandStatus.NotSupported : CommandStatus.Success;

    public CommandStatus OperateAnalog(ushort index, AnalogOutputCommand v, OperateType op)
    {
        if (index >= 2)
        {
            return CommandStatus.NotSupported;
        }

        Session!.Update(db => db.UpdateAnalogOutputStatus(
            index,
            new AnalogOutputStatus(v.Value, Flags.Online, Timestamp.Now(DateTimeOffset.UtcNow))));
        return CommandStatus.Success;
    }
}

// Supplies the clock and the restart behaviour. Deriving from NopApplication
// gives working defaults for anything we leave out.
//
// Accepting a clock write tells the master the outstation is now synchronized,
// so the write has to take effect: here it is kept as an offset from the host
// clock, which an outstation process should not be changing. Never return true
// without applying it.
internal sealed class Application : NopApplication
{
    private readonly Lock _gate = new();
    private TimeSpan _offset;

    public override DateTimeOffset Now()
    {
        lock (_gate)
        {
            return DateTimeOffset.UtcNow + _offset;
        }
    }

    public override bool SupportsWriteTime() => true;

    public override bool WriteAbsoluteTime(DateTimeOffset t)
    {
        lock (_gate)
        {
            _offset = t - DateTimeOffset.UtcNow;
            return true;
        }
    }

    public override TimeSpan ColdRestart() => TimeSpan.FromSeconds(30);
    public override TimeSpan WarmRestart() => TimeSpan.FromSeconds(2);
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

var commands = new Commands();

var outstation = new OutstationSession(new OutstationConfig
{
    LocalAddr = 10, // our link address
    RemoteAddr = 1, // the master's

    Database = new DatabaseConfig
    {
        Binary = 8,
        Analog = 4,
        Counter = 2,
        BinaryOutputStatus = 4,
        AnalogOutputStatus = 2,
        DefaultClass = Class.Class1, // every point's events go to class 1
    },
    Events = new EventBufferConfig { MaxEvents = 5000 },

    // Push events rather than waiting to be polled. The master still has to send
    // ENABLE_UNSOLICITED for the classes it wants.
    Unsolicited = new UnsolicitedConfig
    {
        Enabled = true,
        HoldTime = TimeSpan.FromMilliseconds(200), // coalesce a burst into one response
        MaxEvents = 20,
    },
}, new Application(), commands);

commands.Session = outstation; // the handler needs the session to write back

// Point configuration, before RunAsync: analog 0 carries fractions, so give it a
// float variation, and a deadband so it does not chatter.
if (outstation.Database.TryGetAnalog(0, out _, out var cfg))
{
    cfg.StaticVariation = 5; // g30v5, single precision with flags
    cfg.EventVariation = 7;  // g32v7, single precision with time
    cfg.Deadband = 0.1;
    outstation.Database.Configure(PointType.Analog, 0, cfg);
}

using var channel = new TcpServerChannel(":20000");
var session = outstation.RunAsync(channel, cts.Token);

// Feed the database from wherever the real measurements come from.
using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
while (await timer.WaitForNextTickAsync(cts.Token))
{
    var v = ReadTheFieldSomehow();
    outstation.Update(db => db.UpdateAnalog(
        0, new Analog(v, Flags.Online, Timestamp.Now(DateTimeOffset.UtcNow))));
}
```

### The rules that matter

**Update through `Session.Update`, not through `Database` directly.** The database
is not safe for concurrent use; `Update` runs your action as one batch holding the
database's lock — between requests, while the session runs — in the order the
batches were submitted. That serialises it against the protocol, and applies it
before any request that arrives after `Update` returns is answered. Touching
`Database` directly is fine *before* `RunAsync` starts — that is where point
configuration belongs — and a race afterwards.

**Batch related changes into one `Update`.** A breaker opening and its alarm
asserting should be one call, so they become one consistent set of events rather
than a torn read.

**Set `Time` on your updates.** An event with no timestamp is an event a
sequence-of-events record cannot order. Use `Timestamp.Now(t)` when your clock is
synchronised and `Timestamp.Unsynchronized(t)` when it is not — do not claim
synchronisation you do not have.

**Set `Flags`.** A value with no `Online` bit reads as untrustworthy to every
master. When a source goes away, say so: `Flags.CommLost` rather than a stale
value left in place, and rather than zero.

**A null `ICommandHandler` refuses everything.** `new OutstationSession(config)`
gives you `RejectingCommandHandler`, which answers `NOT_SUPPORTED` to every
control. That is deliberate: an outstation whose controls are not wired up must
say so, not silently report that a breaker operated.

**`Select` must not operate anything.** It answers whether the outstation would
accept the command. The stack holds the reservation for `SelectTimeout` (five
seconds by default) and calls `Operate` when the master follows through.

**Command handlers run on the session loop.** Slow work there stalls the protocol
— but returning success before the operation completes is a claim you cannot take
back. If the plant takes ten seconds to move, the honest answer is usually to
return success on *accepting* the command and report the actual movement through
the status point, which is what the example above does.

### Serving several masters

A control centre and an engineering workstation polling the same RTU is one
outstation with two masters attached, not two outstations. Set `MaxMasters`:

```csharp
var outstation = new OutstationSession(new OutstationConfig
{
    LocalAddr = 10,
    RemoteAddr = 1,
    MaxMasters = 4,
    Events = new EventBufferConfig { MaxEvents = 1000 },
    Database = new DatabaseConfig { Binary = 8, Analog = 4, DefaultClass = Class.Class1 },
});

// A listening channel, because each accept has to be a different master.
using var channel = new TcpServerChannel(":20000");
await outstation.RunAsync(channel, cts.Token);
```

The session accepts up to that many connections and runs a conversation on each.
What they share is the device: the point database, the clock, your
`ICommandHandler`, your `IOutstationApplication`, and the counters in `Stats`.
What each one keeps to itself is the conversation:

| Per master | Why |
| --- | --- |
| The event queue | Selection and confirmation are per-master. One shared queue would let the first master to poll take the events and leave the second never knowing they happened. |
| Application sequence numbers and confirm state | Two masters do not take turns. |
| The select-before-operate reservation | A select from the control centre must not be operable from the workstation. |
| Which classes are enabled for unsolicited reporting | Each master enables its own, and each response is addressed to that master's link address. |
| The internal indications, including `DEVICE_RESTART` | Clearing the restart bit is a handshake with one master. One having re-baselined says nothing about another. |

Four things to know before turning it on:

- **`Events.MaxEvents` is charged per master.** Four masters at 1000 events is
  4000 events of memory, not 1000. Size the two together.
- **`Session.Events` means "the sole master's queue"** when one is attached, and
  "the queue events accumulate in" when none is. With several attached there is
  no single answer and it returns the empty unattached queue — read
  `MastersAttached` before drawing conclusions from it.
- **Requests are processed one at a time across all masters.** Your command
  handler and application need no locking of their own, and a handler that
  blocks stalls every master rather than one.
- **A master arriving past the limit is disconnected immediately** and counted in
  `Stats.MastersRefused`. Leaving it connected and unanswered would look like an
  outstation that had gone mute.

`RemoteAddr` stays useful with several masters: it is where an unsolicited
response goes before that master has said anything. Once a master has sent a
request the outstation answers and reports to whatever address that master
actually uses, so solicited traffic is correct whatever `RemoteAddr` says.

`RunAsync` throws `BadConfigException` if `MaxMasters` is above one and the
channel is one that dials rather than accepts — a TCP client, serial, UDP or
`Pipe`. Asking such a channel for a second connection gets a second connection to
the same peer, so serving one master would be a silent downgrade of what you
configured.

---

## Transports

Every transport is an `IChannel`, and sessions do not care which one they were
given.

```csharp
// TCP client — a master dialling out.
IChannel channel = new TcpClientChannel("10.0.0.5:20000", Retry.Default);

// TCP server — an outstation listening. One master at a time by default; see
// "Serving several masters" for more.
channel = new TcpServerChannel(":20000");

// Serial. USB adapters disappear and come back; the session reconnects.
channel = new SerialChannel(new SerialConfig
{
    Device = "/dev/ttyUSB0",
    Baud = 9600,
    DataBits = 8,
    Parity = Parity.None,
    StopBits = StopBits.One,
});

// UDP. An empty RemoteAddr means "reply to whoever writes first", which is what
// an outstation wants; a master sets it.
channel = new UdpChannel(new UdpConfig { RemoteAddr = "10.0.0.5:20000" });

// In-process, for tests and demos.
var (masterSide, outstationSide) = Pipe.Create();
```

`Retry.Default` backs off from half a second to a minute with 20% jitter. The
jitter is not decoration: a substation that loses a switch brings every master's
connection down at the same instant, and without jitter they all retry in
lockstep and keep colliding. Use `Retry.None` in tests and one-shot tools, where
a single failed attempt should be an error rather than a loop.

Channels are `IDisposable`; `using` them, or call `Close()`, when the session is
finished with them.

### Serial specifics

Over serial you almost certainly want link-layer confirmation, which is normally
off over TCP:

```csharp
new MasterConfig
{
    UseLinkConfirms = true,
    LinkRetries = 3,
    LinkTimeout = TimeSpan.FromSeconds(2), // scale with the baud rate
}
```

And use `SyncTimeWithDelayAsync` rather than `SyncTimeAsync` — see
[Time synchronisation](#time-synchronisation).

### TLS

```csharp
var tls = new Dnp3TlsConfig
{
    CertFile = "master.crt",
    KeyFile = "master.key",
    CaFile = "ca.crt", // the authority that signed the outstation's certificate
};

using var channel = new TlsClientChannel("10.0.0.5:20000", tls, Retry.Default);
```

Bad certificate paths fail when the channel is constructed, not at connect time.

**Mutual authentication is mandatory and cannot be turned off.** DNP3 carries
controls that operate plant; a channel that authenticates only the server lets
anyone who can reach the port issue them. IEC 62351-3 requires both ends to
present certificates, and these channels refuse to build a configuration that
does not. `MinVersion` defaults to TLS 1.2, the floor IEC 62351 sets.

TLS is a transport feature. The library also has an independent symmetric
Secure Authentication subset — see [Extended services](#extended-services) —
which does not replace it.

---

## Variations and precision

A *variation* is the encoding a point is reported in. It decides how many bits
the value gets, whether flags come with it, and whether a timestamp does.

The defaults are the widest **lossless** encoding for each type — but "lossless"
is about the wire format, not about your data. **The analog defaults are 32-bit
integers**, so an outstation configured by default reports `123.5` as `123`:

| Type | Static default | Event default |
| --- | --- | --- |
| Binary | g1v2 (with flags) | g2v2 (absolute time) |
| DoubleBitBinary | g3v2 | g4v2 |
| Counter | g20v1 (32-bit, flags) | g22v5 (with time) |
| FrozenCounter | g21v1 | g23v5 |
| Analog | **g30v1 (32-bit integer, flags)** | **g32v3 (32-bit integer, time)** |
| BinaryOutputStatus | g10v2 | g11v2 |
| AnalogOutputStatus | g40v1 | g42v3 |

If a point carries fractions, configure it:

```csharp
if (db.TryGetAnalog(0, out _, out var cfg))
{
    cfg.StaticVariation = 5; // g30v5, single precision with flags
    cfg.EventVariation = 7;  // g32v7, single precision with time
    db.Configure(PointType.Analog, 0, cfg);
}
```

**Read the current config back before changing one field.** `Configure` replaces
the whole `PointConfig`. A zero `StaticVariation` or `EventVariation` falls back
to what was there, but a zero `Class` means `Class.None` — so passing a fresh
struct with only a variation set silently switches that point's events off.

On the master side, `ScanRangeAsync` takes a variation too. Pass zero and let the
outstation choose: it knows which encoding carries its points without loss.

`AnalogRange.FitsIn16` and `FitsIn32` are there for an outstation deciding
whether a requested narrow variation can carry a reading.

---

## Events, classes and deadbands

An event is generated when a point's value or quality changes **and** the point
is assigned to an event class. `Class.None` suppresses a point's events entirely,
which is what you want for a noisy point nobody watches.

For analogs and counters, a *deadband* says how far the value must move before
the change is worth an event:

```csharp
if (db.TryGetAnalog(0, out _, out var cfg))
{
    cfg.Deadband = 0.5;
    db.Configure(PointType.Analog, 0, cfg);
}
```

The comparison is against the value last **reported**, not the value last stored.
That distinction is the difference between a working deadband and the classic
bug: comparing against the stored value lets a point drift indefinitely in
deadband-sized steps without ever reporting, hiding a slow ramp toward a limit.

A master can set deadbands remotely, which is the usual answer to an analog that
chatters:

```csharp
await master.WriteDeadbandAsync(new Dictionary<ushort, float> { [0] = 0.5f, [4] = 10f }, ct);
```

At most 255 points per request — the limit of the one-octet count.

### The event buffer

Events are queued, **selected** when they go into a response, and only **removed**
when the master confirms that response. If the confirmation never arrives they go
back on the queue and are re-sent. An outstation that dropped events at
transmission would lose exactly the data a sequence-of-events record exists to
preserve, and lose it silently.

Size the buffer for the worst burst you expect, not the average:

```csharp
Events = new EventBufferConfig { MaxEvents = 5000 }, // default is 1000
```

On overflow the **oldest** events are discarded and the overflow is latched into
the internal indications, which is the only way the master learns there is a hole
in its record. Watch for it:

```csharp
if (outstation.Events?.Overflowed == true)
{
    Console.WriteLine("event buffer overflowed: the master's record has a gap");
}
```

### Unsolicited reporting

Two switches, one at each end:

```csharp
// Outstation: the device-level capability.
Unsolicited = new UnsolicitedConfig
{
    Enabled = true,
    HoldTime = TimeSpan.FromMilliseconds(200), // a burst becomes one response
    MaxEvents = 20,                            // ...or send at 20 queued, whichever comes first
    ConfirmTimeout = TimeSpan.FromSeconds(5),
    MaxRetries = 3,
},

// Master: the classes it actually wants.
UnsolClassMask = Class.Class123, // enabled automatically after the integrity poll
// or, at any time:
await master.EnableUnsolicitedAsync(Class.Class123, ct);
await master.DisableUnsolicitedAsync(Class.Class123, ct);
```

Setting `HoldTime` to zero sends as soon as an event appears, which turns a
100-point plant trip into 100 responses.

An unconfirmed response is re-sent after each `ConfirmTimeout`, with the same
objects and sequence number, up to `MaxRetries` times. Once those run out the
outstation puts the events back in the queue, where the next poll collects them,
waits `RetryDelay`, and then starts again with a fresh response carrying
whatever is queued. It never stops for good: against a master that has gone
away, expect `MaxRetries + 1` transmissions every
`(MaxRetries + 1) × ConfirmTimeout + RetryDelay` while events are pending — with
the defaults, four every 25 seconds. `UnlimitedRetries` keeps re-sending the one
response instead. A poll that arrives while a response awaits confirmation is
held until the confirmation or its timeout, and then answered with the events
the response carried. **Keep polling even when you use unsolicited reporting**:
until a response is confirmed, a poll is the only way the events are guaranteed
to arrive. Unsolicited is an optimisation, not a substitute for a poll
schedule.

---

## Controls

```csharp
// Select-before-operate: the outstation gets a chance to refuse before anything
// in the substation moves.
var result = await master.SelectAndOperateAsync([Command.Trip(3, 1000)], ct);

// Direct operate: one pass, no reservation.
result = await master.DirectOperateAsync([Command.AnalogOutputFloat32(7, 13.75f)], ct);

// Several points in one request.
result = await master.DirectOperateAsync(
    Command.LatchOn(1),
    Command.LatchOff(2),
    Command.Close(3, 1000));
```

The factories:

| Factory | What it sends |
| --- | --- |
| `Command.Trip(index, pulseMillis)` | CROB, pulse-on with the trip coil |
| `Command.Close(index, pulseMillis)` | CROB, pulse-on with the close coil |
| `Command.LatchOn(index)` / `LatchOff(index)` | CROB, latch |
| `Command.Crob(index, crob)` | any control relay output block you build |
| `Command.AnalogOutputInt16/Int32/Float32/Float64(index, v)` | g41 setpoints |

**Use `SelectAndOperateAsync` for operator-initiated controls on plant that
matters.** The select is not a formality: it is the outstation's opportunity to
say "not that point, not right now" before anything moves, and a rejected select
throws rather than being followed by an operate. `DirectOperateAsync` is the
right choice for automated action, where there is no operator to protect.

The two requests of a select-and-operate are chained internally so nothing can be
scheduled between them — the standard requires the OPERATE to carry the sequence
number one above the SELECT, and a periodic poll landing in the middle would make
the outstation reject the operate with `NO_SELECT`.

### Checking the outcome

A refused control is not an exception. The exchange completed; the outstation
simply said no. A multi-command request can also partially succeed, so check per
point:

```csharp
var result = await master.DirectOperateAsync([Command.LatchOn(1), Command.LatchOn(2)], ct);

if (!result.OK())
{
    for (var i = 0; i < result.Statuses.Count; i++)
    {
        if (!result.Statuses[i].OK())
        {
            Console.WriteLine($"point {result.Commands[i].Index}: " +
                              result.Statuses[i].ToDisplayString());
        }
    }
}
```

`result.OK()` is false unless every status is `Success`, because treating a
partial success as success would tell an operator a breaker operated when it did
not. `result.ThrowIfFailed()` is the shortcut when an exception is what you want,
and `result.Error()` hands back the same exception without throwing it.

`DirectOperateNoReplyAsync` exists for the cases where no answer is wanted.
Nothing comes back, so nothing can be checked — it returns as soon as the request
is on the wire.

---

## Time synchronisation

An outstation asserts `NEED_TIME` when its clock wants setting. Which procedure
you use depends on the link:

```csharp
// Ethernet: write the time directly. Transit delay is negligible against the
// outstation's timestamp resolution.
await master.SyncTimeAsync(ct);

// Serial, or any slow link: measure the turnaround first, then write a time
// already corrected for the one-way transit.
await master.SyncTimeWithDelayAsync(ct);

// Or set an explicit time.
await master.WriteTimeAsync(someTime, ct);
```

Over a 1200 baud link the one-way transit is easily tens of milliseconds. Without
the correction the outstation's clock lands late by that amount, and every event
it stamps goes into the past.

On the outstation side, `IOutstationApplication.SupportsWriteTime` decides whether
clock writes are accepted at all, and `WriteAbsoluteTime` can reject an individual
one. A device with a GPS clock should refuse.

---

## Device attributes

Group 0 is what a device says about itself: who made it, what it is, what
firmware it runs, and how many points of each kind it has. A master
commissioning an unfamiliar panel reads them instead of trusting a drawing.

```csharp
foreach (var a in await master.ReadAttributesAsync(ct))
{
    Console.WriteLine($"{a.Name()}: {a.ValueText()}");
}

// Or one at a time, when you know what you want.
var model = await master.ReadAttributeAsync(AttributeNumbers.StandardSet, 250, ct);
```

Group 0 is unlike every other object in the protocol: the variation is not an
encoding, it is the attribute's *identity*. Variation 242 **is** the software
version. That is why an attribute a device invents for itself parses as well as
one the standard named — the value carries its own type and length — and why
`DeviceAttribute` exposes `Name()` and `ValueText()` rather than a typed field
per attribute.

On the outstation side, list what only the application can know. The point
counts and fragment sizes are derived from the running database, so they cannot
drift from what a master is about to poll:

```csharp
var config = new OutstationConfig { /* ... */ };
config.Attributes.Add(DeviceAttribute.String(252, "DSC Systems"));
config.Attributes.Add(DeviceAttribute.String(250, "RTU-9000"));
config.Attributes.Add(DeviceAttribute.String(248, "SN-0001"));

var outstation = new OutstationSession(config);   // read once, at construction
```

A configured attribute replaces a derived one with the same number, so a device
that has been told its own point count reports that.

The numbering is IEEE 1815-2012's set 0 — the same table Wireshark's dissector
uses. It is worth checking a number against that table rather than against
memory: the counts sit at 239 (binary inputs), 236 (double-bit), 229 (counters),
233 (analog inputs), 224 (binary outputs) and 221 (analog outputs), with the
fragment sizes at 240 and 241.

Variation 255 asks which attributes a device has rather than what they say, and
is answered with a single list object:

```csharp
var listed = await master.ReadAttributeAsync(AttributeNumbers.StandardSet, 255, ct);
foreach (var item in listed.List())
{
    Console.WriteLine($"{item.Variation}{(item.Writable ? " (writable)" : "")}");
}
```

---

## File transfer

Group 70 moves whole files: configuration, firmware images, event logs, and the
directory listings that say what is there. It is unlike the rest of DNP3 —
nothing is addressed by point index, and a transfer is a conversation rather
than a request.

```csharp
var entries = await master.ReadDirectoryAsync("/", ct);
foreach (var e in entries)
{
    Console.WriteLine(e);           // -rw-r--r--      788 config.yaml
}

var bytes = await master.ReadFileBytesAsync("/config.yaml", ct);
await master.WriteFileBytesAsync("/config.yaml", updated, ct);
await master.DeleteFileAsync("/old.log", ct);

var info = await master.FileInfoAsync("/config.yaml", ct);
```

For anything large, stream it rather than holding it in memory —
`ReadFileBytesAsync` caps at `MasterSession.MaxFileSize` precisely so a device
reporting an implausible size cannot exhaust the master:

```csharp
await using var dst = File.Create("firmware.bin");
var octets = await master.ReadFileAsync("/firmware.bin", dst, ct);
```

A transfer holds the session for its whole duration: polls queued behind a
firmware image wait for it, which on a serial link is minutes of the line. That
is deliberate — a poll landing between two blocks would put the outstation's
inactivity timer at risk, and it is holding a handle throughout.

A failure part way through still closes the file. An outstation left holding a
handle refuses the next transfer until its own timeout expires, so a master that
did not close would have locked itself out.

### Serving files

File transfer is off until a handler is set. Handing a master a path into the
device's filesystem is authority no outstation should grant by default:

```csharp
var config = new OutstationConfig
{
    Files = new FileConfig
    {
        Handler = new DirectoryFileHandler("/var/lib/rtu/files") { ReadOnly = true },
        MaxBlockSize = 1024,
        Timeout = TimeSpan.FromSeconds(60),
    },
};
```

`DirectoryFileHandler` serves one directory and nothing above it. Path traversal
is the obvious attack here, and the defence is not string sanitising: a name is
first collapsed against the served directory as though it were the whole
filesystem — which is what a device does and what a master expects, since DNP3
names are usually absolute — and the resolved path is then compared against the
root's real location, symbolic links included. Anything that lands outside is
refused.

Implement `IFileHandler` for anything else. Every method reports a `FileStatus`
rather than throwing, because the status is what goes on the wire: a master
distinguishes a missing file from a denied one, and flattening both into
"failed" leaves it unable to tell whether retrying could ever work.

---

## Extended services

Everything here is opt-in: a device that configures none of it answers exactly as
it did before.

### Frozen analogs, freezes and command events

`DatabaseConfig.FrozenAnalog` sizes independent frozen-analog storage (g31
static, g33 events), updated with `Database.UpdateFrozenAnalog` or by freezing
running analogs. `IMMED_FREEZE` and `FREEZE_CLEAR` (which freezes and then zeroes
the running values) apply to counters and analogs; `FREEZE_AT_TIME` schedules a
one-shot or repeating freeze. A time already past with no interval is refused
with `PARAMETER_ERROR`; asking for the same freeze twice answers
`ALREADY_EXECUTING`.

```csharp
await master.FreezeCountersAsync(FreezeMode.FreezeAndClear);
await master.FreezeAtTimeAsync(DateTimeOffset.UtcNow.AddSeconds(30), TimeSpan.FromMinutes(15));
await master.SyncTimeRecordedAsync();   // RECORD_CURRENT_TIME then g50v3
```

`PointConfig.CommandEventClass` makes an output record each operated control as a
g13/g43 event in that class (`CommandEventVariation` picks the encoding; zero
mirrors the command). A handler receives them by implementing
`ICommandEventHandler`; `IFrozenAnalogHandler` separates frozen from running
analogs, and `IDatasetHandler` receives whole dataset objects.

`OutstationSession.SetIndication` (and `OutstationConfig.Indications`) asserts the
device-controlled indications — `LocalControl`, `DeviceTrouble`,
`ConfigCorrupt`. A restart requested while one is under way answers
`ALREADY_EXECUTING`.

### Reading events by type

A READ of an event group (g2, g4, g11, g13, g22, g23, g32, g33, g42, g43, g88,
g111, g113, g122) returns the buffered events of that kind in the variation named,
whatever class they are in. A count limits how many; the rest stay queued. A
class read takes a count the same way. Relative-time events (g2v3, g4v3) are sent
with a group 51 CTO in every fragment that needs one — variation 1 when the clock
is synchronised, 2 when it is not — and the master gives the events the same
quality.

### Time intervals, terminals, datasets and management

| You set | The outstation does |
| --- | --- |
| `DatabaseConfig.TimeAndInterval` | Stores indexed g50v4 values, readable and writable by a master; `READ g50v1` reports the clock and `READ g80v1` the internal indications as data |
| `DatabaseConfig.VirtualTerminal`, `TerminalWrite` | Hands master output (g112) to you; `UpdateVirtualTerminal` queues input as g113 events |
| `OutstationConfig.Datasets`, `DatasetWrite` | Stores encoded prototype/descriptor/present-value objects, serves reads and class events, and passes writes to you to validate |
| `Management` | Receives `INITIALIZE_DATA`, `INITIALIZE_APPL`, `START_APPL`, `STOP_APPL`, `SAVE_CONFIG` with the raw object section |
| `ActivateConfig` | Receives file names from g70v8 and answers with a g91v1 delay and status list |
| `WritableAttributes`, `AttributeWrite` | Accepts same-type writes to the listed attributes; variation 255 reports them writable |
| `DisableAttributes` | A device without group 0: every attribute read is refused with OBJECT_UNKNOWN, the derived counts included |

An absent handler answers `NO_FUNC_CODE_SUPPORT`. Datasets are deliberately
thin: prototype-dependent values are the application's to resolve.

### File authentication

Set `FileConfig.Authenticate` on the outstation and `MasterConfig.FileCredentials`
on the master. The master runs `AUTHENTICATE_FILE` before each open and delete;
the outstation returns a random key bound to the requesting link source,
connection and the file timeout, and refuses opens and deletes without it. **The
password crosses the wire unencrypted**; use it only over a channel that provides
confidentiality. Closing a write that did not arrive whole is reported `FATAL`,
and a master abandons a failed write with `ABORT_FILE` rather than committing it.

### Secure Authentication (symmetric subset)

```csharp
// Outstation
var sa = new SharpDnp3.Outstation.SecureAuthenticationConfig();
sa.Users[1] = updateKey;                  // 16 or 32 octets, provisioned locally
config.SecureAuthentication = sa;

// Master
masterConfig.SecureAuthentication = new SharpDnp3.Master.SecureAuthenticationConfig
{
    User = 1, UpdateKey = updateKey,
};
```

Implemented: locally provisioned AES update keys, RFC 3394 session-key wrapping,
SHA-256 HMAC with 16-octet MACs, challenge/reply for every request that changes
state (writes, controls, freezes, class assignment, restarts, file operations,
management and enable/disable unsolicited — only reads, confirms and the delay
measurement stay open), source binding, reply and key timeouts, a per-key message
budget, function authorisation (`Authorize`), and the security statistics (g121)
and threshold events (g122). A g120 object under an ordinary function code is
challenged like any critical request.

Not implemented: aggressive mode (refused with error 4), authenticated unsolicited traffic, remote user
and update-key management, other MAC algorithms. This is **not** a certified SAv5
profile and TLS does not stand in for it, or it for TLS.

---

## Multidrop: several sessions on one line

A session owns its channel, which is right over TCP and impossible on an RS-485
line: one pair carries every station, and a serial port cannot be opened twice.
A `Bus` sits between them, opening the shared channel once and handing each
session a channel of its own.

```csharp
using var port = new SerialChannel(cfg, Retry.Default);
using var bus = new Bus(port, new BusConfig { Turnaround = TimeSpan.FromSeconds(2) });

foreach (ushort addr in new ushort[] { 10, 11, 12 })
{
    var ch = bus.Add(new Station { LocalAddr = 1, RemoteAddr = addr, IsMaster = true });
    var m = new MasterSession(new MasterConfig
    {
        LocalAddr = 1, RemoteAddr = addr, UseLinkConfirms = true,
    }, handler);

    _ = m.RunAsync(ch, ct);
}
```

Nothing above the bus changes: each session still connects, reconnects and owns
its stack. The bus routes inbound frames to the station they are addressed to,
serialises what goes out so two stations' frames cannot interleave, and — because
the line is half duplex — keeps one master's exchange from starting while
another's is still in flight. The same arrangement covers a terminal server:
several RTUs behind one TCP connection to a serial gateway is the same line with
a longer wire.

What the bus does *not* do is schedule the sessions against each other. Each
master polls on its own clock; three of them polling a slow line every second
will spend their time waiting for each other. Pace the polls.

`Turnaround` bounds the damage a silent outstation does: the line is idle for
that long before another master may transmit. Too short and a slow device's reply
collides with the next request; too long and one dead station paces the line.

When two independent parts of a program might reach the same device, neither
aware of the other, each doing the right thing alone reproduces the problem the
bus exists to solve — two buses, two opens, the second refused by the OS. A
`BusRegistry` is where they meet:

```csharp
var bus = registry.Open(new SerialChannel(cfg, Retry.Default));
// ... later, once every caller that opened it has released it, the line closes.
registry.Release(bus);
```

---

## Testing without hardware

`Pipe.Create` connects a full master to a full outstation in memory: the real
link, transport, application and object layers, with no socket and no hardware.
Every integration test in this repository runs over it, and it is the fastest way
to develop against a device you do not have.

```csharp
[Fact]
public async Task MasterReadsWhatTheOutstationHolds()
{
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

    var (masterSide, outstationSide) = Pipe.Create();

    var outstation = new OutstationSession(new OutstationConfig
    {
        LocalAddr = 10,
        RemoteAddr = 1,
        Database = new DatabaseConfig { Binary = 4, Analog = 2, DefaultClass = Class.Class1 },
    });

    var handler = new RecordingHandler();
    var master = new MasterSession(new MasterConfig
    {
        LocalAddr = 1,
        RemoteAddr = 10,
        ResponseTimeout = TimeSpan.FromSeconds(2),
    }, handler);

    var outTask = outstation.RunAsync(outstationSide, cts.Token);
    var masterTask = master.RunAsync(masterSide, cts.Token);

    outstation.Update(db =>
    {
        db.UpdateBinary(0, new Binary(true, Flags.Online, default));
        db.UpdateAnalog(0, new Analog(42, Flags.Online, default));
    });

    while (!master.Connected)
    {
        await Task.Delay(10, cts.Token);
    }

    await master.IntegrityPollAsync(cts.Token);
    // ...assert on what the handler received

    await cts.CancelAsync();
}
```

Wait for `master.Connected` before asserting on anything timing-sensitive.
`MasterConfig.TimeProvider` takes a `FakeTimeProvider` when a test needs to drive
timeouts without waiting for them.

For several masters against one outstation, `PipeListener` is the in-memory
equivalent of a listening socket:

```csharp
using var listener = new PipeListener();

var outTask = outstation.RunAsync(listener.Server, cts.Token);   // MaxMasters > 1
var firstTask = first.RunAsync(listener.Connect(), cts.Token);
var secondTask = second.RunAsync(listener.Connect(), cts.Token);
```

Give each master a different `LocalAddr`, as they would have in the field.

For a more demanding target, the outstation example simulates plant that behaves
like plant and injects the faults that break masters:

```console
$ dotnet run --project src/SharpDnp3.Tools.Outstation -- -inject event-storm=500
$ dotnet run --project src/SharpDnp3.Tools.Outstation -- -inject restart-after=5m
$ dotnet run --project src/SharpDnp3.Tools.Outstation -- -inject offline-every=30s
```

Those are the conditions a master's error handling is usually wrong about, and
the hardest to arrange with real equipment.

---

## Decoding traffic

`SharpDnp3.Decoding` turns octets into a structured tree — which is what the
terminal explorer, the logs and the decode tool all render, none of them
re-implementing any parsing.

```csharp
using SharpDnp3.Decoding;

var decoder = new Dnp3Decoder(Direction.Rx);

decoder.Feed(bytesFromTheSocket, trace =>
{
    var b = new StringBuilder();
    trace.Render(b, showHex: false);
    Console.Write(b.ToString());

    // Or walk it structurally.
    if (trace.App is { } app)
    {
        for (var i = 0; i < app.Objects.Count; i++)
        {
            foreach (var v in app.Values[i])
            {
                Console.WriteLine($"g{app.Objects[i].Group}v{app.Objects[i].Variation} " +
                                  $"[{v.Index}] {v.Text} {v.Flags}");
            }
        }
    }
});
```

**One `Dnp3Decoder` per direction per connection.** It holds link and transport
state; feeding both directions into one would interleave two independent
transport sequences and produce nonsense. Call `Reset()` when the connection comes
back.

`trace.App` is null for frames that did not complete a fragment — a fragment can
span nine frames, and only the last one finishes it. Always check.

For a single self-contained frame with no session state, use
`Dnp3Decoder.TryDecodeFrame(null, data, out var trace, out var consumed)`.

Decoded values are formatted strings, because every consumer of the decoder wants
text. If you need typed measurements, use the `SharpDnp3.Objects` codecs or run a
real master session.

---

## The example tools

Four programs ship with the library. They are usable tools and also worked
examples — `SharpDnp3.Tools.Master` in particular is a reasonable model for a
real polling application.

Each has its own README with the full flag reference, configuration file format
and output shapes: [`SharpDnp3.Tools.Explorer`](../src/SharpDnp3.Tools.Explorer/README.md),
[`SharpDnp3.Tools.Master`](../src/SharpDnp3.Tools.Master/README.md),
[`SharpDnp3.Tools.Outstation`](../src/SharpDnp3.Tools.Outstation/README.md),
[`SharpDnp3.Tools.Decode`](../src/SharpDnp3.Tools.Decode/README.md). What follows
is the short version.

### The explorer — a terminal browser for one outstation

```console
$ dotnet run --project src/SharpDnp3.Tools.Explorer -- -demo
$ dotnet run --project src/SharpDnp3.Tools.Explorer -- -host 10.0.0.5:20000 -remote 10 -poll 2s
```

Five screens: session overview, the point table, the sequence of events, the
activity log, and a key reference. Points can be filtered on anything in the row
and sorted by value or by quality — worst first, which is how you find the broken
points in a device with a thousand good ones. `e` exports what is on screen,
after the filter and the sort, as CSV.

Controls are deliberate: `enter` on an output opens a dialog naming exactly what
will be sent, select-before-operate by default, with a confirmation before
anything moves. `-direct` and `-no-confirm` turn that off for the situations that
need it, and while `-no-confirm` is in effect the toolbar says so.

`C` edits the connection while it runs — address, both link addresses, timeouts,
poll interval — and applies it by tearing the session down and bringing a new one
up in place. A link address read off a drawing is a guess until something
answers, and restarting the tool to try 11 instead of 10 is how ten minutes of
commissioning becomes an afternoon.

### The master — poller, recorder and control tool

```console
$ dotnet run --project src/SharpDnp3.Tools.Master -- -host 127.0.0.1:20000 -record ./data -listen :8080
$ dotnet run --project src/SharpDnp3.Tools.Master -- -config sites.yaml -v
$ dotnet run --project src/SharpDnp3.Tools.Master -- -host 127.0.0.1:20000 operate trip 0
```

Recording is CSV: `values.csv` for the current picture, `events.csv` for the
sequence of record, kept separate because a sequence-of-events file with poll
data mixed into it is no longer a sequence of events. Files are appended and
flushed per row — a recorder that loses the last minute of an outage to a buffer
is worse than one that writes a little more slowly.

`-listen` serves `/status`, `/points` and `/healthz`.

Alongside `operate`, six subcommands connect, do one thing and exit — what you
reach for when commissioning rather than monitoring:

```console
$ dnp3-master -host 10.0.0.5:20000 attributes        # what the device says it is
$ dnp3-master -host 10.0.0.5:20000 ls /              # what files it has
$ dnp3-master -host 10.0.0.5:20000 stat /config.yaml
$ dnp3-master -host 10.0.0.5:20000 get /config.yaml  # to stdout, or name a file
$ dnp3-master -host 10.0.0.5:20000 put /config.yaml ./new.yaml
$ dnp3-master -host 10.0.0.5:20000 rm /old.log
```

### The outstation — a simulated RTU

```console
$ dotnet run --project src/SharpDnp3.Tools.Outstation                       # a default substation on :20000
$ dotnet run --project src/SharpDnp3.Tools.Outstation -- -points            # print the point list and exit
$ dotnet run --project src/SharpDnp3.Tools.Outstation -- -config substation.yaml
$ dotnet run --project src/SharpDnp3.Tools.Outstation -- -inject event-storm=500
$ dotnet run --project src/SharpDnp3.Tools.Outstation -- -max-masters 4         # serve four at once
```

The points behave like plant: a breaker stays open once tripped and takes time to
travel, an analog ramps rather than jumping, and a control closes the loop.

It also answers the two things a master asks about a device rather than about
its plant. Group 0 attributes come from the `device:` section of the
configuration, with the point counts and fragment sizes derived from the running
database so they cannot disagree with it. File transfer serves a small
filesystem synthesised in memory — a device description, the point list, a
configuration file and a log — so a master's file support can be exercised
without preparing anything:

```yaml
device:
  vendor: DSC Systems
  model: RTU-9000
  serial: SN-0001
  location: Bay 3
  attributes:                  # anything the named fields do not cover
    - {variation: 219, type: uint, value: 1}   # analog output events supported

files:
  directory: ./served          # empty serves the in-memory filesystem
  read_only: true              # refuse writes and deletes
  disabled: false              # true answers the file codes as unsupported
```

Naming a directory serves that directory and only that directory: the handler is
rooted, so a master asking for `../../etc/passwd` — or following a symlink out —
is refused rather than served.

### The decoder — offline frame decoder

```console
$ dotnet run --project src/SharpDnp3.Tools.Decode -- 05 64 05 C0 0A 00 01 00 B1 AC
$ dotnet run --project src/SharpDnp3.Tools.Decode -- -x -f capture.hex
$ cat capture.hex | dotnet run --project src/SharpDnp3.Tools.Decode -- -s
```

It reads Wireshark hex-dump exports directly — the offset column and ASCII gutter
are recognised and dropped. `-s` reassembles fragments spanning several frames;
`-x` adds a hex dump.

---

## Logging and observability

Both sessions take an `IDnp3Logger`. Null discards everything.

```csharp
var log = new TextWriterDnp3Logger(Console.Error, Dnp3LogLevel.Debug);

var master = new MasterSession(new MasterConfig { /* … */ Log = log }, handler);
```

The master tags its logger with `role=master` and the outstation link address, so
several sessions in one process stay distinguishable. Debug level includes
per-frame protocol activity, which is verbose enough to be worth a level switch
in production.

Adapting the interface to `Microsoft.Extensions.Logging` is a dozen lines:

```csharp
internal sealed class MelAdapter(ILogger inner) : IDnp3Logger
{
    public bool IsEnabled(Dnp3LogLevel level) => inner.IsEnabled(Map(level));

    public void Log(Dnp3LogLevel level, string message,
                    params ReadOnlySpan<(string Key, object? Value)> fields)
    {
        if (!IsEnabled(level))
        {
            return;
        }

        var state = new List<KeyValuePair<string, object?>>(fields.Length);
        foreach (var (key, value) in fields)
        {
            state.Add(new KeyValuePair<string, object?>(key, value));
        }

        inner.Log(Map(level), default, state, null, (_, _) => message);
    }

    private static LogLevel Map(Dnp3LogLevel level) => level switch
    {
        Dnp3LogLevel.Debug => LogLevel.Debug,
        Dnp3LogLevel.Info => LogLevel.Information,
        Dnp3LogLevel.Warn => LogLevel.Warning,
        _ => LogLevel.Error,
    };
}
```

For metrics, read `Stats` on either session. The fields worth alarming on:

| Field | Meaning |
| --- | --- |
| `MasterStats.ResponseTimeouts` | the outstation is not answering |
| `MasterStats.TasksFailed` | polls or commands giving up after retries |
| `MasterStats.RestartsSeen` | a device that keeps rebooting; each restart loses its event buffer |
| `MasterStats.Connections` | climbing means a flapping link |
| `OutstationStats.ConfirmTimeouts` | the master is not confirming; events are being re-sent |
| `OutstationStats.MalformedRequests` | something on the wire is wrong |
| `OutstationStats.CommandsRejected` | controls are being refused |

---

## Troubleshooting

**Nothing happens at all — no error, no data.**
Almost always the link addresses. Frames addressed to a station that is not
listening are dropped silently by design. Check `LocalAddr` and `RemoteAddr` on
both ends and that they are mirror images: the master's `RemoteAddr` is the
outstation's `LocalAddr`. The explorer lets you edit them live with `C`, which is
the fastest way to find the right pair.

**The connection establishes, but every poll times out.**
The socket is right and the addresses are not, or the outstation is answering a
different master. Run the decode tool over a capture and look at the link header:
the source and destination addresses are in plain sight.

**Analog values arrive truncated.**
The default analog variations are 32-bit integers. Configure the point for a
float variation — see [Variations and precision](#variations-and-precision).

**A point's events stopped arriving after I configured it.**
`Configure` replaces the whole `PointConfig`, and a zero `Class` is `Class.None`.
Read the config back, change the field, write it back.

**Events arrive late or in bursts.**
That is `HoldTime` doing its job. Lower it, or lower `MaxEvents`, if latency
matters more than the frame count.

**The master's picture is missing changes.**
Either the points are not assigned to an event class, or their deadband is too
wide, or the event buffer overflowed. Check `outstation.Events?.Overflowed` and
the `EVENT_BUFFER_OVERFLOW` indication.

**`DEVICE_RESTART` keeps appearing.**
The device is rebooting. Its event history is gone each time, so only an
integrity poll makes the picture correct again — which `IntegrityOnStartup = true`
does automatically on every reported restart.

**Commands return `NO_SELECT`.**
The select expired, or something was scheduled between the select and the
operate. This library chains them so nothing can interleave, so on a real device
suspect a `SelectTimeout` shorter than the round trip.

**Commands return `NOT_SUPPORTED` from my own outstation.**
You passed no `ICommandHandler`. That gives you `RejectingCommandHandler`.

**Updates from `ChannelHandler` are missing.**
The consumer is not keeping up and updates were dropped. Check `Dropped`, and
either enlarge the buffer or make the consumer faster.

**Intermittent corruption or exceptions inside outstation code.**
Something is touching `Database` from outside the session loop after `RunAsync`
started. Move it into `Session.Update`.

---

## Before you put it in a substation

- The API is not stable yet. Pin a version.
- Nothing here is a certified conformance claim. Check that what you rely on is
  actually implemented before you depend on it in the field.
- A `TcpServerChannel` outstation serves **one master at a time** unless you set
  `MaxMasters`. If two SCADA systems poll the device, set it, and size the event
  buffer knowing each master holds its own.
- Self-address (0xFFFC) is opt-in (`OutstationConfig.SelfAddress`): a master
  that does not know the outstation's link address sends to it and adopts the
  address the reply comes from. Leave it off unless you need discovery.
  Broadcast is received and executed but never answered, as the standard
  requires. After a broadcast to 0xFFFE the next response asks for
  confirmation, and the BROADCAST indication stays set until a response that
  asked is confirmed.
- Use TLS with mutual authentication for anything that leaves a locked cabinet.
  The Secure Authentication subset is not a certified SAv5 profile and does not
  replace it.
- File transfer hands a master a path into the device's filesystem over a
  protocol with no authentication of its own. It is off until you set a handler;
  leave it off unless you need it, prefer `ReadOnly`, and serve the narrowest
  directory that will do.
- Size the event buffer for the worst burst, and alarm on the overflow
  indication.
- Keep polling even with unsolicited reporting enabled.
- Set `IntegrityOnStartup` so a device restart re-baselines automatically.
- Prefer `SelectAndOperateAsync` for anything an operator initiates.
- Run the test suites if you fork or modify the stack. The parsers face bytes
  from devices you do not control over links that corrupt them, so treat the
  conformance and interop suites as part of the gate rather than an occasional
  extra.

---

## See also

- [API reference](api.md) — every public type and member
- [`SKILL.md`](../SKILL.md) — condensed reference for AI coding agents
- [The example tools](../src/README.md) — four working programs built on this API
