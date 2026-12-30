using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading; // SCM
using Robust.Shared.Collections;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Physics; // SCM
using Robust.Shared.Player;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

// This partial class contains code for turning a list of visible entities into actual entity states.
internal sealed partial class PvsSystem
{
    // SCM-start
    /// <summary>
    /// Generates a network entity state for the given entity.
    /// </summary>
    /// <param name="pvsSession">The receiving session, including the dedicated replay session.</param>
    /// <param name="entityUid">Uid of the entity to generate the state from.</param>
    /// <param name="fromTick">Only provide delta changes from this tick.</param>
    /// <param name="meta">The entity's metadata component</param>
    /// <param name="continuous">The entity was already in this session's PVS.</param>
    /// <returns>New entity State for the given entity.</returns>
    private EntityState GetEntityState(PvsSession pvsSession, EntityUid entityUid, GameTick fromTick,
        MetaDataComponent meta, bool continuous = false)
    {
        ICommonSession? player = pvsSession.Session;
        var share = continuous && _shareableStates != null && player != null &&
                    fromTick != GameTick.Zero && meta.LastComponentRemoved <= fromTick;
        // Spread consecutive baselines without growing the table. Always verify the full key.
        var hash = meta.NetEntity.Id ^ ((int)(fromTick.Value & 3u) << 10);
        ref var slot = ref _sharedDeltas[hash & (_sharedDeltas.Length - 1)];
        if (share && Volatile.Read(ref slot) is { } hit)
        {
            if (hit.FromTick == fromTick && hit.State.NetEntity == meta.NetEntity)
                return hit.State;

            // A collision falls back to the normal per-session state.
            share = false;
        }

        var changed = GetComponentChangeList(pvsSession, meta.NetComponents.Count);
        // SCM-end

        bool sendCompList = meta.LastComponentRemoved > fromTick;
        HashSet<ushort>? netComps = sendCompList ? GetNetComponentSet() : null;
        var stateEv = new ComponentGetState(player, fromTick);

        foreach (var (netId, component) in meta.NetComponents)
        {
            DebugTools.Assert(component.NetSyncEnabled);

            // SCM-start
            // Check before filtering: even a change hidden from this player must disqualify the entity.
            if (share && component.LastModifiedTick > fromTick &&
                (!_shareableStates![netId] || component.SendOnlyToOwner || component.SessionSpecific ||
                 fromTick <= component.CreationTick))
                share = false;
            // SCM-end

            if (component.Deleted || !component.Initialized)
            {
                share = false; // SCM
                Log.Error($"Entity manager returned deleted or uninitialized component of type {component.GetType()} on entity {ToPrettyString(entityUid)} while generating entity state data for {player?.Name ?? "replay"}");
                continue;
            }

            if (component.SendOnlyToOwner && player != null && player.AttachedEntity != entityUid)
                continue;

            if (component.LastModifiedTick <= fromTick)
            {
                if (sendCompList && (!component.SessionSpecific || player == null || EntityManager.CanGetComponentState(component, player)))
                    netComps!.Add(netId);
                continue;
            }

            if (component.SessionSpecific && player != null && !EntityManager.CanGetComponentState(component, player))
                continue;

            var state = ComponentState(entityUid, component, netId, ref stateEv, out var excludeReplays);

            if (state is IComponentDeltaState && fromTick <= component.CreationTick)
            {
                var fullStateEv = new ComponentGetState(player, GameTick.Zero);
                state = ComponentState(entityUid, component, netId, ref fullStateEv, out excludeReplays);
            }

            if (excludeReplays && player == null)
                continue;

            changed.Add(new ComponentChange(netId, state, component.LastModifiedTick));

            if (state != null)
            {
                DebugTools.Assert(fromTick > component.CreationTick || state is not IComponentDeltaState,
                    $"Expected full state for {ToPrettyString(entityUid)} / {EntityManager.ComponentFactory.CompName(component.GetType())}; got {state.GetType().Name}. From={fromTick}, event from={stateEv.FromTick}, creation={component.CreationTick}, modified={component.LastModifiedTick}.");
            }

            if (sendCompList)
                netComps!.Add(netId);
        }

        DebugTools.Assert(meta.EntityLastModifiedTick >= meta.LastComponentRemoved);
        DebugTools.Assert(GetEntity(meta.NetEntity) == entityUid);
        // SCM-start
        if (share && changed.Count > 0)
        {
            // All recipients keep the array. Only this worker owns the temporary list.
            DebugTools.Assert(netComps == null);
            var snapshot = new EntityState(meta.NetEntity, changed.ToArray(), meta.EntityLastModifiedTick);
            Volatile.Write(ref slot, new SharedDelta(fromTick, snapshot));
            ReturnChangeList(pvsSession, changed);
            return snapshot;
        }
        // SCM-end

        return new EntityState(meta.NetEntity, changed, meta.EntityLastModifiedTick, netComps);
    }

    private IComponentState? ComponentState(EntityUid uid, IComponent comp, ushort netId, ref ComponentGetState stateEv, out bool excludeReplays)
    {
        DebugTools.Assert(comp.NetSyncEnabled, $"Attempting to get component state for an un-synced component: {comp.GetType()}");
        // Reset the ComponentGetState data.
        stateEv.State = null;
        stateEv.ExcludeReplays = false;

        // SCM-start
        /* SCM - Reuse FixtureSystem.OnGetState copies after visibility and recipient checks.
           This code is licensed under AGPLv3. See AGPLv3.txt */
        // Fixtures always send the complete geometry, independent of the baseline.
        // Leave replays and initial snapshots out of the cache (potentially an entire map).
        var fixtures = comp is FixturesComponent geometry && _cacheFixtures && stateEv.Player != null &&
                       stateEv.FromTick != GameTick.Zero && !comp.SessionSpecific && !comp.SendOnlyToOwner
            ? geometry
            : null;
        if (fixtures != null && _fixtureSnapshots.TryGetValue(fixtures, out var cached))
        {
            excludeReplays = false;
            return cached;
        }
        // SCM-end

        _getStateHandlers![netId]?.Invoke(uid, comp, ref Unsafe.As<ComponentGetState, EntityEventBus.Unit>(ref stateEv));

        var state = stateEv.State;
        excludeReplays = stateEv.ExcludeReplays;
        // SCM-start
        if (fixtures != null && state != null && !excludeReplays)
            return _fixtureSnapshots.GetOrAdd(fixtures, state);
        // SCM-end
        return state;
    }

    /// <summary>
    /// Variant of <see cref="GetEntityState"/> that includes all entity data, including data that can be inferred implicitly from the entity prototype.
    /// </summary>
    // SCM-start
    private EntityState GetFullEntityState(PvsSession pvsSession, EntityUid entityUid, MetaDataComponent meta)
    {
        var bus = EntityManager.EventBusInternal;
        var player = pvsSession.Session;
        var changed = GetComponentChangeList(pvsSession, meta.NetComponents.Count);
        // SCM-end
        var stateEv = new ComponentGetState(player, GameTick.Zero);

        HashSet<ushort> netComps = GetNetComponentSet();

        foreach (var (netId, component) in meta.NetComponents)
        {
            DebugTools.Assert(component.NetSyncEnabled);

            if (component.SendOnlyToOwner && player.AttachedEntity != entityUid)
                continue;

            if (component.SessionSpecific && !EntityManager.CanGetComponentState(bus, component, player))
                continue;

            var state = ComponentState(entityUid, component, netId, ref stateEv, out _);
            DebugTools.Assert(state is not IComponentDeltaState);
            changed.Add(new ComponentChange(netId, state, component.LastModifiedTick));
            netComps.Add(netId);
        }

        var entState = new EntityState(meta.NetEntity, changed, meta.EntityLastModifiedTick, netComps);

        return entState;
    }

    /// <summary>
    /// Gets all entity states that have been modified after and including the provided tick.
    /// </summary>
    private void GetAllEntityStates(PvsSession pvsSession)
    {
        var session = pvsSession.Session;
        var toTick = _gameTiming.CurTick;
        var fromTick = pvsSession.FromTick;

        var toSend = _uidSetPool.Get();
        var chunkStates = new ValueList<EntityState>();
        // Null sessions are replays, which use the global deletion history.
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (session != null)
            pvsSession.SentUnculled = true;
        DebugTools.Assert(toSend.Count == 0);
        bool enumerateAll = false;
        DebugTools.AssertEqual(toTick, _gameTiming.CurTick);
        DebugTools.Assert(toTick > fromTick);

        // Null sessions imply this is a replay.
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (session == null)
        {
            enumerateAll = fromTick == GameTick.Zero;
        }
        else if (!_seenAllEnts.Contains(session))
        {
            enumerateAll = true;
            fromTick = GameTick.Zero;
        }

        if (toTick.Value - fromTick.Value > DirtyBufferSize)
        {
            // Fall back to enumerating over all entities.
            enumerateAll = true;
        }

        if (enumerateAll)
        {
            var query = AllEntityQuery<MetaDataComponent>();
            while (query.MoveNext(out var uid, out var md))
            {
                DebugTools.Assert(md.EntityLifeStage >= EntityLifeStage.Initialized, $"Entity {ToPrettyString(uid)} has not been initialized");
                DebugTools.Assert(md.EntityLifeStage < EntityLifeStage.Terminating, $"Entity {ToPrettyString(uid)} is/has been terminated");
                if (md.EntityLastModifiedTick <= fromTick)
                    continue;

                // Full-state requests must include implicit prototype-backed component data, not just deltas.
                var state = pvsSession.RequestedFull && session != null
                    ? GetFullEntityState(pvsSession, uid, md) // SCM
                    : GetEntityState(pvsSession, uid, fromTick, md); // SCM

                if (state.Empty)
                {
                    Log.Error($@"{nameof(GetEntityState)} returned an empty state while enumerating entities.
Tick: {fromTick}--{toTick}
Entity: {ToPrettyString(uid)}
Last modified: {md.EntityLastModifiedTick}
Metadata last modified: {md.LastModifiedTick}
Transform last modified: {Transform(uid).LastModifiedTick}");
                }

                AddOrderedState(pvsSession, state, md, ref chunkStates);
            }
        }
        else
        {
            for (var i = fromTick.Value + 1; i <= toTick.Value; i++)
            {
                if (!TryGetDirtyEntities(new GameTick(i), out var add, out var dirty))
                {
                    // This should be unreachable if `enumerateAll` is false.
                    throw new Exception($"Failed to get tick dirty data. tick: {i}, from: {fromTick}, to {toTick}, buffer: {DirtyBufferSize}");
                }

                foreach (var uid in add)
                {
                    if (!toSend.Add(uid) || !_metaQuery.TryGetComponent(uid, out var md))
                        continue;

                    DebugTools.Assert(md.EntityLifeStage >= EntityLifeStage.Initialized, $"Entity {ToPrettyString(uid)} has not been initialized");
                    DebugTools.Assert(md.EntityLifeStage < EntityLifeStage.Terminating, $"Entity {ToPrettyString(uid)} is/has been terminated");
                    DebugTools.Assert(md.EntityLastModifiedTick >= md.CreationTick, $"Entity {ToPrettyString(uid)} last modified tick is less than creation tick");
                    DebugTools.Assert(md.EntityLastModifiedTick > fromTick, $"Entity {ToPrettyString(uid)} last modified tick is less than from tick");

                    var state = GetEntityState(pvsSession, uid, fromTick, md); // SCM

                    if (state.Empty)
                    {
                        Log.Error($@"{nameof(GetEntityState)} returned an empty state for a new entity.
Tick: {fromTick}--{toTick}
Entity: {ToPrettyString(uid)}
Last modified: {md.EntityLastModifiedTick}
Metadata last modified: {md.LastModifiedTick}
Transform last modified: {Transform(uid).LastModifiedTick}");
                        ReturnEntityState(pvsSession, state); // SCM
                        continue;
                    }

                    AddOrderedState(pvsSession, state, md, ref chunkStates);
                }

                foreach (var uid in dirty)
                {
                    DebugTools.Assert(!add.Contains(uid));
                    if (!toSend.Add(uid) || !_metaQuery.TryGetComponent(uid, out var md))
                        continue;

                    DebugTools.Assert(md.EntityLifeStage >= EntityLifeStage.Initialized, $"Entity {ToPrettyString(uid)} has not been initialized");
                    DebugTools.Assert(md.EntityLifeStage < EntityLifeStage.Terminating, $"Entity {ToPrettyString(uid)} is/has been terminated");
                    DebugTools.Assert(md.EntityLastModifiedTick >= md.CreationTick, $"Entity {ToPrettyString(uid)} last modified tick is less than creation tick");
                    DebugTools.Assert(md.EntityLastModifiedTick > fromTick, $"Entity {ToPrettyString(uid)} last modified tick is less than from tick");

                    var state = GetEntityState(pvsSession, uid, fromTick, md); // SCM
                    if (!state.Empty)
                        AddOrderedState(pvsSession, state, md, ref chunkStates);
                    else
                        ReturnEntityState(pvsSession, state); // SCM
                }
            }
        }

        pvsSession.States.AddRange(chunkStates);
        _uidSetPool.Return(toSend);
    }

    private static void AddOrderedState(
        PvsSession pvsSession,
        EntityState state,
        MetaDataComponent meta,
        ref ValueList<EntityState> chunkStates)
    {
        if ((meta.Flags & MetaDataFlags.ChunkEntity) != 0)
        {
            chunkStates.Add(state);
            return;
        }

        // Chunk entities are nullspace entities, so their root relationship is not captured by the client's
        // transform-parent state sort. Keep all-game-state emission consistent with PVS chunk emission: roots first,
        // attached chunk entities second.
        pvsSession.States.Add(state);
    }
}
