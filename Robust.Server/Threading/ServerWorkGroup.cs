// SCM-start
using System;
using System.Collections.Generic;
using System.Threading;
using Robust.Shared.Log;
using Robust.Shared.Threading;

namespace Robust.Server.Threading;

internal interface IWorkGroupSender
{
    bool Started { get; }
    void Wake();
}

/// <summary>
/// A single producer starts and joins each pass. Helpers claim ranges as they run.
/// The producer can drain local work. Sends stay on background threads.
/// </summary>
internal sealed class ServerWorkGroup : IThreadPoolWorkItem
{
    private readonly object _gate = new();
    private readonly Action<IThreadPoolWorkItem> _enqueue;
    private int _queued;
    private int _active;
    private int _limit;
    private bool _background;
    private int _next;
    private int _count;
    private int _batch;
    private IParallelRangeRobustJob? _job;
    private ISawmill? _rangeLog;
    private ExecutionContext? _context;
    private List<Exception>? _errors;

    public bool Running => _job != null;

    internal static int HelperCount(IParallelManager manager) =>
        Math.Max(0, Math.Min(Environment.ProcessorCount, manager.ParallelProcessCount) - 1);

    public ServerWorkGroup() : this(static item => ThreadPool.UnsafeQueueUserWorkItem(item, preferLocal: false))
    {
    }

    internal ServerWorkGroup(Action<IThreadPoolWorkItem> enqueue)
    {
        _enqueue = enqueue;
    }

    internal static bool TryRunParallel(
        ref ServerWorkGroup? group,
        IParallelManager manager,
        IParallelRobustJob job,
        int count,
        ISawmill log)
    {
        if (count / (float) job.BatchSize <= job.MinimumBatchParallel)
            return false;

        group ??= new ServerWorkGroup();
        group.Start(job, count, HelperCount(manager), log);
        group.Join();
        return true;
    }

    public void Start(
        IParallelRobustJob job,
        int count,
        int helpers,
        ISawmill? rangeLog = null,
        IWorkGroupSender? sender = null)
    {
        int add;
        lock (_gate)
        {
            if (_job != null)
                throw new InvalidOperationException("The previous pass has not been joined.");

            _job = job;
            _batch = job.BatchSize;
            _count = count;
            _next = 0;
            _background = sender != null;
            var workers = _background ? Math.Max(1, helpers) : helpers;
            _limit = Math.Min(workers, (count + _batch - 1) / _batch);
            _rangeLog = rangeLog;
            // Preserve the caller's context when replacing Parallel.For. Logged ranges mirror raw pool jobs.
            _context = rangeLog == null ? ExecutionContext.Capture() : null;

            // Reuse delayed callbacks so a stalled pool cannot accumulate a new set every tick.
            // Until the sender starts, let pool workers claim all outgoing ranges.
            add = Math.Max(0, _limit - (sender is { Started: true } ? 1 : 0) - _queued);
            _queued += add;
        }

        sender?.Wake();
        for (var i = 0; i < add; i++)
        {
            // Callbacks already in flight can claim the last range while the producer is queuing.
            if (Volatile.Read(ref _next) >= count)
            {
                lock (_gate)
                    _queued -= add - i;
                break;
            }

            _enqueue(this);
        }

        if (_limit == 0)
            Join();
    }

    public void Join()
    {
        if (_job == null)
            return;

        if (!_background && Volatile.Read(ref _next) < _count)
            RunInContext();

        lock (_gate)
        {
            while (_active > 0 || Volatile.Read(ref _next) < _count)
                Monitor.Wait(_gate);

            _job = null;
            _rangeLog = null;
            _context = null;
            if (_errors is not { } errors)
                return;

            _errors = null;
            throw new AggregateException(errors);
        }
    }

    void IThreadPoolWorkItem.Execute() => RunHelper(true);

    internal void RunHelper(bool queued)
    {
        lock (_gate)
        {
            if (queued)
                _queued--;

            if (_job == null || _active >= _limit || Volatile.Read(ref _next) >= _count)
                return;

            _active++;
        }

        try
        {
            RunInContext();
        }
        finally
        {
            lock (_gate)
            {
                if (--_active == 0)
                    Monitor.Pulse(_gate);
            }
        }
    }

    private void RunInContext()
    {
        try
        {
            if (_context is { } context)
                ExecutionContext.Run(context, static state => ((ServerWorkGroup)state!).Drain(), this);
            else
                Drain();
        }
        catch (Exception e)
        {
            // Stop claiming new ranges. Join propagates failures after all active helpers have exited.
            Interlocked.Exchange(ref _next, _count);
            lock (_gate)
                (_errors ??= new()).Add(e);
        }
    }

    private void Drain()
    {
        int start;
        while ((start = Interlocked.Add(ref _next, _batch) - _batch) < _count)
        {
            try
            {
                _job!.ExecuteRange(start, Math.Min(_count, start + _batch));
            }
            catch (Exception e) when (_rangeLog != null)
            {
                // Isolate failures per range just like ParallelManager.
                _rangeLog.Log(LogLevel.Error, e, "Caught exception while processing a parallel range.");
            }
        }
    }
}
// SCM-end
