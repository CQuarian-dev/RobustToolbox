using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Shared; // SCM
using Robust.Shared.Configuration;
using Robust.Shared.IntegrationTests.Configuration;
using Robust.Shared.Log;
using Robust.Shared.Threading; // SCM

namespace Robust.UnitTesting.Shared.Configuration;

[Parallelizable(ParallelScope.All)]
[TestFixture]
[TestOf(typeof(ConfigurationManagerTest))]
internal sealed class ConfigurationIntegrationTest : RobustIntegrationTest
{
    // SCM-start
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
                cfg.SetCVar(CVars.ThreadParallelCount, 0);
                Assert.That(parallel.ParallelProcessCount, Is.EqualTo(processors));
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
