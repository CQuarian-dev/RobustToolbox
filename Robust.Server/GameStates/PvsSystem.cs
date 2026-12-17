using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Extensions.ObjectPool;
using Prometheus;
using Robust.Server.Configuration;
using Robust.Server.GameObjects;
using Robust.Server.Player;
using Robust.Server.Replays;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Threading;
using Robust.Shared.Timing;
using Robust.Shared.Utility;
using Dependency = Robust.Shared.IoC.DependencyAttribute;

namespace Robust.Server.GameStates;

// LuaM-start
/* LuaCorp - PVS recovery - Configure the server's full state request budget.
   This code is licensed under AGPLv3. See AGPLv3.txt */
[CVarDefs]
internal static class PvsCVars
{
    public static readonly CVarDef<int> FullStatesPerTick = CVarDef.Create(
        "net.pvs_full_states_per_tick", 12, CVar.ARCHIVE | CVar.SERVERONLY,
        "Maximum queued full state requests served per server tick. Values below 1 are treated as 1.");
}
// LuaM-end

internal sealed partial class PvsSystem : EntitySystem
{
    [Dependency] private Robust.Shared.Profiling.ProfManager _tickProfiler = default!; // LuaM
    [Dependency] private IConfigurationManager _configManager = default!;
    [Dependency] private IServerEntityNetworkManager _netEntMan = default!;
    [Dependency] private IPlayerManager _playerManager = default!;
    [Dependency] private IParallelManager _parallelManager = default!;
    [Dependency] private IServerGameStateManager _serverGameStateManager = default!;
    [Dependency] private IServerNetConfigurationManager _netConfigManager = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private InputSystem _input = default!;
    [Dependency] private IServerNetManager _netMan = default!;
    [Dependency] private IParallelManagerInternal _parallelMgr = default!;
    [Dependency] private PvsOverrideSystem _pvsOverride = default!;
    [Dependency] private IServerReplayRecordingManager _replay = default!;
    [Dependency] private SharedMapSystem _maps = default!;

    // TODO make this a cvar. Make it in terms of seconds and tie it to tick rate?
    // Main issue is that I CBF figuring out the logic for handling it changing mid-game.
    public const int DirtyBufferSize = 20;

    private static readonly TimeSpan FullStateRequestCooldown = TimeSpan.FromSeconds(1);

    // LuaM-start
    /* LuaCorp - PVS recovery - Spread simultaneous client requests across simulation ticks.
       This code is licensed under AGPLv3. See AGPLv3.txt */
    private readonly Queue<PvsSession> _fullRequests = new();
    private readonly HashSet<PvsSession> _waitingForFull = new();
    // LuaM-end

    // Note: If a client has ping higher than TickBuffer / TickRate, then the server will treat every entity as if it
    // had entered PVS for the first time. Note that due to the PVS budget, this buffer is easily overwhelmed.

    /// <summary>
    /// See <see cref="CVars.NetForceAckThreshold"/>.
    /// </summary>
    public int ForceAckThreshold { get; private set; }

    /// <summary>
    /// Is view culling enabled, or will we send the whole map?
    /// </summary>
    public bool CullingEnabled { get; private set; }

    /// <summary>
    /// Size of the side of the view bounds square. Related to <see cref="CVars.NetMaxUpdateRange"/>
    /// </summary>
    private float _viewSize;

    /// <summary>
    /// Size of the side of the priority view bounds square. Related to <see cref="CVars.NetPvsPriorityRange"/>
    /// </summary>
    private float _priorityViewSize;

    // DS14-start
    private float _detailDistance = -1f;
    // DS14-end

    /// <summary>
    /// Per-tick ack data to avoid re-allocating.
    /// </summary>
    private readonly List<PvsSession> _toAck = new();
    internal readonly HashSet<ICommonSession> PendingAcks = new();

    private PvsAckJob _ackJob;
    private PvsChunkJob _chunkJob;
    private PvsLeaveJob _leaveJob;
    private PvsDeletionsJob _deletionJob;
    private PvsSendJob _sendJob;
    private GameTick _sendTick;

    private EntityQuery<EyeComponent> _eyeQuery;
    private EntityQuery<MetaDataComponent> _metaQuery;
    private EntityQuery<TransformComponent> _xformQuery;

    private uint _oldestAck;
    private GameTick _lastOldestAck = GameTick.Zero;

    /// <summary>
    /// List of recently deleted entities.
    /// </summary>
    private readonly List<NetEntity> _deletedEntities = new();

    /// <summary>
    /// The tick at which each entity was deleted.
    /// </summary>
    private readonly List<GameTick> _deletedTick = new();

    private readonly HashSet<EntityUid> _toDelete = new();

    /// <summary>
    /// Ticks an entity may stay out of a client's view before it is evicted from that client. 0 disables eviction.
    /// </summary>
    private uint _evictAgeTicks;

    /// <summary>
    /// Ticks between eviction sweeps of one client.
    /// </summary>
    private uint _evictIntervalTicks = 1;

    /// <summary>
    /// Most entities one sweep evicts from a client.
    /// </summary>
    private int _evictBudget;

    /// <summary>
    /// PVS indices of the grids and maps in <see cref="PvsOverrideSystem.RangeLimited"/>, snapshotted each tick for
    /// the leave job, which evicts them from a client instead of detaching them.
    /// </summary>
    private readonly HashSet<PvsIndex> _rangeLimitedRoots = new();

    /// <summary>
    /// The sessions that are currently being processed. Note that this is in general used by parallel & async tasks.
    /// Hence player disconnection processing is deferred and only run via <see cref="ProcessDisconnections"/>.
    /// </summary>
    private PvsSession[] _sessions = default!;

    private bool _async;

    private DefaultObjectPool<PvsThreadResources> _threadResourcesPool = default!;
    private EntityEventBus.DirectedEventHandler?[]? _getStateHandlers;

    private static readonly Histogram Histogram = Metrics.CreateHistogram("robust_game_state_update_usage",
        "Amount of time spent processing different parts of the game state update", new HistogramConfiguration
        {
            LabelNames = new[] {"area"},
            Buckets = Histogram.ExponentialBuckets(0.000_001, 1.5, 25)
        });

    public override void Initialize()
    {
        base.Initialize();

        if (Marshal.SizeOf<PvsMetadata>() != Marshal.SizeOf<PvsData>())
            throw new Exception($"Pvs struct sizes must match");

        _deletionJob = new PvsDeletionsJob(this);
        _sendJob = new PvsSendJob(this);
        _leaveJob = new PvsLeaveJob(this);
        _chunkJob = new PvsChunkJob(this);
        _ackJob = new PvsAckJob(this);

        _eyeQuery = GetEntityQuery<EyeComponent>();
        _metaQuery = GetEntityQuery<MetaDataComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();

        SubscribeLocalEvent<MapRemovedEvent>(OnMapChanged);
        SubscribeLocalEvent<GridRemovalEvent>(OnGridRemoved);
        SubscribeLocalEvent<TransformComponent, TransformStartupEvent>(OnTransformStartup);
        SubscribeLocalEvent<ChunkEntityAddedEvent>(OnChunkEntityAdded);
        SubscribeLocalEvent<ChunkEntityRemovedEvent>(OnChunkEntityRemoved);
        _playerManager.PlayerStatusChanged += OnPlayerStatusChanged;
        _transform.OnBeforeMoveEvent += OnEntityMove;
        EntityManager.EntityAdded += OnEntityAdded;
        EntityManager.EntityDeleted += OnEntityDeleted;
        EntityManager.AfterEntityFlush += AfterEntityFlush;
        EntityManager.BeforeEntityTerminating += OnEntityTerminating;

        Subs.CVar(_configManager, CVars.NetPVS, SetPvs, true);
        Subs.CVar(_configManager, CVars.NetMaxUpdateRange, OnViewsizeChanged, true);
        Subs.CVar(_configManager, CVars.NetPvsPriorityRange, OnPriorityRangeChanged, true);
        Subs.CVar(_configManager, CVars.NetForceAckThreshold, OnForceAckChanged, true);
        Subs.CVar(_configManager, CVars.NetPvsAsync, OnAsyncChanged, true);
        Subs.CVar(_configManager, CVars.NetPvsDetailRange, OnDetailRangeChanged, true); // DS14
        SubscribeLocalEvent<PvsDetailChangedEvent>(OnDetailChanged); // DS14
        Subs.CVar(_configManager, CVars.NetPvsCompressLevel, ResetParallelism, true);
        Subs.CVar(_configManager, CVars.NetPvsEvictSeconds, OnEvictSecondsChanged, true);
        Subs.CVar(_configManager, CVars.NetPvsEvictInterval, OnEvictIntervalChanged, true);
        Subs.CVar(_configManager, CVars.NetPvsEvictBudget, OnEvictBudgetChanged, true);
        Subs.CVar(_configManager, CVars.NetPvsEvictScan, OnEvictScanChanged, true);

        _serverGameStateManager.ClientAck += OnClientAck;
        _serverGameStateManager.ClientRequestFull += OnClientRequestFull;
        _parallelMgr.ParallelCountChanged += ResetParallelism;

        InitializeDirty();
        InitializePvsArray();
    }

    public override void Shutdown()
    {
        base.Shutdown();

        _playerManager.PlayerStatusChanged -= OnPlayerStatusChanged;
        _transform.OnBeforeMoveEvent -= OnEntityMove;
        EntityManager.EntityAdded -= OnEntityAdded;
        EntityManager.EntityDeleted -= OnEntityDeleted;
        EntityManager.AfterEntityFlush -= AfterEntityFlush;
        EntityManager.BeforeEntityTerminating -= OnEntityTerminating;

        _parallelMgr.ParallelCountChanged -= ResetParallelism;

        _serverGameStateManager.ClientAck -= OnClientAck;
        _serverGameStateManager.ClientRequestFull -= OnClientRequestFull;

        ClearPvsData();
        ShutdownDirty();
        _getStateHandlers = null;
    }

    public override void Update(float frameTime)
    {
        ProcessDeletions();
    }

    /// <summary>
    /// Send this tick's game state data to players.
    /// </summary>
    internal void SendGameStates(ICommonSession[] players)
    {
        _getStateHandlers ??= EntityManager.EventBusInternal.GetNetCompEventHandlers<ComponentGetState>();

        // Wait for pending jobs and process disconnected players
        using (_tickProfiler.Group("PVS sync")) // LuaM
            ProcessDisconnections();

        // LuaM-start
        // Previous send, leave and deletion workers must finish before clearing session memory.
        if (_fullRequests.Count != 0)
        {
            using (_tickProfiler.Group("PVS full"))
                ProcessFullStateRequests();
        }
        // LuaM-end

        // Ensure each session has a PvsSession entry before starting any parallel jobs.
        using (_tickProfiler.Group("PVS sessions")) // LuaM
            CacheSessionData(players);

        // Lupine: the last leave job has finished; take out what clients held under the roots it evicted.
        if (CullingEnabled)
            using (_tickProfiler.Group("PVS evict")) // LuaM
                EvictRootDescendants();

        // Get visible chunks, and update any dirty chunks.
        using (_tickProfiler.Group("PVS prepare")) // LuaM
            BeforeSerializeStates();

        // Construct & serialize the game state for each player (and update the replay).
        using (_tickProfiler.Group("PVS serialize")) // LuaM
            SerializeStates();

        foreach (var uid in _toDelete)
        {
            QueueDel(uid);
        }
        _toDelete.Clear();

        // Compress & send the states.
        using (_tickProfiler.Group(_async ? "PVS enqueue" : "PVS send")) // LuaM
            SendStates();

        // Cull deletion history.
        using (_tickProfiler.Group("PVS finish")) // LuaM
            AfterSerializeStates();

        using (_tickProfiler.Group("PVS leave")) // LuaM
            ProcessLeavePvs();
    }

    private void ResetParallelism(int _) => ResetParallelism();
    private void ResetParallelism()
    {
        var compressLevel = _configManager.GetCVar(CVars.NetPvsCompressLevel);
        // The * 2 is because trusting .NET won't take more is what got this code into this mess in the first place.
        _threadResourcesPool = new DefaultObjectPool<PvsThreadResources>(new PvsThreadResourcesObjectPolicy(compressLevel), _parallelMgr.ParallelProcessCount * 2);
    }

    private void OnAsyncChanged(bool value)
    {
        _async = value;
    }

    private void OnClientRequestFull(ICommonSession session, GameTick tick, NetEntity? missingEntity)
    {
        if (!PlayerData.TryGetValue(session, out var pvsSession))
            return;

        if (!TryQueueFullState(pvsSession)) // LuaM
            return;

        var lastAcked = pvsSession.LastReceivedAck;

        var sb = new StringBuilder();
        sb.Append($"Client {session} requested full state on tick {tick}. Last Acked: {lastAcked}. Curtick: {_gameTiming.CurTick}.");

        // LuaM-start
        var delay = pvsSession.FullStateRequestCooldownEnd - _gameTiming.RealTime;
        if (delay > TimeSpan.Zero)
            sb.Append($" Full state deferred by cooldown: {Math.Ceiling(delay.TotalMilliseconds)} ms remaining.");
        // LuaM-end

        if (missingEntity != null)
        {
            if (TryGetEntityData(missingEntity.Value, out var uid, out _))
            {
                sb.Append($" Apparently they received an entity without metadata: {ToPrettyString(uid)}.");
            }
            else
            {
                sb.Append($" Apparently they received an entity without metadata (No entity found).");
            }

            //sb.Append($" Entity last seen: {meta.PvsData[sessionData.Index].EntityLastAcked}");
        }

        Log.Warning(sb.ToString());
    }

    // LuaM-start
    internal bool TryQueueFullState(PvsSession session)
    {
        // The client has stopped applying deltas. Keep one request until we can send the response.
        if (session.RequestedFull || !_waitingForFull.Add(session))
            return false;

        _fullRequests.Enqueue(session);
        return true;
    }

    private void ProcessFullStateRequests()
    {
        var now = _gameTiming.RealTime;
        // Read once per non-empty tick. A non-positive setting must not stall waiting clients.
        var limit = Math.Max(1, _configManager.GetCVar(PvsCVars.FullStatesPerTick));
        var sent = 0;
        // Visit each entry at most once, even if every session is still on cooldown.
        var remaining = _fullRequests.Count;
        while (sent < limit && remaining-- > 0)
        {
            var session = _fullRequests.Dequeue();
            // A disconnected session's memory may already have been returned to the pool.
            if (!PlayerData.TryGetValue(session.Session, out var current) || !ReferenceEquals(current, session))
            {
                _waitingForFull.Remove(session);
                continue;
            }

            if (session.FullStateRequestCooldownEnd > now)
            {
                // Keep the entry in _waitingForFull to coalesce retries and skip unusable deltas.
                _fullRequests.Enqueue(session);
                continue;
            }

            _waitingForFull.Remove(session);
            ForceFullState(session);
            session.FullStateRequestCooldownEnd = _gameTiming.RealTime + FullStateRequestCooldown;
            sent++;
        }
    }
    // LuaM-end

    private void ForceFullState(PvsSession session)
    {
        WaitSendTask();
        WaitLeaveTask();
        session.LastReceivedAck = _gameTiming.CurTick;
        session.RequestedFull = true;
        ClearSendHistory(session);
        ClearPlayerPvsData(session);
    }

    private void OnViewsizeChanged(float value)
    {
        _viewSize = Math.Max(ChunkSize, value);
        OnPriorityRangeChanged(_configManager.GetCVar(CVars.NetPvsPriorityRange));
    }

    private void OnPriorityRangeChanged(float value)
    {
        _priorityViewSize = Math.Max(_viewSize, value);
    }

    // DS14-start
    private void OnDetailRangeChanged(float value)
    {
        _detailDistance = value > 0f ? value + ChunkSize / 2f : -1f;
    }

    private void OnDetailChanged(ref PvsDetailChangedEvent ev)
    {
        if (TryComp(ev.Uid, out MetaDataComponent? meta) && meta.LastPvsLocation is { } location)
            DirtyChunk(location);
    }
    // DS14-end

    private void OnForceAckChanged(int value)
    {
        ForceAckThreshold = value;
    }

    private void SetPvs(bool value)
    {
        _seenAllEnts.Clear();
        CullingEnabled = value;
    }

    private void CullDeletionHistory(GameTick oldestAck)
    {
        using var _ = Histogram.WithLabels("Cull History").NewTimer();
        CullDeletionHistoryUntil(oldestAck);
        _maps.CullDeletionHistory(oldestAck);
    }

    private void GetEntityStates(PvsSession session)
    {
        // First, we send the client's own viewers. we want to ALWAYS send these, regardless of any pvs budget.
        AddForcedEntities(session);

        // After processing the entity's viewers, we set actual, budget limits.
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (session.Channel != null)
        {
            session.Budget.NewLimit= _netConfigManager.GetClientCVar(session.Channel, CVars.NetPVSEntityBudget);
            session.Budget.EnterLimit = _netConfigManager.GetClientCVar(session.Channel, CVars.NetPVSEntityEnterBudget);
        }
        else
        {
            session.Budget.NewLimit= CVars.NetPVSEntityBudget.DefaultValue;
            session.Budget.EnterLimit = CVars.NetPVSEntityEnterBudget.DefaultValue;
        }

        // Process all PVS overrides.
        AddAllOverrides(session);

        // Process all entities in visible PVS chunks
        AddPvsChunks(session);

#if DEBUG
        VerifySessionData(session);
#endif

        var toSend = session.ToSend!;
        session.ToSend = null;

        // Add the constructed list of visible entities to this client's history.
        if (!session.PreviouslySent.Add(_gameTiming.CurTick, toSend, out var oldEntry))
            return;

        var fromTick = session.FromTick;
        if (oldEntry.Value.Key <= fromTick || session.Overflow != null)
        {
            _entDataListPool.Return(oldEntry.Value.Value);
            return;
        }

        // The clients last ack is too late, the overflow dictionary size has been exceeded, and we will no
        // longer have information about the sent entities. This means we would no longer be able to add
        // entities to _ackedEnts.
        //
        // If the client has enough latency, this result in a situation where we must constantly assume that every entity
        // that needs to get sent to the client is being received by them for the first time.
        //
        // In order to avoid this, while also keeping the overflow dictionary limited in size, we keep a single
        // overflow state, so we can at least periodically update the acked entities.

        // This is pretty shit and there is probably a better way of doing this.
        session.Overflow = oldEntry.Value;
    }

#if DEBUG
    private void VerifySessionData(PvsSession pvsSession)
    {
        var toSend = pvsSession.ToSend!;
        var toSendSet = pvsSession.ToSendSet;
        toSendSet.Clear();

        foreach (var intPtr in toSend)
        {
            toSendSet.Add(IndexToNetEntity(intPtr));
        }
        DebugTools.AssertEqual(toSend.Count, toSendSet.Count);

        foreach (var intPtr in CollectionsMarshal.AsSpan(toSend))
        {
            ref var data = ref pvsSession.DataMemory.GetRef(intPtr.Index);
            DebugTools.AssertEqual(data.LastSeen, _gameTiming.CurTick);
        }

        pvsSession.PreviouslySent.TryGetValue(_gameTiming.CurTick - 1, out var lastSent);
        foreach (var intPtr in CollectionsMarshal.AsSpan(lastSent))
        {
            ref var data = ref pvsSession.DataMemory.GetRef(intPtr.Index);
            DebugTools.Assert(data.LastSeen != GameTick.Zero);
            DebugTools.AssertEqual(toSendSet.Contains(IndexToNetEntity(intPtr)), data.LastSeen == _gameTiming.CurTick);
            DebugTools.Assert(data.LastSeen == _gameTiming.CurTick
                              || data.LastSeen == _gameTiming.CurTick - 1);
        }
    }
#endif

    private (Vector2 worldPos, float range, EntityUid? map) CalcViewBounds(Entity<TransformComponent, EyeComponent?> eye)
    {
        var size = _priorityViewSize;
        var worldPos = _transform.GetWorldPosition(eye.Comp1);

        if (eye.Comp2 is not null)
        {
            // not using EyeComponent.Eye.Position, because it's updated only on the client's side
            worldPos += eye.Comp2.Offset;
            size *= eye.Comp2.PvsScale;
        }

        size = Math.Max(size, 1);

        return (worldPos, size / 2f, eye.Comp1.MapUid);
    }

    private void CullDeletionHistoryUntil(GameTick tick)
    {
        if (tick == GameTick.MaxValue)
        {
            _deletedEntities.Clear();
            _deletedTick.Clear();
            return;
        }

        for (var i = _deletedEntities.Count - 1; i >= 0; i--)
        {
            var delTick = _deletedTick[i];
            if (delTick > tick)
                continue;

            _deletedEntities.RemoveSwap(i);
            _deletedTick.RemoveSwap(i);
        }
    }

    private void BeforeSerializeStates()
    {
        DebugTools.Assert(_chunks.Values.All(x => Exists(x.Map) && Exists(x.Root)));
        DebugTools.Assert(_chunkSets.Keys.All(Exists));

        // Eviction sweeps read every session data slot, so the job clearing freed slots must be done first. Already
        // waited for in ProcessDisconnections; kept so a caller that skips that still can't race the job.
        WaitDeletionTask();
        UpdateEvictTicks(); // LuaM

        _rangeLimitedRoots.Clear();
        foreach (var uid in _pvsOverride.RangeLimited)
        {
            if (_metaQuery.TryGetComponent(uid, out var meta) && meta.PvsData != PvsIndex.Invalid)
                _rangeLimitedRoots.Add(meta.PvsData);
        }

        var ackJob = ProcessQueuedAcks();

        // Figure out what chunks players can see and cache some chunk data.
        if (CullingEnabled)
        {
            using (_tickProfiler.Group("PVS visible")) // LuaM
                GetVisibleChunks();
            using (_tickProfiler.Group("PVS chunks")) // LuaM
                ProcessVisibleChunks();
        }

        ackJob?.WaitOne();
    }

    internal void ProcessDisconnections()
    {
        WaitSendTask();
        WaitLeaveTask();

        // Lupine: the deletions job walks every session's data; freeing a leaving session's memory, or adding a new
        // session (CacheSessionData, next), while it runs read freed memory and crashed the process.
        WaitDeletionTask();

        foreach (var session in _disconnected)
        {
            if (PlayerData.Remove(session, out var pvsSession))
            {
                ClearSendHistory(pvsSession);
                FreeSessionDataMemory(pvsSession);
            }
        }

        _disconnected.Clear(); // LuaM
    }

    private WaitHandle? _sendTask;

    private void WaitSendTask()
    {
        _sendTask?.WaitOne();
        _sendTask = null;
    }

    private void WaitLeaveTask()
    {
        _leaveTask?.WaitOne();
        _leaveTask = null;
    }

    private void WaitDeletionTask()
    {
        _deletionTask?.WaitOne();
        _deletionTask = null;
    }

    internal void CacheSessionData(ICommonSession[] players)
    {
        Array.Resize(ref _sessions, players.Length);
        // LuaM-start
        // Clients waiting for recovery cannot apply deltas. Keep their history intact until their turn.
        var count = 0;
        foreach (var player in players)
        {
            var session = GetOrNewPvsSession(player);
            if (_waitingForFull.Count == 0 || !_waitingForFull.Contains(session))
                _sessions[count++] = session;
        }

        if (count != players.Length)
            Array.Resize(ref _sessions, count);
        // LuaM-end
    }

    private void AfterSerializeStates()
    {
        CleanupDirty();
        FlushStaleOverrides(); // LuaM

        if (_oldestAck == GameTick.MaxValue.Value)
        {
            // There were no connected players?
            // In that case we just clear all deletion history.
            CullDeletionHistory(GameTick.MaxValue);
            _lastOldestAck = GameTick.Zero;
            return;
        }

        if (_oldestAck == _lastOldestAck.Value)
            return;

        _lastOldestAck = new(_oldestAck);
        CullDeletionHistory(_lastOldestAck);
    }
}

[ByRefEvent]
public struct ExpandPvsEvent(ICommonSession session, int mask)
{
    public readonly ICommonSession Session = session;

    /// <summary>
    /// List of entities that will get added to this session's PVS set. This will still respect visibility masks.
    /// </summary>
    public List<EntityUid>? Entities;

    /// <summary>
    /// List of entities that will get added to this session's PVS set. Unlike <see cref="Entities"/> this will also
    /// recursively add all children of the given entity. This will still respect visibility masks.
    /// </summary>
    public List<EntityUid>? RecursiveEntities;

    /// <summary>
    /// Visibility mask to use when adding entities. Defaults to the usual visibility mask for that client.
    /// </summary>
    /// <remarks>
    /// Note that this mask will affect all global & session overrides from <see cref="PvsOverrideSystem"/> for this
    /// client, not just the entities in <see cref="Entities"/> and <see cref="RecursiveEntities"/>.
    /// </remarks>
    public int VisMask = mask;
}
