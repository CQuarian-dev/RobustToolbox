using Robust.Server.GameObjects;
// SCM-start
using Robust.Server.Threading;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Threading;
// SCM-end
using Robust.Shared.Physics;
using Robust.Shared.Physics.Systems;

namespace Robust.Server.Physics
{
    // SCM-start
    [CVarDefs]
    internal static class BroadphaseCVars
    {
        public static readonly CVarDef<bool> CooperativeContacts = CVarDef.Create(
            "physics.cooperative_broadphase", false, CVar.SERVERONLY,
            "Allow the server thread to help find collision pairs while waiting for the thread pool.");
    }
    // SCM-end

    internal sealed partial class BroadPhaseSystem : SharedBroadphaseSystem // SCM
    {
        // SCM-start
        [Dependency] private IConfigurationManager _config = default!;
        [Dependency] private IParallelManager _parallelManager = default!;
        private ServerWorkGroup? _contactWork;
        private bool _cooperative;

        internal override void ProcessContactJob(IParallelRobustJob job, int count)
        {
            if (!_cooperative || !ServerWorkGroup.TryRunParallel(ref _contactWork, _parallelManager, job, count, Log))
                base.ProcessContactJob(job, count);
        }
        // SCM-end

        public override void Initialize()
        {
            base.Initialize();
            UpdatesBefore.Add(typeof(PhysicsSystem));
            Subs.CVar(_config, BroadphaseCVars.CooperativeContacts, value => _cooperative = value, true); // SCM
        }
    }
}
