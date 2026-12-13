using System.Numerics;
using Meitou.Networking;
using Meitou.Networking.VNext;

namespace Meitou.Tests.NetworkingNext;

/// <summary>
/// Exercises the production scheduler, wire data and selective control feedback with an independent clock.
/// </summary>
public sealed class MotionDeltaTests
{
    readonly MotionReceiver _receiver = new(1, 1);
    readonly BandwidthScheduler _scheduler;
    readonly MotionReplicationProducer _producer;
    TimeSpan _now;
    ulong _tick;

    public MotionDeltaTests()
    {
        _scheduler = new(() => _now);
        _scheduler.RegisterPeer(1);
        _producer = new(_scheduler, 1, 1, 1, 1, () => _now);
    }

    static MotionRecord Root(uint revision) => new(7, 1, revision, new(revision, 0, 0), new(32, 0, 0), 0, MotionFlags.Moving, 0);

    byte[] Send(params MotionRecord[] roots)
    {
        _now += TimeSpan.FromMilliseconds(50);
        _tick++;
        foreach (var root in roots) _producer.Capture(1, 1, _tick, root, MotionRelevance.Interactive, _tick);
        _producer.Pump(_tick, _tick, 1f / 32);
        Assert.True(_scheduler.TryAdmit(out var send));
        _scheduler.CompleteSend(send!);
        return send!.Payload;
    }

    WireFrame Feedback()
    {
        WireFrame? ack = null;
        _receiver.Flush(frame => { ack = frame; return true; });
        return Assert.IsType<WireFrame>(ack);
    }

    void Confirm() => _producer.AcknowledgeMotion(Feedback());

    static void EqualBits(MotionRecord expected, MotionRecord actual)
    {
        var header = new MotionHeader(1, 1, 1, 1);
        Assert.Equal(MotionDatagramCodec.Encode(new(header, [expected])), MotionDatagramCodec.Encode(new(header, [actual])));
    }

    [Fact]
    public void LossReorderingAndLateReceiptsNeverPromoteAnUnconfirmedRoot()
    {
        var first = Send(Root(1));
        _receiver.Decode(first);
        var ack = Feedback();
        _ = Send(Root(2));
        var third = Send(Root(3));
        Assert.False(third.AsSpan().StartsWith("MTD1"u8));
        _producer.AcknowledgeMotion(ack);
        var fourth = Send(Root(4));
        Assert.True(fourth.AsSpan().StartsWith("MTD1"u8));
        Assert.Null(new MotionReceiver(1, 1).Decode(fourth));
        EqualBits(Root(4), Assert.Single(_receiver.Decode(fourth)!.Records));
        _receiver.Decode(third);
        Confirm();
        _producer.AcknowledgeMotion(ack);
        _ = Send(Root(5));
        var sixth = Send(Root(6));
        var independent = new MotionReceiver(1, 1);
        independent.Decode(first);
        Assert.Null(independent.Decode(sixth));
        independent.Decode(fourth);
        EqualBits(Root(6), Assert.Single(independent.Decode(sixth)!.Records));
        EqualBits(Root(6), Assert.Single(independent.Decode(sixth)!.Records));
    }

    [Fact]
    public void ExactVelocityOmitsBytesAndResidualsPreserveAllFloatBits()
    {
        _receiver.Decode(Send(Root(1) with { Velocity = Vector3.Zero }));
        Confirm();
        var exact = Send(Root(2));
        EqualBits(Root(2), Assert.Single(_receiver.Decode(exact)!.Records));
        var perturbed = Root(3) with { Velocity = new(float.BitIncrement(32), 0, 0) };
        var withResidual = Send(perturbed);
        Assert.Equal(exact.Length + 2, withResidual.Length); // One revision residual and one velocity residual.
        EqualBits(perturbed, Assert.Single(_receiver.Decode(withResidual)!.Records));

        var other = Root(4) with
        {
            Velocity = new(float.BitIncrement(32), -0f, -3.25f),
            DrawYaw = BitConverter.Int32BitsToSingle(0x7fc00023),
            Yaw = -0f,
            Flags = MotionFlags.Moving | MotionFlags.Swimming
        };
        var residual = Send(other);
        Assert.True(residual.Length > exact.Length);
        EqualBits(other, Assert.Single(_receiver.Decode(residual)!.Records));
        for (int length = 4; length < residual.Length; length++)
            Assert.Throws<InvalidDataException>(() => _receiver.Decode(residual.AsMemory(0, length)));
        Assert.Throws<InvalidDataException>(() => _receiver.Decode(new ReadOnlyMemory<byte>([.. residual, 0])));
    }

    [Fact]
    public void LostFinalDeltaStillGetsAnIndependentIdleRefresh()
    {
        _receiver.Decode(Send(Root(1)));
        Confirm();
        var lost = Send(Root(2));
        Assert.True(lost.AsSpan().StartsWith("MTD1"u8));
        _now += TimeSpan.FromSeconds(1);
        EqualBits(Root(2), Assert.Single(MotionDatagramCodec.Decode(Send(Root(2))).Records));
    }

    [Fact]
    public void DuplicateSequenceCannotChangeABasisOrAcknowledgeFuturePackets()
    {
        var first = _receiver.Decode(Send(Root(1)))!;
        var conflict = MotionDatagramCodec.Encode(first with { Records = [Root(2)] });
        Assert.Throws<InvalidDataException>(() => _receiver.Decode(conflict));
        var ack = Feedback();
        var invalid = ack.Payload.ToArray();
        invalid[0]++;
        Assert.Throws<InvalidDataException>(() => _producer.AcknowledgeMotion(ack with { Payload = invalid }));
        _producer.AcknowledgeMotion(ack);
        EqualBits(Root(2), Assert.Single(_receiver.Decode(Send(Root(2)))!.Records));
    }

    [Fact]
    public void OldViewsAndReenteredEntitiesCannotBorrowAPreviousGeneration()
    {
        _receiver.Decode(Send(Root(1)));
        var ack = Feedback();
        _producer.Withdraw(7, 1);
        var fresh = Root(1) with { InterestGeneration = 2, Position = Vector3.One };
        var packet = Send(fresh);
        _producer.AcknowledgeMotion(ack);
        var updated = Root(2) with { InterestGeneration = 2 };
        EqualBits(updated, Assert.Single(MotionDatagramCodec.Decode(Send(updated)).Records));
        Assert.Null(new MotionReceiver(1, 2).Decode(packet));
        _producer.BeginEpoch(1, 2);
        _producer.AcknowledgeMotion(ack);
        _producer.Capture(1, 2, 1, Root(1), MotionRelevance.Controlled, 1);
        _producer.Pump(1, 1);
        Assert.True(_scheduler.TryAdmit(out var send));
        Assert.Equal(2UL, MotionDatagramCodec.Decode(send!.Payload).Header.ViewEpoch);
        _scheduler.CompleteSend(send);
    }

    [Fact]
    public void ExpiredBasesReturnToAbsoluteAndCannotAliasWrappedSlots()
    {
        _receiver.Decode(Send(Root(1)));
        Confirm();
        for (uint revision = 2; revision < 128; revision++) Send(Root(revision));
        var delayed = Send(Root(128));
        Assert.True(delayed.AsSpan().StartsWith("MTD1"u8));
        var current = Send(Root(129));
        EqualBits(Root(129), Assert.Single(MotionDatagramCodec.Decode(current).Records));
        _receiver.Decode(current);
        EqualBits(Root(128), Assert.Single(_receiver.Decode(delayed)!.Records));
        for (uint revision = 130; revision <= 257; revision++) current = Send(Root(revision));
        _receiver.Decode(current);
        Assert.Null(_receiver.Decode(delayed));
        Confirm();
        var recovered = Send(Root(258));
        Assert.True(recovered.AsSpan().StartsWith("MTD1"u8));
        EqualBits(Root(258), Assert.Single(_receiver.Decode(recovered)!.Records));
    }

    [Fact]
    public void MixedNewAndConfirmedRootsSurviveSlotChangesAndCoalescedFeedback()
    {
        var roots = Enumerable.Range(1, 32).Select(i => Root(1) with { EntityId = (ulong)i, Position = new(i * 17, i, i * 4) }).ToArray();
        _receiver.Decode(Send(roots));
        _receiver.Flush(_ => false);
        Confirm();
        _producer.Withdraw(1, 1);
        var moving = roots.Skip(1).Select(r => r with { Revision = 2, Position = r.Position + Vector3.UnitX }).ToList();
        moving.Add(Root(1) with { EntityId = 33 });
        var bytes = Send(moving.ToArray());
        Assert.True(bytes.AsSpan().StartsWith("MTD1"u8));
        var packet = _receiver.Decode(bytes)!;
        Assert.Equal(32, packet.Records.Count);
        foreach (var root in packet.Records) EqualBits(moving.Single(m => m.EntityId == root.EntityId), root);
    }
}
