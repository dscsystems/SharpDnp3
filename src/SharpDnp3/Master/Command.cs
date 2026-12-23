// SharpDnp3 — a DNP3 (IEEE 1815-2012) implementation in C#.
// Copyright (C) 2026 Ricardo Olsen / DSC Systems
// Licensed under the GNU General Public License v3.0 or later.

using System.Globalization;
using System.Text;
using SharpDnp3.App;
using SharpDnp3.Objects;

namespace SharpDnp3.Master;

/// <summary>One control to issue at one point index.</summary>
/// <remarks>
/// Build one with <see cref="Crob"/> or one of the analog output constructors
/// rather than by hand: the encoding differs per variation, and the status
/// octet must be zero on the way out so the outstation's echo is what fills it
/// in.
/// </remarks>
public readonly record struct Command
{
    /// <summary>The point index to operate.</summary>
    public ushort Index { get; init; }

    internal GroupVar GV { get; init; }

    internal byte[] Data { get; init; }

    internal string Description { get; init; }

    /// <inheritdoc/>
    public override string ToString() =>
        string.Format(CultureInfo.InvariantCulture, "[{0}] {1}", Index, Description);

    /// <summary>
    /// Builds a control relay output block command — the one that operates
    /// breakers, reclosers and other discrete outputs.
    /// </summary>
    public static Command Crob(ushort index, ControlRelayOutputBlock c)
    {
        // Zero on the wire; the outstation fills it in.
        c = c with { Status = CommandStatus.Success };

        var data = new List<byte>(CommandObjects.CrobSize);
        CommandObjects.AppendCrob(data, c);

        return new Command
        {
            Index = index,
            GV = GroupVar.GV(12, 1),
            Data = [.. data],
            Description = c.ToString(),
        };
    }

    /// <summary>
    /// Builds a CROB that trips a breaker with a pulse of the given duration.
    /// </summary>
    public static Command Trip(ushort index, uint pulseMillis) => Crob(index, new ControlRelayOutputBlock
    {
        Code = ControlCode.PulseOn | ControlCode.Trip,
        Count = 1,
        OnTime = pulseMillis,
    });

    /// <summary>
    /// Builds a CROB that closes a breaker with a pulse of the given duration.
    /// </summary>
    public static Command Close(ushort index, uint pulseMillis) => Crob(index, new ControlRelayOutputBlock
    {
        Code = ControlCode.PulseOn | ControlCode.Close,
        Count = 1,
        OnTime = pulseMillis,
    });

    /// <summary>Builds the CROB that holds an output on.</summary>
    public static Command LatchOn(ushort index) => Crob(index, new ControlRelayOutputBlock
    {
        Code = ControlCode.LatchOn,
        Count = 1,
    });

    /// <summary>Builds the CROB that holds an output off.</summary>
    public static Command LatchOff(ushort index) => Crob(index, new ControlRelayOutputBlock
    {
        Code = ControlCode.LatchOff,
        Count = 1,
    });

    /// <summary>Builds a group 41 variation 2 setpoint.</summary>
    public static Command AnalogOutputInt16(ushort index, short v)
    {
        var data = new List<byte>(CommandObjects.AnalogOutput16Size);
        CommandObjects.AppendAnalogOutputInt16(data, new AnalogOutputInt16(v));
        return new Command
        {
            Index = index,
            GV = GroupVar.GV(41, 2),
            Data = [.. data],
            Description = string.Format(CultureInfo.InvariantCulture, "{0} (int16)", v),
        };
    }

    /// <summary>Builds a group 41 variation 1 setpoint.</summary>
    public static Command AnalogOutputInt32(ushort index, int v)
    {
        var data = new List<byte>(CommandObjects.AnalogOutput32Size);
        CommandObjects.AppendAnalogOutputInt32(data, new AnalogOutputInt32(v));
        return new Command
        {
            Index = index,
            GV = GroupVar.GV(41, 1),
            Data = [.. data],
            Description = string.Format(CultureInfo.InvariantCulture, "{0} (int32)", v),
        };
    }

    /// <summary>Builds a group 41 variation 3 setpoint.</summary>
    public static Command AnalogOutputFloat32(ushort index, float v)
    {
        var data = new List<byte>(CommandObjects.AnalogOutputFloatSize);
        CommandObjects.AppendAnalogOutputFloat32(data, new AnalogOutputFloat32(v));
        return new Command
        {
            Index = index,
            GV = GroupVar.GV(41, 3),
            Data = [.. data],
            Description = string.Format(CultureInfo.InvariantCulture, "{0} (float32)", v),
        };
    }

    /// <summary>Builds a group 41 variation 4 setpoint.</summary>
    public static Command AnalogOutputFloat64(ushort index, double v)
    {
        var data = new List<byte>(CommandObjects.AnalogOutputDoubleSize);
        CommandObjects.AppendAnalogOutputFloat64(data, new AnalogOutputFloat64(v));
        return new Command
        {
            Index = index,
            GV = GroupVar.GV(41, 4),
            Data = [.. data],
            Description = string.Format(CultureInfo.InvariantCulture, "{0} (float64)", v),
        };
    }
}

/// <summary>Reports what the outstation made of each command.</summary>
public sealed class CommandResult
{
    /// <summary>
    /// One status per command, in the order they were sent.
    /// </summary>
    public List<CommandStatus> Statuses { get; } = [];

    /// <summary>
    /// Echoes what was sent, so a caller logging a failure has the point index
    /// to hand.
    /// </summary>
    public IReadOnlyList<Command> Commands { get; init; } = [];

    /// <summary>The first way the echo differed from the request.</summary>
    private string? _mismatch;

    /// <summary>
    /// Fills in the result from what has been echoed so far, matching the echo
    /// to the request position by position. A command the echo does not account
    /// for is reported as UNDEFINED.
    /// </summary>
    internal void Check(IReadOnlyList<CommandEcho> echo)
    {
        Statuses.Clear();
        _mismatch = null;
        if (echo.Count == 0)
        {
            return;
        }

        for (var i = 0; i < Commands.Count; i++)
        {
            var c = Commands[i];
            var status = CommandStatus.Undefined;
            if (i >= echo.Count)
            {
                _mismatch ??= string.Format(CultureInfo.InvariantCulture, "index {0} was not echoed", c.Index);
            }
            else if (echo[i].GV != c.GV || echo[i].Index != c.Index || echo[i].Data.Length != c.Data.Length)
            {
                _mismatch ??= string.Format(
                    CultureInfo.InvariantCulture,
                    "the echo of index {0} is for a different object or point", c.Index);
            }
            else
            {
                var last = c.Data.Length - 1;
                status = (CommandStatus)echo[i].Data[last];

                // A refusal stands on its status. A success is only a success
                // for the command that was sent.
                if (status.OK() && !echo[i].Data.AsSpan(0, last).SequenceEqual(c.Data.AsSpan(0, last)))
                {
                    status = CommandStatus.Undefined;
                    _mismatch ??= string.Format(
                        CultureInfo.InvariantCulture, "the echo of index {0} changed the command", c.Index);
                }
            }

            Statuses.Add(status);
        }

        if (echo.Count > Commands.Count)
        {
            _mismatch ??= string.Format(
                CultureInfo.InvariantCulture,
                "{0} command objects echoed for {1} sent", echo.Count, Commands.Count);
        }
    }

    /// <summary>Reports whether every command succeeded.</summary>
    /// <remarks>
    /// A multi-command request can partially succeed, and treating that as
    /// success would tell an operator a breaker operated when it did not. For
    /// the same reason the echo must account for every command that was sent: an
    /// outstation that answers for only some of them, or for something else, has
    /// not confirmed the request.
    /// </remarks>
    public bool OK()
    {
        if (_mismatch is not null || Statuses.Count == 0 ||
            (Commands.Count > 0 && Statuses.Count != Commands.Count))
        {
            return false;
        }

        foreach (var s in Statuses)
        {
            if (!s.OK())
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Returns an exception describing the failures, or <see langword="null"/>
    /// if every command succeeded.
    /// </summary>
    public Dnp3Exception? Error()
    {
        if (OK())
        {
            return null;
        }

        if (Statuses.Count == 0)
        {
            return new Dnp3Exception("master: the outstation returned no command statuses");
        }

        var b = new StringBuilder();
        for (var i = 0; i < Statuses.Count; i++)
        {
            if (Statuses[i].OK())
            {
                continue;
            }

            if (b.Length > 0)
            {
                b.Append("; ");
            }

            var idx = i < Commands.Count ? Commands[i].Index : (ushort)0;
            b.Append(CultureInfo.InvariantCulture, $"index {idx}: {Statuses[i].ToDisplayString()}");
        }

        if (_mismatch is not null)
        {
            if (b.Length > 0)
            {
                b.Append("; ");
            }

            b.Append(_mismatch);
        }

        return new Dnp3Exception("master: command failed: " + b);
    }

    /// <summary>Throws if any command failed.</summary>
    public void ThrowIfFailed()
    {
        var err = Error();
        if (err is not null)
        {
            throw err;
        }
    }

    /// <inheritdoc/>
    public override string ToString()
    {
        var parts = new string[Statuses.Count];
        for (var i = 0; i < Statuses.Count; i++)
        {
            var idx = i < Commands.Count ? Commands[i].Index : (ushort)0;
            parts[i] = string.Format(
                CultureInfo.InvariantCulture, "[{0}]={1}", idx, Statuses[i].ToDisplayString());
        }

        return string.Join(' ', parts);
    }
}

/// <summary>Encodes command requests and decodes their echoes.</summary>
internal static class CommandCodec
{
    /// <summary>Appends the command objects to a request.</summary>
    /// <remarks>
    /// Commands sharing a group and variation are grouped into one header with
    /// per-object index prefixes, since the indexes being operated are rarely
    /// contiguous.
    /// </remarks>
    public static void BuildCommands(FragmentBuilder b, IReadOnlyList<Command> cmds)
    {
        for (var i = 0; i < cmds.Count;)
        {
            var gv = cmds[i].GV;

            var j = i;
            while (j < cmds.Count && cmds[j].GV == gv)
            {
                j++;
            }

            // A one-octet prefix (qualifier 0x17) cannot carry an index above
            // 255: narrowing it would operate a point 256 (or a multiple) lower
            // that may well exist. Any such index, or a run too long for a
            // one-octet count, moves the whole header to qualifier 0x28.
            var wide = j - i > byte.MaxValue;
            for (var k = i; k < j && !wide; k++)
            {
                wide = cmds[k].Index > byte.MaxValue;
            }

            var data = new List<byte>();
            for (var k = i; k < j; k++)
            {
                data.Add((byte)cmds[k].Index);
                if (wide)
                {
                    data.Add((byte)(cmds[k].Index >> 8));
                }

                data.AddRange(cmds[k].Data);
            }

            var prefix = wide ? IndexPrefix.Index2 : IndexPrefix.Index1;
            var spec = wide ? RangeSpec.Count16 : RangeSpec.Count8;
            var added = b.TryAddObject(new ObjectHeader
            {
                Group = gv.Group,
                Variation = gv.Variation,
                Qualifier = Qualifier.Make(prefix, spec),
                Range = new ObjectRange { Spec = spec, Count = (uint)(j - i) },
                Data = data.ToArray(),
            });

            if (!added)
            {
                throw AppParseStatus.FragmentTooLarge.ToException();
            }

            i = j;
        }
    }

    /// <summary>Reads the statuses out of an outstation's echo.</summary>
    public static void ParseCommandStatuses(Fragment frag, List<CommandStatus> output)
    {
        // The status is the last octet of every command object.
        foreach (var e in ParseCommandEcho(frag))
        {
            output.Add((CommandStatus)e.Data[^1]);
        }
    }

    /// <summary>Reads the command objects out of an outstation's echo.</summary>
    public static List<CommandEcho> ParseCommandEcho(Fragment frag)
    {
        var output = new List<CommandEcho>();
        foreach (var h in frag.Objects)
        {
            var gv = GroupVar.GV(h.Group, h.Variation);
            if (!ObjectRegistry.TryLookup(gv, out var d) || d.Kind != Kind.Command)
            {
                continue;
            }

            if (!d.TrySizeOctets(out var size) || size == 0)
            {
                continue;
            }

            var prefixLen = 0;
            var p = h.Qualifier.IndexPrefix;
            if (p.IsIndex())
            {
                prefixLen = p.Octets();
            }

            var data = h.Data.Span;
            var off = 0;
            for (uint n = 0; n < h.Count; n++)
            {
                if (off + prefixLen + size > data.Length)
                {
                    break;
                }

                long index = -1;
                if (prefixLen > 0)
                {
                    index = 0;
                    for (var k = prefixLen - 1; k >= 0; k--)
                    {
                        index = (index << 8) | data[off + k];
                    }
                }

                output.Add(new CommandEcho(gv, index, data.Slice(off + prefixLen, size).ToArray()));
                off += prefixLen + size;
            }
        }

        return output;
    }
}

/// <summary>One command object as an outstation echoed it.</summary>
/// <param name="GV">The group and variation.</param>
/// <param name="Index">The point, or -1 when the object carried no index prefix.</param>
/// <param name="Data">The object, status octet last.</param>
internal readonly record struct CommandEcho(GroupVar GV, long Index, byte[] Data);
