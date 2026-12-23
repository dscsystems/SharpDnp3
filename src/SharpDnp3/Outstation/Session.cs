// SharpDnp3 — a DNP3 (IEEE 1815-2012) implementation in C#.
// Copyright (C) 2026 Ricardo Olsen / DSC Systems
// Licensed under the GNU General Public License v3.0 or later.

using System.Buffers.Binary;
using System.Globalization;
using System.Threading.Channels;
using System.Diagnostics;
using System.Net.Sockets;
using SharpDnp3.App;
using SharpDnp3.Security;
using SharpDnp3.Channels;
using SharpDnp3.Link;
using SharpDnp3.Objects;
using SharpDnp3.Stack;

namespace SharpDnp3.Outstation;

/// <summary>Parameterises an outstation session.</summary>
public sealed class OutstationConfig
{
    /// <summary>This outstation's link address.</summary>
    public ushort LocalAddr { get; set; }

    /// <summary>The master's link address.</summary>
    /// <remarks>
    /// It is where unsolicited responses go before a master has said anything.
    /// Solicited responses always go back to whoever asked, so a session serving
    /// several masters answers each of them correctly whatever this says.
    /// </remarks>
    public ushort RemoteAddr { get; set; }

    /// <summary>Sizes the point database.</summary>
    public DatabaseConfig Database { get; set; } = new();

    /// <summary>Sizes the event buffer.</summary>
    /// <remarks>
    /// Each attached master holds a queue of this size, because what one master
    /// has acknowledged says nothing about what another has seen.
    /// </remarks>
    public EventBufferConfig Events { get; set; } = new();

    /// <summary>
    /// How many masters may be served at once. Zero or one serves one at a
    /// time, which is the usual field configuration.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Above one, the session accepts that many connections and runs a
    /// conversation on each: they share the database, the clock, the command
    /// handler and the counters, and nothing else. Events, sequence numbers,
    /// select-before-operate reservations, unsolicited enables and internal
    /// indications are all per-master, because none of them mean anything
    /// across a connection. A master arriving past the limit is accepted and
    /// immediately disconnected, and counted in
    /// <see cref="OutstationStats.MastersRefused"/>.
    /// </para>
    /// <para>
    /// It requires a channel that accepts connections — <c>TcpServerChannel</c>,
    /// <c>TlsServerChannel</c> or <c>PipeListener</c>. Running it over a channel
    /// that dials is refused rather than quietly serving one master, since a
    /// dialling channel asked for a second connection produces a second
    /// connection to the same peer.
    /// </para>
    /// <para>
    /// Each master costs an event queue of <see cref="Events"/> entries, so size
    /// the two together.
    /// </para>
    /// </remarks>
    public int MaxMasters { get; set; }

    /// <summary>
    /// Caps a response fragment. Zero uses the standard's 2048.
    /// </summary>
    public int MaxTxFragment { get; set; }

    /// <summary>Caps a received request fragment.</summary>
    public int MaxRxFragment { get; set; }

    /// <summary>
    /// How long to wait for an application confirmation before returning the
    /// selected events to the queue for re-sending.
    /// </summary>
    public TimeSpan ConfirmTimeout { get; set; }

    /// <summary>
    /// How long a select-before-operate reservation stays valid. Zero uses five
    /// seconds, which is the conventional default.
    /// </summary>
    public TimeSpan SelectTimeout { get; set; }

    /// <summary>
    /// Caps the command objects one SELECT, OPERATE or DIRECT_OPERATE may
    /// carry, across all its headers. The ones past the cap are answered
    /// TOO_MANY_OPS and never reach the command handler. Zero means no cap.
    /// </summary>
    public int MaxControlsPerRequest { get; set; }

    /// <summary>Paces unsolicited reporting.</summary>
    public UnsolicitedConfig Unsolicited { get; set; } = new();

    /// <summary>
    /// Says when a clock the master has set needs setting again. The default
    /// never asks again.
    /// </summary>
    public ClockConfig Clock { get; set; } = new();

    /// <summary>
    /// What this device says about itself when a master reads group 0.
    /// </summary>
    /// <remarks>
    /// The session derives the point counts and fragment sizes on its own, so
    /// they cannot drift from the database they describe. What belongs here is
    /// everything only the application can know: the vendor, the model, the
    /// serial number, the location. An entry whose set and variation match a
    /// derived one replaces it.
    /// </remarks>
    public IList<DeviceAttribute> Attributes { get; } = [];

    /// <summary>
    /// Answers group 0 the way a device without device attributes does: every
    /// read and write is refused with OBJECT_UNKNOWN.
    /// </summary>
    /// <remarks>
    /// <see cref="Attributes"/>, and the point counts and fragment sizes
    /// otherwise derived from this configuration, are not reported.
    /// </remarks>
    public bool DisableAttributes { get; set; }

    /// <summary>Parameterises file transfer.</summary>
    /// <remarks>
    /// It is off until <see cref="FileConfig.Handler"/> is set: handing a
    /// master a path into the device's filesystem is authority no outstation
    /// should grant by default.
    /// </remarks>
    public FileConfig Files { get; set; } = new();

    /// <summary>
    /// Enables link-layer confirmation, normally off over TCP.
    /// </summary>
    public bool UseLinkConfirms { get; set; }

    /// <summary>How many times a confirmed frame is retransmitted.</summary>
    public int LinkRetries { get; set; }

    /// <summary>
    /// How long to wait for a link-layer acknowledgement before retransmitting.
    /// It matters only when <see cref="UseLinkConfirms"/> is set.
    /// </summary>
    public TimeSpan LinkTimeout { get; set; }

    /// <summary>Attributes that accept same-type writes from a master.</summary>
    public IList<AttributeId> WritableAttributes { get; } = [];

    /// <summary>
    /// May reject or persist an attribute before it is stored. Returning
    /// <see langword="false"/> refuses the write with PARAMETER_ERROR.
    /// </summary>
    public Func<DeviceAttribute, bool>? AttributeWrite { get; set; }

    /// <summary>
    /// Enables the self address (0xFFFC), so a master that does not know this
    /// outstation's link address can discover it. Replies identify the
    /// configured address.
    /// </summary>
    public bool SelfAddress { get; set; }

    /// <summary>Implements the application and configuration function codes 15 to 19.</summary>
    public IManagementHandler? Management { get; set; }

    /// <summary>
    /// Applies the named configuration files and reports the group 91 result
    /// for ACTIVATE_CONFIG.
    /// </summary>
    public Func<IReadOnlyList<string>, ActivationResult>? ActivateConfig { get; set; }

    /// <summary>
    /// Consumes master virtual-terminal output. Null refuses writes.
    /// </summary>
    public Func<ushort, byte[], bool>? TerminalWrite { get; set; }

    /// <summary>Supplies dataset prototype, descriptor and present-value objects.</summary>
    public IList<DatasetObject> Datasets { get; } = [];

    /// <summary>
    /// Enables symmetric DNP3 Secure Authentication independently of TLS.
    /// </summary>
    public SecureAuthenticationConfig? SecureAuthentication { get; set; }

    /// <summary>
    /// Validates and applies prototype-dependent dataset writes. The arguments
    /// are the group, the variation and the object's octets.
    /// </summary>
    public Func<byte, byte, byte[], bool>? DatasetWrite { get; set; }

    /// <summary>
    /// The device-controlled indications asserted from the start, for a device
    /// that already knows its configuration is bad or a point is in local
    /// control when it comes up. Change them while running with
    /// <see cref="OutstationSession.SetIndication"/>.
    /// </summary>
    public Indication Indications { get; set; }

    /// <summary>Receives protocol and session events.</summary>
    public IDnp3Logger? Log { get; set; }

    /// <summary>Quiet time before probing the peer for link status. Zero disables the probe.</summary>
    public TimeSpan IdleTimeout { get; set; }

    /// <summary>Maximum time to finish receiving a link frame. Zero disables the bound.</summary>
    public TimeSpan FrameAssemblyTimeout { get; set; }

    /// <summary>Maximum time allowed to write to the connection. Zero disables the bound.</summary>
    public TimeSpan WriteTimeout { get; set; }

    /// <summary>Optional security event reporting and traffic policy.</summary>
    public SecurityPolicy? Security { get; set; }

    internal void ApplyDefaults()
    {
        if (MaxMasters <= 0)
        {
            MaxMasters = 1;
        }

        if (MaxTxFragment <= 0)
        {
            MaxTxFragment = AppConstants.DefaultMaxFragment;
        }

        if (MaxRxFragment <= 0)
        {
            MaxRxFragment = AppConstants.DefaultMaxFragment;
        }

        if (ConfirmTimeout <= TimeSpan.Zero)
        {
            ConfirmTimeout = TimeSpan.FromSeconds(5);
        }

        if (SelectTimeout <= TimeSpan.Zero)
        {
            SelectTimeout = TimeSpan.FromSeconds(5);
        }

        if (LinkTimeout <= TimeSpan.Zero)
        {
            LinkTimeout = TimeSpan.FromSeconds(1);
        }

        Unsolicited.ApplyDefaults();
        Files.ApplyDefaults();
        Log ??= NullDnp3Logger.Instance;
    }
}

/// <summary>Paces time synchronisation.</summary>
/// <remarks>
/// A clock drifts from the moment it is set. A device that knows how fast asks
/// the master for the time again before the drift matters, with NEED_TIME; if
/// the master does not answer, it stops vouching for the clock, and reports its
/// timestamps as unsynchronised. Without either, one clock write at power-up is
/// trusted forever.
/// </remarks>
public sealed class ClockConfig
{
    /// <summary>
    /// Says the device's clock is set by something other than the master, such
    /// as GPS or NTP, and is right from the start. The outstation then does not
    /// assert NEED_TIME when it starts or restarts, and reports its timestamps
    /// as synchronized. <see cref="SyncInterval"/> still applies, counted from
    /// the start; leave it zero never to ask a master at all.
    /// </summary>
    public bool Synchronized { get; set; }

    /// <summary>
    /// How long after the master sets the clock the outstation asserts
    /// NEED_TIME again. Zero never does.
    /// </summary>
    public TimeSpan SyncInterval { get; set; }

    /// <summary>
    /// How much longer the clock is trusted once NEED_TIME is asserted.
    /// </summary>
    /// <remarks>
    /// When it has passed without the master setting the clock, timestamps are
    /// reported as unsynchronised, and relative-time events are measured from
    /// the unsynchronised common time of occurrence, g51v2. Zero stops trusting
    /// the clock as soon as NEED_TIME is asserted. It applies only with a
    /// <see cref="SyncInterval"/>.
    /// </remarks>
    public TimeSpan Holdover { get; set; }
}

/// <summary>
/// The hook an outstation implementation provides for the behaviour the stack
/// cannot decide on its own.
/// </summary>
/// <remarks>
/// Every method has a usable default in <see cref="NopApplication"/>, so an
/// implementer overrides only what it cares about.
/// </remarks>
public interface IOutstationApplication
{
    /// <summary>
    /// Returns the outstation's idea of the current time. Tests supply a
    /// virtual clock through this.
    /// </summary>
    DateTimeOffset Now();

    /// <summary>
    /// Called when a master sets the clock. Returning <see langword="false"/>
    /// rejects the request.
    /// </summary>
    bool WriteAbsoluteTime(DateTimeOffset t);

    /// <summary>
    /// Called for COLD_RESTART. The returned duration is how long the
    /// outstation expects to be unavailable, reported back in a group 52 time
    /// delay.
    /// </summary>
    TimeSpan ColdRestart();

    /// <summary>Called for WARM_RESTART.</summary>
    TimeSpan WarmRestart();

    /// <summary>Reports whether the outstation accepts clock writes.</summary>
    bool SupportsWriteTime();
}

/// <summary>
/// Implemented by an <see cref="IOutstationApplication"/> that can refuse the
/// restart function codes. An application that does not implement it supports
/// both.
/// </summary>
/// <remarks>
/// It is asked on every request, so support can change while the outstation
/// runs. A restart the device does not support is answered
/// NO_FUNC_CODE_SUPPORT and not carried out. Reporting a restart that did not
/// happen would have the master throw away its picture of the device and poll
/// it all again, for nothing.
/// </remarks>
public interface IRestartSupport
{
    /// <summary>Reports whether COLD_RESTART is supported.</summary>
    bool SupportsColdRestart();

    /// <summary>Reports whether WARM_RESTART is supported.</summary>
    bool SupportsWarmRestart();
}

/// <summary>
/// Implemented by an application that wants to know when a master asks for the
/// link status, which masters use as a keep-alive. The request has been
/// accepted and is answered whatever the application does.
/// </summary>
/// <remarks>It is called on the session loop, so it must not block.</remarks>
public interface ILinkStatusObserver
{
    /// <summary>A link status request arrived from <paramref name="source"/>.</summary>
    void LinkStatusRequested(ushort source);
}

/// <summary>
/// Implemented by an application that wants to know about the requests that
/// arrive by broadcast, which are never answered. It is called for each
/// well-formed one before it is acted on, including one the outstation goes on
/// to refuse, as it does every state-changing broadcast when secure
/// authentication is on.
/// </summary>
/// <remarks>It is called on the session loop, so it must not block.</remarks>
public interface IBroadcastObserver
{
    /// <summary>A broadcast request arrived.</summary>
    void BroadcastReceived(Broadcast broadcast);
}

/// <summary>Describes a broadcast request.</summary>
/// <param name="Source">The master's link address.</param>
/// <param name="Destination">The broadcast address it used: 0xFFFF, 0xFFFE or 0xFFFD.</param>
/// <param name="Function">The application function code.</param>
public readonly record struct Broadcast(ushort Source, ushort Destination, FuncCode Function);

/// <summary>
/// A device-controlled internal indication: one the library cannot know for
/// itself, because it depends on the device rather than on the protocol.
/// </summary>
[Flags]
public enum Indication : ushort
{
    /// <summary>No indication.</summary>
    None = 0,

    /// <summary>One or more points are in local control and refuse commands.</summary>
    LocalControl = 0x0020,

    /// <summary>A device-specific fault, whose meaning is the device's to define.</summary>
    DeviceTrouble = 0x0040,

    /// <summary>The device's configuration is not valid and its answers cannot be relied on.</summary>
    ConfigCorrupt = 0x2000,
}

/// <summary>An application with sensible defaults, for deriving from.</summary>
/// <remarks>
/// Its <see cref="WriteAbsoluteTime"/> accepts a master's clock write and
/// discards it, and its <see cref="Now"/> is the host clock. A derived class
/// that accepts clock writes has to override the two together: accepting a write
/// tells the master the outstation is now synchronised, clearing NEED_TIME, so a
/// time that is never applied leaves the device reporting synchronised
/// timestamps from a clock nobody set. A null application passed to
/// <see cref="OutstationSession"/> does apply the writes.
/// </remarks>
public class NopApplication : IOutstationApplication
{
    /// <inheritdoc/>
    public virtual DateTimeOffset Now() => DateTimeOffset.UtcNow;

    /// <inheritdoc/>
    public virtual bool WriteAbsoluteTime(DateTimeOffset t) => true;

    /// <inheritdoc/>
    public virtual TimeSpan ColdRestart() => TimeSpan.Zero;

    /// <inheritdoc/>
    public virtual TimeSpan WarmRestart() => TimeSpan.Zero;

    /// <inheritdoc/>
    public virtual bool SupportsWriteTime() => true;
}

/// <summary>
/// The application a null one becomes: <see cref="NopApplication"/>'s defaults,
/// with a clock a master can set.
/// </summary>
/// <remarks>
/// A write is kept as an offset from the host clock rather than applied to it,
/// which a library has no business changing.
/// </remarks>
internal sealed class OffsetClockApplication : NopApplication
{
    private long _offsetTicks;

    public override DateTimeOffset Now() =>
        DateTimeOffset.UtcNow + TimeSpan.FromTicks(Interlocked.Read(ref _offsetTicks));

    public override bool WriteAbsoluteTime(DateTimeOffset t)
    {
        Interlocked.Exchange(ref _offsetTicks, (t - DateTimeOffset.UtcNow).Ticks);
        return true;
    }
}

/// <summary>Counts what a session has done.</summary>
public record struct OutstationStats
{
    /// <summary>Request fragments received.</summary>
    public ulong RequestsReceived;

    /// <summary>Responses sent, counting a multi-fragment series once.</summary>
    public ulong ResponsesSent;

    /// <summary>Response fragments put on the wire.</summary>
    public ulong FragmentsSent;

    /// <summary>Application confirmations received.</summary>
    public ulong ConfirmsReceived;

    /// <summary>Responses the master never confirmed.</summary>
    public ulong ConfirmTimeouts;

    /// <summary>Requests carrying a function code we do not implement.</summary>
    public ulong UnknownFunction;

    /// <summary>
    /// Requests recognised as a retransmission and answered from the stored
    /// response rather than executed again.
    /// </summary>
    public ulong RepeatedRequests;

    /// <summary>
    /// Fragments discarded for not carrying both FIR and FIN, so not being a
    /// complete request.
    /// </summary>
    public ulong IncompleteRequests;

    /// <summary>Requests that would not parse.</summary>
    public ulong MalformedRequests;

    /// <summary>Group 0 device attribute reads answered.</summary>
    public ulong AttributesRead;

    /// <summary>File transfers opened.</summary>
    public ulong FilesOpened;

    /// <summary>File blocks sent to a master reading a file.</summary>
    public ulong FileBlocksSent;

    /// <summary>File blocks accepted from a master writing one.</summary>
    public ulong FileBlocksReceived;

    /// <summary>
    /// File operations refused with a status code — a missing file, a denied
    /// write — which is a configuration problem far more often than a protocol
    /// one.
    /// </summary>
    public ulong FileErrors;

    /// <summary>Transfers closed because the master went quiet.</summary>
    public ulong FileTimeouts;

    /// <summary>Transfers the master abandoned.</summary>
    public ulong FilesAborted;

    /// <summary>FREEZE_AT_TIME freezes that have been performed.</summary>
    public ulong ScheduledFreezes;

    /// <summary>Connections established.</summary>
    public ulong Connections;

    /// <summary>Controls the handler accepted.</summary>
    public ulong CommandsExecuted;

    /// <summary>Controls the handler refused.</summary>
    public ulong CommandsRejected;

    /// <summary>Unsolicited responses sent.</summary>
    public ulong UnsolicitedSent;

    /// <summary>Unsolicited responses the master never confirmed.</summary>
    public ulong UnsolicitedTimeouts;

    /// <summary>Masters currently attached.</summary>
    public int MastersAttached;

    /// <summary>The most masters that have been attached at once.</summary>
    public int PeakMastersAttached;

    /// <summary>
    /// Masters turned away because <see cref="OutstationConfig.MaxMasters"/>
    /// was already reached.
    /// </summary>
    public ulong MastersRefused;
}

/// <summary>An outstation.</summary>
/// <remarks>
/// <para>
/// All protocol state lives in the loops started by <see cref="RunAsync"/>.
/// Database updates arrive through <see cref="Update"/>, which is safe to call
/// from anywhere.
/// </para>
/// <para>
/// One session is one device, not one conversation. With
/// <see cref="OutstationConfig.MaxMasters"/> above one it serves that many
/// masters at once over a listening channel, running a conversation per
/// connection against the same database.
/// </para>
/// </remarks>
public sealed partial class OutstationSession
{
    private readonly OutstationConfig _cfg;
    private readonly IOutstationApplication _appl;
    private readonly Database _db;
    private readonly ResponseWriter _writer;
    private readonly IDnp3Logger _log;

    /// <summary>
    /// Tracks whether a master has set our clock, which decides the quality
    /// stamped on the timestamps we report. It is the device's clock, so it is
    /// shared: whichever master sets it, every master's timestamps improve.
    /// </summary>
    private volatile bool _synchronized;

    /// <summary>
    /// When a master last set the clock, by the host's monotonic clock as
    /// <see cref="System.Diagnostics.Stopwatch"/> ticks: the application's clock
    /// is the one that was just set, and would measure the interval across the
    /// jump.
    /// </summary>
    private long _syncedAt;

    /// <summary>
    /// Latched while the device has restarted, and used to seed the restart
    /// indication of a master that attaches later.
    /// </summary>
    /// <remarks>
    /// The indication itself is per-master, because it is a handshake: a master
    /// clears it once it has re-baselined, and one master finishing that says
    /// nothing about another. What is shared is the fact of the restart, which
    /// a master attaching afterwards still needs to be told about.
    /// </remarks>
    private volatile bool _deviceRestart;

    /// <summary>
    /// The device-controlled indications, set from application threads and read
    /// while answering.
    /// </summary>
    private int _indications;

    /// <summary>
    /// When the last restart the application announced is expected to finish,
    /// as ticks. A second request while it is under way is answered
    /// ALREADY_EXECUTING instead of being carried out twice.
    /// </summary>
    private long _restartUntilTicks;

    /// <summary>Executes the controls themselves.</summary>
    private readonly ICommandHandler _cmds;

    /// <summary>
    /// What this device answers a group 0 read with, assembled once at
    /// construction because neither half of it changes.
    /// </summary>
    private readonly Dictionary<AttributeKey, DeviceAttribute> _attributes;

    /// <remarks>
    /// Several readers, because every association drains it before answering a
    /// request as well as the pump draining it while the session is idle. It is
    /// unbounded: a bounded queue has to do something with the batch that does
    /// not fit, and applying it on the caller's thread lets it overtake the
    /// ones queued before it.
    /// </remarks>
    private readonly Channel<Action<Database>> _updates =
        Channel.CreateUnbounded<Action<Database>>();

    /// <summary>
    /// Serialises draining, so a drain that finds the queue empty knows every
    /// earlier update has been applied rather than merely dequeued. It is held
    /// while batches run, so it is never taken by a caller that only queues
    /// one.
    /// </summary>
    private readonly Lock _drainGate = new();

    /// <summary>
    /// Guards <see cref="_serving"/>. When both are needed it is taken inside
    /// <see cref="_drainGate"/>, never around it.
    /// </summary>
    private readonly Lock _queueGate = new();

    /// <summary>
    /// Says whether <see cref="RunAsync"/> is running, and so whether the
    /// session or <see cref="Update"/> applies the next batch.
    /// </summary>
    private bool _serving;

    private readonly Lock _gate = new();
    private OutstationStats _stats;

    /// <summary>The masters currently attached. Guarded by <see cref="_gate"/>.</summary>
    private readonly List<Association> _assocs = [];

    private int _nextAssocId;

    /// <summary>
    /// Asserts or clears device-controlled indications in every response from
    /// now on. Safe to call from any thread.
    /// </summary>
    /// <remarks>
    /// Only <see cref="Indication.LocalControl"/>, <see cref="Indication.DeviceTrouble"/>
    /// and <see cref="Indication.ConfigCorrupt"/> can be set; any other bit is
    /// ignored, since the rest describe the protocol and are the library's to
    /// assert.
    /// </remarks>
    public void SetIndication(Indication indication, bool on)
    {
        var bits = (int)(indication & SettableIndications);
        if (on)
        {
            var previous = Interlocked.Or(ref _indications, bits);
            if ((previous & bits) != bits)
            {
                ReportIndication(bits, on);
            }
        }
        else
        {
            var previous = Interlocked.And(ref _indications, ~bits);
            if ((previous & bits) != 0)
            {
                ReportIndication(bits, on);
            }
        }
    }

    private const Indication SettableIndications =
        Indication.LocalControl | Indication.DeviceTrouble | Indication.ConfigCorrupt;

    /// <summary>Creates an outstation session.</summary>
    /// <remarks>
    /// A null application uses <see cref="NopApplication"/>. A null command
    /// handler uses <see cref="RejectingCommandHandler"/>, which refuses every
    /// control — an outstation whose controls are not wired up must say so
    /// rather than silently report success.
    /// </remarks>
    public OutstationSession(
        OutstationConfig config,
        IOutstationApplication? application = null,
        ICommandHandler? commandHandler = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        config.ApplyDefaults();
        _cfg = config;
        _appl = application ?? new OffsetClockApplication();
        _cmds = commandHandler ?? new RejectingCommandHandler();
        _indications = (int)(config.Indications & SettableIndications);

        _attributes = BuildAttributes(config);

        var events = new EventBuffer(config.Events);
        _db = new Database(config.Database, events);
        foreach (var v in config.Datasets)
        {
            try
            {
                _db.UpdateDataset(v, Class.None);
            }
            catch (Dnp3Exception)
            {
                _indications |= (int)Indication.ConfigCorrupt;
            }
        }
        _writer = new ResponseWriter(_db);
        _log = new ScopedLogger(config.Log!, ("role", "outstation"), ("addr", config.LocalAddr));

        // A fresh outstation reports a restart until the master clears it.
        // Suppressing that would deny the master the one signal that says "my
        // event history is gone, re-poll everything".
        _deviceRestart = true;
        ResetClock();
    }

    /// <summary>Makes the outstation report a restart to its masters.</summary>
    /// <remarks>
    /// It is what a device calls when it has genuinely restarted, and what a
    /// simulator calls to produce the condition on demand. The restart
    /// indication is the only signal that tells a master its whole picture is
    /// stale — the event history is gone, so no incremental poll can recover it
    /// and only a full re-baseline will do. Every attached master is told, and
    /// so is any that attaches before one of them clears it.
    /// </remarks>
    public void Restart()
    {
        _deviceRestart = true;
        ResetClock();
        _db.ResetEvents();

        foreach (var a in Attached())
        {
            // The association's own loop applies it, so nothing but that loop
            // ever writes its protocol state.
            a.RestartPending = true;
        }
    }

    /// <summary>
    /// The point database. Prefer <see cref="Update"/> for modifications, which
    /// serialises them with the session's own work.
    /// </summary>
    public Database Database => _db;

    /// <summary>The event queue.</summary>
    /// <remarks>
    /// Each attached master holds its own, so this returns the sole master's
    /// queue when one is attached and the queue events accumulate in while none
    /// is. With several attached there is no single answer and it returns the
    /// unattached queue, which is empty; read
    /// <see cref="OutstationStats.MastersAttached"/> before drawing conclusions
    /// from it.
    /// </remarks>
    public EventBuffer? Events
    {
        get
        {
            lock (_gate)
            {
                if (_assocs.Count == 1)
                {
                    return _assocs[0].Events;
                }
            }

            return _db.Events;
        }
    }

    /// <summary>How many masters are attached right now.</summary>
    public int MastersAttached
    {
        get
        {
            lock (_gate)
            {
                return _assocs.Count;
            }
        }
    }

    /// <summary>Returns a snapshot of the session counters.</summary>
    public OutstationStats Stats
    {
        get
        {
            lock (_gate)
            {
                var s = _stats;
                s.MastersAttached = _assocs.Count;
                return s;
            }
        }
    }

    /// <summary>Applies an action to the database, serialised with the session.</summary>
    /// <remarks>
    /// <para>
    /// Batching changes in one call is what makes a set of related updates — a
    /// breaker opening and its alarm asserting — produce one consistent set of
    /// events rather than a torn read. Batches are applied in the order they
    /// were submitted, and each runs holding the database's lock, so no master
    /// can be answered halfway through it.
    /// </para>
    /// <para>
    /// While <see cref="RunAsync"/> is running, the action is queued and
    /// <see cref="Update"/> returns without waiting for it; a request that
    /// arrives after it returns is answered with the batch applied. Before
    /// <see cref="RunAsync"/>, and after it returns, there is no protocol for a
    /// batch to interleave with, so the action is applied before this returns,
    /// and changes made before the session starts are in place when it does.
    /// </para>
    /// </remarks>
    public void Update(Action<Database> action)
    {
        ArgumentNullException.ThrowIfNull(action);

        // Queuing takes only the queue's lock: the drain lock is held while
        // batches run, and a caller that merely queues one must not wait for
        // them.
        if (TryQueue(action))
        {
            return;
        }

        lock (_drainGate)
        {
            // Serving may have started since the check, and starting takes the
            // drain lock, so once it is held the answer cannot change again.
            if (TryQueue(action))
            {
                return;
            }

            // Whatever was still queued when serving stopped goes first.
            DrainUpdates();
            ApplyLogged(action);
        }
    }

    /// <summary>Queues a batch for the session if it is serving.</summary>
    private bool TryQueue(Action<Database> action)
    {
        lock (_queueGate)
        {
            if (!_serving)
            {
                return false;
            }

            _updates.Writer.TryWrite(action);
            return true;
        }
    }

    /// <summary>
    /// Records whether the session is running, and so whether it or
    /// <see cref="Update"/> applies the next batch. Batches still queued when it
    /// stops are applied before <see cref="Update"/> can apply a later one
    /// itself.
    /// </summary>
    private void SetServing(bool on)
    {
        lock (_drainGate)
        {
            lock (_queueGate)
            {
                _serving = on;
            }

            if (!on)
            {
                DrainUpdates();
            }
        }
    }

    /// <summary>Runs one update action under the database's lock.</summary>
    private void Apply(Action<Database> action)
    {
        using var scope = _db.EnterScope();
        action(_db);
    }

    /// <summary>Returns the attached associations.</summary>
    private Association[] Attached()
    {
        lock (_gate)
        {
            return [.. _assocs];
        }
    }

    /// <summary>Connects and serves until the token is cancelled.</summary>
    /// <remarks>
    /// With <see cref="OutstationConfig.MaxMasters"/> at one it serves a master,
    /// waits for the next, and repeats. Above one it accepts up to that many at
    /// once and serves each on its own loop.
    /// </remarks>
    public async Task RunAsync(IChannel channel, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channel);

        if (_cfg.MaxMasters > 1 && !channel.SupportsConcurrentConnections)
        {
            throw new BadConfigException(string.Format(
                CultureInfo.InvariantCulture,
                "outstation: MaxMasters is {0} but {1} produces one peer at a time; " +
                "serving several masters needs a listening channel",
                _cfg.MaxMasters,
                channel));
        }

        await using var security = _cfg.Security is { } policy ? new SecurityRuntime(policy, "outstation") : null;
        _reporting = security;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ct = linked.Token;

        // Updates are pumped for as long as the session runs rather than only
        // while a master is attached, so events that happen during an outage
        // are queued for whoever attaches next instead of piling up unapplied.
        SetServing(true);
        var pump = PumpUpdatesAsync(ct);
        var freezes = RunIdleFreezesAsync(ct);

        try
        {
            if (_cfg.MaxMasters > 1)
            {
                await ServeManyAsync(channel, security, ct).ConfigureAwait(false);
            }
            else
            {
                await ServeOneAsync(channel, security, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            await linked.CancelAsync().ConfigureAwait(false);
            try
            {
                await pump.ConfigureAwait(false);
                await freezes.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Shutting down.
            }

            SetServing(false);
        }
    }

    /// <summary>Serves one master at a time, reconnecting after each.</summary>
    private async Task ServeOneAsync(IChannel channel, SecurityRuntime? security, CancellationToken cancellationToken)
    {
        // Cancelling the token is how RunAsync is asked to stop, and a closed
        // channel is the same instruction arriving from the other direction.
        while (true)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            Stream conn;
            try
            {
                conn = await SecurityRuntime.ConnectAsync(channel, security, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Channels.ChannelClosedException)
            {
                return;
            }

            await ServeConnectionAsync(channel, conn, security, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Accepts up to the configured number of masters and serves each.</summary>
    private async Task ServeManyAsync(IChannel channel, SecurityRuntime? security, CancellationToken cancellationToken)
    {
        // The semaphore is the connection limit.
        using var slots = new SemaphoreSlim(_cfg.MaxMasters, _cfg.MaxMasters);
        var live = new List<Task>();

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                Stream conn;
                try
                {
                    conn = await SecurityRuntime.ConnectAsync(channel, security, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Channels.ChannelClosedException)
                {
                    return;
                }
                catch (Exception ex) when (ex is Dnp3Exception or IOException or SystemException)
                {
                    // One master failing to arrive — a refused TLS handshake,
                    // say — must not take down the masters already attached.
                    _log.Log(Dnp3LogLevel.Warn, "accept failed", ("err", ex.Message));
                    await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                if (!slots.Wait(0, cancellationToken))
                {
                    // A master past the limit is turned away rather than left
                    // to time out. Refusing it is a fact the operator can see
                    // in a log and the master can see as a disconnection;
                    // leaving the connection open and unserved looks to both
                    // sides like an outstation that has gone mute.
                    lock (_gate)
                    {
                        _stats.MastersRefused++;
                    }

                    _log.Log(
                        Dnp3LogLevel.Warn,
                        "refusing a master: the connection limit is reached",
                        ("peer", Association.Describe(conn, channel)),
                        ("limit", _cfg.MaxMasters));

                    security?.ForConnection(channel, conn).Emit(new(SecurityEventKind.ConnRejectedBusy)
                    {
                        Action = SecurityAction.Rejected,
                    });
                    conn.Dispose();
                    continue;
                }

                live.RemoveAll(t => t.IsCompleted);
                live.Add(ServeAcceptedAsync(channel, conn, security, slots, cancellationToken));
            }
        }
        finally
        {
            // The connections are cancelled with the session's token; this only
            // waits for their loops to unwind so RunAsync does not return with
            // masters still being served.
            try
            {
                await Task.WhenAll(live).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or Dnp3Exception or IOException)
            {
                // Whatever went wrong has already been logged per connection.
            }
        }
    }

    /// <summary>Serves one accepted connection and frees its slot afterwards.</summary>
    private async Task ServeAcceptedAsync(
        IChannel channel,
        Stream conn,
        SecurityRuntime? security,
        SemaphoreSlim slots,
        CancellationToken cancellationToken)
    {
        // Yield first so the accept loop is back waiting on the listener rather
        // than running this connection's opening turn.
        await Task.Yield();

        try
        {
            await ServeConnectionAsync(channel, conn, security, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The session is stopping.
        }
        catch (Exception ex)
        {
            // Deliberately everything. This task is one master's conversation;
            // whatever ends it badly must end that conversation and no other.
            _log.Log(Dnp3LogLevel.Error, "connection failed", ("err", ex.Message));
        }
        finally
        {
            slots.Release();
        }
    }

    /// <summary>Attaches a master, serves it, and detaches it.</summary>
    private async Task ServeConnectionAsync(
        IChannel channel,
        Stream conn,
        SecurityRuntime? security,
        CancellationToken cancellationToken)
    {
        var observation = security?.ForConnection(channel, conn);
        if (channel is not UdpChannel && !await SecurityRuntime.IdentifyAsync(observation, conn, cancellationToken)
                .ConfigureAwait(false))
        {
            return;
        }

        var a = Attach(channel, conn);
        a.Stack.Security = observation;
        if (_appl is ILinkStatusObserver linkStatus)
        {
            a.Stack.LinkStatusRequested = linkStatus.LinkStatusRequested;
        }

        if (observation is not null) security!.Attach(observation);
        a.Stack.Security?.Emit(new(SecurityEventKind.ConnAccepted));
        try
        {
            await ServeAsync(a, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or Dnp3TimeoutException or SocketException or NoConnectionException)
        {
            a.Log.Log(Dnp3LogLevel.Warn, "connection failed", ("err", ex.Message));
            if (ex is Dnp3TimeoutException)
            {
                a.Stack.Security?.Emit(new(SecurityEventKind.DoSWriteStall) { Action = SecurityAction.Disconnected });
            }
        }
        finally
        {
            if (observation is not null) security!.Detach(observation);
            Detach(a);
            if (observation is not null)
            {
                if (!observation.SawData && !cancellationToken.IsCancellationRequested)
                {
                    observation.Emit(new(SecurityEventKind.ConnNoData));
                }

                observation.Emit(new(SecurityEventKind.ConnClosed));
            }

            conn.Dispose();
            a.Log.Log(Dnp3LogLevel.Info, "disconnected");
        }
    }

    /// <summary>Builds the state for one master and registers it.</summary>
    private Association Attach(IChannel channel, Stream conn)
    {
        var id = Interlocked.Increment(ref _nextAssocId);
        var peer = Association.Describe(conn, channel);

        var a = new Association
        {
            Id = id,
            Connection = conn,
            Peer = peer,
            Security = NewSecurityState(),
            Events = new EventBuffer(_cfg.Events),
            Log = new ScopedLogger(_log, ("conn", id), ("peer", peer)),
            Stack = new ProtocolStack(new StackConfig
            {
                LocalAddr = _cfg.LocalAddr,
                RemoteAddr = _cfg.RemoteAddr,
                IsMaster = false,
                UseConfirms = _cfg.UseLinkConfirms,
                MaxRetries = _cfg.LinkRetries,
                MaxRxFragment = _cfg.MaxRxFragment,
                SelfAddress = _cfg.SelfAddress,
            }),
            RemoteAddr = _cfg.RemoteAddr,

            // A master that attaches after a restart nobody has cleared yet has
            // to be told about it too: its picture is as stale as everyone
            // else's.
            Iin = _deviceRestart ? Iin.DeviceRestart : Iin.None,
        };

        // Subscribing hands over whatever queued while nothing was attached, so
        // a master that reconnects still gets the events it missed.
        _db.Subscribe(a.Events);

        int attached;
        lock (_gate)
        {
            _assocs.Add(a);
            attached = _assocs.Count;
            _stats.Connections++;
            if (attached > _stats.PeakMastersAttached)
            {
                _stats.PeakMastersAttached = attached;
            }
        }

        a.Log.Log(Dnp3LogLevel.Info, "connected", ("masters", attached));
        return a;
    }

    /// <summary>Unregisters a master and returns its queue if it was the last.</summary>
    private void Detach(Association a)
    {
        lock (_gate)
        {
            _assocs.Remove(a);
        }

        _db.Unsubscribe(a.Events);
    }

    /// <summary>Applies queued database updates until the session stops.</summary>
    /// <remarks>
    /// It exists for the quiet times. While a master is being served the
    /// association drains the queue itself before answering, which is what
    /// makes an update that was queued before a request arrived visible to the
    /// response to it.
    /// </remarks>
    private async Task PumpUpdatesAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await _updates.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                DrainUpdates();
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    /// <summary>Applies everything waiting on the update queue.</summary>
    private void DrainUpdates()
    {
        // Under the drain lock rather than merely reading the queue: a request
        // being answered has to know the earlier updates are applied, not just
        // that somebody has taken them off the queue.
        lock (_drainGate)
        {
            while (_updates.Reader.TryRead(out var fn))
            {
                ApplyLogged(fn);
            }
        }
    }

    /// <summary>Applies one batch, logging rather than throwing if it fails.</summary>
    private void ApplyLogged(Action<Database> fn)
    {
        try
        {
            Apply(fn);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A caller's update throwing must not stop the session applying the
            // rest of them.
            _log.Log(Dnp3LogLevel.Error, "update failed", ("err", ex.Message));
        }
    }

    /// <summary>Runs one connection until it fails or the token is cancelled.</summary>
    private async Task ServeAsync(Association a, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ct = linked.Token;

        // The read loop only moves octets. Everything that touches this
        // association's protocol state runs here, so its stack needs no locking
        // and a response can never interleave with the processing of an inbound
        // frame.
        var rx = ReceiveQueue.Create();
        var readTask = ReceiveQueue.ReadAsync(a.Connection, rx, a.Stack.Security, ct);
        var recheckTask = a.Stack.Security?.RecheckAsync(linked) ?? Task.CompletedTask;

        a.Connected = true;
        var trackIdle = _cfg.IdleTimeout > TimeSpan.Zero || _cfg.FrameAssemblyTimeout > TimeSpan.Zero;
        if (trackIdle)
        {
            a.LastFrame = Stopwatch.GetTimestamp();
        }
        a.Unsol.Reset();
        a.DeferredRead = null;

        Task<bool>? rxWait = null;

        try
        {
            // Announce ourselves before servicing anything. The null unsolicited
            // response exists to tell a master "I am here and I have restarted",
            // and waiting for the first tick would let the master's own startup
            // sequence clear the restart indication first — leaving the
            // announcement carrying nothing worth announcing.
            using (_db.EnterScope())
            {
                PollUnsolicited(a, _appl.Now());
            }

            await FlushAsync(a, ct).ConfigureAwait(false);

            // The tick drives the confirm timeout, the select timeout and the
            // unsolicited hold time, so it has to be short relative to all
            // three.
            var tick = TimeSpan.FromMilliseconds(50);
            if (_cfg.FrameAssemblyTimeout > TimeSpan.Zero && _cfg.FrameAssemblyTimeout < tick)
            {
                tick = _cfg.FrameAssemblyTimeout;
            }

            if (_cfg.IdleTimeout > TimeSpan.Zero && _cfg.IdleTimeout < tick)
            {
                tick = _cfg.IdleTimeout;
            }

            while (true)
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                rxWait ??= rx.Reader.WaitToReadAsync(ct).AsTask();

                var delay = Task.Delay(tick, ct);
                var completed = await Task.WhenAny(rxWait, delay, readTask).ConfigureAwait(false);

                if (ct.IsCancellationRequested)
                {
                    return;
                }

                if (completed == readTask)
                {
                    return;
                }

                if (completed == rxWait)
                {
                    // A false result means the read loop has completed the
                    // channel, which it does only on end of stream: the master
                    // has gone. Checking it is what ends this connection —
                    // waiting on the read task alone is not enough, because
                    // once the channel is complete this wait returns
                    // immediately every time round and the loop would spin
                    // without ever noticing.
                    var more = await rxWait.ConfigureAwait(false);
                    rxWait = null;

                    if (!Receive(a, rx.Reader, trackIdle))
                    {
                        return;
                    }

                    if (!more)
                    {
                        return;
                    }
                }
                else
                {
                    var now = _appl.Now();
                    using (_db.EnterScope())
                    {
                        ApplyPendingRestart(a);
                        CheckLinkTimeout(a);
                        CheckConfirmTimeout(a);
                        CheckFileTimeout(now);
                        ClockDue();
                        RunFreezes(now);
                        ExpireSecurity(a);
                        PollUnsolicited(a, now);
                        ResumeDeferredRead(a);
                    }
                }

                if (trackIdle && !CheckIdle(a))
                {
                    return;
                }

                await FlushAsync(a, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // A cancelled session is a clean shutdown.
        }
        finally
        {
            a.Connected = false;

            // A transfer belongs to the connection it started on: the master
            // that opened it cannot come back to the same handle, and holding
            // the file open would deny the next one.
            using (_db.EnterScope())
            {
                if (_file?.Owner == a)
                {
                    TryCloseFile();
                }
            }

            await linked.CancelAsync().ConfigureAwait(false);
            await recheckTask.ConfigureAwait(false);
            rx.Writer.TryComplete();

            try
            {
                await readTask.ConfigureAwait(false);
            }
            catch (Exception ex) when (
                ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // Expected when the connection drops or the session stops.
            }
        }
    }

    /// <summary>
    /// Feeds whatever the read loop has produced through the stack. Returns
    /// false when the connection must be dropped.
    /// </summary>
    private bool Receive(Association a, ChannelReader<byte[]> reader, bool trackIdle)
    {
        // Updates queued before this request arrived are applied first: a
        // master that polls after the application has reported a change must be
        // told about the change, not about the state before it.
        //
        // Before the scope below, not inside it. Draining takes the drain lock
        // and then the database's; doing it while already holding the database
        // would be the reverse order, and two of these running at once would
        // deadlock.
        DrainUpdates();

        // One scope around the whole batch: a request is answered from a
        // database that is not being modified underneath it.
        using var scope = _db.EnterScope();

        for (var batch = 0; batch < ReceiveQueue.Capacity && reader.TryRead(out var chunk); batch++)
        {
            if (trackIdle && FrameAssemblyExpired(a))
            {
                return false;
            }

            try
            {
                var previousFrames = a.Stack.AdmittedFrames;
                a.Stack.Receive(a.Sink, chunk, r => Handle(a, r));
                if (a.Stack.Security?.Disconnect == true)
                {
                    return false;
                }

                if (trackIdle)
                {
                    var gotFrame = a.Stack.AdmittedFrames != previousFrames;
                    var now = Stopwatch.GetTimestamp();
                    if (gotFrame)
                    {
                        a.LastFrame = now;
                        a.ProbedAt = null;
                    }

                    if (a.Stack.Buffered == 0)
                    {
                        a.PartialSince = null;
                    }
                    else if (gotFrame || a.PartialSince is null)
                    {
                        a.PartialSince = now;
                    }
                }
            }
            catch (Dnp3Exception ex)
            {
                a.Log.Log(Dnp3LogLevel.Warn, "receive failed", ("err", ex.Message));
                return false;
            }
        }

        // A link-layer acknowledgement in that batch may have freed the stack
        // for the next fragment of a response in progress. Nothing else would
        // notice: the confirm path drives the application-layer pacing, but the
        // link's own is only ever released here.
        try
        {
            AdvanceResponse(a);
        }
        catch (Dnp3Exception ex)
        {
            a.Log.Log(
                Dnp3LogLevel.Warn,
                "sending a queued response fragment failed",
                ("err", ex.Message));
            return false;
        }

        try
        {
            ResumeDeferredRead(a);
        }
        catch (Dnp3Exception ex)
        {
            a.Log.Log(Dnp3LogLevel.Warn, "answering a deferred read failed", ("err", ex.Message));
            return false;
        }

        return true;
    }

    /// <summary>
    /// Holds a read back while an unsolicited response awaits its confirmation,
    /// and reports whether it did.
    /// </summary>
    /// <remarks>
    /// Answered at once, the read would be selecting events while the
    /// unsolicited response still holds its own: two responses awaiting
    /// confirmation, and either confirmation able to release the other's
    /// events. So the read waits, and is answered once the confirmation arrives
    /// or times out (see <see cref="ResumeDeferredRead"/>). Only the latest read
    /// is kept, since a master that asks again has given up on the first, and
    /// any other request discards it: the master has moved on to something
    /// else, and that is answered at once.
    /// </remarks>
    private static bool DeferRead(Association a, Received r)
    {
        if (!a.Unsol.Awaiting || r.Broadcast)
        {
            return false;
        }

        if (HeaderCodec.ParseHeader(r.Fragment.Span, out var hdr, out _) != AppParseStatus.Ok ||
            hdr.IsResponse || hdr.Func == FuncCode.Confirm)
        {
            return false;
        }

        if (hdr.Func != FuncCode.Read)
        {
            if (a.DeferredRead is not null)
            {
                a.Log.Log(Dnp3LogLevel.Debug, "a request discards the deferred read", ("func", hdr.Func.ToDisplayString()));
                a.DeferredRead = null;
            }

            return false;
        }

        // Copied: the fragment points into the stack's reassembly buffer.
        a.DeferredRead = r with { Fragment = r.Fragment.ToArray() };
        a.Log.Log(
            Dnp3LogLevel.Debug,
            "read deferred until the unsolicited response is confirmed",
            ("seq", hdr.Control.Seq));
        return true;
    }

    /// <summary>
    /// Answers the deferred read, once nothing unsolicited is awaiting
    /// confirmation any more.
    /// </summary>
    private void ResumeDeferredRead(Association a)
    {
        if (a.DeferredRead is not { } r || a.Unsol.Awaiting)
        {
            return;
        }

        a.DeferredRead = null;
        Handle(a, r);
        AdvanceResponse(a);
    }

    /// <summary>Picks up a restart raised from outside this loop.</summary>
    private void ApplyPendingRestart(Association a)
    {
        if (!a.RestartPending)
        {
            return;
        }

        a.RestartPending = false;
        a.Iin = a.Iin.Set(Iin.DeviceRestart);
        a.Sel.Clear();
        a.Unsol.Reset();
        a.AwaitingConfirm = false;
        a.PendingBodies = null;
        a.PendingIndex = 0;

        // Events selected for a response that will not now be confirmed go back
        // in the queue, or the next confirmation would discard them unsent.
        a.Events.Unselect();
        a.Log.Log(Dnp3LogLevel.Info, "device restarted; reporting it to this master");
    }

    /// <summary>Moves octets from the connection to the session loop.</summary>
    /// <summary>Writes whatever the stack queued to the connection.</summary>
    private async Task FlushAsync(Association a, CancellationToken cancellationToken)
    {
        if (a.Sink.IsEmpty)
        {
            return;
        }

        var pending = a.Sink.Pending.ToArray();
        a.Sink.Clear();
        try
        {
            await ConnectionIo.WriteAsync(a.Connection, pending, _cfg.WriteTimeout, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (NoPeerException ex)
        {
            // A UDP outstation with no configured master has nowhere to send
            // until one has been heard from. That is a datagram lost, not a
            // connection: an unsolicited response goes unconfirmed and is
            // retried.
            a.Log.Log(Dnp3LogLevel.Debug, "response not sent", ("err", ex.Message));
        }
    }

    private bool FrameAssemblyExpired(Association a)
    {
        if (_cfg.FrameAssemblyTimeout <= TimeSpan.Zero || a.PartialSince is not { } started ||
            Stopwatch.GetElapsedTime(started) < _cfg.FrameAssemblyTimeout)
        {
            return false;
        }

        a.Log.Log(Dnp3LogLevel.Warn, "link frame assembly timed out");
        a.Stack.Security?.Emit(new(SecurityEventKind.DoSSlowFrame) { Action = SecurityAction.Disconnected });
        return true;
    }

    private bool CheckIdle(Association a)
    {
        if (FrameAssemblyExpired(a))
        {
            return false;
        }

        if (_cfg.IdleTimeout <= TimeSpan.Zero || Stopwatch.GetElapsedTime(a.LastFrame) < _cfg.IdleTimeout)
        {
            return true;
        }

        if (a.ProbedAt is { } probed)
        {
            if (Stopwatch.GetElapsedTime(probed).TotalSeconds <
                _cfg.LinkTimeout.TotalSeconds * (_cfg.LinkRetries + 1.0))
            {
                return true;
            }

            a.Log.Log(Dnp3LogLevel.Warn, "idle link status probe timed out");
            a.Stack.Security?.Emit(new(SecurityEventKind.ConnIdleTimeout) { Action = SecurityAction.Disconnected });
            return false;
        }

        if (!a.Stack.Busy)
        {
            a.Stack.SendLinkStatusRequest(a.Sink, a.RemoteAddr);
            a.ProbedAt = Stopwatch.GetTimestamp();
            a.LinkDeadline = _appl.Now() + _cfg.LinkTimeout;
        }

        return true;
    }

    /// <summary>Retransmits an unacknowledged link frame.</summary>
    private void CheckLinkTimeout(Association a)
    {
        if (!a.Stack.Pending || _appl.Now() < a.LinkDeadline)
        {
            return;
        }

        bool failed;
        try
        {
            failed = a.Stack.OnTimeout(a.Sink);
        }
        catch (Dnp3Exception ex)
        {
            a.Log.Log(Dnp3LogLevel.Warn, "link retransmission failed", ("err", ex.Message));
            return;
        }

        a.LinkDeadline = _appl.Now() + _cfg.LinkTimeout;
        if (failed)
        {
            a.Log.Log(Dnp3LogLevel.Warn, "link layer gave up on a response");
            a.Stack.Security?.Emit(new(SecurityEventKind.DoSLinkRetriesExhausted));
        }
    }

    /// <summary>
    /// Returns selected events to the queue when the master never confirmed the
    /// response that carried them.
    /// </summary>
    private void CheckConfirmTimeout(Association a)
    {
        if (!a.AwaitingConfirm || _appl.Now() < a.ConfirmDeadline)
        {
            return;
        }

        a.AwaitingConfirm = false;
        ConfirmMissed(a);

        // The master's silence on one fragment means it cannot be paced through
        // the rest of the response either, so the whole thing is abandoned
        // rather than pressing on: the events it carried, wherever in the
        // series they actually landed, go back in the queue for the master's
        // next poll.
        a.PendingBodies = null;
        a.PendingIndex = 0;

        // An unconfirmed response discharges no broadcast confirmation; the
        // next response asks again.
        a.BroadcastConfirmSought = false;

        var n = a.Events.Unselect();

        lock (_gate)
        {
            _stats.ConfirmTimeouts++;
        }

        a.Log.Log(
            Dnp3LogLevel.Warn,
            "application confirm timed out; events requeued",
            ("events", n));
    }

    /// <summary>Dispatches one request fragment.</summary>
    private void Handle(Association a, Received r, bool authenticated = false)
    {
        if (DeferRead(a, r))
        {
            return;
        }

        // Whatever this request is answered with is stamped with the clock's
        // quality as of now.
        ClockDue();

        // Before anything is answered: a restart raised a moment ago has to be
        // reported in this response rather than waiting for the next tick, or a
        // master that polls immediately after one is told the device is fine.
        ApplyPendingRestart(a);

        lock (_gate)
        {
            _stats.RequestsReceived++;
        }

        if (Sa is not null)
        {
            CountSecurity(6);
            ExpireSecurity(a);
        }

        // Whatever address this master uses is where its unsolicited responses
        // go from now on, whether or not the configuration guessed it right.
        a.RemoteAddr = r.Source;
        a.RemoteKnown = true;

        var observation = a.Stack.Security;
        var status = FragmentParser.ParseFragment(null, r.Fragment, out var frag, out var error);
        if (status != AppParseStatus.Ok)
        {
            lock (_gate)
            {
                _stats.MalformedRequests++;
            }

            observation?.Application(SecurityEventKind.ProtoAppMalformed, r, frag.Header, SecurityAction.Ignored);
            if (observation is not null && status == AppParseStatus.UnknownObject && error is not null)
            {
                observation.Application(SecurityEventKind.AccessUnknownObject, r, frag.Header, SecurityAction.Rejected);
                observation.Scan(error);
            }
            a.Log.Log(Dnp3LogLevel.Warn, "malformed request", ("err", error));
            RejectMalformed(a, r, frag, status);
            return;
        }

        // Only a fragment carrying both FIR and FIN is a complete request. A
        // multi-fragment request is not something this outstation reassembles,
        // and a fragment with FIR clear is a continuation of a series whose
        // beginning it never saw — acting on either means acting on a request
        // it cannot know the whole of, which for a control means operating a
        // point on the strength of half a message.
        if (!frag.Header.Control.Fir || !frag.Header.Control.Fin)
        {
            observation?.Application(SecurityEventKind.ProtoIncompleteRequest, r, frag.Header, SecurityAction.Ignored);
            lock (_gate)
            {
                _stats.IncompleteRequests++;
            }

            a.Log.Log(
                Dnp3LogLevel.Warn,
                "discarding a fragment that is not a complete request",
                ("fir", frag.Header.Control.Fir),
                ("fin", frag.Header.Control.Fin),
                ("seq", frag.Header.Control.Seq));

            // As with a fragment we cannot parse: there is nothing meaningful
            // to answer, so the indication rides on the next response instead.
            a.Iin = a.Iin.Set(Iin.ParameterError);
            return;
        }

        // Two things a well-formed message never does, whatever it is asking
        // for. A CONFIRM is a bare header: objects after it are not an
        // acknowledgement of anything. And CON and UNS belong to responses — a
        // request asks the outstation for nothing by setting them, so one that
        // does is discarded unanswered rather than acted on as though it meant
        // something else.
        if (frag.Header.Func == FuncCode.Confirm && frag.Objects.Count > 0)
        {
            observation?.Application(SecurityEventKind.ProtoConfirmWithObjects, r, frag.Header, SecurityAction.Ignored);
            lock (_gate)
            {
                _stats.MalformedRequests++;
            }

            a.Log.Log(Dnp3LogLevel.Warn, "discarding a confirm that carries objects", ("seq", frag.Header.Control.Seq));
            return;
        }

        if (frag.Header.Func != FuncCode.Confirm && (frag.Header.Control.Con || frag.Header.Control.Uns))
        {
            observation?.Application(SecurityEventKind.ProtoRequestCONUNS, r, frag.Header, SecurityAction.Ignored);
            lock (_gate)
            {
                _stats.MalformedRequests++;
            }

            a.Log.Log(
                Dnp3LogLevel.Warn,
                "discarding a request with CON or UNS set",
                ("func", frag.Header.Func.ToDisplayString()),
                ("con", frag.Header.Control.Con), ("uns", frag.Header.Control.Uns));
            return;
        }

        // A prefix and a range that do not go together — an index prefix on a
        // start-stop range, say — are not a qualifier the standard defines, and
        // which points they name is anyone's guess.
        foreach (var h in frag.Objects)
        {
            if (!h.Qualifier.Consistent())
            {
                observation?.Application(SecurityEventKind.ProtoInconsistentQualifier, r, frag.Header,
                    SecurityAction.Ignored, h);
                lock (_gate)
                {
                    _stats.MalformedRequests++;
                }

                a.Log.Log(
                    Dnp3LogLevel.Warn,
                    "request carries an inconsistent qualifier",
                    ("group", h.Group), ("variation", h.Variation), ("qualifier", h.Qualifier.ToString()));
                RejectMalformed(a, r, frag, AppParseStatus.BadQualifier);
                return;
            }
        }

        if (!authenticated && observation is not null && r.Broadcast && !observation.Policy.AllowsBroadcast(frag))
        {
            var reject = observation.Policy.RejectBroadcastMisuse;
            observation.Application(SecurityEventKind.AccessBroadcastMisuse, r, frag.Header,
                reject ? SecurityAction.Blocked : SecurityAction.Observed);
            if (reject)
            {
                return;
            }
        }

        if (frag.Header.IsResponse)
        {
            observation?.Application(SecurityEventKind.ProtoWrongDirection, r, frag.Header, SecurityAction.Ignored);
        }

        if (r.Broadcast && _appl is IBroadcastObserver broadcasts)
        {
            broadcasts.BroadcastReceived(new Broadcast(r.Source, r.Dest, frag.Header.Func));
        }

        if (frag.Header.Func is FuncCode.AuthRequest or FuncCode.AuthRequestNoAck)
        {
            OnAuthentication(a, r, frag);
            return;
        }

        if (Sa is not null && IsAggressiveMode(frag))
        {
            RefuseAggressiveMode(a, r, frag);
            return;
        }

        if (!authenticated && Sa is not null &&
            (CriticalFunction(frag.Header.Func) || HasAuthenticationObject(frag)))
        {
            if (HasAuthenticationObject(frag))
            {
                observation?.Application(SecurityEventKind.AuthObjectSmuggled, r, frag.Header);
            }

            ChallengeRequest(a, r, frag);
            return;
        }

        // A confirm is an acknowledgement of our own response, not a request:
        // it has its own sequence space and nothing to replay, so it is
        // dispatched without going near the repeat-detection below.
        if (frag.Header.Func != FuncCode.Confirm)
        {
            if (IsRepeatRequest(a, r, frag))
            {
                lock (_gate)
                {
                    _stats.RepeatedRequests++;
                }

                if (observation is not null)
                {
                    observation.Emit(new(SecurityEventKind.SeqRepeatRequest)
                    {
                        AppFunc = frag.Header.Func.ToDisplayString(),
                        AppSeq = frag.Header.Control.Seq,
                        Severity = observation.Over(SecurityEventKind.SeqRepeatRequest, observation.Policy.Limits.Repeats)
                            ? SecuritySeverity.Warning : default,
                    });
                }

                a.Log.Log(
                    Dnp3LogLevel.Debug,
                    "repeated request; re-sending the previous response",
                    ("seq", frag.Header.Control.Seq));
                ReplayResponse(a, r, frag.Header);
                return;
            }

            if (a.LastReqValid && a.LastReqSource == r.Source && a.LastReqSeq == frag.Header.Control.Seq)
            {
                observation?.Application(SecurityEventKind.SeqReusedSeq, r, frag.Header);
            }

            RememberRequest(a, r, frag);

            // A new request ends whatever response the last one was still
            // owed: the master has moved on, and will not confirm it now.
            AbandonResponse(a);
        }

        if (r.Broadcast)
        {
            // A broadcast request is executed but never answered — every
            // outstation answering at once would collide. The next response
            // carries the broadcast indication instead.
            a.Iin = a.Iin.Set(Iin.Broadcast);

            // Sent to the mandatory-confirm address, it also obliges the next
            // response to be confirmed. A new obligation is not discharged by
            // the confirmation of a response already in flight, which reported
            // an earlier broadcast.
            if (r.Dest == LinkConstants.BroadcastMandatoryConfirm)
            {
                a.BroadcastConfirmOwed = true;
                a.BroadcastConfirmSought = false;
            }
        }

        // A request whose function code is meaningless without objects asked
        // for nothing, which is not the same as having nothing to do. Answering
        // it with an empty success would tell the master its request was
        // carried out: for a control, that its point was operated.
        if (frag.Header.Func.RequiresObjects() && frag.Objects.Count == 0)
        {
            observation?.Application(SecurityEventKind.ProtoNoObjects, r, frag.Header, SecurityAction.Rejected);
            lock (_gate)
            {
                _stats.MalformedRequests++;
            }

            a.Log.Log(
                Dnp3LogLevel.Warn,
                "request carried no objects but requires them",
                ("func", frag.Header.Func.ToDisplayString()),
                ("seq", frag.Header.Control.Seq));

            a.Iin = a.Iin.Set(Iin.ParameterError);
            if (frag.Header.Func.NoReply() || r.Broadcast)
            {
                // Nothing to answer to; the indication rides on the next
                // response.
                return;
            }

            // Unlike a fragment we cannot parse, this one has a valid header
            // and a sequence number to answer on, and the master is waiting: it
            // gets a null response carrying the error rather than silence.
            Respond(a, r, frag.Header, []);
            return;
        }

        if (observation is not null)
        {
            if (CheckRequestPolicy(a, observation, r, frag))
            {
                return;
            }

            AuditRequest(observation, r, frag);
        }

        switch (frag.Header.Func)
        {
            case FuncCode.Confirm:
                // Solicited and unsolicited responses have separate sequence
                // spaces, so the UNS bit decides which one this acknowledges.
                // Confusing them would drop events the master never received.
                if (frag.Header.Control.Uns)
                {
                    OnUnsolicitedConfirm(a, frag.Header);
                }
                else
                {
                    OnConfirm(a, frag.Header);
                }

                return;

            case FuncCode.Read:
                OnRead(a, r, frag);
                return;

            case FuncCode.Write:
                OnWrite(a, r, frag);
                return;

            case FuncCode.DelayMeasure:
                OnDelayMeasure(a, r, frag);
                return;

            case FuncCode.RecordCurrentTime:
                OnRecordCurrentTime(a, r, frag);
                return;

            case FuncCode.AuthenticateFile:
                OnAuthenticateFile(a, r, frag);
                return;

            case FuncCode.OpenFile:
                OnOpenFile(a, r, frag);
                return;

            case FuncCode.CloseFile:
                OnCloseFile(a, r, frag);
                return;

            case FuncCode.DeleteFile:
                OnDeleteFile(a, r, frag);
                return;

            case FuncCode.GetFileInfo:
                OnGetFileInfo(a, r, frag);
                return;

            case FuncCode.AbortFile:
                OnAbortFile(a, r, frag);
                return;

            case FuncCode.ColdRestart:
            case FuncCode.WarmRestart:
                OnRestart(a, r, frag);
                return;

            case FuncCode.EnableUnsolicited:
            case FuncCode.DisableUnsolicited:
                OnUnsolicitedControl(a, r, frag);
                return;

            case FuncCode.AssignClass:
                OnAssignClass(a, r, frag);
                return;

            case FuncCode.Select:
            case FuncCode.Operate:
            case FuncCode.DirectOperate:
            case FuncCode.DirectOperateNR:
                OnCommand(a, r, frag);
                return;

            case FuncCode.InitializeData:
            case FuncCode.InitializeAppl:
            case FuncCode.StartAppl:
            case FuncCode.StopAppl:
            case FuncCode.SaveConfig:
            case FuncCode.ActivateConfig:
                OnManagement(a, r, frag);
                return;

            case FuncCode.ImmedFreeze:
            case FuncCode.ImmedFreezeNR:
            case FuncCode.FreezeClear:
            case FuncCode.FreezeClearNR:
                OnFreeze(a, r, frag, frag.Header.Func is FuncCode.FreezeClear or FuncCode.FreezeClearNR);
                if (frag.Header.Func.NoReply() || r.Broadcast)
                {
                    return;
                }

                Respond(a, r, frag.Header, []);
                return;

            case FuncCode.FreezeAtTime:
            case FuncCode.FreezeAtTimeNR:
                OnFreezeAtTime(a, frag);
                if (frag.Header.Func.NoReply() || r.Broadcast)
                {
                    return;
                }

                Respond(a, r, frag.Header, []);
                return;

            default:
                lock (_gate)
                {
                    _stats.UnknownFunction++;
                }

                a.Iin = a.Iin.Set(Iin.NoFuncCodeSupport);
                if (r.Broadcast)
                {
                    return;
                }

                Respond(a, r, frag.Header, []);
                return;
        }
    }

    /// <summary>
    /// Answers a request whose object section could not be parsed or whose
    /// qualifiers are inconsistent.
    /// </summary>
    /// <remarks>
    /// An object the outstation cannot size is one it does not know; anything
    /// else wrong with the objects is a parameter error. When the application
    /// header itself was readable, the master is waiting on a sequence number
    /// we know, so it is answered at once with a null response carrying the
    /// error: left to time out, it learns nothing about why. Anything that would
    /// not have been answered had it parsed — a confirm, a response, a no-reply
    /// function, a broadcast, one fragment of a series — is not answered now
    /// either, and the indication rides on the next response instead.
    /// </remarks>
    private void RejectMalformed(Association a, Received r, Fragment frag, AppParseStatus status)
    {
        if (status == AppParseStatus.ShortFragment || frag.Header.Func.IsResponse())
        {
            a.Iin = a.Iin.Set(Iin.ParameterError);
            return;
        }

        if (!HandlesFunc(frag.Header.Func))
        {
            lock (_gate)
            {
                _stats.UnknownFunction++;
            }

            a.Iin = a.Iin.Set(Iin.NoFuncCodeSupport);
        }
        else
        {
            a.Iin = a.Iin.Set(status == AppParseStatus.UnknownObject ? Iin.ObjectUnknown : Iin.ParameterError);
        }

        if (frag.Header.Control is { Fir: true, Fin: true } &&
            frag.Header.Func != FuncCode.Confirm &&
            !frag.Header.Func.NoReply() &&
            !r.Broadcast)
        {
            // Remembered like any other request, so a retransmission of it
            // is answered from the same null response, error and all.
            if (IsRepeatRequest(a, r, frag))
            {
                lock (_gate)
                {
                    _stats.RepeatedRequests++;
                }

                ReplayResponse(a, r, frag.Header);
                return;
            }

            RememberRequest(a, r, frag);
            AbandonResponse(a);
            Respond(a, r, frag.Header, []);
        }
    }

    /// <summary>
    /// Reports whether <see cref="Handle"/> dispatches a function code to
    /// something other than its "not supported" default. It mirrors the switch
    /// there.
    /// </summary>
    private static bool HandlesFunc(FuncCode f) => f is
        FuncCode.Confirm or FuncCode.Read or FuncCode.Write or FuncCode.DelayMeasure or
        FuncCode.RecordCurrentTime or FuncCode.AuthenticateFile or FuncCode.OpenFile or FuncCode.CloseFile or
        FuncCode.InitializeData or FuncCode.InitializeAppl or FuncCode.StartAppl or
        FuncCode.StopAppl or FuncCode.SaveConfig or FuncCode.ActivateConfig or
        FuncCode.DeleteFile or FuncCode.GetFileInfo or FuncCode.AbortFile or
        FuncCode.ColdRestart or FuncCode.WarmRestart or
        FuncCode.EnableUnsolicited or FuncCode.DisableUnsolicited or
        FuncCode.AssignClass or FuncCode.Select or FuncCode.Operate or
        FuncCode.DirectOperate or FuncCode.DirectOperateNR or
        FuncCode.ImmedFreeze or FuncCode.ImmedFreezeNR or
        FuncCode.FreezeClear or FuncCode.FreezeClearNR or
        FuncCode.FreezeAtTime or FuncCode.FreezeAtTimeNR or
        FuncCode.AuthRequest or FuncCode.AuthRequestNoAck;

    /// <summary>Clears the wait on the fragment just confirmed.</summary>
    /// <remarks>
    /// It does not touch the event buffer: a multi-fragment response may still
    /// have fragments left to send, sharing this same sequence number, so this
    /// confirm cannot be told apart from one for a later fragment. The events
    /// are only actually cleared once the whole response is done — see
    /// <see cref="FinishResponse"/>, reached through <see cref="AdvanceResponse"/>
    /// once every fragment has both gone out and, where it needed one, been
    /// confirmed.
    /// </remarks>
    private void OnConfirm(Association a, AppHeader h)
    {
        lock (_gate)
        {
            _stats.ConfirmsReceived++;
        }

        if (!a.AwaitingConfirm || h.Control.Seq != a.ConfirmSeq)
        {
            UnexpectedConfirm(a, h);
            // A confirm for a response we are not waiting on. Ignoring it is
            // right: acting on it would drop events the master never received.
            a.Log.Log(
                Dnp3LogLevel.Debug,
                "unexpected confirm",
                ("seq", h.Control.Seq), ("awaiting", a.AwaitingConfirm));
            return;
        }

        Confirmed(a);
        a.AwaitingConfirm = false;

        // The confirmation released the pacing: whatever is left of the
        // response can now go out, and if nothing is left this closes it.
        AdvanceResponse(a);
    }

    /// <summary>Answers a read request.</summary>
    private void OnRead(Association a, Received r, Fragment frag)
    {
        // A poll during an unconfirmed unsolicited series ends that series at
        // its next timeout; see UnsolicitedConfig.UnlimitedRetries. Not the
        // null response's: it holds no events for the poll to have collected,
        // and announcing the outstation goes on until the master confirms it.
        if (a.Unsol.Retained && a.Unsol.NullConfirmed)
        {
            a.Unsol.ReadSinceSent = true;
        }

        // A group 0 read is answered on its own. The attributes are not
        // measurements and share none of the machinery below: each carries its
        // own header, because for group 0 the variation is the attribute's
        // identity rather than an encoding of a point.
        if (TryAttributeHeader(frag, out var attributeHeader))
        {
            OnAttributeRead(a, r, frag, attributeHeader);
            return;
        }

        // A group 70 read is not a read of measurements either: it asks for the
        // next block of a file already open, addressed by handle rather than by
        // index.
        if (TryFileObject(frag, out var fileHeader))
        {
            OnFileRead(a, r, frag, fileHeader);
            return;
        }

        var ctx = new Context { Synchronized = _synchronized };
        var b = new ResponseBuilder(_cfg.MaxTxFragment, ctx);

        // Events go first in the response, whatever order the request named
        // them in, and the static data after them. A master applies a response
        // in order, so the static values, which are newer than every event, have
        // the last word; events after them would roll each point back to
        // whatever it last changed from. The events are still selected in the
        // request's order, and everything else is built once they have been.
        var selected = new List<Event>();
        var later = new List<Action>();

        foreach (var h in frag.Objects)
        {
            if (h.Group == 60)
            {
                switch (h.Variation)
                {
                    case 1: // class 0: all static data
                        later.Add(() =>
                        {
                            foreach (var staticType in ResponseWriter.StaticTypes)
                            {
                                _writer.BuildStaticRange(b, staticType, 0, 0, 0xFFFF);
                            }

                            ReadDatasets(a, b, FragmentFactory.ReadAllObjects(87, 1));
                        });
                        break;

                    case 2:
                    case 3:
                    case 4: // event classes 1, 2 and 3
                        // A class read names how many events it wants when its
                        // range is a count; without one it wants every event in
                        // the class.
                        if (!TryEventReadLimit(h, out var classLimit))
                        {
                            a.Iin = a.Iin.Set(Iin.ParameterError);
                            ReportUnknown(a, r, frag.Header, h, SecurityEventKind.ProtoFieldInvalid);
                            break;
                        }

                        var mask = (Class)((byte)Class.Class1 << (h.Variation - 2));
                        selected.AddRange(a.Events.Select(mask, classLimit));
                        break;

                    default:
                        break;
                }

                continue;
            }

            if (ResponseWriter.TryEventTypeForGroup(h.Group, out var eventType))
            {
                // A read of an event group asks for the buffered events of that
                // kind, in the variation named — not the static values of the
                // group's namesake, which is what falling into the static path
                // below would have answered.
                if (h.Variation != 0 && !EventVariationKnown(eventType, h.Variation))
                {
                    a.Iin = a.Iin.Set(Iin.ObjectUnknown);
                    ReportUnknown(a, r, frag.Header, h, SecurityEventKind.AccessUnknownObject);
                    continue;
                }

                if (Array.IndexOf(ResponseWriter.StaticTypes, eventType) >= 0 &&
                    _db.Count(eventType) == 0)
                {
                    // The events of a type the device has no points of: there
                    // can never be any, and an empty answer would say there are
                    // none just now.
                    a.Iin = a.Iin.Set(Iin.ObjectUnknown);
                    ReportUnknown(a, r, frag.Header, h, SecurityEventKind.AccessUnknownObject);
                    continue;
                }

                if (!TryEventReadLimit(h, out var limit))
                {
                    a.Iin = a.Iin.Set(Iin.ParameterError);
                    ReportUnknown(a, r, frag.Header, h, SecurityEventKind.ProtoFieldInvalid);
                    continue;
                }

                var evs = a.Events.SelectType(eventType, limit);
                if (h.Variation != 0 && eventType != PointType.OctetString)
                {
                    for (var k = 0; k < evs.Count; k++)
                    {
                        evs[k] = evs[k] with { Variation = h.Variation };
                    }
                }

                selected.AddRange(evs);
                continue;
            }

            // Captured per header: the closures below run after the loop.
            var hdr = h;

            if (h.Group == 50 && h.Variation == 1)
            {
                later.Add(() => ReadCurrentTime(a, b, hdr));
                continue;
            }

            if (h.Group == 80 && h.Variation == 1)
            {
                later.Add(() => ReadIin(a, b, hdr));
                continue;
            }

            if (h.Group == 50 && h.Variation == 4)
            {
                later.Add(() => ReadTimeIntervals(a, b, hdr));
                continue;
            }

            if (h.Group == 34)
            {
                later.Add(() => ReadDeadbands(a, r, frag.Header, b, hdr));
                continue;
            }

            if (h.Group is >= 85 and <= 87)
            {
                later.Add(() => ReadDatasets(a, b, hdr));
                continue;
            }

            if (h.Group == 112)
            {
                later.Add(() => ReadTerminals(a, b, hdr));
                continue;
            }

            if (h.Group == 121)
            {
                later.Add(() => ReadSecurityStatistics(a, b, hdr));
                continue;
            }

            if (h.Group == 50 && h.Variation == 3)
            {
                // The second half of the LAN time-sync procedure: hand back the
                // time the RECORD_CURRENT_TIME request arrived.
                if (a.RecordedTime is not { } recorded)
                {
                    a.Iin = a.Iin.Set(Iin.ParameterError);
                    ReportUnknown(a, r, frag.Header, h, SecurityEventKind.ProtoFieldInvalid);
                    continue;
                }

                var data = new List<byte>(CommandObjects.Time48Size);
                CommandObjects.AppendTime48(data, Timestamp.Now(recorded));

                later.Add(() => b.Add(new ObjectHeader
                {
                    Group = 50,
                    Variation = 3,
                    Qualifier = Qualifier.Make(IndexPrefix.None, RangeSpec.Count8),
                    Range = new ObjectRange { Spec = RangeSpec.Count8, Count = 1 },
                    Data = data.ToArray(),
                }));
                continue;
            }

            if (!TryPointTypeForGroup(h.Group, out var pt))
            {
                a.Iin = a.Iin.Set(Iin.ObjectUnknown);
                ReportUnknown(a, r, frag.Header, h, SecurityEventKind.AccessUnknownObject);
                continue;
            }

            // A variation the group does not have would otherwise read as an
            // empty database, and a master could not tell the two apart. An
            // octet string's variation is its length, so it has no table row.
            if (h.Variation != 0 && pt != PointType.OctetString &&
                !ObjectRegistry.TryLookup(Database.StaticGroupVar(pt, h.Variation), out _))
            {
                a.Iin = a.Iin.Set(Iin.ObjectUnknown);
                ReportUnknown(a, r, frag.Header, h, SecurityEventKind.AccessUnknownObject);
                continue;
            }

            CheckStaticRead(a, r, frag.Header, pt, h);

            later.Add(() =>
            {
                void Build(ushort start, ushort stop) =>
                    _writer.BuildStaticRange(b, pt, hdr.Variation, start, stop);

                if (!TryForEachPointRun(hdr, Build))
                {
                    // A count with no index prefix says how many points but not
                    // which. It has always been answered with every point, and
                    // still is.
                    Build(0, 0xFFFF);
                }
            });
        }

        var hasEvents = false;
        if (selected.Count > 0)
        {
            var unsent = _writer.BuildEvents(b, selected, _appl.Now);
            a.Events.Discard(unsent);
            hasEvents = unsent.Count < selected.Count;
        }

        foreach (var build in later)
        {
            build();
        }

        SendFragments(a, r, frag.Header, b.Done(), hasEvents);
    }

    /// <summary>
    /// Sets the indication a read of static points earns when it names points
    /// the device does not have.
    /// </summary>
    /// <remarks>
    /// OBJECT_UNKNOWN when it has none of the type at all, PARAMETER_ERROR when
    /// the range or the listed indexes reach past the last one. The points that
    /// do exist are reported regardless; the indication is what tells the
    /// master the rest were not left out by accident.
    /// </remarks>
    private void CheckStaticRead(Association a, Received r, AppHeader header, PointType pt, ObjectHeader h)
    {
        if (_db.Count(pt) == 0)
        {
            a.Iin = a.Iin.Set(Iin.ObjectUnknown);
            ReportUnknown(a, r, header, h, SecurityEventKind.AccessUnknownObject);
            return;
        }

        if (NamesMissing(pt, h))
        {
            a.Iin = a.Iin.Set(Iin.ParameterError);
            ReportUnknown(a, r, header, h, SecurityEventKind.AccessUnknownPoint);
        }
    }

    /// <summary>
    /// <see cref="CheckStaticRead"/> for a request that acts on points: all
    /// objects names whatever there is, which may be nothing.
    /// </summary>
    private void CheckNamedPoints(Association a, Received r, AppHeader header, PointType pt, ObjectHeader h)
    {
        if (h.Range.Spec != RangeSpec.AllObjects)
        {
            CheckStaticRead(a, r, header, pt, h);
        }
    }

    /// <summary>
    /// Reports whether a request header names a point the database does not
    /// have. All objects names only the points there are, and a count without
    /// an index prefix names none in particular.
    /// </summary>
    private bool NamesMissing(PointType pt, ObjectHeader h)
    {
        var spec = h.Range.Spec;
        if (spec.IsStartStop())
        {
            if (h.Range.Start > h.Range.Stop || h.Range.Stop >= (uint)_db.Extent(pt))
            {
                return true;
            }

            // The range has a gap unless its points make one run covering it.
            var missing = true;
            _db.EachRun(pt, (ushort)h.Range.Start, (ushort)h.Range.Stop, (start, stop) =>
                missing &= start != h.Range.Start || stop != h.Range.Stop);
            return missing;
        }

        if (spec.IsCount() && h.Qualifier.IndexPrefix.IsIndex())
        {
            var width = h.Qualifier.IndexPrefix.Octets();
            var data = h.Data.Span;
            for (var off = 0; off + width <= data.Length; off += width)
            {
                var index = ReadPrefix(data[off..], width);
                if (index > 0xFFFF || !_db.Has(pt, (ushort)index))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Returns the octets of the first time object in a write, skipping the
    /// object's index prefix when the qualifier carries one.
    /// </summary>
    /// <remarks>
    /// <see cref="ObjectHeader.Data"/> includes per-object index prefixes, and
    /// both qualifiers 0x17 and 0x28 are legal for a write: reading Data from
    /// its first octet would take the index for the top of the timestamp and
    /// set a garbage clock.
    /// </remarks>
    private static bool TryTimeWriteData(ObjectHeader h, out ReadOnlySpan<byte> stamp)
    {
        var skip = h.Qualifier.IndexPrefix.Octets();
        if (h.Data.Length < skip + CommandObjects.Time48Size)
        {
            stamp = default;
            return false;
        }

        stamp = h.Data.Span.Slice(skip, CommandObjects.Time48Size);
        return true;
    }

    /// <summary>
    /// Reports whether a variation of an event group exists. An octet string
    /// event's variation is its length, so it has no table row and only the
    /// "any" variation is a request that means anything.
    /// </summary>
    private static bool EventVariationKnown(PointType pt, byte variation)
    {
        if (pt == PointType.Dataset)
        {
            return variation == 1;
        }

        if (pt is PointType.OctetString or PointType.VirtualTerminal)
        {
            return false;
        }

        if (pt is PointType.BinaryCommandEvent or PointType.AnalogCommandEvent)
        {
            return CommandEventCodec.TrySize(ResponseWriter.EventGroup(pt), variation, out _);
        }

        return ObjectRegistry.TryLookup(GroupVar.GV(ResponseWriter.EventGroup(pt), variation), out _);
    }

    /// <summary>
    /// Says how many events an event read asks for: the count when the range is
    /// one, every event when it is "all objects". Any other range — a
    /// start-stop, or an index prefix — means nothing for events, which have no
    /// stable index to range over, and is not a limit at all.
    /// </summary>
    private static bool TryEventReadLimit(ObjectHeader h, out int limit)
    {
        limit = 0;
        if (h.Qualifier.IndexPrefix != IndexPrefix.None)
        {
            return false;
        }

        switch (h.Range.Spec)
        {
            case RangeSpec.AllObjects:
                limit = int.MaxValue;
                return true;
            case RangeSpec.Count8 or RangeSpec.Count16 or RangeSpec.Count32:
                limit = (int)Math.Min(h.Range.Count, int.MaxValue);
                return true;
            default:
                return false;
        }
    }

    /// <summary>Handles the write function code.</summary>
    private void OnWrite(Association a, Received r, Fragment frag)
    {
        // A group 70 write carries a block of a file being written, which
        // shares nothing with the point writes below.
        if (TryFileObject(frag, out var fileHeader))
        {
            OnFileWrite(a, r, frag, fileHeader);
            return;
        }

        foreach (var h in frag.Objects)
        {
            if (h.Group is >= 85 and <= 87)
            {
                WriteDatasets(a, h);
                continue;
            }

            if (h.Group == 0)
            {
                WriteAttribute(a, h);
                continue;
            }

            if (h.Group == 50 && h.Variation == 4)
            {
                WriteTimeIntervals(a, h);
                continue;
            }

            if (h.Group == 112)
            {
                WriteTerminals(a, h);
                continue;
            }

            if (h.Group == 80 && h.Variation == 1)
            {
                WriteIndications(a, h);
                continue;
            }

            if (h.Group == 50 && h.Variation == 3)
            {
                // The second half of the LAN time-synchronisation procedure.
                //
                // The master sent RECORD_CURRENT_TIME, we noted when it
                // arrived, and it is now telling us what its own clock read at
                // that moment. The correction is that value plus however long
                // we have taken since — which is what makes this procedure
                // better than a plain clock write: the transit delay is
                // measured rather than assumed.
                if (!_appl.SupportsWriteTime())
                {
                    a.Iin = a.Iin.Set(Iin.NoFuncCodeSupport);
                    continue;
                }

                if (a.RecordedTime is not { } reference)
                {
                    // No RECORD_CURRENT_TIME preceded this, so there is no
                    // reference to correct against.
                    a.Iin = a.Iin.Set(Iin.ParameterError);
                    continue;
                }

                if (!TryTimeWriteData(h, out var recordedStamp))
                {
                    a.Iin = a.Iin.Set(Iin.ParameterError);
                    continue;
                }

                var recorded = CommandObjects.ParseTime48(recordedStamp);
                var elapsed = _appl.Now() - reference;
                ReportClockStep(a, r, frag.Header, recorded.Time + elapsed);
                if (_appl.WriteAbsoluteTime(recorded.Time + elapsed))
                {
                    ClockSet(a);
                    a.RecordedTime = null;
                    a.Log.Log(
                        Dnp3LogLevel.Debug,
                        "clock set by the recorded-time procedure",
                        ("recorded_at", recorded.Time), ("elapsed", elapsed));
                }
                else
                {
                    a.Iin = a.Iin.Set(Iin.ParameterError);
                }

                continue;
            }

            if (h.Group == 50 && h.Variation == 1)
            {
                if (!_appl.SupportsWriteTime())
                {
                    a.Iin = a.Iin.Set(Iin.NoFuncCodeSupport);
                    continue;
                }

                if (!TryTimeWriteData(h, out var stamp))
                {
                    a.Iin = a.Iin.Set(Iin.ParameterError);
                    continue;
                }

                var ts = CommandObjects.ParseTime48(stamp);
                ReportClockStep(a, r, frag.Header, ts.Time);
                if (_appl.WriteAbsoluteTime(ts.Time))
                {
                    ClockSet(a);
                    a.Log.Log(Dnp3LogLevel.Debug, "clock set by master", ("time", ts.Time));
                }
                else
                {
                    a.Iin = a.Iin.Set(Iin.ParameterError);
                }

                continue;
            }

            if (h.Group == 34)
            {
                WriteDeadbands(a, h);
                continue;
            }

            a.Iin = a.Iin.Set(Iin.ObjectUnknown);
        }

        if (r.Broadcast)
        {
            return;
        }

        Respond(a, r, frag.Header, []);
    }

    /// <summary>The index of DEVICE_RESTART in group 80.</summary>
    private const uint RestartIndication = 7;

    /// <summary>
    /// Applies a write of internal indications, packed one bit each. The only
    /// write there is to make is a zero to DEVICE_RESTART, the handshake that
    /// ends the restart sequence.
    /// </summary>
    private void WriteIndications(Association a, ObjectHeader h)
    {
        if (!h.Range.Spec.IsStartStop())
        {
            a.Iin = a.Iin.Set(Iin.ParameterError);
            return;
        }

        var data = h.Data.Span;
        var count = (uint)Math.Min(h.Range.Count, data.Length * 8L);
        for (uint i = 0; i < count; i++)
        {
            if (h.Range.Start + i != RestartIndication || ((data[(int)(i / 8)] >> (int)(i % 8)) & 1) != 0)
            {
                a.Iin = a.Iin.Set(Iin.ParameterError);
                continue;
            }

            // For this master. Another that has not re-baselined keeps its own
            // indication until it does the same.
            a.Iin = a.Iin.Clear(Iin.DeviceRestart);
            _deviceRestart = false;
            a.Log.Log(Dnp3LogLevel.Debug, "device restart indication cleared by master");
        }
    }

    /// <summary>Applies a group 34 analog deadband write.</summary>
    /// <remarks>
    /// A deadband is how a master tells an outstation how much a point must
    /// move before it is worth an event, which is the only lever it has over a
    /// chattering analog short of dropping the point from its class. It is a
    /// property of the point rather than of the conversation, so a deadband one
    /// master writes applies to what every master is told.
    /// </remarks>
    private void WriteDeadbands(Association a, ObjectHeader h)
    {
        if (!ObjectRegistry.TryLookup(GroupVar.GV(h.Group, h.Variation), out var d))
        {
            a.Iin = a.Iin.Set(Iin.ObjectUnknown);
            return;
        }

        if (!d.TrySizeOctets(out var size) || size == 0)
        {
            a.Iin = a.Iin.Set(Iin.ObjectUnknown);
            return;
        }

        var prefixLen = 0;
        var p = h.Qualifier.IndexPrefix;
        if (p.IsIndex())
        {
            prefixLen = p.Octets();
        }

        var data = h.Data.Span;
        var off = 0;
        for (uint i = 0; i < h.Count; i++)
        {
            if (off + prefixLen + size > data.Length)
            {
                a.Iin = a.Iin.Set(Iin.ParameterError);
                return;
            }

            var wide = (ulong)h.Range.IndexOf(i);
            if (prefixLen > 0)
            {
                wide = ReadPrefix(data[off..], prefixLen);
                off += prefixLen;
            }

            var value = DecodeDeadband(h.Variation, data.Slice(off, size));
            off += size;

            // A four-octet index can name a point no database has. Narrowing it
            // would wrap it onto one that does — index 65541 setting point 5's
            // deadband — so it is refused, as a command's would be.
            if (wide > 0xFFFF)
            {
                a.Iin = a.Iin.Set(Iin.ParameterError);
                continue;
            }

            // Nothing exceeds a deadband that is not a number or is infinite,
            // so either would silence the point, and a negative one means
            // nothing.
            if (!double.IsFinite(value) || value < 0)
            {
                a.Iin = a.Iin.Set(Iin.ParameterError);
                continue;
            }

            var index = (ushort)wide;

            if (!_db.TryGetAnalog(index, out _, out var cfg))
            {
                a.Iin = a.Iin.Set(Iin.ParameterError);
                continue;
            }

            cfg.Deadband = value;
            _db.Configure(PointType.Analog, index, cfg);
            a.Log.Log(Dnp3LogLevel.Debug, "deadband written", ("index", index), ("value", value));
        }
    }

    /// <summary>
    /// Answers a READ of group 34 with the analog deadbands, so a master can
    /// read back what it wrote. Variation zero is answered with variation 3,
    /// the floating-point form, which carries a fractional deadband without
    /// loss.
    /// </summary>
    private void ReadDeadbands(Association a, Received r, AppHeader header, ResponseBuilder b, ObjectHeader h)
    {
        var variation = h.Variation == 0 ? (byte)3 : h.Variation;
        if (variation > 3)
        {
            a.Iin = a.Iin.Set(Iin.ObjectUnknown);
            return;
        }

        var width = variation == 1 ? 2 : 4;

        void Points(ushort start, ushort stop)
        {
            // A header per fragment's worth of points: one header cannot be
            // split across fragments, and a few hundred deadbands outgrow one.
            for (var i = (int)start; i <= stop;)
            {
                const int RangeSize = 4; // a 16-bit start and stop
                var fit = (b.Room - ObjectHeader.ObjectHeaderSize - RangeSize) / width;
                if (fit < 1 && !b.IsEmpty)
                {
                    b.Flush();
                    continue;
                }

                var first = i;
                var last = Math.Min(i + Math.Max(fit, 1) - 1, stop);
                var data = new List<byte>((last - first + 1) * width);
                for (; i <= last; i++)
                {
                    _db.TryGetAnalog((ushort)i, out _, out var cfg);
                    AppendDeadband(data, variation, cfg.Deadband);
                }

                b.Add(ResponseWriter.RangeObjectHeader(
                    GroupVar.GV(34, variation), (ushort)first, (ushort)last, [.. data]));
            }
        }

        if (!TryForEachPointRun(h, (start, stop) => _db.EachRun(PointType.Analog, start, stop, Points)))
        {
            a.Iin = a.Iin.Set(Iin.ParameterError);
            return;
        }

        // The points that exist are reported; naming ones that do not is flagged.
        CheckStaticRead(a, r, header, PointType.Analog, h);
    }

    /// <summary>
    /// Encodes one group 34 value, saturating at the range of the integer
    /// variations.
    /// </summary>
    private static void AppendDeadband(List<byte> dst, byte variation, double v)
    {
        Span<byte> buf = stackalloc byte[4];
        switch (variation)
        {
            case 1:
                BinaryPrimitives.WriteUInt16LittleEndian(
                    buf, (ushort)Math.Round(Math.Clamp(v, 0, ushort.MaxValue), MidpointRounding.AwayFromZero));
                dst.AddRange(buf[..2]);
                break;
            case 2:
                BinaryPrimitives.WriteUInt32LittleEndian(
                    buf, (uint)Math.Round(Math.Clamp(v, 0, uint.MaxValue), MidpointRounding.AwayFromZero));
                dst.AddRange(buf);
                break;
            default:
                BinaryPrimitives.WriteSingleLittleEndian(buf, (float)v);
                dst.AddRange(buf);
                break;
        }
    }

    /// <summary>Reads one group 34 value.</summary>
    private static double DecodeDeadband(byte variation, ReadOnlySpan<byte> buf) => variation switch
    {
        1 => BinaryPrimitives.ReadUInt16LittleEndian(buf),
        2 => BinaryPrimitives.ReadUInt32LittleEndian(buf),
        3 => BinaryPrimitives.ReadSingleLittleEndian(buf),
        _ => 0,
    };

    /// <summary>
    /// Answers with the fine time delay, which a master uses to estimate the
    /// round trip before setting the clock.
    /// </summary>
    private void OnDelayMeasure(Association a, Received r, Fragment frag)
    {
        var body = new List<byte>();
        ObjectHeaderCodec.AppendObjectHeader(body, new ObjectHeader
        {
            Group = 52,
            Variation = 2,
            Qualifier = Qualifier.Make(IndexPrefix.None, RangeSpec.Count8),
            Range = new ObjectRange { Spec = RangeSpec.Count8, Count = 1 },
            Data = new byte[] { 0, 0 }, // no processing delay to declare
        });

        Respond(a, r, frag.Header, [.. body]);
    }

    /// <summary>Notes when the request arrived.</summary>
    /// <remarks>
    /// <para>
    /// This is the first half of the standard's LAN time-synchronisation
    /// procedure: the master sends it, the outstation records the arrival time,
    /// and the master then reads that time back as group 50 variation 3 to work
    /// out how long the message took to get there. An outstation that refuses
    /// it leaves that master unable to set the clock at all. The recorded time
    /// belongs to the master that asked for it, so two masters running the
    /// procedure at once do not overwrite each other's reference.
    /// </para>
    /// <para>
    /// The standard says to record the time the <em>first octet</em> arrived.
    /// This records the time the fragment was dispatched, which is later by the
    /// time it took to receive and reassemble the frame — negligible over
    /// Ethernet, and on a slow serial link the delay-measure procedure is the
    /// right one to use anyway.
    /// </para>
    /// </remarks>
    private void OnRecordCurrentTime(Association a, Received r, Fragment frag)
    {
        a.RecordedTime = _appl.Now();
        a.Log.Log(Dnp3LogLevel.Debug, "current time recorded", ("time", a.RecordedTime));

        if (r.Broadcast)
        {
            return;
        }

        Respond(a, r, frag.Header, []);
    }

    /// <summary>
    /// Answers a restart request with how long the outstation expects to be
    /// unavailable.
    /// </summary>
    /// <remarks>
    /// A restart is the device restarting, not one conversation ending: every
    /// other attached master is told about it too, because their event history
    /// has gone with everyone else's.
    /// </remarks>
    private void OnRestart(Association a, Received r, Fragment frag)
    {
        if (_appl is IRestartSupport rs)
        {
            var supported = frag.Header.Func == FuncCode.ColdRestart
                ? rs.SupportsColdRestart()
                : rs.SupportsWarmRestart();
            if (!supported)
            {
                a.Iin = a.Iin.Set(Iin.NoFuncCodeSupport);
                if (!r.Broadcast)
                {
                    Respond(a, r, frag.Header, []);
                }

                return;
            }
        }

        TimeSpan d;
        var now = _appl.Now();
        var until = new DateTimeOffset(Interlocked.Read(ref _restartUntilTicks), TimeSpan.Zero);
        if (now < until)
        {
            // A restart already under way. Doing it again would restart what has
            // not finished restarting, so the request is understood but not
            // repeated, and the delay reported is what is left of the first.
            d = until - now;
            a.Stack.Security?.Application(SecurityEventKind.CtrlAlreadyExecuting, r, frag.Header, SecurityAction.Rejected);
            a.Iin = a.Iin.Set(Iin.AlreadyExecuting);
        }
        else
        {
            if (frag.Header.Func == FuncCode.ColdRestart)
            {
                d = _appl.ColdRestart();
                _db.ResetEvents();
            }
            else
            {
                d = _appl.WarmRestart();
            }

            if (d > TimeSpan.Zero)
            {
                Interlocked.Exchange(ref _restartUntilTicks, (_appl.Now() + d).UtcTicks);
            }

            _deviceRestart = true;
            ResetClock();
            a.Iin = a.Iin.Set(Iin.DeviceRestart);
        }

        if (!a.Iin.Has(Iin.AlreadyExecuting))
        {
            foreach (var other in Attached())
            {
                if (!ReferenceEquals(other, a))
                {
                    other.RestartPending = true;
                }
            }
        }

        var ms = (long)d.TotalMilliseconds;
        if (ms > 0xFFFF)
        {
            ms = 0xFFFF;
        }
        else if (ms < 0)
        {
            ms = 0;
        }

        var body = new List<byte>();
        ObjectHeaderCodec.AppendObjectHeader(body, new ObjectHeader
        {
            Group = 52,
            Variation = 2,
            Qualifier = Qualifier.Make(IndexPrefix.None, RangeSpec.Count8),
            Range = new ObjectRange { Spec = RangeSpec.Count8, Count = 1 },
            Data = new[] { (byte)ms, (byte)(ms >> 8) },
        });

        if (r.Broadcast)
        {
            return;
        }

        Respond(a, r, frag.Header, [.. body]);
    }

    /// <summary>
    /// Records the enable or disable, answering truthfully that the request was
    /// understood.
    /// </summary>
    private void OnUnsolicitedControl(Association a, Received r, Fragment frag)
    {
        if (!_cfg.Unsolicited.Enabled)
        {
            // A device configured without unsolicited responses has nothing to
            // enable or disable, and accepting the request would tell the
            // master its events are now on their way.
            a.Iin = a.Iin.Set(Iin.NoFuncCodeSupport);
            if (!r.Broadcast)
            {
                Respond(a, r, frag.Header, []);
            }

            return;
        }

        var enable = frag.Header.Func == FuncCode.EnableUnsolicited;
        foreach (var h in frag.Objects)
        {
            if (h.Group != 60 || h.Variation is < 2 or > 4)
            {
                a.Iin = a.Iin.Set(Iin.ObjectUnknown);
                continue;
            }

            var cls = (Class)((byte)Class.Class1 << (h.Variation - 2));
            if (enable)
            {
                a.UnsolClasses |= cls;
            }
            else
            {
                a.UnsolClasses &= ~cls;
            }
        }

        if (r.Broadcast)
        {
            return;
        }

        Respond(a, r, frag.Header, []);
    }

    /// <summary>Moves point types between event classes.</summary>
    private void OnAssignClass(Association a, Received r, Fragment frag)
    {
        var cls = Class.None;
        var named = false;
        foreach (var h in frag.Objects)
        {
            if (h.Group == 60)
            {
                named = true;
                cls = h.Variation switch
                {
                    // Class 0 means "no events".
                    1 => Class.None,
                    2 or 3 or 4 => (Class)((byte)Class.Class1 << (h.Variation - 2)),
                    _ => cls,
                };
                continue;
            }

            if (!TryPointTypeForGroup(h.Group, out var assigned))
            {
                a.Iin = a.Iin.Set(Iin.ObjectUnknown);
                continue;
            }

            // Points named before any class have none to be assigned to.
            if (!named)
            {
                a.Iin = a.Iin.Set(Iin.ParameterError);
                continue;
            }

            // Only the points the header names change class. Assigning the
            // whole type regardless would move every other point too — a
            // request to put two analogs in class 1 silently reclassifying all
            // of them.
            var assignedClass = cls;
            if (!TryForEachPointRun(
                    h, (start, stop) => _db.AssignClass(assigned, assignedClass, start, stop)))
            {
                // A count with no index prefix does not say which points.
                a.Iin = a.Iin.Set(Iin.ParameterError);
            }
            else if (assigned != PointType.Dataset)
            {
                CheckNamedPoints(a, r, frag.Header, assigned, h);
            }
        }

        if (r.Broadcast)
        {
            return;
        }

        Respond(a, r, frag.Header, []);
    }

    /// <summary>Sends a single-fragment response carrying a body.</summary>
    private void Respond(Association a, Received r, AppHeader req, byte[] body) =>
        SendFragments(a, r, req, [body], false);

    /// <summary>
    /// Starts a response, splitting it across fragments as needed, and sends as
    /// much of it as the link and the master's pacing allow right now.
    /// </summary>
    /// <remarks>
    /// The rest, if any, is queued and driven forward by
    /// <see cref="AdvanceResponse"/> as each fragment's acknowledgement arrives
    /// — see <see cref="Association.PendingBodies"/>.
    /// <para>
    /// Every fragment but the last carries FIN clear. A fragment carrying
    /// events sets CON, because only a confirmation lets the outstation drop
    /// them.
    /// </para>
    /// </remarks>
    private void SendFragments(
        Association a,
        Received r,
        AppHeader req,
        List<byte[]> bodies,
        bool hasEvents)
    {
        if (r.Broadcast)
        {
            return;
        }

        if (a.Iin.Has(Iin.ParameterError))
        {
            a.Stack.Security?.Application(SecurityEventKind.ProtoParameterError, r, req,
                SecurityAction.Rejected, detail: "The response carries PARAMETER_ERROR");
        }

        a.PendingBodies = bodies;
        a.PendingIndex = 0;
        a.PendingDest = r.Source;
        a.PendingSeq = req.Control.Seq;
        a.PendingHasEvents = hasEvents;

        // Kept so a retransmission of the request that produced it is answered
        // with this same response rather than by running the request again.
        a.LastRespBodies = bodies;
        a.LastRespEvents = hasEvents;
        a.LastRespErrors = a.Iin & Iin.RequestErrorMask;

        AdvanceResponse(a);
    }

    /// <summary>
    /// Sends the next queued fragment of a response in progress, if nothing is
    /// holding it back, and finishes the response once every fragment has been
    /// both sent and, where required, confirmed.
    /// </summary>
    /// <remarks>
    /// Two independent things can hold the next fragment back, and only one is
    /// ever outstanding for long: the link layer, when link confirms are in use
    /// and the peer has not yet acknowledged the last frame
    /// (<see cref="ProtocolStack.Busy"/>), and the application layer, when the
    /// fragment just sent asked for a confirmation of its own
    /// (<see cref="Association.AwaitingConfirm"/>). Both gate on state the rest
    /// of the session already maintains — the stack for the first,
    /// <see cref="OnConfirm"/> and <see cref="CheckConfirmTimeout"/> for the
    /// second — so this only needs to check them.
    /// </remarks>
    private void AdvanceResponse(Association a)
    {
        if (a.PendingBodies is not { Count: > 0 } bodies)
        {
            return;
        }

        if (a.AwaitingConfirm || a.Stack.Busy)
        {
            return;
        }

        if (a.PendingIndex >= bodies.Count)
        {
            FinishResponse(a);
            return;
        }

        var i = a.PendingIndex;
        var last = i == bodies.Count - 1;

        // Intermediate fragments must be confirmed or the master cannot pace
        // the series; the final one only needs it when it carries events, or
        // when a broadcast to the mandatory-confirm address is owed one.
        var needConfirm = !last || a.PendingHasEvents || a.BroadcastConfirmOwed;
        if (last && a.BroadcastConfirmOwed)
        {
            a.BroadcastConfirmSought = true;
        }

        var ctrl = new AppControl(
            Fir: i == 0,
            Fin: last,
            Con: needConfirm,
            Uns: false,
            // The first fragment answers the request under its sequence number
            // and each later one increments it, so a confirm names exactly the
            // fragment it acknowledges.
            Seq: (byte)((a.PendingSeq + i) % AppConstants.SeqModulus));

        var frag = new List<byte>(AppConstants.ResponseHeaderSize + bodies[i].Length);
        HeaderCodec.AppendHeader(frag, new AppHeader(ctrl, FuncCode.Response, CurrentIin(a)));
        frag.AddRange(bodies[i]);

        a.Stack.SendTo(a.Sink, a.PendingDest, [.. frag]);

        lock (_gate)
        {
            _stats.FragmentsSent++;
        }

        if (a.Stack.Pending)
        {
            a.LinkDeadline = _appl.Now() + _cfg.LinkTimeout;
        }

        a.PendingIndex++;

        if (needConfirm)
        {
            a.AwaitingConfirm = true;
            a.ConfirmSeq = ctrl.Seq;
            a.ConfirmDeadline = _appl.Now() + _cfg.ConfirmTimeout;
            return;
        }

        FinishResponse(a);
    }

    /// <summary>
    /// Gives up on a solicited response still in progress, because a new
    /// request has arrived: fragments not yet sent are dropped, and the wait
    /// for a confirmation ends.
    /// </summary>
    /// <remarks>
    /// It has to run before the new request is acted on. The events the old
    /// response carried go back to the queue here, and a read that selected its
    /// own first would have them handed back too: put in its response, but never
    /// confirmed away, so the master is sent them again on the next poll — and
    /// an EVENT_BUFFER_OVERFLOW it reported is never cleared. Left waiting
    /// instead, the new response would queue behind a confirmation the master is
    /// never going to send, and the confirm timeout would then discard both.
    /// </remarks>
    private static void AbandonResponse(Association a)
    {
        if (a.PendingBodies is not { Count: > 0 } bodies)
        {
            return;
        }

        a.Log.Log(
            Dnp3LogLevel.Debug,
            "a new request abandons the response in progress",
            ("fragment", a.PendingIndex), ("of", bodies.Count), ("awaiting_confirm", a.AwaitingConfirm));

        if (a.PendingHasEvents)
        {
            a.Events.Unselect();
        }

        a.AwaitingConfirm = false;
        a.BroadcastConfirmSought = false;
        a.PendingBodies = null;
        a.PendingIndex = 0;
    }

    /// <summary>
    /// Closes out a response once every fragment has gone out and none is still
    /// awaiting confirmation.
    /// </summary>
    /// <remarks>
    /// Only now is it safe to drop the events it carried, however many trailing
    /// fragments they ended up spread across, since only now do we know the
    /// master has everything.
    /// </remarks>
    private void FinishResponse(Association a)
    {
        var hasEvents = a.PendingHasEvents;
        a.PendingBodies = null;
        a.PendingIndex = 0;

        if (hasEvents)
        {
            var n = a.Events.Confirm();
            a.Log.Log(Dnp3LogLevel.Debug, "events confirmed", ("count", n));
        }

        lock (_gate)
        {
            _stats.ResponsesSent++;
        }

        // The broadcast indication reports only the request that arrived by
        // broadcast, so it is cleared once reported. So are the request-error
        // indications (NO_FUNC_CODE_SUPPORT, OBJECT_UNKNOWN, PARAMETER_ERROR and
        // ALREADY_EXECUTING): they describe the request this response answers
        // (or, for one that could not be answered, the first response after
        // it). Left latched, one bad request would make every later response
        // report an error the master never caused.
        a.Iin = a.Iin.Clear(Iin.RequestErrorMask);

        // A response that asked for confirmation on behalf of a mandatory-
        // confirm broadcast only finishes once the master has confirmed it,
        // which discharges the obligation. Until then the indication stays.
        if (a.BroadcastConfirmSought)
        {
            a.BroadcastConfirmOwed = false;
            a.BroadcastConfirmSought = false;
        }

        if (!a.BroadcastConfirmOwed)
        {
            a.Iin = a.Iin.Clear(Iin.Broadcast);
        }
    }

    /// <summary>
    /// Reports whether this is the request the association last acted on, sent
    /// again because the master did not see the response.
    /// </summary>
    /// <remarks>
    /// The whole fragment is compared, not just the sequence number: a master
    /// that reuses a sequence number for genuinely new work must have its new
    /// request executed, and only the octets can tell the two apart.
    /// </remarks>
    private static bool IsRepeatRequest(Association a, Received r, Fragment frag) =>
        a.LastReqValid &&
        r.Source == a.LastReqSource &&
        frag.Header.Control.Seq == a.LastReqSeq &&
        a.LastReqFrag is { } previous &&
        r.Fragment.Span.SequenceEqual(previous);

    /// <summary>Records a request as the one to compare repeats against.</summary>
    private static void RememberRequest(Association a, Received r, Fragment frag)
    {
        a.LastReqValid = true;
        a.LastReqSource = r.Source;
        a.LastReqSeq = frag.Header.Control.Seq;

        // Copied rather than aliased: the fragment points into the stack's
        // reassembly buffer, which the next segment overwrites.
        a.LastReqFrag = r.Fragment.ToArray();

        // Whatever the previous request produced is no answer to this one; it
        // is replaced when this request produces its own response. Kept, a
        // repeat of a request that is never answered (one sent with a
        // no-response function code) would be answered with the previous
        // request's response.
        a.LastRespBodies = null;
        a.LastRespEvents = false;
        a.LastRespErrors = Iin.None;
    }

    /// <summary>Re-sends the response a repeated request already produced.</summary>
    private void ReplayResponse(Association a, Received r, AppHeader req)
    {
        if (r.Broadcast || a.LastRespBodies is not { Count: > 0 } bodies)
        {
            // A broadcast is executed but never answered, and a request that
            // produced no response has nothing to repeat.
            return;
        }

        // This supersedes any part of that same response still in flight with
        // an identical send from its first fragment. The events it carries stay
        // selected rather than going back to the queue, because they are the
        // very events this replay is about to carry again.
        a.AwaitingConfirm = false;
        a.PendingBodies = null;
        a.PendingIndex = 0;

        // The request error indications the original response carried were
        // cleared once it was sent, and the repeat is owed the same answer:
        // without them, a master whose refused request's response was lost
        // would read the replay as that request succeeding.
        a.Iin = a.Iin.Set(a.LastRespErrors);

        SendFragments(a, r, req, bodies, a.LastRespEvents);
    }

    /// <summary>
    /// Assembles the indications to report to one master, folding in the event
    /// state that changes between responses.
    /// </summary>
    private Iin CurrentIin(Association a)
    {
        var iin = a.Iin | new Iin((ushort)Volatile.Read(ref _indications));

        var classes = a.Events.Classes();
        if ((classes & Class.Class1) != 0)
        {
            iin = iin.Set(Iin.Class1Events);
        }

        if ((classes & Class.Class2) != 0)
        {
            iin = iin.Set(Iin.Class2Events);
        }

        if ((classes & Class.Class3) != 0)
        {
            iin = iin.Set(Iin.Class3Events);
        }

        var overflow = a.Events.Overflowed;
        if (overflow)
        {
            iin = iin.Set(Iin.EventBufferOverflow);
            if (!a.ReportedEventOverflow)
            {
                a.Stack.Security?.Emit(new(SecurityEventKind.DoSEventOverflow));
            }
        }

        a.ReportedEventOverflow = overflow;

        if (ClockDue())
        {
            iin = iin.Set(Iin.NeedTime);
        }

        return iin;
    }

    /// <summary>
    /// Puts the clock back to how the device starts: waiting for a master to set
    /// it, or trusted already when the device keeps its own time.
    /// </summary>
    private void ResetClock()
    {
        Interlocked.Exchange(ref _syncedAt, System.Diagnostics.Stopwatch.GetTimestamp());
        _synchronized = _cfg.Clock.Synchronized;
    }

    /// <summary>Records that a master has just set the clock.</summary>
    private void ClockSet(Association a)
    {
        Interlocked.Exchange(ref _syncedAt, System.Diagnostics.Stopwatch.GetTimestamp());
        _synchronized = true;
        a.Iin = a.Iin.Clear(Iin.NeedTime);
    }

    /// <summary>
    /// Reports whether the clock needs setting again, and expires the
    /// synchronisation once the holdover after that has passed too.
    /// </summary>
    private bool ClockDue()
    {
        if (!_synchronized)
        {
            return true;
        }

        var interval = _cfg.Clock.SyncInterval;
        if (interval <= TimeSpan.Zero)
        {
            return false;
        }

        var since = System.Diagnostics.Stopwatch.GetElapsedTime(Interlocked.Read(ref _syncedAt));
        var holdover = _cfg.Clock.Holdover > TimeSpan.Zero ? _cfg.Clock.Holdover : TimeSpan.Zero;
        if (since >= interval + holdover && _synchronized)
        {
            _synchronized = false;
            _log.Log(Dnp3LogLevel.Debug, "the clock has not been set again; timestamps are now unsynchronized");
        }

        return since >= interval;
    }

    /// <summary>
    /// Calls <paramref name="fn"/> for each run of consecutive point indexes a
    /// request header names.
    /// </summary>
    /// <returns>
    /// Whether the header names points in a form the outstation understands:
    /// all objects (every point), a start-stop range (that range), or a count
    /// with an index prefix (the listed indexes, consecutive ones merged into
    /// one run). A count with no index prefix says how many points but not
    /// which, and is left to the caller.
    /// </returns>
    /// <remarks>
    /// Indexes above the 16-bit point space name no point: a range starting
    /// there is empty, one ending there stops at the top, and a listed one is
    /// skipped. Narrowing them instead would wrap each onto a point that does
    /// exist.
    /// </remarks>
    private static bool TryForEachPointRun(ObjectHeader h, Action<ushort, ushort> fn)
    {
        var spec = h.Range.Spec;

        if (spec == RangeSpec.AllObjects)
        {
            fn(0, 0xFFFF);
            return true;
        }

        if (spec.IsStartStop())
        {
            if (h.Range.Start <= 0xFFFF)
            {
                fn((ushort)h.Range.Start, (ushort)Math.Min(h.Range.Stop, 0xFFFF));
            }

            return true;
        }

        if (spec.IsCount() && h.Qualifier.IndexPrefix.IsIndex())
        {
            var width = h.Qualifier.IndexPrefix.Octets();
            var data = h.Data.Span;
            uint first = 0;
            uint last = 0;
            var open = false;

            for (var off = 0; off + width <= data.Length; off += width)
            {
                var idx = ReadPrefix(data[off..], width);
                if (idx > 0xFFFF)
                {
                    continue;
                }

                if (open && idx == last + 1)
                {
                    last = idx;
                    continue;
                }

                if (open)
                {
                    fn((ushort)first, (ushort)last);
                }

                first = idx;
                last = idx;
                open = true;
            }

            if (open)
            {
                fn((ushort)first, (ushort)last);
            }

            return true;
        }

        return false;
    }

    /// <summary>
    /// Copies the counters a freeze request names into their frozen
    /// counterparts.
    /// </summary>
    /// <remarks>
    /// A request with no objects freezes every counter. One naming counters by
    /// a group 20 header freezes only those: freezing the lot regardless
    /// overwrites frozen values the master never asked to change.
    /// </remarks>
    private void OnFreeze(Association a, Received r, Fragment frag, bool clear)
    {
        // Every counter frozen by one request shares the one moment of the
        // freeze, taken from the application's clock and only as trustworthy as
        // that clock: synchronized once the master has set it, unsynchronized
        // until.
        var now = _appl.Now();
        var at = _synchronized ? Timestamp.Now(now) : Timestamp.Unsynchronized(now);

        void Freeze(ushort start, ushort stop) => _db.FreezeCounters(start, stop, at, clear);
        void FreezeAnalog(ushort start, ushort stop) => _db.FreezeAnalogs(start, stop, at, clear);

        if (frag.Objects.Count == 0)
        {
            Freeze(0, 0xFFFF);
            FreezeAnalog(0, 0xFFFF);
            return;
        }

        foreach (var h in frag.Objects)
        {
            if (h.Group == 30)
            {
                if (!TryForEachPointRun(h, FreezeAnalog))
                {
                    a.Iin = a.Iin.Set(Iin.ParameterError);
                }
                else
                {
                    CheckNamedPoints(a, r, frag.Header, PointType.Analog, h);
                }

                continue;
            }

            if (h.Group != 20)
            {
                a.Iin = a.Iin.Set(Iin.ObjectUnknown);
                continue;
            }

            if (!TryForEachPointRun(h, Freeze))
            {
                a.Iin = a.Iin.Set(Iin.ParameterError);
            }
            else
            {
                CheckNamedPoints(a, r, frag.Header, PointType.Counter, h);
            }
        }
    }

    /// <summary>Maps a static object group to its measurement type.</summary>
    private static bool TryPointTypeForGroup(byte group, out PointType pt)
    {
        switch (group)
        {
            case 1 or 2: pt = PointType.Binary; return true;
            case 3 or 4: pt = PointType.DoubleBitBinary; return true;
            case 10 or 11: pt = PointType.BinaryOutputStatus; return true;
            case 20 or 22: pt = PointType.Counter; return true;
            case 21 or 23: pt = PointType.FrozenCounter; return true;
            case 30 or 32: pt = PointType.Analog; return true;
            case 31 or 33: pt = PointType.FrozenAnalog; return true;
            case 87 or 88: pt = PointType.Dataset; return true;
            case 112 or 113: pt = PointType.VirtualTerminal; return true;
            case 40 or 42: pt = PointType.AnalogOutputStatus; return true;
            case 110 or 111: pt = PointType.OctetString; return true;
            default: pt = PointType.Unknown; return false;
        }
    }
}
