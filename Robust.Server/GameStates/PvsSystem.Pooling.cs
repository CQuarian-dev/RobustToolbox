using System;
using System.Collections.Concurrent; // SCM
using System.Collections.Generic;
using Microsoft.Extensions.ObjectPool;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Utility;
using SharpZstd.Interop;

namespace Robust.Server.GameStates;

// This partial class contains code for pooling objects to avoid allocations.
internal sealed partial class PvsSystem
{
    /// <summary>
    /// Maximum number of pooled objects.
    /// </summary>
    private const int MaxVisPoolSize = 1024;

    private readonly ObjectPool<List<PvsIndex>> _entDataListPool
        = new DefaultObjectPool<List<PvsIndex>>(new ListPolicy<PvsIndex>(), MaxVisPoolSize);

    // SCM-start
    // Each session owns its batches until serialization finishes. Retain at most MaxVisPoolSize lists.
    // Rent 32 slots together so workers touch the shared queue once per batch.
    // Only the owning serializer sees the chain. Live lists belong to the states,
    // so any cleared list can fill any vacated slot, regardless of return order.
    internal sealed class ChangeBatch
    {
        public const int Size = 32;
        public readonly List<ComponentChange>?[] Lists = new List<ComponentChange>[Size];
        public int InUse;
        public ChangeBatch? Previous;
    }

    private readonly ConcurrentQueue<ChangeBatch> _changeBatches = CreateChangeBatches();

    private static ConcurrentQueue<ChangeBatch> CreateChangeBatches()
    {
        var pool = new ConcurrentQueue<ChangeBatch>();
        for (var i = 0; i < MaxVisPoolSize / ChangeBatch.Size; i++)
            pool.Enqueue(new ChangeBatch());
        return pool;
    }
    // SCM-end

    private readonly ObjectPool<HashSet<EntityUid>> _uidSetPool
        = new DefaultObjectPool<HashSet<EntityUid>>(new SetPolicy<EntityUid>(), MaxVisPoolSize);

    private readonly ObjectPool<HashSet<ushort>> _netComponentSetPool
        = new DefaultObjectPool<HashSet<ushort>>(new SetPolicy<ushort>(), MaxVisPoolSize);

    private readonly ObjectPool<PvsChunk> _chunkPool =
        new DefaultObjectPool<PvsChunk>(new PvsChunkPolicy(), 256);

    private sealed class PvsChunkPolicy : PooledObjectPolicy<PvsChunk>
    {
        public override PvsChunk Create()
        {
            return new PvsChunk();
        }

        public override bool Return(PvsChunk obj)
        {
            obj.Wipe();
            return true;
        }
    }

    private sealed class PvsThreadResourcesObjectPolicy(int ce) : IPooledObjectPolicy<PvsThreadResources>
    {
        PvsThreadResources IPooledObjectPolicy<PvsThreadResources>.Create()
        {
            var res = new PvsThreadResources();
            res.CompressionContext.SetParameter(ZSTD_cParameter.ZSTD_c_compressionLevel, ce);
            return res;
        }

        bool IPooledObjectPolicy<PvsThreadResources>.Return(PvsThreadResources _)
        {
            return true;
        }
    }

    private sealed class PvsThreadResources
    {
        public ZStdCompressionContext CompressionContext = new();

        ~PvsThreadResources()
        {
            CompressionContext.Dispose();
        }
    }

    // SCM-start
    private List<ComponentChange> GetComponentChangeList(PvsSession session, int capacity)
    {
        var batch = session.ChangeLists;
        if (batch == null || batch.InUse == ChangeBatch.Size)
        {
            // A large snapshot can temporarily exceed the shared retention limit.
            if (!_changeBatches.TryDequeue(out batch))
                return new List<ComponentChange>(capacity);

            batch.Previous = session.ChangeLists;
            session.ChangeLists = batch;
        }

        ref var slot = ref batch.Lists[batch.InUse++];
        var list = slot;
        if (list == null)
            return new List<ComponentChange>(capacity);

        slot = null;
        list.EnsureCapacity(capacity);
        return list;
    }

    private void ReturnBatch(PvsSession session, ChangeBatch batch)
    {
        session.ChangeLists = batch.Previous;
        batch.Previous = null;
        batch.InUse = 0;
        _changeBatches.Enqueue(batch);
    }
    // SCM-end

    private HashSet<ushort> GetNetComponentSet()
    {
        return _netComponentSetPool.Get();
    }

    // SCM-start
    private void ReturnChangeList(PvsSession session, List<ComponentChange> changes)
    {
        changes.Clear();
        if (session.ChangeLists is { InUse: > 0 } batch)
        {
            batch.Lists[--batch.InUse] = changes;
            // Keep one batch for repeated empty deltas until this session finishes.
            if (batch.InUse == 0 && batch.Previous != null)
                ReturnBatch(session, batch);
        }
    }

    private void ReturnEntityState(PvsSession session, EntityState state)
    {
        if (state.ComponentChanges.Value is List<ComponentChange> changes)
            ReturnChangeList(session, changes);
        // SCM-end

        if (state.NetComponents is { } netComps)
        {
            _netComponentSetPool.Return(netComps);
            state.NetComponents = null;
        }
    }

    internal void ClearSessionState(PvsSession session)
    {
        foreach (var state in session.States)
        {
            ReturnEntityState(session, state); // SCM
        }

        session.ClearState();
        // SCM-start
        // A state provider may fail before its visibility list is transferred to history.
        if (session.ToSend is { } pending)
        {
            session.ToSend = null;
            _entDataListPool.Return(pending);
        }

        while (session.ChangeLists is { } batch)
            ReturnBatch(session, batch);
        // SCM-end
    }
}
