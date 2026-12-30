using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Shared; // SCM
using Robust.Shared.Configuration;
using Robust.Shared.IntegrationTests.Configuration;
using Robust.Shared.Log;
using Robust.Shared.Threading; // SCM
using Robust.Server.Configuration; // SCM

namespace Robust.UnitTesting.Shared.Configuration;

[Parallelizable(ParallelScope.All)]
[TestFixture]
[TestOf(typeof(ConfigurationManagerTest))]
internal sealed class ConfigurationIntegrationTest : RobustIntegrationTest
{
    // SCM-start
    [Test]
    public async Task PerformanceOverridesPreserveFileAndHostSettings()
    {
        using var server = StartServer();
        await server.WaitAssertion(() =>
        {
            var cfg = server.Resolve<IServerNetConfigurationManager>();
            var compression = CVars.NetPvsCompressLevel;
            var asyncSend = CVars.NetPvsAsync;
            cfg.SetCVar(compression, 2);
            ((IConfigurationManagerInternal) cfg).OverrideConVars([(compression.Name, "1")]);
            var initialAsync = cfg.GetCVar(asyncSend);

            byte[] SavedConfig()
            {
                using var output = new System.IO.MemoryStream();
                cfg.SaveToTomlStream(output, [compression.Name, asyncSend.Name]);
                return output.ToArray();
            }

            var original = SavedConfig();
            cfg.SetPerformanceOverride(compression, 3);
            cfg.SetPerformanceOverride(compression, 2);
            cfg.SetPerformanceOverride(asyncSend, !initialAsync);
            Assert.That(cfg.GetCVar(asyncSend), Is.EqualTo(!initialAsync));
            Assert.That(cfg.GetCVar(compression), Is.EqualTo(2));
            Assert.That(SavedConfig(), Is.EqualTo(original));
            Assert.Throws<ArgumentException>(() => cfg.SetPerformanceOverride(CVars.ProfEnabled, false));

            cfg.ResetPerformanceOverrides();
            Assert.That(cfg.GetCVar(compression), Is.EqualTo(1));
            Assert.That(cfg.GetCVar(asyncSend), Is.EqualTo(initialAsync));
            Assert.That(SavedConfig(), Is.EqualTo(original));
            cfg.SetPerformanceOverride(compression, 3);
            cfg.SetCVar(compression, 2);
            cfg.ResetPerformanceOverrides();
            Assert.That(cfg.GetCVar(compression), Is.EqualTo(2));
            cfg.SetPerformanceOverride(compression, 1);
            cfg.SetCVar(compression, 1);
            cfg.ResetPerformanceOverrides();
            Assert.That(cfg.GetCVar(compression), Is.EqualTo(1));
            Assert.That(SavedConfig(), Is.Not.EqualTo(original));

            var physics = CVars.ThreadPhysicsParallelCount;
            var parallel = server.Resolve<IParallelManager>();
            cfg.SetCVar(physics, 2);
            cfg.SetPerformanceOverride(physics, 3);
            using var file = new System.IO.MemoryStream("[thread]\nphysics_parallel_count = 0\n"u8.ToArray());
            cfg.LoadFromTomlStream(file);
            Assert.That(cfg.GetCVar(physics), Is.EqualTo(3));
            Assert.That(parallel.PhysicsParallelCount, Is.EqualTo(Math.Min(3, Environment.ProcessorCount)));

            cfg.SetPerformanceOverride(compression, 2);
            ((IConfigurationManagerInternal) cfg).OverrideConVars([(compression.Name, "3")]);
            cfg.ResetPerformanceOverrides();
            Assert.That(cfg.GetCVar(compression), Is.EqualTo(3));
            Assert.That(cfg.GetCVar(physics), Is.Zero);
            Assert.That(parallel.PhysicsParallelCount, Is.EqualTo(parallel.ParallelProcessCount));
        });
    }

    [Test, NonParallelizable]
    public async Task AutomaticParallelismIgnoresPreviousLimitAndPreservesThreadPool()
    {
        ThreadPool.GetMaxThreads(out var workers, out var io);
        using var server = StartServer();
        await server.WaitAssertion(() =>
        {
            var cfg = server.CfgMan;
            var parallel = server.Resolve<IParallelManager>();
            var processors = Environment.ProcessorCount;
            var manual = processors + 1;
            var changes = new List<int>();
            void Changed() => changes.Add(parallel.ParallelProcessCount);

            parallel.ParallelCountChanged += Changed;
            try
            {
                cfg.SetCVar(CVars.ThreadParallelCount, manual);
                Assert.That(parallel.ParallelProcessCount, Is.EqualTo(manual));
                Assert.That((parallel.PhysicsParallelCount, parallel.PvsParallelCount), Is.EqualTo((manual, manual)));
                cfg.SetCVar(CVars.ThreadPhysicsParallelCount, 1);
                Assert.That((parallel.PhysicsParallelCount, parallel.PvsParallelCount), Is.EqualTo((1, manual)));
                cfg.SetCVar(CVars.ThreadPvsParallelCount, int.MaxValue);
                Assert.That((parallel.PhysicsParallelCount, parallel.PvsParallelCount), Is.EqualTo((1, processors)));
                Assert.That(parallel.ParallelProcessCount, Is.EqualTo(manual));
                ThreadPool.GetMaxThreads(out var currentWorkers, out var currentIo);
                Assert.That((currentWorkers, currentIo), Is.EqualTo((workers, io)));

                cfg.SetCVar(CVars.ThreadParallelCount, 0);
                Assert.That(parallel.ParallelProcessCount, Is.EqualTo(processors));
                cfg.SetCVar(CVars.ThreadParallelCount, processors);
                cfg.SetCVar(CVars.ThreadParallelCount, 0);
                cfg.SetCVar(CVars.ThreadParallelCount, -1);
                Assert.That(changes, Is.EqualTo(new[] { manual, processors }));

                cfg.SetCVar(CVars.ThreadParallelCount, 1);
                Assert.That(parallel.ParallelProcessCount, Is.EqualTo(1));
                Assert.That(parallel.PvsParallelCount, Is.EqualTo(processors));
                cfg.SetCVar(CVars.ThreadPvsParallelCount, 0);
                Assert.That(parallel.PvsParallelCount, Is.EqualTo(1));
                cfg.SetCVar(CVars.ThreadParallelCount, 0);
                Assert.That(parallel.ParallelProcessCount, Is.EqualTo(processors));
                Assert.That((parallel.PhysicsParallelCount, parallel.PvsParallelCount), Is.EqualTo((1, processors)));
                cfg.SetCVar(CVars.ThreadPhysicsParallelCount, -1);
                Assert.That(parallel.PhysicsParallelCount, Is.EqualTo(processors));
                cfg.SetCVar(CVars.ThreadPhysicsParallelCount, 0);
                Assert.That(changes, Is.EqualTo(processors == 1
                    ? new[] { manual, processors }
                    : new[] { manual, processors, 1, processors }));
                ThreadPool.GetMaxThreads(out currentWorkers, out currentIo);
                Assert.That((currentWorkers, currentIo), Is.EqualTo((workers, io)));
            }
            finally
            {
                parallel.ParallelCountChanged -= Changed;
            }
        });
    }
    // SCM-end

    [Test]
    public async Task TestSaveNoWarningServer()
    {
        using var server = StartServer(new ServerIntegrationOptions
        {
            FailureLogLevel = LogLevel.Warning
        });
        await server.WaitPost(() =>
        {
            // ReSharper disable once AccessToDisposedClosure
            var cfg = server.Resolve<IConfigurationManager>();
            cfg.SaveToFile();
        });
    }

    [Test]
    public async Task TestSaveNoWarningClient()
    {
        using var server = StartClient(new ClientIntegrationOptions
        {
            FailureLogLevel = LogLevel.Warning
        });
        await server.WaitPost(() =>
        {
            // ReSharper disable once AccessToDisposedClosure
            var cfg = server.Resolve<IConfigurationManager>();
            cfg.SaveToFile();
        });
    }
}
