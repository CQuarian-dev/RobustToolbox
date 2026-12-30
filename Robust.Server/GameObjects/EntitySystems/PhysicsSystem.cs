using JetBrains.Annotations;
using Robust.Server.Physics;
using Robust.Server.Threading; // SCM
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Map;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Threading; // SCM

namespace Robust.Server.GameObjects
{
    // SCM-start
    [CVarDefs]
    internal static class ManifoldCVars
    {
        public static readonly CVarDef<bool> CooperativeManifolds = CVarDef.Create(
            "physics.cooperative_manifolds", false, CVar.SERVERONLY,
            "Allow the server thread to help update contact manifolds while waiting for the thread pool.");
    }
    // SCM-end

    [UsedImplicitly]
    public sealed partial class PhysicsSystem : SharedPhysicsSystem
    {
        [Dependency] private IConfigurationManager _configurationManager = default!;

        // SCM-start
        [Dependency] private IParallelManager _parallelManager = default!;
        private ServerWorkGroup? _manifoldWork;
        private bool _cooperativeManifolds;

        internal override void ProcessManifolds(IParallelRobustJob job, int count)
        {
            if (!_cooperativeManifolds || !ServerWorkGroup.TryRunParallel(ref _manifoldWork, _parallelManager, job, count, Log))
                base.ProcessManifolds(job, count);
        }
        // SCM-end

        public override void Initialize()
        {
            base.Initialize();
            LoadMetricCVar();
            Subs.CVar(_configurationManager, ManifoldCVars.CooperativeManifolds, value => _cooperativeManifolds = value, true); // SCM

            Subs.CVar(_configurationManager, CVars.MetricsEnabled, _ => LoadMetricCVar());
        }

        private void LoadMetricCVar()
        {
            MetricsEnabled = _configurationManager.GetCVar(CVars.MetricsEnabled);
        }

        /// <inheritdoc />
        public override void Update(float frameTime)
        {
            SimulateWorld(frameTime, false);
        }
    }
}
