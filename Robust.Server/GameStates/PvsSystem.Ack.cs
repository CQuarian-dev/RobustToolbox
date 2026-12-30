using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Prometheus;
using Robust.Shared.Enums;
using Robust.Shared.GameObjects;
using Robust.Shared.Log;
using Robust.Shared.Player;
using Robust.Shared.Threading;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

// This partial class contains code relating to acknowledging game states received by clients.
internal sealed partial class PvsSystem
{
    /// <summary>
    ///     Invoked when a client ack message is received. Queues up for processing in parallel prior to sending game
    ///     state data.
    /// </summary>
    internal void OnClientAck(ICommonSession session, GameTick ackedTick)
    {
        DebugTools.Assert(ackedTick < _gameTiming.CurTick);
        if (!PlayerData.TryGetValue(session, out var sessionData))
            return;

        lock (PendingAcks)
        {
            if (ackedTick <= sessionData.LastReceivedAck)
                return;

            sessionData.LastReceivedAck = ackedTick;
            PendingAcks.Add(session);
        }
    }

    /// <summary>
    ///     Processes queued client acks in parallel
    /// </summary>
    private IParallelCompletion? ProcessQueuedAcks() // SCM
    {
        // SCM-start
        lock (PendingAcks)
        {
            if (PendingAcks.Count == 0)
                return null;

            // The list is cleared after the acknowledgement workers finish. // SCM
            foreach (var session in PendingAcks)
            {
                if (session.Status != SessionStatus.Disconnected)
                    _toAck.Add(GetOrNewPvsSession(session));
            }

            PendingAcks.Clear();
            if (_toAck.Count == 0)
                return null;
        }
        // SCM-end

        if (!_async)
        {
            using var _ = (_ackHistogram ??= Histogram.WithLabels("Process Acks")).NewTimer(); // SCM
            _parallelManager.ProcessNow(_ackJob, _ackJob.Count);
            return null;
        }

        return StartPvsJob(_stateWork, _ackJob, _ackJob.Count); // SCM
    }

    // SCM-start
    private sealed class PvsAckJob(PvsSystem pvs) : IParallelRobustJob
    {
        private readonly PvsSystem _pvs = pvs;
        public int BatchSize => 2;
        // SCM-end
        public int Count => _pvs._toAck.Count;

        public void Execute(int index)
        {
            try
            {
                _pvs.ProcessQueuedAck(_pvs._toAck[index]);
            }
            catch (Exception e)
            {
                _pvs.Log.Log(LogLevel.Error, e, $"Caught exception while processing PVS acks.");
            }
        }
    }

    // SCM-start
    private sealed class PvsChunkJob(PvsSystem pvs) : IParallelRobustJob
    {
        private readonly PvsSystem _pvs = pvs;
        public int BatchSize => 2;
        // SCM-end
        public int Count => _pvs._dirtyChunks.Count;

        public void Execute(int index)
        {
            try
            {
                _pvs.UpdateDirtyChunks(index);
            }
            catch (Exception e)
            {
                _pvs.Log.Log(LogLevel.Error, e, $"Caught exception while updating dirty PVS chunks.");
            }
        }
    }

    /// <summary>
    ///     Process a given client's queued ack.
    /// </summary>
    private void ProcessQueuedAck(PvsSession session)
    {
        var ackedTick = session.LastReceivedAck;
        List<PvsIndex>? ackedEnts;
        var fromOverflow = false; // SCM

        if (session.Overflow != null && session.Overflow.Value.Tick <= ackedTick)
        {
            var (overflowTick, overflowEnts) = session.Overflow.Value;
            session.Overflow = null;
            ackedEnts = overflowEnts;
            fromOverflow = true; // SCM

            // Even though the acked tick might be newer, we have no guarantee that the client received the cached tick,
            // so discard it unless they happen to be equal.
            if (overflowTick != ackedTick)
            {
                ReturnOverflowList(session, overflowEnts); // SCM
                return;
            }
        }
        else if (!session.PreviouslySent.TryGetValue(ackedTick, out ackedEnts))
            return;

        foreach (ref var intPtr in CollectionsMarshal.AsSpan(ackedEnts))
        {
            ref var data = ref session.DataMemory.GetRef(intPtr.Index);

            // Evicted since this state was sent: the client is deleting it, so there is nothing to ack.
            if (data.LastSeen == GameTick.Zero)
                continue;

            DebugTools.Assert(data.LastSeen >= ackedTick); // LastSent may equal ackedTick if the packet was sent reliably.
            data.EntityLastAcked = ackedTick;
        }

        // The client acked a tick. If they requested a full state, this ack happened some time after that, so we can safely set this to false
        session.RequestedFull = false;

        // SCM-start
        // Only the overflow entry has left the history. Keep normal entries for later ticks.
        if (fromOverflow)
            ReturnOverflowList(session, ackedEnts);
    }

    private void ReturnOverflowList(PvsSession session, List<PvsIndex> entities)
    {
        DebugTools.Assert(!session.PreviouslySent.Values.Contains(entities));
        // A gap in visibility updates can leave the previous list in use by the leave pass.
        if (!ReferenceEquals(session.LastSent?.PreviouslySent, entities))
            _entDataListPool.Return(entities);
    }
    // SCM-end
}
