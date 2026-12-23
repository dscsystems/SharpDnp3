// SharpDnp3 — a DNP3 (IEEE 1815-2012) implementation in C#.
// Copyright (C) 2026 Ricardo Olsen / DSC Systems
// Licensed under the GNU General Public License v3.0 or later.

using System.Threading.Channels;
using System.Net.Sockets;
using SharpDnp3.App;
using SharpDnp3.Security;
using SharpDnp3.Channels;
using SharpDnp3.Objects;
using SharpDnp3.Stack;

namespace SharpDnp3.Master;

/// <summary>Parameterises a master session.</summary>
public sealed class MasterConfig
{
    /// <summary>This master's link address.</summary>
    public ushort LocalAddr { get; set; }

    /// <summary>The outstation's link address.</summary>
    public ushort RemoteAddr { get; set; }

    /// <summary>How long to wait for an outstation to answer.</summary>
    public TimeSpan ResponseTimeout { get; set; }

    /// <summary>How long to wait before retrying a failed task.</summary>
    public TimeSpan TaskRetryPeriod { get; set; }

    /// <summary>
    /// Runs a class 0+1+2+3 poll when the session starts and whenever the
    /// outstation reports a restart.
    /// </summary>
    public bool IntegrityOnStartup { get; set; }

    /// <summary>
    /// Sends a disable-unsolicited request before the integrity poll, which is
    /// the standard's startup sequence.
    /// </summary>
    public bool DisableUnsolOnStartup { get; set; }

    /// <summary>
    /// The set of classes to enable for unsolicited reporting after the
    /// integrity poll. <see cref="Class.None"/> enables none.
    /// </summary>
    public Class UnsolClassMask { get; set; }

    /// <summary>Caps request fragments.</summary>
    public int MaxTxFragment { get; set; }

    /// <summary>Caps response fragments.</summary>
    public int MaxRxFragment { get; set; }

    /// <summary>
    /// The largest file block this master will ask for. Zero derives one from
    /// the fragment caps.
    /// </summary>
    /// <remarks>
    /// Both caps bound it, because one block size covers both directions: a
    /// read block arrives in a response and a write block goes out in a
    /// request, and a master that sized only for what it can receive would
    /// negotiate a block it could not then send.
    /// </remarks>
    public ushort FileBlockSize { get; set; }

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

    /// <summary>
    /// Probes an idle link this often with a link status request. Zero disables
    /// it.
    /// </summary>
    /// <remarks>
    /// An idle TCP connection is indistinguishable from a peer that has gone
    /// away: both are silent. Without a probe, a master notices only when its
    /// next poll times out, which on a slow schedule can be minutes.
    /// </remarks>
    public TimeSpan KeepAlive { get; set; }

    /// <summary>
    /// Enables AUTHENTICATE_FILE before each file open or delete. DNP3 file
    /// authentication sends the password on the wire; protect the channel when
    /// credentials require confidentiality.
    /// </summary>
    public FileCredentials? FileCredentials { get; set; }

    /// <summary>
    /// Enables the symmetric Secure Authentication master exchange. The update
    /// key must match the outstation's locally provisioned user key.
    /// </summary>
    public SecureAuthenticationConfig? SecureAuthentication { get; set; }

    /// <summary>Receives protocol and session events.</summary>
    public IDnp3Logger? Log { get; set; }

    /// <summary>
    /// Supplies the clock, so tests can drive a session without waiting.
    /// </summary>
    public TimeProvider? TimeProvider { get; set; }

    /// <summary>Maximum time allowed to write to the connection. Zero disables the bound.</summary>
    public TimeSpan WriteTimeout { get; set; }

    /// <summary>Optional security event reporting and traffic policy.</summary>
    public SecurityPolicy? Security { get; set; }

    internal void ApplyDefaults()
    {
        if (ResponseTimeout <= TimeSpan.Zero)
        {
            ResponseTimeout = TimeSpan.FromSeconds(5);
        }

        if (TaskRetryPeriod <= TimeSpan.Zero)
        {
            TaskRetryPeriod = TimeSpan.FromSeconds(5);
        }

        if (MaxTxFragment <= 0)
        {
            MaxTxFragment = AppConstants.DefaultMaxFragment;
        }

        if (MaxRxFragment <= 0)
        {
            MaxRxFragment = AppConstants.DefaultMaxFragment;
        }

        if (LinkTimeout <= TimeSpan.Zero)
        {
            LinkTimeout = TimeSpan.FromSeconds(1);
        }

        Log ??= NullDnp3Logger.Instance;
        TimeProvider ??= TimeProvider.System;
    }
}

/// <summary>Counts what a session has done.</summary>
public record struct MasterStats
{
    /// <summary>Requests put on the wire.</summary>
    public ulong TasksRun;

    /// <summary>Requests that completed successfully.</summary>
    public ulong TasksSucceeded;

    /// <summary>Requests that failed.</summary>
    public ulong TasksFailed;

    /// <summary>Requests the outstation never answered.</summary>
    public ulong ResponseTimeouts;

    /// <summary>Application fragments received.</summary>
    public ulong FragmentsRx;

    /// <summary>Unsolicited responses received.</summary>
    public ulong Unsolicited;

    /// <summary>
    /// Response fragments dropped for not continuing the series in flight.
    /// </summary>
    public ulong FragmentsDiscarded;

    /// <summary>Connections established.</summary>
    public ulong Connections;

    /// <summary>Times the outstation reported a restart.</summary>
    public ulong RestartsSeen;
}

/// <summary>A master's connection to one outstation.</summary>
/// <remarks>
/// All protocol state lives in the loop started by
/// <see cref="RunAsync"/>. The request methods are safe to call from anywhere:
/// they hand a task to that loop and wait for it to finish.
/// </remarks>
public sealed partial class MasterSession
{
    private readonly MasterConfig _cfg;
    private readonly IMasterHandler _handler;
    private readonly IDnp3Logger _log;
    private readonly TimeProvider _time;
    private ProtocolStack? _stack;
    private readonly BufferSink _sink = new();

    /// <summary>The application sequence number for solicited requests.</summary>
    private byte _seq;

    /// <summary>
    /// Tracks the outstation's unsolicited sequence space, which is separate
    /// from the solicited one.
    /// </summary>
    private byte _unsolSeq;

    private bool _hasUnsolSeq;

    /// <summary>
    /// Mirrors the outstation's clock state, taken from NEED_TIME.
    /// </summary>
    private bool _synchronized;

    private readonly Scheduler _sched = new();
    private MasterTask? _inflight;

    // The next step of a chain, and the application confirmations, waiting for
    // the link layer to finish its last fragment.
    private MasterTask? _held;
    private readonly List<byte[]> _heldConfirms = [];

    private readonly Channel<MasterTask> _submit =
        Channel.CreateBounded<MasterTask>(new BoundedChannelOptions(32)
        {
            SingleReader = true,
        });

    private readonly Lock _gate = new();
    private MasterStats _stats;
    private bool _connected;
    private Iin _lastIin;

    /// <summary>When octets last arrived, which paces the keep-alive.</summary>
    private DateTimeOffset _lastRx;

    /// <summary>When an unacknowledged link frame should be retried.</summary>
    private DateTimeOffset _linkDeadline;

    /// <summary>
    /// Set while the startup sequence is in flight.
    /// </summary>
    /// <remarks>
    /// It has to exist because the sequence is triggered by an indication that
    /// is still set until the sequence's own first step clears it: without the
    /// guard, every response arriving mid-sequence starts another one.
    /// </remarks>
    private bool _startupActive;

    /// <summary>
    /// Set while the outstation is still echoing the restart the running
    /// startup sequence was raised to handle.
    /// </summary>
    /// <remarks>
    /// It is what tells that echo apart from a device that has restarted
    /// again since. The echo ends at the first response without the
    /// indication, which is the outstation confirming the sequence's clear
    /// landed.
    /// </remarks>
    private bool _restartUnacknowledged;

    /// <summary>
    /// Creates a master session. Pass a null handler for
    /// <see cref="NopHandler"/>.
    /// </summary>
    public MasterSession(MasterConfig config, IMasterHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        config.ApplyDefaults();
        _cfg = config;
        _handler = handler ?? new NopHandler();
        _time = config.TimeProvider!;
        _log = new ScopedLogger(
            config.Log!, ("role", "master"), ("outstation", config.RemoteAddr));

        // Assume the outstation's clock is good until it says otherwise, so a
        // capture from a healthy device is not littered with unsynchronized
        // stamps.
        _synchronized = true;
    }

    /// <summary>Returns a snapshot of the session counters.</summary>
    public MasterStats Stats
    {
        get
        {
            lock (_gate)
            {
                return _stats;
            }
        }
    }

    /// <summary>
    /// The internal indications from the most recent response.
    /// </summary>
    public Iin LastIin
    {
        get
        {
            lock (_gate)
            {
                return _lastIin;
            }
        }
    }

    /// <summary>Reports whether a connection is currently established.</summary>
    public bool Connected
    {
        get
        {
            lock (_gate)
            {
                return _connected;
            }
        }
    }

    /// <summary>
    /// Set when the link layer gave up on a keep-alive probe with no
    /// application request in flight, and ends the connection.
    /// </summary>
    private bool _peerSilent;

    private void SetConnected(bool v)
    {
        lock (_gate)
        {
            _connected = v;
        }
    }

    /// <summary>Connects and polls until the token is cancelled.</summary>
    public async Task RunAsync(IChannel channel, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channel);

        await using var security = _cfg.Security is { } policy ? new SecurityRuntime(policy, "master") : null;
        _reporting = security;
        _stack = new ProtocolStack(new StackConfig
        {
            LocalAddr = _cfg.LocalAddr,
            RemoteAddr = _cfg.RemoteAddr,
            IsMaster = true,
            UseConfirms = _cfg.UseLinkConfirms,
            MaxRetries = _cfg.LinkRetries,
            MaxRxFragment = _cfg.MaxRxFragment,
        });

        // Cancelling the token is how RunAsync is asked to stop, and a closed
        // channel is the same instruction arriving from the other direction.
        // Both end the loop by returning: a shutdown that reports itself as a
        // failure makes every caller write the same "unless I asked for it"
        // check.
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
                // Qualified: System.Threading.Channels declares a type of the
                // same name, and this is the transport's, not the queue's.
                return;
            }

            var observation = security?.ForConnection(channel, conn);
            if (channel is not UdpChannel && !await SecurityRuntime.IdentifyAsync(observation, conn, cancellationToken)
                    .ConfigureAwait(false))
            {
                continue;
            }

            lock (_gate)
            {
                _stats.Connections++;
            }

            _log.Log(Dnp3LogLevel.Info, "connected", ("channel", channel.ToString()));

            _stack.Reset();
            _stack.Security = observation;
            if (observation is not null) security!.Attach(observation);
            _stack.Security?.Emit(new(SecurityEventKind.ConnConnected));
            _lastReportedIin = Iin.None;
            _unsolicitedDisabled = Class.None;
            _hasUnsolSeq = false;
            _security.Clear();
            _sink.Clear();
            SetConnected(true);
            _lastRx = _time.GetUtcNow();
            StartupSequence();

            try
            {
                await ServeAsync(conn, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or Dnp3TimeoutException or SocketException)
            {
                _log.Log(Dnp3LogLevel.Warn, "connection failed", ("err", ex.Message));
                if (ex is Dnp3TimeoutException)
                {
                    _stack.Security?.Emit(new(SecurityEventKind.DoSWriteStall) { Action = SecurityAction.Disconnected });
                }
            }
            finally
            {
                if (observation is not null) security!.Detach(observation);
                SetConnected(false);
                conn.Dispose();
                FailInflight(new NoConnectionException());
                if (observation is not null)
                {
                    if (!observation.SawData && !cancellationToken.IsCancellationRequested)
                    {
                        observation.Emit(new(SecurityEventKind.ConnNoData));
                    }

                    observation.Emit(new(SecurityEventKind.ConnClosed));
                    _stack.Security = null;
                }

                _log.Log(Dnp3LogLevel.Info, "disconnected");
            }
        }
    }

    /// <summary>
    /// Queues the tasks the standard requires after connecting or after the
    /// outstation reports a restart.
    /// </summary>
    /// <remarks>
    /// The order is not negotiable: clear the restart indication, stop
    /// unsolicited reporting, take a complete picture, then re-enable
    /// unsolicited. Running the integrity poll before disabling unsolicited
    /// would race an event stream against the poll and produce a picture that
    /// is neither.
    /// </remarks>
    private void StartupSequence()
    {
        _sched.Clear();

        // The steps are chained rather than queued so nothing can be
        // interleaved between them. Queuing them relies on scheduler ordering
        // to keep the sequence intact, and a user-submitted poll arriving
        // mid-sequence would then land between the disable and the integrity
        // read — exactly the race the ordering exists to prevent.
        var steps = new List<MasterTask> { MasterTasks.ClearRestart() };

        if (_cfg.DisableUnsolOnStartup)
        {
            steps.Add(MasterTasks.Unsolicited(false, Class.Class123));
        }

        if (_cfg.IntegrityOnStartup)
        {
            steps.Add(MasterTasks.Scan(Class.All));
        }

        if (_cfg.UnsolClassMask != 0)
        {
            steps.Add(MasterTasks.Unsolicited(true, _cfg.UnsolClassMask));
        }

        for (var i = 0; i < steps.Count; i++)
        {
            steps[i].Startup = true;
            if (i < steps.Count - 1)
            {
                var next = steps[i + 1];
                steps[i].Next = () => next;
            }
        }

        _startupActive = true;

        // Until the outstation stops asserting it, every response still
        // carries the restart this sequence is answering.
        _restartUnacknowledged = true;

        Enqueue(steps[0]);
    }

    /// <summary>Schedules a task to run as soon as the session is free.</summary>
    private void Enqueue(MasterTask t)
    {
        t.Due = _time.GetUtcNow();
        _sched.Push(t);
    }

    /// <summary>Runs one connection.</summary>
    private async Task ServeAsync(Stream conn, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ct = linked.Token;

        // The read loop only moves octets. Everything that touches protocol
        // state — the link state machines, the reassembler, the scheduler —
        // runs here, so the stack needs no locking and a send can never
        // interleave with the processing of an inbound frame.
        var rx = ReceiveQueue.Create();
        var readTask = ReceiveQueue.ReadAsync(conn, rx, _stack?.Security, ct);
        var recheckTask = _stack?.Security?.RecheckAsync(linked) ?? Task.CompletedTask;

        _peerSilent = false;
        Task<bool>? rxWait = null;
        Task<bool>? submitWait = null;

        try
        {
            while (true)
            {
                RunDueTask();
                await FlushAsync(conn, ct).ConfigureAwait(false);

                if (ct.IsCancellationRequested)
                {
                    return;
                }

                rxWait ??= rx.Reader.WaitToReadAsync(ct).AsTask();
                submitWait ??= _submit.Reader.WaitToReadAsync(ct).AsTask();

                var delay = Task.Delay(NextWakeup(), _time, ct);
                var completed = await Task.WhenAny(rxWait, submitWait, delay, readTask)
                    .ConfigureAwait(false);

                if (ct.IsCancellationRequested)
                {
                    return;
                }

                if (completed == readTask)
                {
                    // The peer closed or the socket failed; either way this
                    // connection is over.
                    return;
                }

                if (completed == rxWait)
                {
                    rxWait = null;
                    while (rx.Reader.TryRead(out var chunk))
                    {
                        _lastRx = _time.GetUtcNow();
                        try
                        {
                            _stack!.Receive(_sink, chunk, OnFragment);
                            if (_stack.Security?.Disconnect == true)
                            {
                                return;
                            }
                        }
                        catch (Dnp3Exception ex)
                        {
                            _log.Log(Dnp3LogLevel.Warn, "receive failed", ("err", ex.Message));
                            return;
                        }
                    }

                    continue;
                }

                if (completed == submitWait)
                {
                    submitWait = null;
                    while (_submit.Reader.TryRead(out var t))
                    {
                        Enqueue(t);
                    }

                    continue;
                }

                // The timer fired.
                if (CheckLinkTimeout())
                {
                    continue;
                }

                if (_peerSilent)
                {
                    _peerSilent = false;
                    _stack?.Security?.Emit(new(SecurityEventKind.ConnKeepaliveFailed)
                    {
                        Action = SecurityAction.Disconnected,
                    });
                    return;
                }

                CheckTimeout();
                CheckKeepAlive();
            }
        }
        catch (OperationCanceledException)
        {
            // A cancelled session is a clean shutdown.
        }
        finally
        {
            await linked.CancelAsync().ConfigureAwait(false);
            await recheckTask.ConfigureAwait(false);
            rx.Writer.TryComplete();

            // Surface nothing from the read loop: it ends with the connection.
            try
            {
                await readTask.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // Expected when the connection drops or the session stops.
            }
        }
    }

    /// <summary>Writes whatever the stack queued to the connection.</summary>
    private async Task FlushAsync(Stream conn, CancellationToken cancellationToken)
    {
        if (_sink.IsEmpty)
        {
            return;
        }

        var pending = _sink.Pending.ToArray();
        _sink.Clear();
        await ConnectionIo.WriteAsync(conn, pending, _cfg.WriteTimeout, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Retransmits an unacknowledged link frame.</summary>
    /// <returns>
    /// Whether the link layer handled the tick, so the caller does not also age
    /// out the application request that is still legitimately in flight.
    /// </returns>
    private bool CheckLinkTimeout()
    {
        if (!_stack!.Pending || _time.GetUtcNow() < _linkDeadline)
        {
            return false;
        }

        bool failed;
        try
        {
            failed = _stack.OnTimeout(_sink);
        }
        catch (Dnp3Exception ex)
        {
            _log.Log(Dnp3LogLevel.Warn, "link retransmission failed", ("err", ex.Message));
            return false;
        }

        _linkDeadline = _time.GetUtcNow() + _cfg.LinkTimeout;
        if (failed)
        {
            _log.Log(Dnp3LogLevel.Warn, "link layer gave up on a frame");
            if (_inflight is null)
            {
                // A keep-alive probe went unanswered. Nothing is waiting on the
                // link, so nothing else will notice the peer is gone: end the
                // connection and let RunAsync reconnect.
                _peerSilent = true;
            }

            FailInflight(new Dnp3TimeoutException());
            return false;
        }

        return true;
    }

    /// <summary>
    /// Probes an idle link so a peer that has gone away is noticed before the
    /// next poll is due.
    /// </summary>
    private void CheckKeepAlive()
    {
        if (_cfg.KeepAlive <= TimeSpan.Zero || _inflight is not null || _stack!.Busy)
        {
            return;
        }

        if (_time.GetUtcNow() - _lastRx < _cfg.KeepAlive)
        {
            return;
        }

        _lastRx = _time.GetUtcNow();
        try
        {
            _stack.SendLinkStatusRequest(_sink);
        }
        catch (Dnp3Exception ex)
        {
            _log.Log(Dnp3LogLevel.Warn, "keep-alive failed", ("err", ex.Message));
            return;
        }

        _linkDeadline = _time.GetUtcNow() + _cfg.LinkTimeout;
        _log.Log(Dnp3LogLevel.Debug, "keep-alive sent");
    }

    /// <summary>Returns how long to sleep before something needs doing.</summary>
    private TimeSpan NextWakeup()
    {
        var now = _time.GetUtcNow();
        var floor = TimeSpan.FromMilliseconds(1);

        // An unacknowledged link frame is retried at the link timeout whether
        // or not a request is waiting on it; sleeping until the response
        // deadline would let the link layer's whole retry budget collapse into
        // one late retransmission.
        var linkPending = _stack is not null && _stack.Pending;
        if (_inflight is not null)
        {
            var next = _inflight.Deadline;
            if (linkPending && _linkDeadline < next)
            {
                next = _linkDeadline;
            }

            return Max(next - now, floor);
        }

        if (linkPending)
        {
            return Max(_linkDeadline - now, floor);
        }

        if (_stack is not null && _stack.Busy && (_held is not null || _sched.Peek() is not null))
        {
            return _cfg.LinkTimeout;
        }

        if (_sched.Peek() is { } t)
        {
            return Max(t.Due - now, floor);
        }

        if (_cfg.KeepAlive > TimeSpan.Zero)
        {
            return Max(_lastRx + _cfg.KeepAlive - now, floor);
        }

        return TimeSpan.FromHours(1);
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    /// <summary>Sends the next due task if nothing is in flight.</summary>
    private void RunDueTask()
    {
        // A confirmed link may still be waiting for the acknowledgement of the
        // last fragment, such as the application confirmation of the previous
        // response. Confirmations held back go first, and go whatever else is
        // outstanding.
        while (_heldConfirms.Count > 0 && !_stack!.Busy)
        {
            var frag = _heldConfirms[0];
            _heldConfirms.RemoveAt(0);
            TrySendConfirm(frag);
        }

        if (_inflight is not null || _stack!.Busy)
        {
            return;
        }

        // Then the next step of a chain, ahead of everything queued.
        if (_held is { } held)
        {
            _held = null;
            SendTask(held);
            return;
        }

        var t = _sched.Peek();
        if (t is null || t.Due > _time.GetUtcNow())
        {
            return;
        }

        _sched.Pop();
        SendTask(t);
    }

    /// <summary>
    /// Builds and transmits one task, making it the in-flight request.
    /// </summary>
    /// <remarks>
    /// Chained tasks come through here too, which is what keeps a select and
    /// its operate on consecutive sequence numbers.
    /// </remarks>
    private void SendTask(MasterTask t)
    {
        t.Failure = null;
        if (t.Op is { IsCancelled: true })
        {
            CompleteTask(t, new AbandonedRequestException());
            return;
        }

        if (_cfg.SecureAuthentication is not null && t.FuncCode != FuncCode.AuthRequest && !SecurityReady())
        {
            SendTask(NewSessionKeysTask(t));
            return;
        }

        // The next step of a chain can be ready before a confirmed link has had
        // the confirmation of the previous response acknowledged.
        if (_stack!.Busy)
        {
            _held = t;
            return;
        }

        // Authentication exchanges do not consume the application's sequence
        // space. A key refresh between SELECT and OPERATE must preserve the
        // consecutive sequence numbers the control reservation requires.
        if (t.FuncCode != FuncCode.AuthRequest)
        {
            _seq = (byte)((_seq + 1) % AppConstants.SeqModulus);
        }

        byte[] fragment;
        try
        {
            var b = new FragmentBuilder(_cfg.MaxTxFragment);
            b.SetHeader(new AppHeader(
                new AppControl(Fir: true, Fin: true, Con: false, Uns: false, Seq: _seq),
                t.FuncCode,
                Iin.None));

            if (!t.WhileWanted(() =>
                {
                    t.Build?.Invoke(b);
                    t.Op?.MarkSent();
                }))
            {
                CompleteTask(t, new AbandonedRequestException());
                return;
            }

            fragment = b.ToArray();
            if (_cfg.SecureAuthentication is not null && t.FuncCode != FuncCode.AuthRequest)
            {
                _security.LastRequest = fragment;
            }
        }
        catch (Dnp3Exception ex)
        {
            CompleteTask(t, ex);
            return;
        }

        try
        {
            Send(fragment);
        }
        catch (Dnp3Exception ex)
        {
            _log.Log(Dnp3LogLevel.Warn, "send failed", ("task", t.Name), ("err", ex.Message));
            CompleteTask(t, ex);
            return;
        }

        t.Seq = _seq;

        // A periodic task is the same object run again, so the series state
        // from its previous run has to be cleared or the first fragment of this
        // run's response looks like a repeat of the last one's.
        t.Started = false;

        lock (_gate)
        {
            _stats.TasksRun++;
        }

        _log.Log(Dnp3LogLevel.Debug, "task sent", ("task", t.Name), ("seq", _seq));

        if (t.NoResponse && _cfg.SecureAuthentication is null)
        {
            // Nothing will come back, so there is nothing to wait for.
            _inflight = null;
            CompleteTask(t, null);
            return;
        }

        t.Deadline = _time.GetUtcNow() + _cfg.ResponseTimeout;
        _inflight = t;
    }

    /// <summary>
    /// Fails the in-flight task when the outstation did not answer.
    /// </summary>
    private void CheckTimeout()
    {
        if (_inflight is null || _time.GetUtcNow() < _inflight.Deadline)
        {
            return;
        }

        var t = _inflight;
        _inflight = null;
        lock (_gate)
        {
            _stats.ResponseTimeouts++;
        }

        _log.Log(Dnp3LogLevel.Warn, "response timeout", ("task", t.Name), ("seq", t.Seq));
        CompleteTask(t, new Dnp3TimeoutException());
    }

    /// <summary>Finishes a task, rescheduling it if it is periodic.</summary>
    private void CompleteTask(MasterTask t, Exception? error)
    {
        // The startup sequence ends when its last step finishes, or when any
        // step fails — leaving the flag set would suppress the re-baseline a
        // genuine later restart needs.
        if (t.Startup && (error is not null || t.Next is null))
        {
            _startupActive = false;
        }

        lock (_gate)
        {
            if (error is not null)
            {
                _stats.TasksFailed++;
            }
            else
            {
                _stats.TasksSucceeded++;
            }
        }

        if (error is not null && t.Origin is { } origin && origin.Period > TimeSpan.Zero)
        {
            // A failed key exchange must not lose the periodic task it was run
            // for.
            _sched.Push(origin.CloneForPeriod(_time.GetUtcNow() + origin.Period));
        }

        if (t.Period > TimeSpan.Zero)
        {
            // A periodic task keeps its slot in the schedule whether or not
            // this run succeeded; a failed poll should not stop the next one.
            _sched.Push(t.CloneForPeriod(_time.GetUtcNow() + t.Period));
        }

        // Only the task holding the completion source ends the caller's request.
        if (t.Op?.Settle(t.Done is not null) == true)
        {
            // Let go of whatever the request still holds on the outstation.
            // Over a lost connection there is nothing to send it on.
            if (t.Abandon is not null && error is not NoConnectionException && t.Abandon() is { } release)
            {
                // The caller is waiting on the release, not on this task, and
                // it goes ahead of everything queued.
                release.Done = t.Done;
                t.Done = null;
                release.Due = DateTimeOffset.MinValue;
                _sched.Push(release);
            }

            error = new AbandonedRequestException();
        }

        t.Finish(error);
    }

    /// <summary>
    /// Abandons the in-flight task when the connection drops.
    /// </summary>
    private void FailInflight(Exception error)
    {
        _heldConfirms.Clear();
        if (_held is { } held)
        {
            _held = null;
            CompleteTask(held, error);
        }

        if (_inflight is null)
        {
            return;
        }

        var t = _inflight;
        _inflight = null;
        CompleteTask(t, error);
    }

    /// <summary>Routes an incoming fragment.</summary>
    private void OnFragment(Received r)
    {
        lock (_gate)
        {
            _stats.FragmentsRx++;
        }

        var status = FragmentParser.ParseFragment(null, r.Fragment, out var frag, out var error);
        if (status != AppParseStatus.Ok)
        {
            _stack?.Security?.Application(SecurityEventKind.ProtoAppMalformed, r, frag.Header,
                SecurityAction.Ignored);
            _log.Log(Dnp3LogLevel.Warn, "malformed response", ("err", error));
            lock (_gate)
            {
                _stats.FragmentsDiscarded++;
            }

            // A response to the request in flight that cannot be parsed is not a
            // timeout, and counting it as one would hide the outstation's fault
            // behind the counter that says it did not answer.
            if (_inflight is { } pending &&
                HeaderCodec.ParseHeader(r.Fragment.Span, out var header, out _) == AppParseStatus.Ok &&
                header.IsResponse && header.Control.Seq == pending.Seq)
            {
                _inflight = null;
                CompleteTask(pending, new MalformedException(
                    $"master: {pending.Name} response: dnp3: malformed data: {error}"));
            }

            return;
        }

        if (!frag.Header.IsResponse)
        {
            _stack?.Security?.Application(SecurityEventKind.ProtoWrongDirection, r, frag.Header,
                SecurityAction.Ignored);
            _log.Log(
                Dnp3LogLevel.Debug,
                "ignoring a non-response fragment",
                ("func", frag.Header.Func.ToDisplayString()));
            return;
        }

        if (frag.Header.Func == FuncCode.AuthResponse && _cfg.SecureAuthentication is not null)
        {
            OnAuthenticationResponse(r, frag);
            return;
        }

        // Only two response codes mean anything to this master, and the UNS bit
        // has to agree with which one it is. AUTH_RESPONSE is handled above when
        // authentication is enabled; a solicited response claiming to be
        // unsolicited, or the reverse, would otherwise complete an in-flight task
        // or deliver data through the wrong path. None of it is allowed to touch
        // session state, indications included.
        var uns = frag.Header.Control.Uns;
        if (!((frag.Header.Func == FuncCode.Response && !uns) ||
              (frag.Header.Func == FuncCode.UnsolicitedResponse && uns)))
        {
            lock (_gate)
            {
                _stats.FragmentsDiscarded++;
            }

            _stack?.Security?.Application(SecurityEventKind.ProtoInvalidResponse, r, frag.Header,
                SecurityAction.Ignored);
            _log.Log(
                Dnp3LogLevel.Debug,
                "discarding an invalid response",
                ("func", frag.Header.Func.ToDisplayString()),
                ("uns", uns), ("seq", frag.Header.Control.Seq));
            return;
        }

        if (_stack?.Security is { } security)
        {
            ObserveRemote(security, r, frag);
            if (uns && security.Flood(SecurityEventKind.FloodUnsolicited, security.Policy.Limits.Unsolicited) ==
                SecurityAction.Disconnected)
            {
                return;
            }
        }

        ObserveIin(frag.Header.Iin);

        if (frag.Header.Func == FuncCode.UnsolicitedResponse)
        {
            OnUnsolicited(r, frag);
            return;
        }

        OnSolicited(r, frag);
    }

    /// <summary>Reacts to the indications on every response.</summary>
    private void ObserveIin(Iin iin)
    {
        lock (_gate)
        {
            _lastIin = iin;
        }

        // NEED_TIME means the outstation's clock is not set, so the timestamps
        // it reports cannot be treated as synchronized.
        _synchronized = !iin.Has(Iin.NeedTime);

        if (!iin.Has(Iin.DeviceRestart))
        {
            // The outstation has stopped asserting it, which is proof the
            // clear this startup sequence sent has landed. Anything that
            // asserts it again is a new restart rather than an echo of the one
            // being handled.
            _restartUnacknowledged = false;
            return;
        }

        if (_startupActive && _restartUnacknowledged)
        {
            // The sequence already running is the response to this. Its first
            // step is the write that clears the indication, so every fragment
            // until then still carries it — reacting again would restart the
            // sequence on its own output, indefinitely.
            //
            // Only until then, though. The sequence takes several round trips
            // after the clear, and a device that restarts during them has to be
            // heard: suppressing that would leave the master holding a stale
            // picture with nothing left to tell it so, because this sequence's
            // own clear has already taken the indication away.
            return;
        }

        lock (_gate)
        {
            _stats.RestartsSeen++;
        }

        _log.Log(
            Dnp3LogLevel.Info,
            "outstation reported a restart; re-running the startup sequence");

        // The outstation's event buffer is gone, so the master's picture is
        // stale in a way no incremental poll can fix. Only a full re-baseline
        // restores it.
        StartupSequence();
    }

    /// <summary>Handles a response to a request we sent.</summary>
    private void OnSolicited(Received r, Fragment frag)
    {
        var t = _inflight;
        if (t is null)
        {
            _stack?.Security?.Application(SecurityEventKind.UnsolResponseWithoutRequest, r, frag.Header,
                SecurityAction.Ignored);
            _log.Log(
                Dnp3LogLevel.Debug,
                "response with nothing in flight",
                ("seq", frag.Header.Control.Seq));
            return;
        }

        var seq = frag.Header.Control.Seq;

        // The first fragment of a response carries the request's sequence number
        // and each later one increments it, so a continuation is recognised by
        // position in the series rather than by matching the request alone. A
        // fragment carrying the number of the one before it is the outstation
        // repeating that fragment because it never saw the confirm.
        bool stale;
        bool repeat;
        if (!t.Started)
        {
            // Nothing has been accepted yet: only a FIR fragment answering this
            // request can begin the series. One without FIR continues a series
            // that never began, and delivering it would report part of a
            // response as the whole of one.
            stale = seq != t.Seq;
            repeat = !frag.Header.Control.Fir;
        }
        else if (frag.Header.Control.Fir)
        {
            // A FIR arriving once the series has started is the first fragment
            // repeated; delivering it would report the same measurements twice.
            stale = seq != t.Seq;
            repeat = true;
        }
        else
        {
            var next = (byte)((t.RespSeq + 1) % AppConstants.SeqModulus);
            stale = seq != next && seq != t.RespSeq;
            repeat = seq == t.RespSeq;
        }

        if (stale)
        {
            _stack?.Security?.Application(SecurityEventKind.SeqResponseStale, r, frag.Header,
                SecurityAction.Ignored);
            // A response for a request we have already given up on. Acting on
            // it would attribute stale data to the current poll.
            _log.Log(
                Dnp3LogLevel.Debug,
                "response sequence mismatch",
                ("got", seq), ("want", t.Seq), ("started", t.Started));
            return;
        }

        if (repeat)
        {
            _stack?.Security?.Application(SecurityEventKind.SeqResponseRepeat, r, frag.Header,
                SecurityAction.Ignored);
            lock (_gate)
            {
                _stats.FragmentsDiscarded++;
            }

            _log.Log(
                Dnp3LogLevel.Debug,
                "discarding a response fragment that does not continue the series",
                ("fir", frag.Header.Control.Fir),
                ("started", t.Started),
                ("seq", seq));

            // The confirm still goes out. A repeat is sent precisely because
            // the outstation did not see the confirm the first time, and
            // withholding it now would only have the outstation repeat itself
            // again.
            if (frag.Header.Control.Con)
            {
                SendConfirm(seq, unsolicited: false);
            }

            // The task is deliberately not completed, whatever this fragment's
            // FIN says: nothing valid has been received for it, so letting it
            // time out reports that honestly rather than reporting success on a
            // response that was thrown away.
            t.Deadline = _time.GetUtcNow() + _cfg.ResponseTimeout;
            return;
        }

        t.Started = true;
        t.RespSeq = seq;

        if (_stack?.Security is { } security)
        {
            ObserveRemoteRejections(security, r, frag, t);
        }

        Deliver(frag, unsolicited: false);
        if (t.OnFragment is { } onFragment)
        {
            t.OnResponse(() => onFragment(frag));
        }

        if (frag.Header.Control.Con)
        {
            SendConfirm(frag.Header.Control.Seq, unsolicited: false);
        }

        if (!frag.Header.Control.Fin)
        {
            // More fragments are coming. Extend the deadline rather than
            // completing, so a large integrity poll is not cut off midway.
            t.Deadline = _time.GetUtcNow() + _cfg.ResponseTimeout;
            return;
        }

        _inflight = null;
        if (t.OnDone is { } onDone)
        {
            t.OnResponse(() => onDone(frag.Header.Iin));
        }

        if (t.Failure is { } failure)
        {
            CompleteTask(t, failure);
            return;
        }

        if (_stack?.Security is not null && !frag.Header.Iin.HasAny(RequestErrors))
        {
            _unsolicitedDisabled = t.FuncCode switch
            {
                FuncCode.DisableUnsolicited => _unsolicitedDisabled | t.UnsolicitedMask,
                FuncCode.EnableUnsolicited => _unsolicitedDisabled & ~t.UnsolicitedMask,
                _ => _unsolicitedDisabled,
            };
        }

        // A chained task runs immediately rather than going back to the
        // scheduler, so nothing can be interleaved between the two.
        if (t.Next is not null)
        {
            // A cancelled request goes no further: in particular, a SELECT
            // nobody is waiting on is never followed by its OPERATE.
            MasterTask? nt = null;
            t.WhileWanted(() => nt = t.Next());
            if (nt is not null)
            {
                nt.Op = t.Op;
                nt.Done = t.Done;
                t.Done = null;

                // What is held open on the outstation is now the next step's to
                // let go of: a cancellation landing here must not release it
                // twice.
                if (nt.Abandon is not null)
                {
                    t.Abandon = null;
                }
                CompleteTask(t, null);
                SendTask(nt);
                return;
            }
        }

        CompleteTask(t, null);
    }

    /// <summary>Handles a fragment the outstation sent on its own.</summary>
    private void OnUnsolicited(Received r, Fragment frag)
    {
        lock (_gate)
        {
            _stats.Unsolicited++;
        }

        if (_unsolicitedDisabled == Class.Class123 && frag.Objects.Count != 0)
        {
            _stack?.Security?.Application(SecurityEventKind.UnsolWhileDisabled, r, frag.Header);
        }

        var seq = frag.Header.Control.Seq;
        var duplicate = _hasUnsolSeq && seq == _unsolSeq;
        _unsolSeq = seq;
        _hasUnsolSeq = true;

        if (duplicate)
        {
            // Our confirm was lost, not the data. Confirm again but do not
            // deliver the measurements a second time.
            _stack?.Security?.Application(SecurityEventKind.SeqUnsolDuplicate, r, frag.Header,
                SecurityAction.Ignored);
            _log.Log(Dnp3LogLevel.Debug, "duplicate unsolicited response", ("seq", seq));
        }
        else
        {
            Deliver(frag, unsolicited: true);
        }

        if (frag.Header.Control.Con)
        {
            SendConfirm(seq, unsolicited: true);
        }
    }

    /// <summary>
    /// Transmits a fragment and, when the link layer is now waiting for an
    /// acknowledgement, arms the retransmission timer.
    /// </summary>
    /// <remarks>
    /// Without the timer the deadline is whatever it was last set to — usually
    /// long past — and the frame would be retransmitted on the very next tick.
    /// </remarks>
    private void Send(byte[] fragment)
    {
        _stack!.Send(_sink, fragment);
        if (_stack.Pending)
        {
            _linkDeadline = _time.GetUtcNow() + _cfg.LinkTimeout;
        }
    }

    /// <summary>Answers a fragment that asked to be confirmed.</summary>
    private void SendConfirm(byte seq, bool unsolicited)
    {
        var dst = new List<byte>(AppConstants.RequestHeaderSize);
        HeaderCodec.AppendHeader(dst, new AppHeader(
            new AppControl(Fir: true, Fin: true, Con: false, Uns: unsolicited, Seq: seq),
            FuncCode.Confirm,
            Iin.None));

        if (_stack!.Busy)
        {
            _heldConfirms.Add([.. dst]);
            return;
        }

        TrySendConfirm([.. dst]);
    }

    private void TrySendConfirm(byte[] fragment)
    {
        try
        {
            Send(fragment);
        }
        catch (Dnp3Exception ex)
        {
            _log.Log(Dnp3LogLevel.Warn, "confirm failed", ("err", ex.Message));
        }
    }

    /// <summary>
    /// Decodes a fragment's measurements and hands them to the handler.
    /// </summary>
    private void Deliver(Fragment frag, bool unsolicited)
    {
        var info = new ResponseInfo
        {
            Iin = frag.Header.Iin,
            Unsolicited = unsolicited,
            Sequence = frag.Header.Control.Seq,
            Received = _time.GetUtcNow(),
        };

        _handler.BeginFragment(info);
        try
        {
            var ctx = new Context { Synchronized = _synchronized };
            foreach (var h in frag.Objects)
            {
                // A group 51 object sets the base for the relative-time events
                // that follow it in this fragment.
                if (h.Group == 51 && h.Data.Length >= CommandObjects.Time48Size)
                {
                    ctx = ctx.WithGroup51(CommandObjects.ParseTime48(h.Data.Span).Time, h.Variation);
                    continue;
                }

                Dispatcher.Dispatch(_handler, h, ctx);
            }
        }
        finally
        {
            _handler.EndFragment(info);
        }
    }
}
