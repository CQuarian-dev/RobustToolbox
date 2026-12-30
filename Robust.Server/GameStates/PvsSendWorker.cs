// SCM-start
using System;
using System.Threading;
using Robust.Server.Threading;
using Robust.Shared.Log;

namespace Robust.Server.GameStates;

/// <summary>
/// Keep network sends off the game thread. NetManager queues another pool item per packet
/// when an unordered message originates on that thread. One signal covers both outgoing passes.
/// </summary>
internal sealed class PvsSendWorker : IDisposable, IWorkGroupSender
{
    private readonly ServerWorkGroup _send;
    private readonly ServerWorkGroup _leave;
    private readonly AutoResetEvent _ready = new(false);
    private readonly object _startGate = new();
    private volatile Thread? _thread;
    private volatile bool _stopping;

    public bool Started => _thread != null;

    public PvsSendWorker(ServerWorkGroup send, ServerWorkGroup leave)
    {
        _send = send;
        _leave = leave;
    }

    public static PvsSendWorker QueueStart(ServerWorkGroup send, ServerWorkGroup leave, ISawmill log)
    {
        var sender = new PvsSendWorker(send, leave);
        ThreadPool.UnsafeQueueUserWorkItem(static args =>
        {
            try
            {
                args.Sender.Start();
            }
            catch (Exception e)
            {
                args.Log.Log(LogLevel.Error, e, "PVS sender failed to start, using pool workers.");
            }
        }, (Sender: sender, Log: log), preferLocal: false);
        return sender;
    }

    internal void Start()
    {
        lock (_startGate)
        {
            if (_stopping || _thread != null)
                return;

            var thread = new Thread(Run) { Name = "PVS send", IsBackground = true };
            thread.UnsafeStart();
            _thread = thread;
        }
    }

    public void Wake() => _ready.Set();

    private void Run()
    {
        while (true)
        {
            _ready.WaitOne();
            if (_stopping)
                return;

            _send.RunHelper(false);
            _leave.RunHelper(false);
        }
    }

    public void Dispose()
    {
        lock (_startGate)
        {
            if (_stopping)
                return;

            _stopping = true;
            _ready.Set();
        }

        _thread?.Join();
        _ready.Dispose();
    }
}
// SCM-end
