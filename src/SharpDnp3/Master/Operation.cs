// SharpDnp3 — a DNP3 (IEEE 1815-2012) implementation in C#.
// Copyright (C) 2026 Ricardo Olsen / DSC Systems
// Licensed under the GNU General Public License v3.0 or later.

namespace SharpDnp3.Master;

/// <summary>
/// One caller's request, shared by every task it chains. The session loop runs
/// each task's callbacks under the operation's lock, so once
/// <see cref="Cancel"/> has returned nothing touches the caller's results or
/// buffers again.
/// </summary>
internal sealed class Operation
{
    private readonly Lock _gate = new();
    private bool _cancelled;

    // The request finished while still wanted, after which cancelling it has no
    // effect.
    private bool _settled;

    // Something has gone to the outstation.
    private bool _sent;

    /// <summary>
    /// Gives the request up, waiting for any callback in progress. Says whether
    /// anything had been sent, and whether the request had already finished, in
    /// which case its outcome stands and it is not cancelled.
    /// </summary>
    public (bool Sent, bool Settled) Cancel()
    {
        lock (_gate)
        {
            if (!_settled)
            {
                _cancelled = true;
            }

            return (_sent, _settled);
        }
    }

    /// <summary>
    /// Reports whether the request was cancelled. When it was not and
    /// <paramref name="final"/> is set, the request is finishing and can no
    /// longer be cancelled.
    /// </summary>
    public bool Settle(bool final)
    {
        lock (_gate)
        {
            if (final && !_cancelled)
            {
                _settled = true;
            }

            return _cancelled;
        }
    }

    public bool IsCancelled
    {
        get
        {
            lock (_gate)
            {
                return _cancelled;
            }
        }
    }

    /// <summary>Runs <paramref name="action"/> unless the request was cancelled, and says whether it ran.</summary>
    public bool WhileWanted(Action action)
    {
        lock (_gate)
        {
            if (_cancelled)
            {
                return false;
            }

            action();
            return true;
        }
    }

    /// <summary>Runs <paramref name="action"/> under the lock, cancelled or not.</summary>
    public void Locked(Action action)
    {
        lock (_gate)
        {
            action();
        }
    }

    /// <summary>Records that part of the request is going on the wire.</summary>
    public void MarkSent() => _sent = true;
}

/// <summary>Completes a task whose caller has given up.</summary>
internal sealed class AbandonedRequestException : Dnp3Exception
{
    public AbandonedRequestException()
        : base("master: request abandoned by its caller")
    {
    }
}
