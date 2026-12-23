// SharpDnp3 — a DNP3 (IEEE 1815-2012) implementation in C#.
// Copyright (C) 2026 Ricardo Olsen / DSC Systems
// Licensed under the GNU General Public License v3.0 or later.

using SharpDnp3.App;
using SharpDnp3.Objects;

namespace SharpDnp3.Master;

/// <summary>
/// Names the points a request acts on: every point of a group, or a contiguous
/// index range of it. Make one with <see cref="All"/> or <see cref="Range"/>;
/// the default value names nothing and is refused.
/// </summary>
public readonly record struct PointSet
{
    /// <summary>The static object group.</summary>
    public byte Group { get; private init; }

    /// <summary>The first index of a range.</summary>
    public ushort Start { get; private init; }

    /// <summary>The last index of a range.</summary>
    public ushort Stop { get; private init; }

    /// <summary>Whether every point of the group is named.</summary>
    public bool IsAll { get; private init; }

    /// <summary>
    /// Names every point of a static object group, such as 20 for counters or
    /// 30 for analog inputs.
    /// </summary>
    public static PointSet All(byte group) => new() { Group = group, IsAll = true };

    /// <summary>Names the points of a static object group from start to stop, both included.</summary>
    public static PointSet Range(byte group, ushort start, ushort stop) =>
        new() { Group = group, Start = start, Stop = stop };

    internal void Check()
    {
        if (Group == 0)
        {
            throw new BadConfigException("master: dnp3: invalid configuration: a point set without a group");
        }

        if (Start > Stop)
        {
            throw new BadConfigException(
                $"master: dnp3: invalid configuration: start {Start} above stop {Stop}");
        }
    }

    internal ObjectHeader Header() => IsAll
        ? FragmentFactory.ReadAllObjects(Group, 0)
        : FragmentFactory.ReadRange(Group, 0, Start, Stop);
}

/// <summary>Describes a freeze for <see cref="MasterSession.FreezeAsync"/>.</summary>
public sealed record FreezeRequest
{
    /// <summary>
    /// The counters (group 20) and analog inputs (group 30) to freeze. None
    /// means every counter.
    /// </summary>
    public IReadOnlyList<PointSet> Points { get; init; } = [];

    /// <summary>
    /// Also zeroes the running values once they are frozen. It cannot be
    /// combined with <see cref="At"/>: there is no function code for it.
    /// </summary>
    public bool Clear { get; init; }

    /// <summary>When to freeze. Null freezes at once.</summary>
    public DateTimeOffset? At { get; init; }

    /// <summary>Repeats a freeze made with <see cref="At"/>. Zero freezes once.</summary>
    public TimeSpan Interval { get; init; }

    /// <summary>
    /// Uses the function code that asks for no response. Nothing comes back, so
    /// a refusal goes unnoticed; it is meant above all for broadcasts.
    /// </summary>
    public bool NoReply { get; init; }
}

public sealed partial class MasterSession
{
    // The interval counts whole milliseconds on the wire, and zero means the
    // freeze does not repeat.
    private static void CheckFreezeInterval(TimeSpan interval)
    {
        if (interval < TimeSpan.Zero || interval.Ticks % TimeSpan.TicksPerMillisecond != 0 ||
            interval.TotalMilliseconds > uint.MaxValue)
        {
            throw new BadConfigException($"master: dnp3: invalid configuration: freeze interval {interval}");
        }
    }

    /// <summary>
    /// Moves points to an event class, with ASSIGN_CLASS. The class is one of
    /// <see cref="Class.Class1"/>, <see cref="Class.Class2"/> and
    /// <see cref="Class.Class3"/>, or <see cref="Class.None"/> (equally
    /// <see cref="Class.Class0"/>) to stop the points raising events.
    /// </summary>
    /// <remarks>An outstation that refuses part of the request may have applied the rest.</remarks>
    public Task AssignClassAsync(
        Class cls, IReadOnlyList<PointSet> points, CancellationToken cancellationToken = default)
    {
        byte variation = cls switch
        {
            Class.None or Class.Class0 => 1,
            Class.Class1 => 2,
            Class.Class2 => 3,
            Class.Class3 => 4,
            _ => throw new BadConfigException(
                "master: dnp3: invalid configuration: points belong to one event class"),
        };
        ArgumentNullException.ThrowIfNull(points);
        if (points.Count == 0)
        {
            throw new BadConfigException("master: dnp3: invalid configuration: no points to assign");
        }

        var headers = PointHeaders(points);
        headers.Insert(0, FragmentFactory.ReadAllObjects(60, variation));
        return RunCheckedAsync(
            "assign class", RequestTask("assign-class", FuncCode.AssignClass, headers), cancellationToken);
    }

    /// <summary>
    /// Asks the outstation to freeze counters, analog inputs or both: now or at
    /// a time, with or without a response. Read the frozen counters (group 21)
    /// or frozen analog inputs (group 31) to collect the result.
    /// </summary>
    public Task FreezeAsync(FreezeRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var points = request.Points.Count == 0 ? [PointSet.All(20)] : request.Points;
        var headers = PointHeaders(points);
        if (points.Any(p => p.Group is not (20 or 30)))
        {
            throw new BadConfigException(
                "master: dnp3: invalid configuration: only counters (20) and analog inputs (30) can be frozen");
        }

        MasterTask t;
        if (request.At is not { } at)
        {
            if (request.Interval != TimeSpan.Zero)
            {
                throw new BadConfigException(
                    "master: dnp3: invalid configuration: a freeze interval needs a first time");
            }

            var fc = (request.Clear, request.NoReply) switch
            {
                (false, false) => FuncCode.ImmedFreeze,
                (false, true) => FuncCode.ImmedFreezeNR,
                (true, false) => FuncCode.FreezeClear,
                _ => FuncCode.FreezeClearNR,
            };
            t = RequestTask("freeze-" + fc.ToDisplayString(), fc, headers, request.NoReply);
        }
        else
        {
            if (request.Clear)
            {
                throw new BadConfigException(
                    "master: dnp3: invalid configuration: a freeze at a time cannot clear");
            }

            CheckFreezeInterval(request.Interval);
            var data = new List<byte>(10);
            CommandObjects.AppendTime48(data, Timestamp.Now(at));
            var ms = (uint)request.Interval.TotalMilliseconds;
            data.AddRange([(byte)ms, (byte)(ms >> 8), (byte)(ms >> 16), (byte)(ms >> 24)]);
            headers.Insert(0, new ObjectHeader
            {
                Group = 50,
                Variation = 2,
                Qualifier = Qualifier.Make(IndexPrefix.None, RangeSpec.Count8),
                Range = new ObjectRange { Spec = RangeSpec.Count8, Count = 1 },
                Data = data.ToArray(),
            });
            var fc = request.NoReply ? FuncCode.FreezeAtTimeNR : FuncCode.FreezeAtTime;
            t = RequestTask("freeze-at-time", fc, headers, request.NoReply);
        }

        return request.NoReply
            ? RunTaskAsync(t, cancellationToken)
            : RunCheckedAsync("freeze", t, cancellationToken);
    }

    /// <summary>
    /// Asks the outstation to set data back to its initial values, with
    /// INITIALIZE_DATA. No points sends the request without objects, which
    /// leaves the choice of data to the device.
    /// </summary>
    /// <remarks>
    /// This and the other management requests below act on the device rather
    /// than on the protocol, so what they do is the device's to define, and many
    /// devices support none: that comes back as
    /// <see cref="NotSupportedByPeerException"/>.
    /// </remarks>
    public Task InitializeDataAsync(
        IReadOnlyList<PointSet>? points = null, CancellationToken cancellationToken = default) =>
        RunCheckedAsync(
            "initialize data",
            RequestTask("initialize-data", FuncCode.InitializeData, PointHeaders(points ?? [])),
            cancellationToken);

    /// <summary>Asks the outstation to make the named applications ready to run.</summary>
    public Task InitializeApplicationAsync(
        IReadOnlyList<string> names, CancellationToken cancellationToken = default) =>
        ApplicationRequestAsync("initialize application", FuncCode.InitializeAppl, names, cancellationToken);

    /// <summary>Asks the outstation to start the named applications.</summary>
    public Task StartApplicationAsync(
        IReadOnlyList<string> names, CancellationToken cancellationToken = default) =>
        ApplicationRequestAsync("start application", FuncCode.StartAppl, names, cancellationToken);

    /// <summary>Asks the outstation to stop the named applications.</summary>
    public Task StopApplicationAsync(
        IReadOnlyList<string> names, CancellationToken cancellationToken = default) =>
        ApplicationRequestAsync("stop application", FuncCode.StopAppl, names, cancellationToken);

    /// <summary>
    /// Asks the outstation to store its running configuration in non-volatile
    /// memory, with SAVE_CONFIGURATION.
    /// </summary>
    public Task SaveConfigurationAsync(CancellationToken cancellationToken = default) =>
        RunCheckedAsync(
            "save configuration",
            RequestTask("save-configuration", FuncCode.SaveConfig, []),
            cancellationToken);

    /// <summary>
    /// Asks the outstation to put the named configuration files into use, with
    /// ACTIVATE_CONFIG. The files are ones the outstation already holds;
    /// <see cref="WriteFileAsync"/> puts one there.
    /// </summary>
    /// <returns>
    /// How long the device expects to need and a status for each file. Success
    /// means only that the request was accepted: look at the status codes for
    /// whether each file was. An outstation that answers without a group 91
    /// object gives an empty result.
    /// </returns>
    public async Task<ActivationResult> ActivateConfigurationAsync(
        IReadOnlyList<string> files, CancellationToken cancellationToken = default)
    {
        const string What = "activate configuration";
        var t = RequestTask(What, FuncCode.ActivateConfig, NameHeaders(What, 70, 8, files));
        var result = new ActivationResult();
        Exception? parseError = null;
        t.OnFragment = frag =>
        {
            foreach (var h in frag.Objects)
            {
                if (h.Group == 91 && h.Variation == 1)
                {
                    try
                    {
                        result = ActivationCodec.Parse(FreeFormat.FirstObject(h).Span);
                    }
                    catch (MalformedException ex)
                    {
                        parseError = ex;
                    }

                    return;
                }
            }
        };

        await RunCheckedAsync(What, t, cancellationToken).ConfigureAwait(false);
        return parseError is null
            ? result
            : throw new MalformedException($"master: {What}: {parseError.Message}");
    }

    private Task ApplicationRequestAsync(
        string what, FuncCode fc, IReadOnlyList<string> names, CancellationToken cancellationToken) =>
        RunCheckedAsync(what, RequestTask(what, fc, NameHeaders(what, 90, 1, names)), cancellationToken);

    private static List<ObjectHeader> PointHeaders(IReadOnlyList<PointSet> points)
    {
        var headers = new List<ObjectHeader>(points.Count + 1);
        foreach (var p in points)
        {
            p.Check();
            headers.Add(p.Header());
        }

        return headers;
    }

    // A list of names, each as one free-format object.
    private static List<ObjectHeader> NameHeaders(
        string what, byte group, byte variation, IReadOnlyList<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        if (names.Count == 0)
        {
            throw new BadConfigException($"master: dnp3: invalid configuration: {what} names nothing");
        }

        var headers = new List<ObjectHeader>(names.Count);
        foreach (var name in names)
        {
            if (string.IsNullOrEmpty(name))
            {
                throw new BadConfigException($"master: dnp3: invalid configuration: {what} with an empty name");
            }

            headers.Add(FreeFormat.Build(group, variation, System.Text.Encoding.UTF8.GetBytes(name)));
        }

        return headers;
    }

    private static MasterTask RequestTask(
        string name, FuncCode fc, IReadOnlyList<ObjectHeader> headers, bool noResponse = false) => new()
        {
            Name = name,
            FuncCode = fc,
            Priority = TaskPriority.Command,
            NoResponse = noResponse,
            Build = b =>
            {
                foreach (var h in headers)
                {
                    AddExt(b, h);
                }
            },
        };
}
