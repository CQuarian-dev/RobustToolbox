/*
 * SCM - This file is licensed under AGPLv3
 * Copyright (c) 2026 SCM Contributors
 * See AGPLv3.txt for details.
 */
using System.Buffers;
using System.Net;
using System.Reflection;
using System.Threading.Channels;
using Lidgren.Network;
using Moq;
using NUnit.Framework;
using Robust.Shared.Log;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages.Transfer;
using Robust.Shared.Network.Transfer;
using Robust.Shared.Profiling;

namespace Robust.UnitTesting.Server.Network;

// SCM-start
public sealed class TransferDisconnectTest : RobustIntegrationTest
{
    [Test]
    public async Task FailedSendStopsOnlyTheAffectedTransfer()
    {
        var server = StartServer();
        await server.WaitIdleAsync();
        var manager = (BaseTransferManager) server.ResolveDependency<ITransferManager>();
        var lost = MakeChannel();
        var healthy = MakeChannel();
        using var first = new TransferImplLidgren(server.Log, lost.Object, manager, server.NetMan);
        using var second = new TransferImplLidgren(server.Log, healthy.Object, manager, server.NetMan);

        // A genuine Lidgren connection with no live peer. Use its internal constructor to avoid
        // binding a socket or relying on timing a disconnect between two consecutive sends.
        var peer = new NetPeer(new NetPeerConfiguration("transfer-test"));
        var offline = (NetConnection) Activator.CreateInstance(typeof(NetConnection),
            BindingFlags.Instance | BindingFlags.NonPublic, null,
            new object[] { peer, new IPEndPoint(IPAddress.Loopback, 1) }, null)!;
        NetSendResult? failure = null;
        lost.Setup(c => c.SendMessage(It.IsAny<NetMessage>())).Callback<NetMessage>(message =>
        {
            var packet = peer.CreateMessage();
            message.WriteToBuffer(packet, null!);
            var result = offline.SendMessage(packet, message.DeliveryMethod, message.SequenceChannel);
            failure = result;
            NetManager.HandleLidgrenSendResult(true, message, result);
        });

        async Task Send(TransferImplLidgren transfer)
        {
            await using var stream = transfer.StartTransfer(new TransferStartInfo { MessageKey = "test" });
            await stream.WriteAsync(new byte[BaseTransferImpl.BufferSize * 4]);
        }

        Assert.That(async () => await Send(first), Throws.TypeOf<InvalidOperationException>());
        Assert.That(failure, Is.EqualTo(NetSendResult.FailedNotConnected));
        Assert.That(lost.Object.IsConnected, Is.True);
        Assert.That(first.IsConnected, Is.False);
        lost.Verify(c => c.SendMessage(It.IsAny<NetMessage>()), Times.Once);

        // Success, queueing, and a dropped packet must leave the other connection usable.
        var other = new MsgTransferData { Sender = second };
        Assert.That(NetManager.HandleLidgrenSendResult(true, other, NetSendResult.Sent), Is.True);
        Assert.That(NetManager.HandleLidgrenSendResult(true, other, NetSendResult.Queued), Is.True);
        Assert.That(NetManager.HandleLidgrenSendResult(true, other, NetSendResult.Dropped), Is.False);
        Assert.That(NetManager.HandleLidgrenSendResult(false, other, NetSendResult.FailedNotConnected), Is.False);
        await Send(second);
        healthy.Verify(c => c.SendMessage(It.IsAny<NetMessage>()), Times.AtLeast(2));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task DisconnectWhileWaitingForWindowIsAnIoFailure(bool failureBeforeStatusUpdate)
    {
        var server = StartServer();
        await server.WaitIdleAsync();
        var manager = (BaseTransferManager) server.ResolveDependency<ITransferManager>();
        var channel = MakeChannel(false);
        var other = MakeChannel(false);
        using var lost = new TransferImplLidgren(server.Log, channel.Object, manager, server.NetMan);
        using var active = new TransferImplLidgren(server.Log, other.Object, manager, server.NetMan);
        var pending = manager.WaitToSend(lost).AsTask();
        var unaffected = manager.WaitToSend(active).AsTask();
        Assert.That(pending.IsCompleted, Is.False);

        if (failureBeforeStatusUpdate)
        {
            var message = new MsgTransferData { Sender = lost };
            await Task.Run(() => NetManager.HandleLidgrenSendResult(true, message, NetSendResult.FailedNotConnected));
        }
        else
            channel.SetupGet(c => c.IsConnected).Returns(false);

        manager.FrameUpdate();
        Assert.That(async () => await pending.WaitAsync(TimeSpan.FromSeconds(5)), Throws.InstanceOf<IOException>());
        channel.Verify(c => c.SendMessage(It.IsAny<NetMessage>()), Times.Never);
        Assert.That(unaffected.IsCompleted, Is.False);
        other.Setup(c => c.CanSendImmediately(MsgTransferData.Method, MsgTransferData.Channel)).Returns(true);
        manager.FrameUpdate();
        await unaffected.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestCase(true, false)]
    [TestCase(true, true)]
    [TestCase(false, false)]
    public async Task EncryptionQueueClosesDuringFinalWrite(bool isServer, bool completeWithError)
    {
        var server = StartServer();
        await server.WaitIdleAsync();
        var manager = (BaseTransferManager) server.ResolveDependency<ITransferManager>();
        var channel = MakeChannel();
        var owner = isServer ? server.NetMan : Mock.Of<INetManager>(n => n.IsClient && !n.IsServer);
        channel.SetupGet(c => c.NetPeer).Returns(owner);
        using var transfer = new TransferImplLidgren(server.Log, channel.Object, manager, owner);

        // The header fills the queue. Close it only once the final payload is waiting for space.
        var queue = Channel.CreateBounded<NetMessage>(1);
        var blocked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var monitor = new NetManager.EncryptionQueueMonitor(Environment.CurrentManagedThreadId,
            Mock.Of<ISawmill>(), new ProfManager());
        channel.Setup(c => c.SendMessage(It.IsAny<NetMessage>())).Callback<NetMessage>(message =>
        {
            var pending = queue.Writer.WriteAsync(message);
            if (pending.IsCompletedSuccessfully)
                return;

            blocked.TrySetResult(!pending.IsCompleted);
            if (isServer)
                monitor.Wait(pending, message.GetType());
            else
                pending.AsTask().Wait();
        });

        var stream = transfer.StartTransfer(new TransferStartInfo { MessageKey = "test" });
        stream.WriteByte(42);
        var closing = Task.Run(async () => await stream.DisposeAsync());
        var timeout = TimeSpan.FromSeconds(5);
        var cause = completeWithError ? new IOException("queue failed") : null;
        try
        {
            Assert.That(await blocked.Task.WaitAsync(timeout), Is.True);
            Assert.That(closing.IsCompleted, Is.False);
        }
        finally
        {
            queue.Writer.TryComplete(cause);
        }

        if (isServer && !completeWithError)
        {
            var ex = Assert.ThrowsAsync<IOException>(async () => await closing.WaitAsync(timeout));
            Assert.That(ex!.InnerException, Is.TypeOf<ChannelClosedException>());
            Assert.That(transfer.IsConnected, Is.False);
            Assert.That(channel.Object.IsConnected, Is.True);

            var healthy = MakeChannel();
            using var other = new TransferImplLidgren(server.Log, healthy.Object, manager, server.NetMan);
            await using (var next = other.StartTransfer(new TransferStartInfo { MessageKey = "test" }))
                next.WriteByte(43);
            healthy.Verify(c => c.SendMessage(It.IsAny<NetMessage>()), Times.Exactly(2));
        }
        else
        {
            var ex = Assert.ThrowsAsync<AggregateException>(async () => await closing.WaitAsync(timeout));
            if (completeWithError)
                Assert.That(ex!.InnerException!.GetBaseException(), Is.SameAs(cause));
            else
                Assert.That(ex!.InnerException, Is.TypeOf<ChannelClosedException>());
            Assert.That(transfer.IsConnected, Is.True);
        }

        await stream.DisposeAsync();
        channel.Verify(c => c.SendMessage(It.IsAny<NetMessage>()), Times.Exactly(2));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task RepeatedCloseAfterSendFailureDoesNotRetry(bool asyncFirst)
    {
        var server = StartServer();
        await server.WaitIdleAsync();
        var manager = (BaseTransferManager) server.ResolveDependency<ITransferManager>();
        var channel = MakeChannel();
        using var transfer = new TransferImplLidgren(server.Log, channel.Object, manager, server.NetMan);
        var stream = transfer.StartTransfer(new TransferStartInfo { MessageKey = "test" });
        var error = new IOException("Final send failed");
        channel.Setup(c => c.SendMessage(It.IsAny<NetMessage>())).Throws(error);
        stream.WriteByte(42);

        if (asyncFirst)
        {
            var ex = Assert.ThrowsAsync<IOException>(async () => await stream.DisposeAsync());
            Assert.That(ex, Is.SameAs(error));
        }
        else
        {
            var ex = Assert.Throws<AggregateException>(() => stream.Dispose());
            Assert.That(ex!.InnerException, Is.SameAs(error));
        }

        Assert.That(stream.CanWrite, Is.False);
        await stream.DisposeAsync();
        stream.Dispose();
        Assert.That(() => stream.WriteByte(1), Throws.TypeOf<ObjectDisposedException>());
        Assert.That(async () => await stream.FlushAsync(), Throws.TypeOf<ObjectDisposedException>());
        channel.Verify(c => c.SendMessage(It.IsAny<NetMessage>()), Times.Once);
    }

    [Test]
    public async Task RepeatedCloseWhileWaitingForWindowFinishesOnlyOnce()
    {
        var server = StartServer();
        await server.WaitIdleAsync();
        var manager = (BaseTransferManager) server.ResolveDependency<ITransferManager>();
        var channel = MakeChannel(false);
        using var transfer = new TransferImplLidgren(server.Log, channel.Object, manager, server.NetMan);
        var stream = transfer.StartTransfer(new TransferStartInfo { MessageKey = "test" });
        stream.WriteByte(42);

        var closing = stream.DisposeAsync().AsTask();
        Assert.That(closing.IsCompleted, Is.False);
        Assert.That(stream.CanWrite, Is.False);
        await stream.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        channel.Setup(c => c.CanSendImmediately(MsgTransferData.Method, MsgTransferData.Channel)).Returns(true);
        manager.FrameUpdate();
        await closing.WaitAsync(TimeSpan.FromSeconds(5));
        stream.Dispose();
        channel.Verify(c => c.SendMessage(It.IsAny<NetMessage>()), Times.Exactly(2)); // Header and payload.
    }

    [Test]
    public async Task RepeatedCloseAfterPartialReadDoesNotReuseBuffer()
    {
        var server = StartServer();
        await server.WaitIdleAsync();
        var manager = (BaseTransferManager) server.ResolveDependency<ITransferManager>();
        var channel = MakeChannel();
        using var transfer = new TransferImplLidgren(server.Log, channel.Object, manager, server.NetMan);
        var received = new TaskCompletionSource<Stream>(TaskCreationOptions.RunContinuationsAsynchronously);
        await server.WaitPost(() => manager.RegisterTransferMessage("test", e => received.SetResult(e.DataStream)));
        channel.Setup(c => c.SendMessage(It.IsAny<NetMessage>())).Callback<NetMessage>(message =>
        {
            // As on the wire, the receiver owns a separate rented buffer.
            var data = ((MsgTransferData) message).Data;
            var copy = ArrayPool<byte>.Shared.Rent(data.Count);
            data.AsSpan().CopyTo(copy);
            transfer.ReceiveData(new MsgTransferData { Data = new ArraySegment<byte>(copy, 0, data.Count) });
        });

        var sender = transfer.StartTransfer(new TransferStartInfo { MessageKey = "test" });
        sender.Write(new byte[] { 42, 43 });
        sender.Dispose();
        Assert.That(sender.CanWrite, Is.False);
        await sender.DisposeAsync();
        Assert.That(async () => await sender.WriteAsync(new byte[] { 44 }), Throws.TypeOf<ObjectDisposedException>());
        Assert.That(() => sender.Flush(), Throws.TypeOf<ObjectDisposedException>());
        channel.Verify(c => c.SendMessage(It.IsAny<NetMessage>()), Times.Exactly(2));

        await server.WaitRunTicks(1);
        var reader = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(reader.ReadByte(), Is.EqualTo(42));
        reader.Dispose();
        Assert.That(reader.CanRead, Is.False);
        await reader.DisposeAsync();
        Assert.That(() => reader.ReadByte(), Throws.TypeOf<ObjectDisposedException>());
        Assert.That(async () => await reader.ReadAsync(new byte[1]), Throws.TypeOf<ObjectDisposedException>());
    }

    private static Mock<INetChannel> MakeChannel(bool ready = true)
    {
        var channel = new Mock<INetChannel>();
        channel.SetupGet(c => c.IsConnected).Returns(true);
        channel.Setup(c => c.CanSendImmediately(MsgTransferData.Method, MsgTransferData.Channel)).Returns(ready);
        return channel;
    }
}
// SCM-end
