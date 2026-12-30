using System;
using System.Threading;
using Microsoft.Extensions.ObjectPool;
using Robust.Shared.Configuration;
using Robust.Shared.IoC;
using Robust.Shared.Log;

namespace Robust.Shared.Threading;

[NotContentImplementable]
public interface IParallelManager
{
    event Action ParallelCountChanged;

    int ParallelProcessCount { get; }

    // SCM-start
    int PhysicsParallelCount => ParallelProcessCount;
    int PvsParallelCount => ParallelProcessCount;
    // SCM-end

    /// <summary>
    /// Add the delegate to <see cref="ParallelCountChanged"/> and immediately invoke it.
    /// </summary>
    void AddAndInvokeParallelCountChanged(Action changed);

    // SCM-start
    /// <summary>Queue one job. The caller owns the returned completion handle.</summary>
    WaitHandle Process(IRobustJob job);
    // SCM-end

    public void ProcessNow(IRobustJob job);

    /// <summary>
    /// Takes in a parallel job and runs it the specified amount.
    /// </summary>
    void ProcessNow(IParallelRobustJob jobs, int amount);

    /// <summary>
    /// Processes a robust job sequentially if desired.
    /// </summary>
    void ProcessSerialNow(IParallelRobustJob jobs, int amount);

    /// <summary>
    /// Takes in a parallel job and runs it without blocking.
    /// </summary>
    WaitHandle Process(IParallelRobustJob jobs, int amount);

    /// <summary>
    /// Takes in a bulk parallel job and runs it the specified amount.
    /// </summary>
    /// <param name="jobs">The bulk parallel job to process.</param>
    /// <param name="amount">The total number of elements to process.</param>
    void ProcessNow(IParallelBulkRobustJob jobs, int amount);

    /// <summary>
    /// Processes a bulk robust job sequentially if desired.
    /// </summary>
    /// <param name="jobs">The bulk parallel job to process.</param>
    /// <param name="amount">The total number of elements to process.</param>
    void ProcessSerialNow(IParallelBulkRobustJob jobs, int amount);

    /// <summary>
    /// Takes in a bulk parallel job and runs it without blocking.
    /// </summary>
    /// <param name="jobs">The bulk parallel job to process.</param>
    /// <param name="amount">The total number of elements to process.</param>
    /// <returns>A wait handle that signals when the job is complete.</returns>
    WaitHandle Process(IParallelBulkRobustJob jobs, int amount);
}

// SCM-start
/// <summary>Single owner. Join exactly once, then discard the reference.</summary>
internal interface IParallelCompletion
{
    void WaitAndReturn();
}
// SCM-end

internal interface IParallelManagerInternal : IParallelManager
{
    void Initialize();

    // SCM-start
    // A synchronous implementation has no outstanding work to join.
    IParallelCompletion? ProcessTracked(IParallelRangeRobustJob job, int amount)
    {
        if (amount > 0)
            job.ExecuteRange(0, amount);

        return null;
    }
    // SCM-end
}

internal sealed partial class ParallelManager : IParallelManagerInternal
{
    [Dependency] private IConfigurationManager _cfg = default!;
    [Dependency] private ILogManager _logs = default!;

    public event Action? ParallelCountChanged;
    public int ParallelProcessCount { get; private set; }

    // SCM-start
    private int _physicsCount;
    private int _pvsCount;
    public int PhysicsParallelCount => _physicsCount > 0 ? _physicsCount : ParallelProcessCount;
    public int PvsParallelCount => _pvsCount > 0 ? _pvsCount : ParallelProcessCount;
    // SCM-end

    public static readonly ManualResetEventSlim DummyResetEvent = new(true);

    private ISawmill _sawmill = default!;

    // Without pooling it's hard to keep task allocations down for classes
    // This lets us avoid re-allocating the ManualResetEventSlims constantly when we just need a way to signal job completion
    // and Parallel.For is really not built for running parallel tasks every tick.

    private readonly ObjectPool<InternalJob> _jobPool =
        new DefaultObjectPool<InternalJob>(new DefaultPooledObjectPolicy<InternalJob>(), 1024);

    private readonly ObjectPool<InternalParallelRangeJob> _parallelPool =
        new DefaultObjectPool<InternalParallelRangeJob>(new DefaultPooledObjectPolicy<InternalParallelRangeJob>(), 1024);

    /// <summary>
    /// Used internally for Parallel jobs, for external callers it gets garbage collected.
    /// </summary>
    private readonly ObjectPool<ParallelTracker> _trackerPool =
        new DefaultObjectPool<ParallelTracker>(new DefaultPooledObjectPolicy<ParallelTracker>(), 1024);

    public void Initialize()
    {
        _sawmill = _logs.GetSawmill("parallel");
        _cfg.OnValueChanged(CVars.ThreadParallelCount, UpdateCVar, true);
        // SCM-start
        // Only the server registers these overrides. Each loop samples its own limit at entry.
        if (_cfg.IsCVarRegistered(CVars.ThreadPhysicsParallelCount.Name))
            _cfg.OnValueChanged(CVars.ThreadPhysicsParallelCount, v => _physicsCount = Math.Min(v, Environment.ProcessorCount), true);
        if (_cfg.IsCVarRegistered(CVars.ThreadPvsParallelCount.Name))
            _cfg.OnValueChanged(CVars.ThreadPvsParallelCount, v => _pvsCount = Math.Min(v, Environment.ProcessorCount), true);
        // SCM-end
    }

    public void AddAndInvokeParallelCountChanged(Action changed)
    {
        ParallelCountChanged += changed;
        changed();
    }

    private InternalParallelRangeJob GetParallelJob(
        IParallelRangeRobustJob job,
        int start,
        int end,
        ParallelTracker tracker)
    {
        var internalJob = _parallelPool.Get();
        internalJob.Set(_sawmill, job, start, end, tracker, _parallelPool);
        return internalJob;
    }

    private void UpdateCVar(int value)
    {
        // SCM-start
        // Only limit engine parallel loops. Idle workers fluctuate and the pool is shared with unrelated tasks.
        var count = value > 0 ? value : Environment.ProcessorCount;
        if (count == ParallelProcessCount)
            return;

        ParallelProcessCount = count;
        ParallelCountChanged?.Invoke();
        // SCM-end
    }

    /// <inheritdoc/>
    public WaitHandle Process(IRobustJob job)
    {
        // SCM-start
        // The caller may still be waiting when the pooled wrapper is reused.
        var completion = new ManualResetEvent(false);
        var subJob = _jobPool.Get();
        subJob.Set(_sawmill, job, completion, _jobPool);
        // SCM-end
        // From what I can tell preferLocal is more of a !forceGlobal flag.
        // Also UnsafeQueue should be fine as long as we don't use async locals.
        ThreadPool.UnsafeQueueUserWorkItem(subJob, true);
        return completion; // SCM
    }

    public void ProcessNow(IRobustJob job)
    {
        job.Execute();
    }

    public void ProcessNow(IParallelRobustJob jobs, int amount) =>
        ProcessNow((IParallelRangeRobustJob) jobs, amount);

    public void ProcessNow(IParallelBulkRobustJob jobs, int amount) =>
        ProcessNow((IParallelRangeRobustJob) jobs, amount);

    public void ProcessSerialNow(IParallelRobustJob jobs, int amount) =>
        ProcessSerialNow((IParallelRangeRobustJob) jobs, amount);

    public void ProcessSerialNow(IParallelBulkRobustJob jobs, int amount) =>
        ProcessSerialNow((IParallelRangeRobustJob) jobs, amount);

    public WaitHandle Process(IParallelRobustJob jobs, int amount) =>
        Process((IParallelRangeRobustJob) jobs, amount);

    public WaitHandle Process(IParallelBulkRobustJob jobs, int amount) =>
        Process((IParallelRangeRobustJob) jobs, amount);

    public void ProcessNow(IParallelRangeRobustJob job, int amount)
    {
        var batches = amount / (float) job.BatchSize;

        // Below the threshold so just do it now.
        if (batches <= job.MinimumBatchParallel)
        {
            ProcessSerialNow(job, amount);
            return;
        }

        ProcessTracked(job, amount).WaitAndReturn(); // SCM
    }

    public void ProcessSerialNow(IParallelRangeRobustJob jobs, int amount)
    {
        if (amount <= 0)
            return;

        jobs.ExecuteRange(0, amount);
    }

    public WaitHandle Process(IParallelRangeRobustJob job, int amount)
    {
        var tracker = InternalProcess(job, amount);
        return tracker.Event.WaitHandle;
    }

    // SCM-start
    public IParallelCompletion ProcessTracked(IParallelRangeRobustJob job, int amount)
    {
        var tracker = _trackerPool.Get();
        tracker.Owner = _trackerPool;
        // Materialize the kernel event before a worker can signal a reusable tracker.
        _ = tracker.Event.WaitHandle;
        return InternalProcess(job, amount, tracker);
    }

    private ParallelTracker InternalProcess(IParallelRangeRobustJob job, int amount, ParallelTracker? tracker = null)
    {
        var batches = (int) MathF.Ceiling(amount / (float) job.BatchSize);
        var batchSize = job.BatchSize;
        // Public Process hands out a WaitHandle that may outlive this pass. Never recycle it.
        tracker ??= new ParallelTracker();
        // SCM-end

        // Need to set this up front to avoid firing too early.
        tracker.Event.Reset();
        if (amount <= 0)
        {
            tracker.Event.Set();
            return tracker;
        }

        tracker.PendingTasks = batches;

        for (var i = 0; i < batches; i++)
        {
            var start = i * batchSize;
            var end = Math.Min(start + batchSize, amount);
            var subJob = GetParallelJob(job, start, end, tracker);

            // From what I can tell preferLocal is more of a !forceGlobal flag.
            // Also UnsafeQueue should be fine as long as we don't use async locals.
            ThreadPool.UnsafeQueueUserWorkItem(subJob, true);
        }

        return tracker;
    }

    #region Jobs

    /// <summary>
    /// Runs an <see cref="IRobustJob"/> and handles cleanup.
    /// </summary>
    private sealed class InternalJob : IRobustJob, IThreadPoolWorkItem
    {
        private ISawmill _sawmill = default!;
        private IRobustJob _robust = default!;

        // SCM-start
        private ManualResetEvent _completion = default!;
        private ObjectPool<InternalJob> _parentPool = default!;

        public void Set(ISawmill sawmill, IRobustJob job, ManualResetEvent completion, ObjectPool<InternalJob> parentPool)
        {
            _sawmill = sawmill;
            _robust = job;
            _completion = completion;
            _parentPool = parentPool;
        }
        // SCM-end

        public void Execute()
        {
            try
            {
                _robust.Execute();
            }
            catch (Exception exc)
            {
                _sawmill.Error($"Exception in ParallelManager: {exc}");
            }
            finally
            {
                // SCM-start
                var completion = _completion;
                _completion = default!;
                _robust = default!;
                try
                {
                    completion.Set();
                }
                catch (ObjectDisposedException)
                {
                    // The caller stopped waiting and released its handle.
                }
                // SCM-end
                _parentPool.Return(this);
            }
        }
    }

    /// <summary>
    /// Runs a <see cref="IParallelRangeRobustJob"/> for a specified range and handles cleanup.
    /// This is so jobs that process per-element (<see cref="IParallelRobustJob"/>)
    /// and jobs that process in bulk (<see cref="IParallelBulkRobustJob"/>) can both use it.
    /// </summary>
    private sealed class InternalParallelRangeJob : IRobustJob, IThreadPoolWorkItem
    {
        private IParallelRangeRobustJob _robust = default!;
        private int _start;
        private int _end;

        private ISawmill _sawmill = default!;

        private ParallelTracker _tracker = default!;
        private ObjectPool<InternalParallelRangeJob> _parentPool = default!;

        public void Set(
            ISawmill sawmill,
            IParallelRangeRobustJob robust,
            int start,
            int end,
            ParallelTracker tracker,
            ObjectPool<InternalParallelRangeJob> parentPool)
        {
            _sawmill = sawmill;
            _robust = robust;
            _start = start;
            _end = end;
            _tracker = tracker;
            _parentPool = parentPool;
        }

        public void Execute()
        {
            try
            {
                _robust.ExecuteRange(_start, _end);
            }
            catch (Exception exc)
            {
                _sawmill.Error($"Exception in ParallelManager: {exc}");
            }
            finally
            {
                // SCM-start
                // An idle wrapper must not keep the previous job's buffers or wait handle alive.
                var tracker = _tracker;
                _tracker = default!;
                _robust = default!;
                tracker.Set();
                // SCM-end
                _parentPool.Return(this);
            }
        }
    }

    /// <summary>
    /// Tracks jobs internally. This is because WaitHandle has a max limit of 64 tasks.
    /// So we'll just decrement PendingTasks in lieu.
    /// </summary>
    private sealed class ParallelTracker : IParallelCompletion // SCM
    {
        public readonly ManualResetEventSlim Event = new();
        public int PendingTasks;

        // SCM-start
        public ObjectPool<ParallelTracker>? Owner;

        public void WaitAndReturn()
        {
            var owner = Owner ?? throw new InvalidOperationException("The job was already joined.");
            Event.WaitHandle.WaitOne();
            Owner = null;
            owner.Return(this);
        }
        // SCM-end

        /// <summary>
        /// Marks the tracker as having 1 less pending task.
        /// </summary>
        public void Set()
        {
            // We should atomically get new value of PendingTasks
            // as the result of Decrement call and use it to prevent data race.
            if (Interlocked.Decrement(ref PendingTasks) <= 0)
                Event.Set();
        }
    }

    #endregion
}

