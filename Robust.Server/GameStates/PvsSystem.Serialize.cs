using System;
using System.Collections.Concurrent; // SCM
using System.Threading.Tasks;
using Prometheus;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.IoC;
using Robust.Shared.Log;
using Robust.Shared.Physics; // SCM
using Robust.Shared.Player;
using Robust.Shared.Serialization;
using Robust.Shared.Threading; // SCM
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

internal sealed partial class PvsSystem
{
    // SCM-start
    /* SCM - Share read-only fixture snapshots within one parallel serialization pass.
       This code is licensed under AGPLv3. See AGPLv3.txt */
    private readonly ConcurrentDictionary<FixturesComponent, IComponentState> _fixtureSnapshots = new();
    private bool _cacheFixtures;

    // Immutable entries are published to the other workers for this pass only. Collisions just miss.
    private sealed record SharedDelta(GameTick FromTick, EntityState State);
    private readonly SharedDelta?[] _sharedDeltas = new SharedDelta?[4096];
    private bool[]? _shareableStates;
    // SCM-end

    [Dependency] private IRobustSerializer _serializer = default!;

    // SCM-start
    private readonly ParallelOptions _serializeOptions = new();
    private Action<int>? _serializeCallback;

    private sealed class SerializeJob(PvsSystem system) : IParallelRobustJob
    {
        // The first item updates the replay, then one item per session.
        public void Execute(int index) => system.SerializeState(index - 1);
    }
    // SCM-end

    /// <summary>
    /// Get and serialize <see cref="GameState"/> objects for each player. Compressing & sending the states is done later.
    /// </summary>
    private void SerializeStates()
    {
        using var _ = (_serializeHistogram ??= Histogram.WithLabels("Serialize States")).NewTimer(); // SCM
        _oldestAck = GameTick.MaxValue.Value;
        // SCM-start
        _cacheFixtures = _sessions.Length > 1;
        _shareableStates = _cacheFixtures ? _pvsOverride.ShareableStates : null;
        try
        {
            var parallelism = _parallelMgr.ParallelProcessCount;
            if (UseCooperativeJobs)
            {
                // The caller participates in serialization. Only the remaining slots need helpers.
                var helpers = Math.Max(0, Math.Min(Environment.ProcessorCount, parallelism) - 1);
                _stateWork.Start(_serializeJob, _sessions.Length + 1, helpers);
                _stateWork.Join();
            }
            else
            {
                _serializeOptions.MaxDegreeOfParallelism = parallelism;
                Parallel.For(-1, _sessions.Length, _serializeOptions, _serializeCallback ??= SerializeState);
            }
        }
        finally
        {
            // All workers have joined. The send job only uses the serialized streams.
            if (_shareableStates != null)
            {
                _shareableStates = null;
                Array.Clear(_sharedDeltas);
            }

            _cacheFixtures = false;
            _fixtureSnapshots.Clear();
        }
        // SCM-end
    }

    /// <summary>
    /// Get and serialize a <see cref="GameState"/> for a single session (or update the current replay).
    /// </summary>
    private void SerializeState(int i)
    {
        try
        {
            var guid = i >= 0 ? _sessions[i].Session.UserId.UserId : default;
            ServerGameStateManager.PvsEventSource.Log.WorkStart(_gameTiming.CurTick.Value, i, guid);

            if (i >= 0)
                SerializeSessionState(_sessions[i]);
            else
                _replay.Update();

            ServerGameStateManager.PvsEventSource.Log.WorkStop(_gameTiming.CurTick.Value, i, guid);
        }
        catch (Exception e) // Catch EVERY exception
        {
            var source = i >= 0 ? _sessions[i].Session.ToString() : "replays";
            Log.Log(LogLevel.Error, e, $"Caught exception while serializing game state for {source}.");
#if !EXCEPTION_TOLERANCE
            throw;
#endif
        }
    }

    /// <summary>
    /// Get and serialize a <see cref="GameState"/> for a single session.
    /// </summary>
    private void SerializeSessionState(PvsSession data)
    {
        // SCM-start
        try
        {
            var state = ComputeSessionState(data);
            InterlockedHelper.Min(ref _oldestAck, data.FromTick.Value);
            DebugTools.AssertEqual(data.StateStream, null);

            // PVS benchmarks use dummy sessions.
            // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
            if (data.Session.Channel is not DummyChannel)
            {
                var stream = data.GetStateBuffer();
                _serializer.SerializeDirect(stream, state);
                data.StateStream = stream;
            }
        }
        finally
        {
            ClearSessionState(data);
        }
        // SCM-end
    }
}
