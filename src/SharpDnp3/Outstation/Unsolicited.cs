// SharpDnp3 — a DNP3 (IEEE 1815-2012) implementation in C#.
// Copyright (C) 2026 Ricardo Olsen / DSC Systems
// Licensed under the GNU General Public License v3.0 or later.

using SharpDnp3.App;
using SharpDnp3.Objects;

namespace SharpDnp3.Outstation;

/// <summary>The outstation's unsolicited reporting state.</summary>
/// <remarks>
/// Unsolicited responses have their own sequence space, separate from the
/// solicited one, and their own confirmation: an outstation that mixed the two
/// would confirm a poll with an event acknowledgement and drop data.
/// </remarks>
internal sealed class UnsolState
{
    /// <summary>The next unsolicited sequence number to use.</summary>
    public byte Seq;

    /// <summary>Records that the initial null unsolicited response has been sent.</summary>
    public bool NullSent;

    /// <summary>Records that the master answered the null response.</summary>
    public bool NullConfirmed;

    /// <summary>Set while a response is unconfirmed.</summary>
    public bool Awaiting;

    /// <summary>The sequence number of the unconfirmed response.</summary>
    public byte AwaitSeq;

    /// <summary>When the unconfirmed response gives up waiting.</summary>
    public DateTimeOffset Deadline;

    /// <summary>Counts consecutive unconfirmed attempts.</summary>
    public int Retries;

    /// <summary>
    /// Set when the master reads while an unsolicited response with events is
    /// awaiting confirmation, which ends the series at its next timeout.
    /// </summary>
    public bool ReadSinceSent;

    /// <summary>
    /// The object data of the response last transmitted, kept so a retry can
    /// repeat it; <see cref="Retained"/> says there is one, since a null
    /// response's body is empty.
    /// </summary>
    /// <remarks>
    /// A master tells a retransmission apart from new data purely by the
    /// sequence number, so a retry that keeps the sequence number — as it must
    /// — has to carry the same data too, or the master matches genuinely new
    /// events as a duplicate and discards them.
    /// </remarks>
    public byte[]? LastBody;

    /// <summary>Says <see cref="LastBody"/> holds a response to retry.</summary>
    public bool Retained;

    /// <summary>Forgets the response kept for a retry.</summary>
    public void Forget()
    {
        LastBody = null;
        Retained = false;
    }

    /// <summary>
    /// The earliest a further unsolicited response may be sent, which is how a
    /// device that has given up retrying backs off.
    /// </summary>
    public DateTimeOffset NextAllowed;

    /// <summary>
    /// When the oldest unreported event appeared, which starts the hold-time
    /// clock. It is null when nothing is waiting.
    /// </summary>
    public DateTimeOffset? FirstEventAt;

    /// <summary>Returns the state to what it is after a restart.</summary>
    public void Reset()
    {
        Seq = 0;
        NullSent = false;
        NullConfirmed = false;
        Awaiting = false;
        AwaitSeq = 0;
        Deadline = default;
        Retries = 0;
        ReadSinceSent = false;
        Forget();
        NextAllowed = default;
        FirstEventAt = null;
    }
}

/// <summary>Paces unsolicited reporting.</summary>
public sealed class UnsolicitedConfig
{
    /// <summary>
    /// Allows the outstation to send unsolicited responses at all.
    /// </summary>
    /// <remarks>
    /// The master still has to enable the individual classes with
    /// ENABLE_UNSOLICITED; this is the device-level switch that says the
    /// outstation is capable of it.
    /// </remarks>
    public bool Enabled { get; set; }

    /// <summary>
    /// How long to wait after an event before transmitting, so a burst of
    /// changes becomes one response rather than twenty. Zero sends as soon as
    /// an event appears.
    /// </summary>
    public TimeSpan HoldTime { get; set; }

    /// <summary>
    /// Transmits as soon as this many events are queued, regardless of the hold
    /// time. Zero means no threshold.
    /// </summary>
    public int MaxEvents { get; set; }

    /// <summary>
    /// How long to wait for the master's confirmation before retrying.
    /// </summary>
    public TimeSpan ConfirmTimeout { get; set; }

    /// <summary>
    /// How many times an unconfirmed response is re-sent before the outstation
    /// gives up on the series. Zero means the default of three; see
    /// <see cref="UnlimitedRetries"/> for no limit.
    /// </summary>
    public int MaxRetries { get; set; }

    /// <summary>
    /// Re-sends an unconfirmed response for as long as it goes unconfirmed,
    /// ignoring <see cref="MaxRetries"/>.
    /// </summary>
    /// <remarks>
    /// IEEE 1815-2012 allows the retry count to be infinite. The series still
    /// ends when the master reads while it is awaiting confirmation: a master
    /// that is polling is plainly there, and the events the series holds go
    /// back in the queue for its next poll rather than being withheld from it
    /// for ever.
    /// </remarks>
    public bool UnlimitedRetries { get; set; }

    /// <summary>
    /// How long to wait after a series ends unconfirmed before starting
    /// another. Zero means the default of five seconds.
    /// </summary>
    public TimeSpan RetryDelay { get; set; }

    internal void ApplyDefaults()
    {
        if (ConfirmTimeout <= TimeSpan.Zero)
        {
            ConfirmTimeout = TimeSpan.FromSeconds(5);
        }

        if (MaxRetries <= 0)
        {
            MaxRetries = 3;
        }

        if (RetryDelay <= TimeSpan.Zero)
        {
            RetryDelay = TimeSpan.FromSeconds(5);
        }
    }
}

public sealed partial class OutstationSession
{
    /// <summary>
    /// Decides whether to transmit an unsolicited response and does so if the
    /// moment is right.
    /// </summary>
    /// <remarks>
    /// It runs on the association's tick, which is what lets the hold time and
    /// the confirm timeout be enforced without a timer per event. Each master
    /// enables its own classes and acknowledges its own responses, so this runs
    /// once per attached master against that master's own event queue.
    /// </remarks>
    private void PollUnsolicited(Association a, DateTimeOffset now)
    {
        if (!_cfg.Unsolicited.Enabled || !a.Connected)
        {
            return;
        }

        if (_cfg.MaxMasters > 1 && !a.RemoteKnown)
        {
            // With one master the configured address is the master's address,
            // so the announcement can go out the moment the connection is up.
            // With several it is a guess that is wrong for all but one of them,
            // and an announcement sent to the wrong link address is not
            // received at all — so this waits until the master has said
            // something and named itself.
            return;
        }

        // An unconfirmed response is either still in its window or has run out.
        if (a.Unsol.Awaiting)
        {
            if (now < a.Unsol.Deadline)
            {
                return;
            }

            OnUnsolicitedTimeout(a, now);
            return;
        }

        // Nothing unsolicited goes out while a solicited response is in
        // progress. The two would be awaiting confirmations at once, and the
        // events a confirmation of one released could be the other's.
        if (a.PendingBodies is { Count: > 0 })
        {
            return;
        }

        // Nor while the link layer is still sending the last fragment, which
        // with confirmed frames takes until the master has acknowledged them
        // all.
        if (a.Stack.Busy)
        {
            return;
        }

        // A retry repeats the fragment the master did not confirm, exactly as
        // it went out the first time. Building a fresh one from whatever is
        // queued now would put events the master has never seen behind the
        // sequence number of a transmission it has already seen, so it would
        // match them as a duplicate, deliver none of them, and confirm them
        // away regardless.
        if (a.Unsol.Retries > 0 && a.Unsol.Retained)
        {
            RetryUnsolicited(a, now);
            return;
        }

        // The null unsolicited response comes first and comes before any data.
        //
        // Its job is to tell a master that has just connected — or reconnected
        // to an outstation that restarted — that this outstation exists and is
        // asserting DEVICE_RESTART, without gambling event data on a session
        // the master may not be ready for.
        if (!a.Unsol.NullConfirmed)
        {
            if (!a.Unsol.NullSent || now > a.Unsol.NextAllowed)
            {
                SendUnsolicited(a, [], now, isNull: true);
            }

            return;
        }

        if (a.UnsolClasses == 0 || now < a.Unsol.NextAllowed)
        {
            return;
        }

        var pending = a.Events.Count(a.UnsolClasses);
        if (pending == 0)
        {
            return;
        }

        // Hold briefly so a burst of changes becomes one response, unless
        // enough events have piled up that waiting no longer helps.
        if (_cfg.Unsolicited.HoldTime > TimeSpan.Zero)
        {
            a.Unsol.FirstEventAt ??= now;

            var enough = _cfg.Unsolicited.MaxEvents > 0 && pending >= _cfg.Unsolicited.MaxEvents;
            if (!enough && now - a.Unsol.FirstEventAt.Value < _cfg.Unsolicited.HoldTime)
            {
                return;
            }
        }

        a.Unsol.FirstEventAt = null;

        var events = a.Events.Select(a.UnsolClasses, 64);
        if (events.Count == 0)
        {
            return;
        }

        SendUnsolicited(a, events, now, isNull: false);
    }

    /// <summary>Retries or gives up on an unconfirmed response.</summary>
    private void OnUnsolicitedTimeout(Association a, DateTimeOffset now)
    {
        a.Unsol.Awaiting = false;
        ConfirmMissed(a);
        a.Unsol.Retries++;

        lock (_gate)
        {
            _stats.UnsolicitedTimeouts++;
        }

        if (a.DeferredRead is not null && a.Unsol.NullConfirmed)
        {
            // A read has been waiting for this response to be confirmed. It is
            // answered now instead of the retry, and its response carries the
            // events this one did: sending them both ways would report them
            // twice. The null response has no events for a read to take over,
            // so it goes on being retried, after the read is answered.
            var handed = a.Events.Unselect();
            a.Log.Log(
                Dnp3LogLevel.Debug,
                "unsolicited response unconfirmed; answering the deferred read instead of retrying",
                ("events_requeued", handed));

            a.Unsol.Retries = 0;
            a.Unsol.ReadSinceSent = false;
            a.Unsol.Forget();
            a.Unsol.NextAllowed = now + _cfg.Unsolicited.RetryDelay;
            return;
        }

        // A read while the response awaited confirmation ends the series too:
        // the master is there and polling, and repeating the same response at
        // it would keep the events it holds out of every poll's reach.
        var exhausted = !_cfg.Unsolicited.UnlimitedRetries &&
            a.Unsol.Retries > _cfg.Unsolicited.MaxRetries;

        if (exhausted || a.Unsol.ReadSinceSent)
        {
            // Only now do the events go back in the queue, for the master's
            // next poll to collect: losing them because unsolicited delivery
            // failed would defeat the point of the confirmation. Returning them
            // any earlier, while a retry still owes them, would let the retry
            // sweep up whatever else has arrived since and send the lot under
            // the original sequence number.
            var requeued = a.Events.Unselect();

            a.Log.Log(
                Dnp3LogLevel.Warn,
                "unsolicited series ended unconfirmed; events requeued, pausing before the next",
                ("retries", a.Unsol.Retries),
                ("pause", _cfg.Unsolicited.RetryDelay),
                ("read_since_sent", a.Unsol.ReadSinceSent),
                ("events_requeued", requeued));

            a.Unsol.Retries = 0;
            a.Unsol.ReadSinceSent = false;
            a.Unsol.Forget();
            a.Unsol.NextAllowed = now + _cfg.Unsolicited.RetryDelay;
            return;
        }

        a.Log.Log(
            Dnp3LogLevel.Debug,
            "unsolicited response unconfirmed; retrying",
            ("attempt", a.Unsol.Retries));
    }

    /// <summary>
    /// Retransmits the unconfirmed response: the same sequence number and the
    /// same objects.
    /// </summary>
    /// <remarks>
    /// The internal indications are not repeated but taken afresh. They describe
    /// the outstation now, not when the first attempt was made, and the master
    /// may have changed them in the meantime: a retry still asserting the
    /// DEVICE_RESTART the master has just cleared would tell it the outstation
    /// had restarted again.
    /// </remarks>
    private void RetryUnsolicited(Association a, DateTimeOffset now)
    {
        try
        {
            a.Stack.SendTo(a.Sink, a.RemoteAddr, UnsolicitedFragment(a, a.Unsol.LastBody ?? []));
        }
        catch (Dnp3Exception ex)
        {
            // The events stay selected; the retry path keeps hold of them until
            // the transmission is either confirmed or given up on.
            a.Log.Log(
                Dnp3LogLevel.Warn,
                "unsolicited retransmission failed",
                ("err", ex.Message));
            return;
        }

        a.Unsol.Awaiting = true;
        a.Unsol.AwaitSeq = a.Unsol.Seq;
        a.Unsol.Deadline = now + _cfg.Unsolicited.ConfirmTimeout;

        lock (_gate)
        {
            _stats.UnsolicitedSent++;
        }

        a.Log.Log(
            Dnp3LogLevel.Debug,
            "unsolicited response retransmitted",
            ("seq", a.Unsol.Seq), ("attempt", a.Unsol.Retries));
    }

    /// <summary>
    /// Returns how many of <paramref name="events"/>, taken in order, fit in one
    /// unsolicited fragment. A single event too large for the limit is still
    /// reported alone.
    /// </summary>
    private int EventsThatFit(Association a, IReadOnlyList<Event> events)
    {
        var ctx = new Context { Synchronized = _synchronized };

        bool Fits(int n)
        {
            var b = new ResponseBuilder(_cfg.MaxTxFragment, ctx);
            _writer.BuildEvents(b, [.. events.Take(n)], _appl.Now);
            return b.Done().Count == 1;
        }

        // The answer is in [lo, hi]; one is always allowed.
        int lo = 1, hi = events.Count;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (Fits(mid))
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return lo;
    }

    /// <summary>Transmits one unsolicited response.</summary>
    private void SendUnsolicited(
        Association a,
        IReadOnlyList<Event> events,
        DateTimeOffset now,
        bool isNull)
    {
        // An unsolicited response is a single fragment. If the events do not
        // fit, the rest stay queued for the next one rather than being split
        // across a series the master would have to reassemble without having
        // asked for it. They have to be handed back as well as left out:
        // confirming the response removes every event that is still selected,
        // including the ones that were never sent.
        if (!isNull)
        {
            var fit = EventsThatFit(a, events);
            a.Events.Release([.. events.Skip(fit)]);
            events = [.. events.Take(fit)];
        }

        var ctx = new Context { Synchronized = _synchronized };
        var b = new ResponseBuilder(_cfg.MaxTxFragment, ctx);
        if (!isNull)
        {
            a.Events.Discard(_writer.BuildEvents(b, events, _appl.Now));
        }

        var body = b.Done()[0];

        // Every transmission through here is a new one, carrying data the
        // master has not been offered before, so it takes the next sequence
        // number. A retry does not come through here at all: it goes through
        // RetryUnsolicited, which repeats the stored fragment under the
        // sequence number it already had, because that is the only thing a
        // master's duplicate detection matches on.
        a.Unsol.Seq = (byte)((a.Unsol.Seq + 1) % AppConstants.SeqModulus);
        var frag = UnsolicitedFragment(a, body);

        try
        {
            // Addressed rather than sent to the configured master: with several
            // attached, each one's unsolicited responses have to go to its own
            // link address.
            a.Stack.SendTo(a.Sink, a.RemoteAddr, frag);
        }
        catch (Dnp3Exception ex)
        {
            // The events are still selected; the retry path requeues them.
            a.Log.Log(Dnp3LogLevel.Warn, "unsolicited transmission failed", ("err", ex.Message));
            return;
        }

        a.Unsol.Awaiting = true;
        a.Unsol.AwaitSeq = a.Unsol.Seq;
        a.Unsol.Deadline = now + _cfg.Unsolicited.ConfirmTimeout;
        a.Unsol.NullSent = a.Unsol.NullSent || isNull;
        a.Unsol.ReadSinceSent = false;

        // Kept for a retry to repeat. The body is the builder's own, built for
        // this response alone, so holding the reference is enough.
        a.Unsol.LastBody = body;
        a.Unsol.Retained = true;

        lock (_gate)
        {
            _stats.UnsolicitedSent++;
        }

        a.Log.Log(
            Dnp3LogLevel.Debug,
            "unsolicited response sent",
            ("seq", a.Unsol.Seq), ("events", events.Count), ("null", isNull));
    }

    /// <summary>
    /// Builds an unsolicited response carrying <paramref name="body"/>, under the
    /// current sequence number and with the indications as they are now.
    /// </summary>
    private byte[] UnsolicitedFragment(Association a, byte[] body)
    {
        var builder = new List<byte>(AppConstants.ResponseHeaderSize + body.Length);
        HeaderCodec.AppendHeader(builder, new AppHeader(
            new AppControl(Fir: true, Fin: true, Con: true, Uns: true, Seq: a.Unsol.Seq),
            FuncCode.UnsolicitedResponse,
            CurrentIin(a)));
        builder.AddRange(body);
        return [.. builder];
    }

    /// <summary>Handles a confirmation of an unsolicited response.</summary>
    private void OnUnsolicitedConfirm(Association a, AppHeader h)
    {
        if (!a.Unsol.Awaiting || h.Control.Seq != a.Unsol.AwaitSeq)
        {
            UnexpectedConfirm(a, h);
            a.Log.Log(
                Dnp3LogLevel.Debug,
                "unexpected unsolicited confirm",
                ("seq", h.Control.Seq), ("awaiting", a.Unsol.Awaiting));
            return;
        }

        Confirmed(a);
        a.Unsol.Awaiting = false;
        a.Unsol.Retries = 0;
        a.Unsol.ReadSinceSent = false;
        a.Unsol.Forget();

        if (!a.Unsol.NullConfirmed)
        {
            // The master has acknowledged our existence; data may now flow.
            a.Unsol.NullConfirmed = true;
            a.Log.Log(Dnp3LogLevel.Debug, "null unsolicited response confirmed");
            return;
        }

        var n = a.Events.Confirm();
        a.Log.Log(Dnp3LogLevel.Debug, "unsolicited events confirmed", ("count", n));
    }
}
