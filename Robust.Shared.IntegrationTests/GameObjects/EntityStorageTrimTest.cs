using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Reflection;
using Robust.UnitTesting.Server;

namespace Robust.UnitTesting.Shared.GameObjects;

[TestFixture]
internal sealed partial class EntityStorageTrimTest
{
    [Test]
    public void DirectedEventsSurviveTrimAndLaterChanges()
    {
        var simulation = RobustServerSimulation
            .NewSimulation()
            .RegisterComponents(f =>
            {
                f.RegisterClass<TrimAComponent>();
                f.RegisterClass<TrimBComponent>();
                f.RegisterClass<TrimCComponent>();
                f.RegisterClass<TrimDComponent>();
                f.RegisterClass<TrimMarkerComponent>(); // SCM
            })
            .RegisterEntitySystems(f => f.LoadExtraSystemType<TrimTestSystem>())
            .RegisterPrototypes(p => p.LoadString(Prototypes))
            .InitializeInstance();

        var entMan = simulation.Resolve<IEntityManager>();
        entMan.System<SharedMapSystem>().CreateMap(out var map);

        var uid = entMan.Spawn("TrimTestDummy", new MapCoordinates(0, 0, map));
        Assert.That(Raise(entMan, uid), Is.EqualTo(TrimTestSystem.A | TrimTestSystem.B | TrimTestSystem.C));

        entMan.AddComponent<TrimDComponent>(uid);
        Assert.That(Raise(entMan, uid), Is.EqualTo(TrimTestSystem.A | TrimTestSystem.B | TrimTestSystem.C | TrimTestSystem.D));

        entMan.RemoveComponent<TrimBComponent>(uid);
        Assert.That(Raise(entMan, uid), Is.EqualTo(TrimTestSystem.A | TrimTestSystem.C | TrimTestSystem.D));

        entMan.AddComponent<TrimBComponent>(uid);
        Assert.That(Raise(entMan, uid), Is.EqualTo(TrimTestSystem.A | TrimTestSystem.B | TrimTestSystem.C | TrimTestSystem.D));

        var first = entMan.Spawn("TrimTestDummy", new MapCoordinates(0, 0, map));
        var second = entMan.Spawn("TrimTestDummy", new MapCoordinates(0, 0, map));
        // SCM-start
        var bus = (EntityEventBus) entMan.EventBus;
        var manager = (EntityManager) entMan;
        var entries = bus.GetEventTable(manager.GetArchetypeIndex(first))[typeof(TrimTestEvent)];
        Assert.That(bus.GetEventTable(manager.GetArchetypeIndex(second))[typeof(TrimTestEvent)], Is.SameAs(entries));
        var pending = entMan.CreateEntityUninitialized("TrimTestDummy", new MapCoordinates(0, 0, map));
        entMan.InitializeAndStartEntity(pending);
        var variant = entMan.CreateEntityUninitialized("TrimTestDummy", new MapCoordinates(0, 0, map));
        var concurrent = entMan.CreateEntityUninitialized("TrimTestDummy", new MapCoordinates(0, 0, map));
        entMan.AddComponent<TrimDComponent>(variant);
        entMan.InitializeAndStartEntity(variant);
        entMan.InitializeAndStartEntity(concurrent);
        Assert.That(Raise(entMan, concurrent), Is.EqualTo(TrimTestSystem.A | TrimTestSystem.B | TrimTestSystem.C));
        Assert.That(Raise(entMan, variant), Is.EqualTo(TrimTestSystem.A | TrimTestSystem.B | TrimTestSystem.C | TrimTestSystem.D));
        Assert.That(Raise(entMan, pending), Is.EqualTo(TrimTestSystem.A | TrimTestSystem.B | TrimTestSystem.C));
        entMan.AddComponent<TrimMarkerComponent>(first);
        Assert.That(Raise(entMan, first), Is.EqualTo(TrimTestSystem.A | TrimTestSystem.B | TrimTestSystem.C));
        entMan.RemoveComponent<TrimMarkerComponent>(first);
        Assert.That(Raise(entMan, first), Is.EqualTo(TrimTestSystem.A | TrimTestSystem.B | TrimTestSystem.C));
        // SCM-end
        entMan.AddComponent<TrimDComponent>(first);
        entMan.RemoveComponent<TrimAComponent>(second);
        Assert.That(Raise(entMan, first), Is.EqualTo(TrimTestSystem.A | TrimTestSystem.B | TrimTestSystem.C | TrimTestSystem.D));
        Assert.That(Raise(entMan, second), Is.EqualTo(TrimTestSystem.B | TrimTestSystem.C));
        var donor = entMan.Spawn("TrimTestDummy", new MapCoordinates(0, 0, map));
        var neighbour = entMan.Spawn("TrimTestDummy", new MapCoordinates(0, 0, map));
        entMan.RemoveComponent<TrimBComponent>(donor);
        Assert.That(Raise(entMan, donor), Is.EqualTo(TrimTestSystem.A | TrimTestSystem.C));
        Assert.That(Raise(entMan, neighbour), Is.EqualTo(TrimTestSystem.A | TrimTestSystem.B | TrimTestSystem.C));

        var third = entMan.Spawn("TrimTestDummy", new MapCoordinates(0, 0, map));
        Assert.That(Raise(entMan, third), Is.EqualTo(TrimTestSystem.A | TrimTestSystem.B | TrimTestSystem.C));

        var other = entMan.Spawn(null, new MapCoordinates(0, 0, map));
        Assert.That(Raise(entMan, other), Is.EqualTo(0));
        entMan.AddComponent<TrimDComponent>(other);
        entMan.AddComponent<TrimAComponent>(other);
        Assert.That(Raise(entMan, other), Is.EqualTo(TrimTestSystem.A | TrimTestSystem.D));
    }

    private const string Prototypes = @"
- type: entity
  id: TrimTestDummy
  components:
  - type: TrimA
  - type: TrimB
  - type: TrimC
";

    private static int Raise(IEntityManager entMan, EntityUid uid)
    {
        var ev = new TrimTestEvent();
        entMan.EventBus.RaiseLocalEvent(uid, ref ev);
        return ev.Hits;
    }

    [ByRefEvent]
    private struct TrimTestEvent
    {
        public int Hits;
    }

    private sealed partial class TrimAComponent : Component;
    private sealed partial class TrimBComponent : Component;
    private sealed partial class TrimCComponent : Component;
    private sealed partial class TrimMarkerComponent : Component; // SCM
    private sealed partial class TrimDComponent : Component;

    [Reflect(false)]
    private sealed class TrimTestSystem : EntitySystem
    {
        public const int A = 1, B = 2, C = 4, D = 8;

        public override void Initialize()
        {
            SubscribeLocalEvent<TrimAComponent, TrimTestEvent>(OnA);
            SubscribeLocalEvent<TrimBComponent, TrimTestEvent>(OnB);
            SubscribeLocalEvent<TrimCComponent, TrimTestEvent>(OnC);
            SubscribeLocalEvent<TrimDComponent, TrimTestEvent>(OnD);
        }

        private void OnA(Entity<TrimAComponent> ent, ref TrimTestEvent ev) => Hit(ref ev, A);
        private void OnB(Entity<TrimBComponent> ent, ref TrimTestEvent ev) => Hit(ref ev, B);
        private void OnC(Entity<TrimCComponent> ent, ref TrimTestEvent ev) => Hit(ref ev, C);
        private void OnD(Entity<TrimDComponent> ent, ref TrimTestEvent ev) => Hit(ref ev, D);

        private static void Hit(ref TrimTestEvent ev, int bit)
        {
            Assert.That(ev.Hits & bit, Is.EqualTo(0));
            ev.Hits |= bit;
        }
    }
}
