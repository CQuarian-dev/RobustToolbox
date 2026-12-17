using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Robust.Shared.Collections;

namespace Robust.Shared.Network.Transfer;

internal abstract partial class BaseTransferManager
{
    // LuaM-start
    // Keep the transfer identity so a worker's FailedNotConnected also wakes a blocked writer
    // on the next frame, even before Lidgren publishes the channel status to the main thread.
    private readonly Lock _waitingSendChannelLock = new();
    private readonly Dictionary<TransferImplLidgren, TaskCompletionSource> _waitingSendChannels = [];
    private ValueList<(TransferImplLidgren, TaskCompletionSource)> _sendChannelQueue;

    public void FrameUpdate()
    {
        lock (_waitingSendChannelLock)
        {
            foreach (var (transfer, tcs) in _waitingSendChannels)
            {
                if (!transfer.IsConnected || transfer.CanSendImmediately)
                    _sendChannelQueue.Add((transfer, tcs));
            }

            // Remove BEFORE dispatching any TCSes, so we don't try to add to the list from a callback.
            foreach (var (transfer, _) in _sendChannelQueue)
            {
                _waitingSendChannels.Remove(transfer);
            }
        }

        foreach (var (transfer, tcs) in _sendChannelQueue)
        {
            if (!transfer.IsConnected)
                tcs.TrySetException(new NetChannelClosedException("Channel closed"));
            else
                tcs.TrySetResult();
        }

        _sendChannelQueue.Clear();
    }

    public async ValueTask WaitToSend(TransferImplLidgren transfer)
    {
        if (transfer.CanSendImmediately)
            return;

        TaskCompletionSource tcs;
        lock (_waitingSendChannelLock)
        {
            ref var tcsSlot = ref CollectionsMarshal.GetValueRefOrAddDefault(_waitingSendChannels, transfer, out _);
            tcsSlot ??= new TaskCompletionSource();
            tcs = tcsSlot;
        }

        await tcs.Task;
    }

    // LuaM-end

    // LuaM - A closed transfer is an I/O failure handled by the resource sender.
    private sealed class NetChannelClosedException(string message) : System.IO.IOException(message);
}
