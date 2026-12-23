// SharpDnp3 — a DNP3 (IEEE 1815-2012) implementation in C#.
// Copyright (C) 2026 Ricardo Olsen / DSC Systems
// Licensed under the GNU General Public License v3.0 or later.

using System.Buffers.Binary;
using SharpDnp3.App;
using SharpDnp3.Objects;

namespace SharpDnp3.Master;

/// <summary>
/// Decodes object headers into typed measurements and hands them to a handler.
/// </summary>
/// <remarks>
/// The headers a master must cope with come in two shapes: a contiguous index
/// range with no per-object prefix, which is how static data arrives, and a
/// count with a per-object index prefix, which is how events arrive because the
/// points that changed are not adjacent.
/// </remarks>
internal static class Dispatcher
{
    /// <summary>Group 110 carries static octet strings.</summary>
    private const byte GroupOctetString = 110;

    /// <summary>Group 111 carries octet string events.</summary>
    private const byte GroupOctetStringEvent = 111;

    /// <summary>
    /// Decodes one object header and hands the result to
    /// <paramref name="handler"/>.
    /// </summary>
    public static void Dispatch(IMasterHandler handler, ObjectHeader h, Context ctx)
    {
        var gv = GroupVar.GV(h.Group, h.Variation);
        if (h.Data.IsEmpty)
        {
            return;
        }

        if (h.Group is >= 85 and <= 88)
        {
            if (handler is IDatasetHandler datasetHandler)
            {
                var kind = h.Group == 88 ? Kind.Event : Kind.Static;
                var dinfo = new HeaderInfo { GV = gv, Kind = kind };
                if (h.Group == 86 && h.Variation == 2)
                {
                    datasetHandler.HandleDataset(dinfo, h.Data.ToArray());
                }
                else
                {
                    try
                    {
                        foreach (var value in FreeFormat.Objects(h))
                        {
                            datasetHandler.HandleDataset(dinfo, value.ToArray());
                        }
                    }
                    catch (MalformedException)
                    {
                        // A header whose objects cannot be walked delivers nothing.
                    }
                }
            }

            return;
        }

        // Octet strings are checked before the registry lookup, not after:
        // their length lives in the variation number, so there is no descriptor
        // row for g110v5 to find. Looking them up first would silently drop
        // every string a device reports.
        if (h.Group is GroupOctetString or GroupOctetStringEvent or 112 or 113)
        {
            DispatchOctetStrings(
                handler,
                h,
                new HeaderInfo { GV = gv, Kind = Kind.String },
                h.Group is GroupOctetStringEvent or 113);
            return;
        }

        if (h.Group is 13 or 43)
        {
            DispatchCommandEvents(handler, h, new HeaderInfo { GV = gv, Kind = Kind.CommandEvent });
            return;
        }

        if (!ObjectRegistry.TryLookup(gv, out var d))
        {
            return;
        }

        if (d.Measurement == PointType.Unknown)
        {
            // Objects that are not measurements still carry data a master may
            // have asked for. Each goes to an optional handler, so one that does
            // not care is not made to implement it.
            DispatchNonMeasurement(handler, h, d, new HeaderInfo { GV = gv, Kind = d.Kind });
            return;
        }

        var info = new HeaderInfo { GV = gv, Kind = d.Kind };

        if (d.Packed)
        {
            DispatchPacked(handler, h, d, info);
            return;
        }

        if (!d.TrySizeOctets(out var size) || size == 0)
        {
            return;
        }

        var prefixLen = 0;
        var p = h.Qualifier.IndexPrefix;
        if (p.IsIndex())
        {
            prefixLen = p.Octets();
        }

        switch (d.Measurement)
        {
            case PointType.Binary:
                ObjectRegistry.TryBinaryCodec(gv, out var bc);
                handler.HandleBinary(info, DecodeRun(h, size, prefixLen, ctx, bc.Parse));
                break;

            case PointType.DoubleBitBinary:
                ObjectRegistry.TryDoubleBitCodec(gv, out var dc);
                handler.HandleDoubleBit(info, DecodeRun(h, size, prefixLen, ctx, dc.Parse));
                break;

            case PointType.Counter:
                ObjectRegistry.TryCounterCodec(gv, out var cc);
                handler.HandleCounter(info, DecodeRun(h, size, prefixLen, ctx, cc.Parse));
                break;

            case PointType.FrozenCounter:
                ObjectRegistry.TryFrozenCounterCodec(gv, out var fc);
                handler.HandleFrozenCounter(info, DecodeRun(h, size, prefixLen, ctx, fc.Parse));
                break;

            case PointType.Analog:
                ObjectRegistry.TryAnalogCodec(gv, out var ac);
                if (handler is IFrozenAnalogHandler frozenAnalog && h.Group is 31 or 33)
                {
                    frozenAnalog.HandleFrozenAnalog(info, DecodeRun(h, size, prefixLen, ctx, ac.Parse));
                }
                else
                {
                    handler.HandleAnalog(info, DecodeRun(h, size, prefixLen, ctx, ac.Parse));
                }

                break;

            case PointType.BinaryOutputStatus:
                ObjectRegistry.TryBinaryOutputCodec(gv, out var boc);
                handler.HandleBinaryOutputStatus(info, DecodeRun(h, size, prefixLen, ctx, boc.Parse));
                break;

            case PointType.AnalogOutputStatus:
                ObjectRegistry.TryAnalogOutputCodec(gv, out var aoc);
                handler.HandleAnalogOutputStatus(info, DecodeRun(h, size, prefixLen, ctx, aoc.Parse));
                break;

            default:
                break;
        }
    }

    /// <summary>
    /// Walks the objects a header introduces, taking each index either from the
    /// range or from a per-object prefix.
    /// </summary>
    private static List<Indexed<T>> DecodeRun<T>(
        ObjectHeader h,
        int size,
        int prefixLen,
        Context ctx,
        ParseObject<T>? parse)
    {
        if (parse is null)
        {
            return [];
        }

        var count = (int)h.Count;
        var output = new List<Indexed<T>>(count);
        var data = h.Data.Span;

        var off = 0;
        for (var i = 0; i < count; i++)
        {
            if (off + prefixLen + size > data.Length)
            {
                // The framing layer already validated the header's arithmetic,
                // so this should not happen; stopping rather than indexing past
                // the buffer keeps a malformed peer from crashing the session.
                break;
            }

            var index = h.Range.IndexOf((uint)i);
            if (prefixLen > 0)
            {
                index = ReadPrefix(data[off..], prefixLen);
                off += prefixLen;
            }

            output.Add(new Indexed<T>(index, parse(data.Slice(off, size), ctx)));
            off += size;
        }

        return output;
    }

    /// <summary>
    /// Delivers the objects whose descriptor has no measurement type:
    /// time-and-interval (g50v4), analog deadbands (g34) and security statistics
    /// (g121, g122). Anything else of that kind is dropped.
    /// </summary>
    private static void DispatchNonMeasurement(
        IMasterHandler handler, ObjectHeader h, Descriptor d, HeaderInfo info)
    {
        if (!d.TrySizeOctets(out var size) || size == 0)
        {
            return;
        }

        var prefixLen = h.Qualifier.IndexPrefix.IsIndex() ? h.Qualifier.IndexPrefix.Octets() : 0;

        if (h.Group == 50 && h.Variation == 4 && handler is ITimeAndIntervalHandler times)
        {
            var values = DecodeRun<TimeAndInterval>(h, size, prefixLen, default, (b, _) => new TimeAndInterval(
                CommandObjects.ParseTime48(b),
                BinaryPrimitives.ReadUInt32LittleEndian(b[6..]),
                b[10]));
            if (values.Count > 0)
            {
                times.HandleTimeAndInterval(info, values);
            }
        }
        else if (h.Group == 34 && handler is IDeadbandHandler deadbands)
        {
            var variation = h.Variation;
            var values = DecodeRun<double>(h, size, prefixLen, default, (b, _) => variation switch
            {
                1 => BinaryPrimitives.ReadUInt16LittleEndian(b),
                2 => BinaryPrimitives.ReadUInt32LittleEndian(b),
                _ => BinaryPrimitives.ReadSingleLittleEndian(b),
            });
            if (values.Count > 0)
            {
                deadbands.HandleDeadband(info, values);
            }
        }
        else if (h.Group is 121 or 122 && handler is ISecurityStatisticHandler statistics)
        {
            var withTime = h.Group == 122 && h.Variation == 2;
            var values = DecodeRun<SecurityStatistic>(h, size, prefixLen, default, (b, _) => new SecurityStatistic(
                (Flags)b[0],
                BinaryPrimitives.ReadUInt16LittleEndian(b[1..]),
                BinaryPrimitives.ReadUInt32LittleEndian(b[3..]),
                withTime ? CommandObjects.ParseTime48(b[7..]) : default));
            if (values.Count > 0)
            {
                statistics.HandleSecurityStatistic(info, values);
            }
        }
    }

    /// <summary>
    /// Delivers group 13 and 43 objects to a handler that asks for them. They
    /// record controls that were operated, so a handler that does not implement
    /// <see cref="ICommandEventHandler"/> simply never sees them.
    /// </summary>
    private static void DispatchCommandEvents(IMasterHandler handler, ObjectHeader h, HeaderInfo info)
    {
        if (handler is not ICommandEventHandler ch || !CommandEventCodec.TrySize(h.Group, h.Variation, out var size))
        {
            return;
        }

        var prefixLen = h.Qualifier.IndexPrefix.IsIndex() ? h.Qualifier.IndexPrefix.Octets() : 0;
        var vals = DecodeRun<CommandEvent>(h, size, prefixLen, default, (b, _) =>
        {
            CommandEventCodec.TryParse(h.Group, h.Variation, b, out var e);
            return e;
        });
        if (vals.Count > 0)
        {
            ch.HandleCommandEvent(info, vals);
        }
    }

    /// <summary>
    /// Handles the bit-packed variations, whose unit of encoding is the range
    /// rather than the object.
    /// </summary>
    private static void DispatchPacked(
        IMasterHandler handler,
        ObjectHeader h,
        Descriptor d,
        HeaderInfo info)
    {
        var count = (int)h.Count;
        var start = h.Range.Start;
        var data = h.Data.Span;

        switch (d.Measurement)
        {
            case PointType.Binary:
            {
                var raw = new List<Binary>(count);
                PackedObjects.ParsePackedBinary(data, count, raw);
                var output = new List<Indexed<Binary>>(raw.Count);
                for (var i = 0; i < raw.Count; i++)
                {
                    output.Add(new Indexed<Binary>(start + (uint)i, raw[i]));
                }

                handler.HandleBinary(info, output);
                break;
            }

            case PointType.DoubleBitBinary:
            {
                var raw = new List<DoubleBitBinary>(count);
                PackedObjects.ParsePackedDoubleBit(data, count, raw);
                var output = new List<Indexed<DoubleBitBinary>>(raw.Count);
                for (var i = 0; i < raw.Count; i++)
                {
                    output.Add(new Indexed<DoubleBitBinary>(start + (uint)i, raw[i]));
                }

                handler.HandleDoubleBit(info, output);
                break;
            }

            case PointType.BinaryOutputStatus:
            {
                var raw = new List<BinaryOutputStatus>(count);
                PackedObjects.ParsePackedBinaryOutput(data, count, raw);
                var output = new List<Indexed<BinaryOutputStatus>>(raw.Count);
                for (var i = 0; i < raw.Count; i++)
                {
                    output.Add(new Indexed<BinaryOutputStatus>(start + (uint)i, raw[i]));
                }

                handler.HandleBinaryOutputStatus(info, output);
                break;
            }

            default:
                break;
        }
    }

    /// <summary>Decodes group 110 and 111 objects.</summary>
    /// <remarks>
    /// The variation is the string's length, which is why a range of strings of
    /// differing lengths arrives as several headers rather than one.
    /// </remarks>
    private static void DispatchOctetStrings(
        IMasterHandler handler,
        ObjectHeader h,
        HeaderInfo info,
        bool isEvent)
    {
        if (isEvent)
        {
            info = info with { Kind = Kind.Event };
        }

        var size = (int)h.Variation;
        if (size == 0)
        {
            // Variation zero means "any length" and appears only in requests.
            return;
        }

        var prefixLen = 0;
        var p = h.Qualifier.IndexPrefix;
        if (p.IsIndex())
        {
            prefixLen = p.Octets();
        }

        var count = (int)h.Count;
        var output = new List<Indexed<byte[]>>(count);
        var data = h.Data.Span;

        var off = 0;
        for (var i = 0; i < count; i++)
        {
            if (off + prefixLen + size > data.Length)
            {
                break;
            }

            var index = h.Range.IndexOf((uint)i);
            if (prefixLen > 0)
            {
                index = ReadPrefix(data[off..], prefixLen);
                off += prefixLen;
            }

            // Copied: the header aliases the session's receive buffer, and a
            // handler that keeps the string would otherwise see it change.
            var v = data.Slice(off, size).ToArray();
            off += size;

            output.Add(new Indexed<byte[]>(index, v));
        }

        handler.HandleOctetString(info, output);
    }

    private static uint ReadPrefix(ReadOnlySpan<byte> buf, int width) => width switch
    {
        1 => buf[0],
        2 => (uint)(buf[0] | (buf[1] << 8)),
        4 => (uint)(buf[0] | (buf[1] << 8) | (buf[2] << 16) | (buf[3] << 24)),
        _ => 0,
    };
}
