using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Robust.Shared.Log;
using Robust.Shared.Network.Messages.Transfer;
using Robust.Shared.Utility;

namespace Robust.Shared.Network.Transfer;

internal sealed class TransferImplLidgren(
    ISawmill sawmill,
    INetChannel channel,
    BaseTransferManager transferManager,
    INetManager netManager) : BaseTransferImpl(sawmill, transferManager, channel)
{
    private TaskCompletionSource? _serverInitTcs;

    // LuaM-start
    // Lidgren's public connection status can lag behind its send result until the next packet pump.
    // The encryption worker reports failures to the transfer belonging to this connection only.
    private volatile bool _disconnected;
    internal bool IsConnected => !_disconnected && Channel.IsConnected;
    internal bool CanSendImmediately => Channel.CanSendImmediately(MsgTransferData.Method, MsgTransferData.Channel);
    internal void MarkDisconnected() => _disconnected = true;
    // LuaM-end

    private (TransferFlags Flags, long TransferId, ChannelWriter<ArraySegment<byte>> Channel)? _parsedHeader;

    public override Task ServerInit()
    {
        var initMsg = new MsgTransferInit();

        netManager.ServerSendMessage(initMsg, Channel);

        _serverInitTcs = new TaskCompletionSource();
        return _serverInitTcs.Task;
    }

    public override Task ClientInit(CancellationToken cancel)
    {
        var initMsg = new MsgTransferAckInit();

        netManager.ClientSendMessage(initMsg);

        return Task.CompletedTask;
    }

    public override Stream StartTransfer(TransferStartInfo startInfo)
    {
        var id = Interlocked.Increment(ref OutgoingIdCounter);

        return new SendStream(this, id, startInfo.MessageKey); // LuaM
    }

    // We can't meaningfully communicate backpressure into Lidgren so this is our only option.
    protected override bool BoundedChannel => false;

    public void ReceiveInitAck()
    {
        _serverInitTcs?.TrySetResult();
    }

    public void ReceiveData(MsgTransferData data)
    {
        DebugTools.Assert(data.Data.Array != null);

        BaseTransferManager.ReceivedDataMetrics.Inc(data.Data.Count);

        // Header message
        if (!_parsedHeader.HasValue)
        {
            HandleHeaderReceived(data.Data, out var flags, out var transferId, out var channel);
            ArrayPool<byte>.Shared.Return(data.Data.Array);

            if ((flags & TransferFlags.HasData) == 0)
                HandlePostData(flags, transferId, channel);
            else
                _parsedHeader = (flags, transferId, channel);

            return;
        }

        // Data message

        {
            var (flags, transferId, channel) = _parsedHeader.Value;

            _parsedHeader = null;

            channel.WriteAsync(data.Data).AsTask().Wait();

            HandlePostData(flags, transferId, channel);
        }
    }

    private sealed class SendStream : ChunkedSendStream
    {
        // LuaM-start
        private readonly TransferImplLidgren _transfer;

        public SendStream(TransferImplLidgren parent, long id, string key) : base(parent, id, key)
        {
            _transfer = parent;
        }
        // LuaM-end

        protected override async ValueTask SendChunkAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            // LuaM-start
            if (!_transfer.IsConnected)
                throw new InvalidOperationException("Channel is disconnected");

            await Parent.Parent.WaitToSend(_transfer);
            if (!_transfer.IsConnected)
                throw new InvalidOperationException("Channel is disconnected");

            BaseTransferManager.SentDataMetrics.Inc(buffer.Count);
            var msgData = new MsgTransferData
            {
                Data = buffer,
                Sender = _transfer
            };

            // Disconnect can complete the encryption queue while this write is waiting for space.
            try
            {
                _transfer.Channel.SendMessage(msgData);
            }
            catch (AggregateException e) when (e.InnerExceptions is [ChannelClosedException { InnerException: null } closed]
                                               && _transfer.Channel.NetPeer.IsServer)
            {
                _transfer.MarkDisconnected();
                throw new IOException("Transfer encryption queue closed", closed);
            }
            // LuaM-end
        }
    }
}
