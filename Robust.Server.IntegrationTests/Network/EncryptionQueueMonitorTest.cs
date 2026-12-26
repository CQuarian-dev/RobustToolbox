/*
 * LuaCorp - This file is licensed under AGPLv3
 * Copyright (c) 2026 LuaCorp Contributors
 * See AGPLv3.txt for details.
 */
using System.Collections.Concurrent;
// LuaM-start
using Stopwatch = System.Diagnostics.Stopwatch;
using Lidgren.Network;
using Robust.Shared.Upload;
// LuaM-end
using Moq;
using NUnit.Framework;
using Robust.Shared;
using Robust.Shared.Log;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages;
using Robust.Shared.Network.Messages.Transfer;
using Robust.Shared.Profiling;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Server.Network;

// LuaM-start
public sealed class EncryptionQueueMonitorTest : RobustIntegrationTest
{
    [Test]
    public void SeveralShortMainThreadWaitsAreReportedTogetherWithoutWorkerTime()
    {
        var lines = new ConcurrentQueue<string>();
        var monitor = CreateMonitor(lines, new ProfManager());
        using (monitor.BeginPhase("input", new GameTick(41)))
            monitor.Record(typeof(MsgState), TimeSpan.FromMilliseconds(90), false);

        using (monitor.BeginPhase("tick", new GameTick(41)))
        {
            monitor.Record(typeof(MsgState), TimeSpan.FromMilliseconds(60), false);
            var worker = new Thread(() =>
                monitor.Record(typeof(MsgState), TimeSpan.FromMilliseconds(500), false));
            worker.Start();
            Assert.That(worker.Join(TimeSpan.FromSeconds(5)), Is.True);
            monitor.Record(typeof(MsgTransferData), TimeSpan.FromMilliseconds(80), false);
        }

        using (monitor.BeginPhase("tick", new GameTick(42)))
            monitor.Record(typeof(MsgState), TimeSpan.FromMilliseconds(10), false);

        var messages = lines.ToArray();
        Assert.That(messages, Has.Length.EqualTo(2));
        Assert.That(messages[0], Does.Contain("thread=worker").And.Contain("wait=500"));
        Assert.That(messages[1], Does.Contain("thread=main phase=tick tick=41 count=2"));
        Assert.That(messages[1], Does.Contain("total=140").And.Contain("max=80"));
        Assert.That(messages[1], Does.Contain("message=MsgTransferData failures=0"));
    }

    [Test]
    public async Task FailedWaitPreservesExceptionAndClosesProfilerGroup()
    {
        var server = StartServer();
        await server.WaitIdleAsync();
        var profiler = server.ResolveDependency<ProfManager>();
        var lines = new ConcurrentQueue<string>();
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.ProfEnabled, true);
            var monitor = CreateMonitor(lines, profiler);
            var error = new IOException("private payload");
            var ex = Assert.Throws<AggregateException>(() =>
            {
                using var phase = monitor.BeginPhase("tick", new GameTick(77));
                monitor.Wait(ValueTask.FromException(error), typeof(MsgTransferData));
            });

            Assert.That(ex!.InnerException, Is.SameAs(error));
            Assert.That(profiler.GetStringIdx("Server encryption wait"), Is.Not.Null);
            var line = lines.Single();
            Assert.That(line, Does.Contain("tick=77 count=1").And.Contain("failures=1"));
            Assert.That(line, Does.Not.Contain(error.Message));
        });
    }

    [Test]
    public void SlowPacketBatchReportsOnePeakAndSeparatesHandlerTime()
    {
        var lines = new ConcurrentQueue<string>();
        var log = new Mock<ISawmill>();
        log.Setup(l => l.Warning(It.IsAny<string>())).Callback<string>(lines.Enqueue);
        var tick = new GameTick(437300);
        var pause = GC.GetTotalPauseDuration();
        var timings = new NetManager.PacketTimings();
        var ms = Stopwatch.Frequency / 1000;
        timings.Record(1, NetIncomingMessageType.Data, typeof(MsgStateAck), 0, ms, 2 * ms);
        timings.Report(log.Object, tick, 1, TimeSpan.FromMilliseconds(2), pause);
        Assert.That(lines, Is.Empty);

        timings.Record(2, NetIncomingMessageType.Data, typeof(GamePrototypeLoadMessage), 3 * ms, 7 * ms, 127 * ms);
        timings.Record(3, NetIncomingMessageType.StatusChanged, null, 128 * ms, 128 * ms, 130 * ms);
        timings.Report(log.Object, tick, 3, TimeSpan.FromMilliseconds(130), pause);

        var line = lines.Single();
        Assert.That(line, Does.Contain("tick=437300 count=3 total=130").And.Contain("dispatch=128"));
        Assert.That(line, Does.Contain("handlers=123").And.Contain("GC="));
        Assert.That(line, Does.Contain("slowest=GamePrototypeLoadMessage index=2 max=124").And.Contain("handler=120"));
    }

    private static NetManager.EncryptionQueueMonitor CreateMonitor(ConcurrentQueue<string> lines, ProfManager profiler)
    {
        var log = new Mock<ISawmill>();
        log.Setup(l => l.Warning(It.IsAny<string>())).Callback<string>(lines.Enqueue);
        return new NetManager.EncryptionQueueMonitor(Environment.CurrentManagedThreadId, log.Object, profiler);
    }
}
// LuaM-end
