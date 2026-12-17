/*
 * LuaCorp - This file is licensed under AGPLv3
 * Copyright (c) 2026 LuaCorp Contributors
 * See AGPLv3.txt for details.
 */
using System.Collections.Concurrent;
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

    private static NetManager.EncryptionQueueMonitor CreateMonitor(ConcurrentQueue<string> lines, ProfManager profiler)
    {
        var log = new Mock<ISawmill>();
        log.Setup(l => l.Warning(It.IsAny<string>())).Callback<string>(lines.Enqueue);
        return new NetManager.EncryptionQueueMonitor(Environment.CurrentManagedThreadId, log.Object, profiler);
    }
}
// LuaM-end
