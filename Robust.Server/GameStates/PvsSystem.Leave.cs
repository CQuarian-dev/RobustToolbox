using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Prometheus;
using Robust.Shared.Enums;
using Robust.Shared.Log;
using Robust.Shared.Network.Messages;
using Robust.Shared.Player;
using Robust.Shared.Threading;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

// Partial class for handling entities leaving a player's pvs range.
internal sealed partial class PvsSystem
{
    private IParallelCompletion? _leaveTask; // SCM

    private void ProcessLeavePvs()
    {
        if (!CullingEnabled || _sessions.Length == 0)
            return;

        DebugTools.AssertNull(_leaveTask);

        if (_async)
        {
            _leaveTask = StartPvsJob(_leaveWork, _leaveJob, _leaveJob.Count); // SCM
            return;
        }

        using var _ = (_leaveHistogram ??= Histogram.WithLabels("Process Leave")).NewTimer(); // SCM
        _parallelMgr.ProcessNow(_leaveJob, _leaveJob.Count);
    }

    /// <summary>
    /// Figure out what entities are no longer visible to the client. These entities are sent reliably to the client
    /// in a separate net message. This has to be called after EntityData.LastSent is updated.
    /// </summary>
    private void ProcessLeavePvs(PvsSession session)
    {
        if (session.DisableCulling || session.Session.Status != SessionStatus.InGame)
            return;

        if (session.LastSent == null)
            return;

        var (toTick, lastSent) = session.LastSent.Value;

        foreach (var intPtr in CollectionsMarshal.AsSpan(lastSent))
        {
            ref var data = ref session.DataMemory.GetRef(intPtr.Index);
            if (data.LastSeen == toTick)
                continue;

            // A range-limited grid or map must never sit detached on a client, which can't re-attach a grid's
            // children. Delete it there instead; it is sent as new if a viewer comes back. The deletion first rides
            // in the next tick's state, so that is the eviction tick. What the client holds under it goes too, on the
            // main thread (EvictRootDescendants): this job runs while the next tick simulates.
            if (_rangeLimitedRoots.Contains(intPtr))
            {
                var evictTick = new GameTick(toTick.Value + 1);
                var root = IndexToNetEntity(intPtr);
                session.Evicted.Add((root, evictTick));
                session.EvictedRoots.Add(root);
                data = new PvsData { Evicted = evictTick };
                continue;
            }

            ref var meta = ref _metadataMemory.GetRef(intPtr.Index);
            if (meta.IsChunkEntity)
                session.LeftViewChunkEntities.Add(IndexToNetEntity(intPtr));
            else
                session.LeftView.Add(IndexToNetEntity(intPtr));

            data.LastLeftView = toTick;
        }

        if (session.LeftView.Count == 0 && session.LeftViewChunkEntities.Count == 0)
            return;

        var pvsMessage = new MsgStateLeavePvs
        {
            Entities = session.LeftView,
            ChunkEntities = session.LeftViewChunkEntities,
            Tick = toTick,
        };

        // PVS benchmarks use dummy sessions.
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (session.Session.Status == SessionStatus.InGame && session.Channel != null)
            _netMan.ServerSendMessage(pvsMessage, session.Channel);

        session.LeftView.Clear();
        session.LeftViewChunkEntities.Clear();
    }

    // SCM-start
    private sealed class PvsLeaveJob(PvsSystem pvs) : IParallelRobustJob
    {
        private readonly PvsSystem _pvs = pvs;
        public int BatchSize => 2;
        // SCM-end
        public int Count => _pvs._sessions.Length;


        public void Execute(int index)
        {
            try
            {
                _pvs.ProcessLeavePvs(_pvs._sessions[index]);
            }
            catch (Exception e)
            {
                _pvs.Log.Log(LogLevel.Error, e, $"Caught exception while processing pvs-leave messages.");
#if !EXCEPTION_TOLERANCE
                throw;
#endif
            }
        }
    }
}
