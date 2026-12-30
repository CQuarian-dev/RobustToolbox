using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.ObjectPool;
using Prometheus;
using Robust.Server.Configuration;
using Robust.Server.GameObjects;
using Robust.Server.Player;
using Robust.Server.Replays;
using Robust.Server.Threading; // SCM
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

// SCM-start
/* SCM - PVS recovery - Configure the server's full state request budget.
   This code is licensed under AGPLv3. See AGPLv3.txt */
[CVarDefs]
internal static class PvsCVars
{
    public static readonly CVarDef<bool> CooperativeJobs = CVarDef.Create(
        "net.pvs_cooperative_jobs", false, CVar.SERVERONLY,
        "Let the server thread process unclaimed PVS work when net.pvs_async is enabled.");

    public static readonly CVarDef<int> FullStatesPerTick = CVarDef.Create(
        "net.pvs_full_states_per_tick", 12, CVar.ARCHIVE | CVar.SERVERONLY,
        "Maximum queued full state requests served per server tick. Values below 1 are treated as 1.");
}
// SCM-end

internal sealed partial class PvsSystem : EntitySystem
{
    [Dependency] private Robust.Shared.Profiling.ProfManager _tickProfiler = default!; // SCM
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

    /// <summary>
    /// How many ticks of sent entities to remember for each session.
    /// </summary>
    /// <remarks>
    /// If a client acks a tick that isn't in the history the server can't tell what they received and resends every
    /// visible entity each tick. Acks older than <see cref="ForceAckThreshold"/> are ignored so this covers any ack
    /// that can still be accepted.
    /// </remarks>
    public int SentHistorySize => Math.Max(ForceAckThreshold, DirtyBufferSize) + 1;

    private static readonly TimeSpan FullStateRequestCooldown = TimeSpan.FromSeconds(1);

    // SCM-start
    /* SCM - PVS recovery - Spread simultaneous client requests across simulation ticks.
       This code is licensed under AGPLv3. See AGPLv3.txt */
    private readonly Queue<PvsSession> _fullRequests = new();
    private readonly HashSet<PvsSession> _waitingForFull = new();
    // SCM-end

    /// <summary>
    /// See <see cref="CVars.NetForceAckThreshold"/>.
    /// </summary>
    public int ForceAckThreshold { get; private set; }

    /// <summary>
    /// Is view culling enabled, or will we send the whole map?
    /// </summary>
    public bool CullingEnabled { get; private set; }

    /// <summary>
    /// <see cref="CVars.NetPvsUnackedEnterBudget"/>.
    /// </summary>
    private int _unackedEnterBudget;

    /// <summary>
    /// Size of the side of the view bounds square. Related to <see cref="CVars.NetMaxUpdateRange"/>
    /// </summary>
    private float _viewSize;

    /// <summary>
    /// Size of the side of the priority view bounds square. Related to <see cref="CVars.NetPvsPriorityRange"/>
    /// </summary>
    private float _priorityViewSize;

    // SCM-start
    private float _detailDistance = -1f;
    // SCM-end

    /// <summary>
    /// Per-tick ack data to avoid re-allocating.
    /// </summary>
    private readonly List<PvsSession> _toAck = new();
    internal readonly HashSet<ICommonSession> PendingAcks = new();

    // SCM-start
    private PvsDeletionsJob _deletionJob;
    // Reuse the jobs across passes instead of boxing a struct for each dispatch.
    private PvsAckJob _ackJob = default!;
    private PvsChunkJob _chunkJob = default!;
    private PvsLeaveJob _leaveJob = default!;
    private PvsSendJob _sendJob = default!;
    private SerializeJob _serializeJob = default!;
    // SCM-end
    private GameTick _sendTick;

    private EntityQuery<EyeComponent> _eyeQuery;
    private EntityQuery<MetaDataComponent> _metaQuery;
    private EntityQuery<TransformComponent> _xformQuery;

    private uint _oldestAck;
    private GameTick _lastOldestAck = GameTick.Zero;

    // SCM-start
    private readonly List<(NetEntity Entity, GameTick Tick, PvsIndex History, PvsIndex MapHistory)> _deletedEntities = new();
    private GameTick _historyClearedThrough;
    private int _firstPendingDeletion;
    // SCM-end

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
    private PvsSession[] _sessions = []; // SCM

    private bool _async;

    private DefaultObjectPool<PvsThreadResources> _threadResourcesPool = default!;
    private EntityEventBus.DirectedEventHandler?[]? _getStateHandlers;

    private static readonly Histogram Histogram = Metrics.CreateHistogram("robust_game_state_update_usage",
        "Amount of time spent processing different parts of the game state update", new HistogramConfiguration
        {
            LabelNames = new[] {"area"},
            Buckets = Histogram.ExponentialBuckets(0.000_001, 1.5, 25)
        });

    // SCM-start
    // Bind each label on first use. Keep creating a separate timer for every observation.
    private Histogram.Child? _cullHistoryHistogram;
    private Histogram.Child? _ackHistogram;
    private Histogram.Child? _getChunksHistogram;
    private Histogram.Child? _updateChunksHistogram;
    private Histogram.Child? _cleanDirtyHistogram;
    private Histogram.Child? _leaveHistogram;
    private Histogram.Child? _sendHistogram;
    private Histogram.Child? _serializeHistogram;
    // SCM-end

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
        _serializeJob = new SerializeJob(this); // SCM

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
        Subs.CVar(_configManager, CVars.NetPvsUnackedEnterBudget, v => _unackedEnterBudget = v, true);
        Subs.CVar(_configManager, CVars.NetPvsAsync, OnAsyncChanged, true);
        Subs.CVar(_configManager, PvsCVars.CooperativeJobs, OnCooperativeJobsChanged, true); // SCM
        Subs.CVar(_configManager, CVars.NetPvsDetailRange, OnDetailRangeChanged, true); // SCM
        SubscribeLocalEvent<PvsDetailChangedEvent>(OnDetailChanged); // SCM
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
    // SCM-start
    internal void SendGameStates(ICommonSession[] players) => SendGameStates(players.AsSpan());

    internal void SendGameStates(ReadOnlySpan<ICommonSession> players)
    // SCM-end
    {
        _getStateHandlers ??= EntityManager.EventBusInternal.GetNetCompEventHandlers<ComponentGetState>();

        // Wait for pending jobs and process disconnected players
        using (_tickProfiler.Group("PVS sync")) // SCM
            ProcessDisconnections();

        // SCM-start
        if (_sendWorker == null)
            PrepareSendWorker(players.Length != 0);
        else if (!UseCooperativeJobs || players.Length == 0)
            StopSendWorker();

        // Previous send, leave and deletion workers must finish before clearing session memory.
        if (_fullRequests.Count != 0)
        {
            using (_tickProfiler.Group("PVS full"))
                ProcessFullStateRequests();
        }
        // SCM-end

        // Ensure each session has a PvsSession entry before starting any parallel jobs.
        using (_tickProfiler.Group("PVS sessions")) // SCM
            CacheSessionData(players);

        // Lupine: the last leave job has finished; take out what clients held under the roots it evicted.
        if (CullingEnabled)
            using (_tickProfiler.Group("PVS evict")) // SCM
                EvictRootDescendants();

        // Get visible chunks, and update any dirty chunks.
        using (_tickProfiler.Group("PVS prepare")) // SCM
            BeforeSerializeStates();

        // Construct & serialize the game state for each player (and update the replay).
        using (_tickProfiler.Group("PVS serialize")) // SCM
            SerializeStates();

        foreach (var uid in _toDelete)
        {
            QueueDel(uid);
        }
        _toDelete.Clear();

        // Compress & send the states.
        using (_tickProfiler.Group(_async ? "PVS enqueue" : "PVS send")) // SCM
            SendStates();

        // Cull deletion history.
        using (_tickProfiler.Group("PVS finish")) // SCM
            AfterSerializeStates();
        // SCM - Culling may reorder the retained history. Only later appends need visibility checks.
        _firstPendingDeletion = _deletedEntities.Count;

        using (_tickProfiler.Group("PVS leave")) // SCM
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
        PrepareSendWorker(_sessions.Length != 0); // SCM
    }

    // SCM-start
    private void OnCooperativeJobsChanged(bool value)
    {
        _cooperativeJobs = value;
        PrepareSendWorker(_sessions.Length != 0);
    }

    private void PrepareSendWorker(bool hasPlayers)
    {
        // Queue startup before the first send competes for the same pool as other tick jobs.
        // Never join here. Mode changes can arrive while a previous send is still in flight.
        if (hasPlayers && UseCooperativeJobs)
            GetOrStartSendWorker();
    }
    // SCM-end

    private void OnClientRequestFull(ICommonSession session, GameTick tick, NetEntity? missingEntity)
    {
        if (!PlayerData.TryGetValue(session, out var pvsSession))
            return;

        if (!TryQueueFullState(pvsSession)) // SCM
            return;

        var lastAcked = pvsSession.LastReceivedAck;

        var sb = new StringBuilder();
        sb.Append($"Client {session} requested full state on tick {tick}. Last Acked: {lastAcked}. Curtick: {_gameTiming.CurTick}.");

        // SCM-start
        var delay = pvsSession.FullStateRequestCooldownEnd - _gameTiming.RealTime;
        if (delay > TimeSpan.Zero)
            sb.Append($" Full state deferred by cooldown: {Math.Ceiling(delay.TotalMilliseconds)} ms remaining.");
        // SCM-end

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

    // SCM-start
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
    // SCM-end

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

    // SCM-start
    private void OnDetailRangeChanged(float value)
    {
        _detailDistance = value > 0f ? value + ChunkSize / 2f : -1f;
    }

    private void OnDetailChanged(ref PvsDetailChangedEvent ev)
    {
        if (TryComp(ev.Uid, out MetaDataComponent? meta) && meta.LastPvsLocation is { } location)
            DirtyChunk(location);
    }
    // SCM-end

    private void OnForceAckChanged(int value)
    {
        ForceAckThreshold = value;

        WaitSendTask();
        WaitLeaveTask();

        foreach (var session in PlayerData.Values)
        {
            ResizeSendHistory(session);
        }
    }

    private void SetPvs(bool value)
    {
        _seenAllEnts.Clear();
        CullingEnabled = value;
    }

    private void CullDeletionHistory(GameTick oldestAck)
    {
        using var _ = (_cullHistoryHistogram ??= Histogram.WithLabels("Cull History")).NewTimer(); // SCM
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

        session.Budget.UnackedEnterLimit = _unackedEnterBudget;

        // Process all PVS overrides.
        AddAllOverrides(session);

        // Process all entities in visible PVS chunks
        AddPvsChunks(session);

#if DEBUG
        VerifySessionData(session);
#endif

        // A full state is sent reliably and counts as acked on send so ignore those.
        session.LastEnteringSent = session.RequestedFull ? 0 : session.Budget.EnteringSent;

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
            return;
        }

        for (var i = _deletedEntities.Count - 1; i >= 0; i--)
        {
            var delTick = _deletedEntities[i].Tick; // SCM
            if (delTick > tick)
                continue;

            _deletedEntities.RemoveSwap(i);
        }
    }

    // SCM-start
    private readonly ServerWorkGroup _stateWork = new();
    private readonly ServerWorkGroup _chunkWork = new();
    private readonly ServerWorkGroup _sendWork = new();
    private readonly ServerWorkGroup _leaveWork = new();
    private readonly ServerWorkGroup _deletionWork = new();
    private PvsSendWorker? _sendWorker;
    private bool _cooperativeJobs;
    private bool UseCooperativeJobs => _async && _cooperativeJobs;
    private int PvsHelpers => ServerWorkGroup.HelperCount(_parallelMgr);

    private IParallelCompletion? StartPvsJob(ServerWorkGroup group, IParallelRobustJob job, int count)
    {
        if (!UseCooperativeJobs)
            return _parallelMgr.ProcessTracked(job, count);

        PvsSendWorker? sender = null;
        if (group == _sendWork || group == _leaveWork)
            sender = GetOrStartSendWorker();

        group.Start(job, count, PvsHelpers, Log, sender);
        return null;
    }

    private PvsSendWorker GetOrStartSendWorker() =>
        _sendWorker ??= PvsSendWorker.QueueStart(_sendWork, _leaveWork, Log);

    private void StopSendWorker()
    {
        _sendWorker?.Dispose();
        _sendWorker = null;
    }
    // SCM-end

    private void BeforeSerializeStates()
    {
        DebugTools.Assert(_chunks.Values.All(x => Exists(x.Map) && Exists(x.Root)));
        DebugTools.Assert(_chunkSets.Keys.All(Exists));

        // Eviction sweeps read every session data slot, so the job clearing freed slots must be done first. Already
        // waited for in ProcessDisconnections; kept so a caller that skips that still can't race the job.
        WaitDeletionTask();
        UpdateEvictTicks(); // SCM

        _rangeLimitedRoots.Clear();
        foreach (var uid in _pvsOverride.RangeLimited)
        {
            if (_metaQuery.TryGetComponent(uid, out var meta) && meta.PvsData != PvsIndex.Invalid)
                _rangeLimitedRoots.Add(meta.PvsData);
        }

        // SCM-start
        IParallelCompletion? ackJob = null;
        try
        {
            ackJob = ProcessQueuedAcks();
            if (CullingEnabled)
            {
                using (_tickProfiler.Group("PVS visible"))
                    GetVisibleChunks();
                using (_tickProfiler.Group("PVS chunks"))
                    ProcessVisibleChunks();
            }
        }
        finally
        {
            using var finish = _tickProfiler.Group("PVS complete acks");
            ackJob?.WaitAndReturn();
            _stateWork.Join();
            // The final batch may never be followed by another acknowledgement.
            _toAck.Clear();
        }
        // SCM-end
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

        _disconnected.Clear(); // SCM
    }

    private IParallelCompletion? _sendTask; // SCM

    private void WaitSendTask()
    {
        // SCM-start
        if (_sendTask == null && !_sendWork.Running)
            return;

        using var finish = _tickProfiler.Group("PVS complete sends");
        _sendTask?.WaitAndReturn();
        _sendWork.Join();
        // SCM-end
        _sendTask = null;
    }

    private void WaitLeaveTask()
    {
        // SCM-start
        if (_leaveTask == null && !_leaveWork.Running)
            return;

        using var finish = _tickProfiler.Group("PVS complete leave");
        _leaveTask?.WaitAndReturn();
        _leaveWork.Join();
        // SCM-end
        _leaveTask = null;
    }

    private void WaitDeletionTask()
    {
        // SCM-start
        if (_deletionTask == null && !_deletionWork.Running)
            return;

        using var finish = _tickProfiler.Group("PVS complete deletions");
        _deletionTask?.WaitAndReturn();
        _deletionWork.Join();
        // SCM-end
        _deletionTask = null;
    }

    // SCM-start
    internal void CacheSessionData(ICommonSession[] players) => CacheSessionData(players.AsSpan());

    private void CacheSessionData(ReadOnlySpan<ICommonSession> players)
    {
        if (_waitingForFull.Count == 0)
        {
            if (_sessions.Length != players.Length)
                _sessions = new PvsSession[players.Length];

            for (var i = 0; i < players.Length; i++)
                _sessions[i] = GetOrNewPvsSession(players[i]);

            return;
        }

        // Clients waiting for recovery cannot apply deltas. Keep their history intact until their turn.
        // Grow only when another eligible session needs a slot, so a stable backlog does not resize twice per tick.
        var count = 0;
        foreach (var player in players)
        {
            var session = GetOrNewPvsSession(player);
            if (_waitingForFull.Contains(session))
                continue;

            if (count == _sessions.Length)
                Array.Resize(ref _sessions, players.Length);

            _sessions[count++] = session;
        }

        if (count != _sessions.Length)
            Array.Resize(ref _sessions, count);
    }
    // SCM-end

    private void AfterSerializeStates()
    {
        CleanupDirty();
        FlushStaleOverrides(); // SCM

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
