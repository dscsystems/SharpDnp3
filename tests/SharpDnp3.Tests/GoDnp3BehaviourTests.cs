// SharpDnp3 — a DNP3 (IEEE 1815-2012) implementation in C#.
// Copyright (C) 2026 Ricardo Olsen / DSC Systems
// Licensed under the GNU General Public License v3.0 or later.
//
// Behaviours ported from go-dnp3: sparse indexes, a self-set clock, deadband
// reads, the management requests, command echo checks and cancellation.

using SharpDnp3.App;
using SharpDnp3.Master;
using SharpDnp3.Outstation;

namespace SharpDnp3.Tests;

public class GoDnp3BehaviourTests
{
    [Fact]
    public async Task SparseIndexesReportOnlyTheListedPoints()
    {
        await using var pair = new TestPair(configureOutstation: c =>
            c.Database.Indexes = new Dictionary<PointType, IReadOnlyList<ushort>>
            {
                [PointType.Binary] = [100, 2, 100],
            });
        await pair.WaitConnectedAsync();

        pair.Outstation.Update(db =>
        {
            db.UpdateBinary(100, new Binary(true, Flags.Online, default));
            db.UpdateBinary(3, new Binary(true, Flags.Online, default));
        });
        await pair.Master.IntegrityPollAsync();

        Assert.Equal([2u, 100u], pair.Handler.Read(h => h.Binaries.Keys.Order().ToArray()));
        Assert.True(pair.Handler.Read(h => h.Binaries[100].Value));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASynchronizedClockDoesNotAskForTheTime(bool synchronized)
    {
        await using var pair = new TestPair(configureOutstation: c => c.Clock.Synchronized = synchronized);
        await pair.WaitConnectedAsync();
        await pair.Master.IntegrityPollAsync();

        Assert.Equal(!synchronized, pair.Handler.Read(h => h.LastIin.Has(Iin.NeedTime)));
    }

    [Fact]
    public async Task DeadbandsCanBeReadBack()
    {
        await using var pair = new TestPair();
        await pair.WaitConnectedAsync();

        await pair.Master.WriteDeadbandAsync(new Dictionary<ushort, float> { [3] = 2.5f });
        await pair.Master.ScanAllAsync(34);

        Assert.Equal(2.5, pair.Handler.Read(h => h.Deadbands[3]));
    }

    [Fact]
    public async Task FreezeAndClearZeroesTheCounter()
    {
        await using var pair = new TestPair();
        await pair.WaitConnectedAsync();

        pair.Outstation.Update(db => db.UpdateCounter(1, new Counter(42, Flags.Online, default)));
        await pair.Master.FreezeAsync(new FreezeRequest { Clear = true });
        await pair.Master.IntegrityPollAsync();

        Assert.Equal(0u, pair.Handler.Read(h => h.Counters[1].Value));
    }

    [Fact]
    public async Task ManagementRequestsAreValidatedBeforeSending()
    {
        await using var pair = new TestPair();
        await pair.WaitConnectedAsync();

        await Assert.ThrowsAsync<BadConfigException>(
            () => pair.Master.FreezeAsync(new FreezeRequest { Interval = TimeSpan.FromSeconds(1) }));
        await Assert.ThrowsAsync<BadConfigException>(
            () => pair.Master.FreezeAsync(new FreezeRequest { Points = [PointSet.All(1)] }));
        await Assert.ThrowsAsync<BadConfigException>(
            () => pair.Master.FreezeAsync(new FreezeRequest { Clear = true, At = DateTimeOffset.UtcNow }));
        await Assert.ThrowsAsync<BadConfigException>(
            () => pair.Master.AssignClassAsync(Class.Class2, [PointSet.Range(30, 5, 1)]));
    }

    [Fact]
    public async Task AssignClassMovesAPointToAnotherClass()
    {
        await using var pair = new TestPair();
        await pair.WaitConnectedAsync();
        await pair.Master.IntegrityPollAsync();

        await pair.Master.AssignClassAsync(Class.Class3, [PointSet.Range(1, 0, 0)]);
        pair.Outstation.Update(db => db.UpdateBinary(0, new Binary(true, Flags.Online, default)));

        await pair.Master.ScanClassesAsync(Class.Class1);
        Assert.Equal(0, pair.Handler.Read(h => h.BinaryEvents.Count));
        await pair.Master.ScanClassesAsync(Class.Class3);
        Assert.Equal(1, pair.Handler.Read(h => h.BinaryEvents.Count));
    }

    [Fact]
    public async Task ACancelledRequestLeavesTheSessionUsable()
    {
        await using var pair = new TestPair();
        await pair.WaitConnectedAsync();

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => pair.Master.IntegrityPollAsync(cancelled.Token));

        await pair.Master.IntegrityPollAsync();
    }

    [Fact]
    public void AnEchoThatChangedTheCommandIsNotASuccess()
    {
        var sent = Command.LatchOn(4);
        var result = new CommandResult { Commands = [sent] };

        result.Check([new CommandEcho(sent.GV, sent.Index, sent.Data.ToArray())]);
        Assert.True(result.OK());

        var changed = sent.Data.ToArray();
        changed[0] ^= 0x01;
        result.Check([new CommandEcho(sent.GV, sent.Index, changed)]);
        Assert.False(result.OK());

        result.Check([new CommandEcho(sent.GV, sent.Index + 1, sent.Data.ToArray())]);
        Assert.False(result.OK());
    }
}
