using System;
using System.Diagnostics; // LuaM
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Lidgren.Network;
// LuaM-start
using Robust.Shared.Log;
using Robust.Shared.Network.Messages.Transfer;
using Robust.Shared.Profiling;
using GameTick = Robust.Shared.Timing.GameTick;
// LuaM-end

namespace Robust.Shared.Network;

public sealed partial class NetManager
{
    // Encryption is relatively expensive, so we want to not do it on the main thread.
    // We can't *just* thread pool everything though, because most messages still require strict ordering guarantees.
    // For this reason, we create an "encryption channel" per player and use that to do encryption of ordered messages.

    private void SetupEncryptionChannel(NetChannel netChannel)
    {
        if (!_config.GetCVar(CVars.NetEncryptionThread))
            return;

        // We create the encryption channel even if the channel isn't encrypted.
        // This is to ensure consistency of behavior between local testing and production scenarios.

        var channel = Channel.CreateBounded<EncryptChannelItem>(
            new BoundedChannelOptions(_config.GetCVar(CVars.NetEncryptionThreadChannelSize))
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            });

        netChannel.EncryptionChannel = channel.Writer;
        netChannel.EncryptionChannelTask = Task.Run(async () =>
        {
            await EncryptionThread(channel.Reader, netChannel);
        });
    }

    private async Task EncryptionThread(ChannelReader<EncryptChannelItem> itemChannel, NetChannel netChannel)
    {
        await foreach (var item in itemChannel.ReadAllAsync())
        {
            try
            {
                CoreEncryptSendMessage(netChannel, item);
            }
            catch (Exception e)
            {
                _logger.Error($"Error while encrypting message for send on channel {netChannel}: {e}");
            }
        }
    }

    private void CoreSendMessage(
        NetChannel channel,
        NetMessage message)
    {
        if (!channel.IsConnected)
        {
            _logger.Error(
                $"Tried to send message \"{message}\" to disconnected channel {channel}\n{Environment.StackTrace}");
            return;
        }

        var packet = BuildMessage(message, channel);
        var method = message.DeliveryMethod;
        var seqChannel = message.SequenceChannel;

        LogSend(message, method, packet);

        var item = new EncryptChannelItem
        {
            Message = packet,
            Method = method,
            SequenceChannel = seqChannel,
            Owner = this,
            RobustMessage = message,
        };

        // If the message is ordered, we have to send it to the encryption channel.
        if (method is NetDeliveryMethod.ReliableOrdered
            or NetDeliveryMethod.ReliableSequenced
            or NetDeliveryMethod.UnreliableSequenced)
        {
            if (channel.EncryptionChannel is { } encryptionChannel)
            {
                var task = encryptionChannel.WriteAsync(item);
                if (!task.IsCompletedSuccessfully)
                {
                    // LuaM-start
                    if (EncryptionWaits is { } monitor)
                        monitor.Wait(task, message.GetType());
                    else
                        task.AsTask().Wait();
                    // LuaM-end
                }
            }
            else
            {
                CoreEncryptSendMessage(channel, item);
            }
        }
        else
        {
            if (Environment.CurrentManagedThreadId == _mainThreadId)
            {
                ThreadPool.UnsafeQueueUserWorkItem(
                    static state => CoreEncryptSendMessage(state.channel, state.item),
                    new
                    {
                        channel, item
                    },
                    preferLocal: true);
            }
            else
            {
                CoreEncryptSendMessage(channel, item);
            }
        }
    }

    private static void CoreEncryptSendMessage(NetChannel channel, EncryptChannelItem item)
    {
        channel.Encryption?.Encrypt(item.Message);

        var result = channel.Connection.Peer.SendMessage(item.Message, channel.Connection, item.Method, item.SequenceChannel);
        if (!HandleLidgrenSendResult(item.Owner.IsServer, item.RobustMessage, result)) // LuaM
        {
            // Logging stack trace here won't be useful as it'll likely be thread pooled on production scenarios.
            item.Owner._logger.Warning(
                $"Failed to send message {item.RobustMessage} to {channel} via Lidgren: {result}");
        }
    }

    // LuaM-start
    /* LuaCorp - Transfer recovery - Stop a server upload when Lidgren already lost the peer.
       This code is licensed under AGPLv3. See AGPLv3.txt */
    internal static bool HandleLidgrenSendResult(bool isServer, NetMessage message, NetSendResult result)
    {
        if (result is NetSendResult.Sent or NetSendResult.Queued)
            return true;

        if (isServer && result == NetSendResult.FailedNotConnected && message is MsgTransferData transfer)
            transfer.Sender?.MarkDisconnected();

        return false;
    }
    // LuaM-end

    // LuaM-start
    /* LuaCorp - Encryption queue stalls - Aggregate synchronous waits on the server thread.
       This code is licensed under AGPLv3. See AGPLv3.txt */
    internal EncryptionQueueMonitor? EncryptionWaits { get; private set; }

    internal sealed class EncryptionQueueMonitor(int mainThreadId, ISawmill log, ProfManager profiler)
    {
        private const int WarnMs = 100;
        private string? _phase;
        private int _count;
        private int _failures;
        private TimeSpan _total;
        private TimeSpan _max;
        private Type? _slowest;

        internal readonly struct Phase(EncryptionQueueMonitor monitor, GameTick tick) : IDisposable
        {
            public void Dispose() => monitor.EndPhase(tick);
        }

        internal Phase BeginPhase(string name, GameTick tick)
        {
            _phase = name;
            _count = _failures = 0;
            _total = _max = TimeSpan.Zero;
            _slowest = null;
            return new Phase(this, tick);
        }

        internal void Wait(ValueTask pending, Type message)
        {
            // ProfManager and the phase counters belong exclusively to the simulation thread.
            using ProfManager.GroupGuard? group =
                Environment.CurrentManagedThreadId == mainThreadId && _phase == "tick" && profiler.IsEnabled
                    ? profiler.Group("Server encryption wait")
                    : null;
            var start = Stopwatch.GetTimestamp();
            var failed = true;
            try
            {
                pending.AsTask().Wait();
                failed = false;
            }
            finally
            {
                Record(message, Stopwatch.GetElapsedTime(start), failed);
            }
        }

        internal void Record(Type message, TimeSpan elapsed, bool failed)
        {
            var main = Environment.CurrentManagedThreadId == mainThreadId;
            if (!main || _phase == null)
            {
                if (failed || elapsed.TotalMilliseconds >= WarnMs)
                {
                    var thread = main ? "main outside loop" : "worker";
                    log.Warning($"Encryption queue blocked thread={thread} message={message.Name} wait={elapsed.TotalMilliseconds:F1} ms failed={failed}");
                }
                return;
            }

            _count++;
            _total += elapsed;
            if (failed)
                _failures++;
            if (_slowest == null || elapsed > _max)
            {
                _slowest = message;
                _max = elapsed;
            }
        }

        private void EndPhase(GameTick tick)
        {
            var phase = _phase;
            _phase = null;
            if (_total.TotalMilliseconds < WarnMs && _failures == 0)
                return;

            log.Warning($"Encryption queue blocked thread=main phase={phase} tick={tick} count={_count} " +
                        $"total={_total.TotalMilliseconds:F1} ms max={_max.TotalMilliseconds:F1} ms " +
                        $"message={_slowest?.Name} failures={_failures}");
        }
    }
    // LuaM-end

    private struct EncryptChannelItem
    {
        public required NetOutgoingMessage Message;
        public required NetDeliveryMethod Method;
        public required int SequenceChannel;
        public required NetMessage RobustMessage;
        public required NetManager Owner;
    }
}
