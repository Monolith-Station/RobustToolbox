using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Reflection;
using Robust.UnitTesting.Server;

namespace Robust.UnitTesting.Shared.GameObjects;

[TestFixture, TestOf(typeof(Archetype))]
internal sealed partial class ArchetypeTests
{
    private static (EntityManager EntMan, ArchetypeTestSystem Sys) Setup()
    {
        var sim = RobustServerSimulation
            .NewSimulation()
            .RegisterComponents(f =>
            {
                f.RegisterClass<ArchAComponent>();
                f.RegisterClass<ArchBComponent>();
                f.RegisterClass<ArchCComponent>();
                // Mono Start
                f.RegisterClass<ArchDComponent>();
                f.RegisterClass<ArchEComponent>();
                // Mono End
            })
            .RegisterEntitySystems(f => f.LoadExtraSystemType<ArchetypeTestSystem>())
            .InitializeInstance();

        var entMan = (EntityManager) sim.Resolve<IEntityManager>();
        return (entMan, entMan.System<ArchetypeTestSystem>());
    }

    [Test]
    public void SameComponentsShareArchetype()
    {
        var (entMan, _) = Setup();

        var a = entMan.Spawn();
        var b = entMan.Spawn();

        // Different add order, same set.
        entMan.AddComponent<ArchAComponent>(a);
        entMan.AddComponent<ArchBComponent>(a);
        entMan.AddComponent<ArchBComponent>(b);
        entMan.AddComponent<ArchAComponent>(b);

        var archA = entMan.GetArchetypeIndex(a);
        Assert.That(archA, Is.Not.EqualTo(EntityManager.NoArchetype));
        Assert.That(entMan.GetArchetypeIndex(b), Is.EqualTo(archA));

        var archetype = entMan.GetArchetype(archA);
        Assert.That(archetype.Has(CompIdx.Index<ArchAComponent>()));
        Assert.That(archetype.Has(CompIdx.Index<ArchBComponent>()));
        Assert.That(archetype.Has(CompIdx.Index<ArchCComponent>()), Is.False);

        // Removing and re-adding round trips to the same archetypes.
        entMan.RemoveComponent<ArchBComponent>(a);
        var without = entMan.GetArchetypeIndex(a);
        Assert.That(without, Is.Not.EqualTo(archA));
        Assert.That(entMan.GetArchetype(without).Has(CompIdx.Index<ArchBComponent>()), Is.False);

        entMan.AddComponent<ArchBComponent>(a);
        Assert.That(entMan.GetArchetypeIndex(a), Is.EqualTo(archA));

        entMan.DeleteEntity(a);
        Assert.That(entMan.GetArchetypeIndex(a), Is.EqualTo(EntityManager.NoArchetype));
    }

    // Mono Start
    [Test]
    public void DenseQueriesSurviveBucketGrowth()
    {
        var (entMan, _) = Setup();
        var transforms = entMan.GetEntityQuery<TransformComponent>();
        var metadata = entMan.GetEntityQuery<MetaDataComponent>();
        var first = entMan.Spawn();
        var firstTransform = transforms.GetComponent(first);
        var firstMeta = metadata.GetComponent(first);
        var archetype = entMan.GetArchetypeIndex(first);

        foreach (var boundary in new[] { 256, 4096, 8192, 65536 })
        {
            while (entMan.GenerateEntityUid().Id < boundary - 2) { }
            var left = entMan.Spawn();
            var right = entMan.Spawn();
            var next = new EntityUid(boundary + 256);
            Assert.That(left.Id, Is.EqualTo(boundary - 1));
            Assert.That(right.Id, Is.EqualTo(boundary));
            Assert.That(entMan.GetArchetypeIndex(left), Is.EqualTo(archetype));
            Assert.That(entMan.GetArchetypeIndex(right), Is.EqualTo(archetype));
            Assert.That(entMan.GetArchetypeIndex(next), Is.EqualTo(EntityManager.NoArchetype));
            Assert.That(transforms.HasComponent(next), Is.False);
            Assert.That(metadata.HasComponent(next), Is.False);

            var rightTransform = transforms.GetComponent(right);
            entMan.DeleteEntity(left);
            Assert.That(entMan.HasComponent<MetaDataComponent>(left), Is.False);
            Assert.That(entMan.HasComponent<TransformComponent>(left), Is.False);
            Assert.That(transforms.GetComponent(right), Is.SameAs(rightTransform));
            Assert.That(entMan.GetArchetypeIndex(left), Is.EqualTo(EntityManager.NoArchetype));
            Assert.That(transforms.GetComponent(first), Is.SameAs(firstTransform));
            Assert.That(metadata.GetComponent(first), Is.SameAs(firstMeta));
            Assert.That(entMan.GetArchetypeIndex(first), Is.EqualTo(archetype));
        }

        entMan.FlushEntities();
        entMan.ClearComponents();
        var fresh = entMan.Spawn();
        Assert.That(entMan.HasComponent<MetaDataComponent>(first), Is.False);
        Assert.That(entMan.HasComponent<TransformComponent>(first), Is.False);
        Assert.That(entMan.GetArchetypeIndex(first), Is.EqualTo(EntityManager.NoArchetype));
        Assert.That(entMan.GetArchetypeIndex(fresh), Is.EqualTo(archetype));
        Assert.That(transforms.HasComponent(fresh));
        Assert.That(metadata.HasComponent(fresh));
    }

    [Test]
    public void MixedDispatchPreservesTiesAcrossLookupPaths()
    {
        var (entMan, _) = Setup();
        var uid = entMan.Spawn();
        var bus = entMan.EventBusInternal;
        var broadcast = new BroadcastOnlyEvent();
        bus.RaiseLocalEvent(uid, ref broadcast);
        Assert.That(broadcast.Count, Is.Zero);
        bus.RaiseLocalEvent(uid, ref broadcast, true);
        Assert.That(broadcast.Count, Is.EqualTo(1));

        entMan.AddComponent<ArchBComponent>(uid);
        entMan.AddComponent<ArchAComponent>(uid);
        var expected = CompIdx.Index<ArchAComponent>().Value < CompIdx.Index<ArchBComponent>().Value ? 12 : 21;
        var ev = new MixedEvent();
        bus.RaiseLocalEvent(uid, ref ev, true);
        Assert.That(ev.Order, Is.EqualTo(expected * 10 + 9));
        entMan.AddComponent<ArchCComponent>(uid);
        ev = new MixedEvent();
        bus.RaiseLocalEvent(uid, ref ev, true);
        Assert.That(ev.Order, Is.EqualTo(expected * 10 + 9));
    }

    [Test]
    public void SharedSingleHandlerUsesCurrentComponent()
    {
        var (entMan, sys) = Setup();
        var a = entMan.Spawn();
        var b = entMan.Spawn();
        var first = entMan.AddComponent<ArchBComponent>(a);
        var second = entMan.AddComponent<ArchBComponent>(b);
        entMan.AddComponent<ArchCComponent>(b);
        var bus = entMan.EventBusInternal;
        var eventType = typeof(ArchOrderedTestEvent);
        var handlers = bus.GetEventTable(entMan.GetArchetypeIndex(a))[eventType];
        Assert.That(handlers, Has.Length.EqualTo(1));
        Assert.That(bus.GetEventTable(entMan.GetArchetypeIndex(b))[eventType], Is.SameAs(handlers));

        var ev = new ArchOrderedTestEvent();
        bus.RaiseLocalEvent(a, ref ev);
        Assert.That(sys.LastB, Is.SameAs(first));
        bus.RaiseLocalEvent(b, ref ev);
        Assert.That(sys.LastB, Is.SameAs(second));
        entMan.RemoveComponent<ArchBComponent>(a);
        bus.RaiseLocalEvent(a, ref ev);
        Assert.That(ev.Count, Is.EqualTo(2));
    }
    // Mono End

    [Test]
    public void RemoveComponentMidEvent()
    {
        var (entMan, sys) = Setup();
        var uid = entMan.Spawn();
        entMan.AddComponent<ArchAComponent>(uid);
        entMan.AddComponent<ArchBComponent>(uid);

        // Whichever of A / B runs first removes the other, so only one handler should run.
        sys.Mode = TestMode.RemoveOther;
        var ev = new ArchTestEvent();
        entMan.EventBus.RaiseLocalEvent(uid, ref ev);
        Assert.That(ev.Count, Is.EqualTo(1));

        // Ordered path.
        entMan.EnsureComponent<ArchAComponent>(uid);
        entMan.EnsureComponent<ArchBComponent>(uid);
        var ordered = new ArchOrderedTestEvent();
        entMan.EventBus.RaiseLocalEvent(uid, ref ordered);
        Assert.That(ordered.Count, Is.EqualTo(1));
    }

    [Test]
    public void AddComponentMidEvent()
    {
        var (entMan, sys) = Setup();
        var uid = entMan.Spawn();
        entMan.AddComponent<ArchAComponent>(uid);

        sys.Mode = TestMode.AddCu;
        var ev = new ArchTestEvent();
        entMan.EventBus.RaiseLocalEvent(uid, ref ev);
        Assert.That(ev.Count, Is.EqualTo(1));
        Assert.That(entMan.HasComponent<ArchCComponent>(uid));

        // Next raise sees both.
        sys.Mode = TestMode.None;
        ev = new ArchTestEvent();
        entMan.EventBus.RaiseLocalEvent(uid, ref ev);
        Assert.That(ev.Count, Is.EqualTo(2));
    }

    [Test]
    public void DeleteEntityMidEvent()
    {
        var (entMan, sys) = Setup();
        var uid = entMan.Spawn();
        entMan.AddComponent<ArchAComponent>(uid);
        entMan.AddComponent<ArchBComponent>(uid);
        entMan.AddComponent<ArchCComponent>(uid);

        sys.Mode = TestMode.Delete;
        var ev = new ArchTestEvent();
        Assert.DoesNotThrow(() => entMan.EventBus.RaiseLocalEvent(uid, ref ev));
        Assert.That(ev.Count, Is.EqualTo(1));
        Assert.That(entMan.Deleted(uid));

        // Raising on a deleted entity does nothing.
        ev = new ArchTestEvent();
        entMan.EventBus.RaiseLocalEvent(uid, ref ev);
        Assert.That(ev.Count, Is.EqualTo(0));
    }

    [Test]
    public void ReplacedComponentReceivesEvent()
    {
        var (entMan, sys) = Setup();
        var uid = entMan.Spawn();
        entMan.AddComponent<ArchAComponent>(uid);
        entMan.AddComponent<ArchBComponent>(uid);

        var original = entMan.GetComponent<ArchBComponent>(uid);
        entMan.RemoveComponent<ArchBComponent>(uid);
        var replacement = entMan.AddComponent<ArchBComponent>(uid);

        sys.Mode = TestMode.None;
        sys.LastB = null;
        var ev = new ArchTestEvent();
        entMan.EventBus.RaiseLocalEvent(uid, ref ev);
        Assert.That(ev.Count, Is.EqualTo(2));
        Assert.That(sys.LastB, Is.SameAs(replacement));
        Assert.That(sys.LastB, Is.Not.SameAs(original));
    }

    internal enum TestMode : byte
    {
        None,
        RemoveOther,
        AddCu,
        Delete,
    }

    [Reflect(false)]
    internal sealed class ArchetypeTestSystem : EntitySystem
    {
        public TestMode Mode;
        public ArchBComponent? LastB;

        public override void Initialize()
        {
            base.Initialize();
            SubscribeLocalEvent<ArchAComponent, ArchTestEvent>(OnA);
            SubscribeLocalEvent<ArchBComponent, ArchTestEvent>(OnB);
            SubscribeLocalEvent<ArchCComponent, ArchTestEvent>(OnC);

            SubscribeLocalEvent<ArchAComponent, ArchOrderedTestEvent>(OnOrderedA, before: [typeof(SharedMapSystem)]);
            SubscribeLocalEvent<ArchBComponent, ArchOrderedTestEvent>(OnOrderedB, before: [typeof(SharedMapSystem)]);
            // Mono Start
            SubscribeLocalEvent<BroadcastOnlyEvent>((ref BroadcastOnlyEvent ev) => ev.Count++);
            SubscribeLocalEvent<MixedEvent>((ref MixedEvent ev) => ev.Order = ev.Order * 10 + 9);
            SubscribeLocalEvent<ArchBComponent, MixedEvent>((Entity<ArchBComponent> _, ref MixedEvent ev) => ev.Order = ev.Order * 10 + 2);
            SubscribeLocalEvent<ArchAComponent, MixedEvent>((Entity<ArchAComponent> _, ref MixedEvent ev) => ev.Order = ev.Order * 10 + 1);
            SubscribeLocalEvent<ArchCComponent, MixedEvent>((Entity<ArchCComponent> _, ref MixedEvent ev) => { });
            SubscribeLocalEvent<ArchDComponent, MixedEvent>((Entity<ArchDComponent> _, ref MixedEvent ev) => Assert.Fail());
            SubscribeLocalEvent<ArchEComponent, MixedEvent>((Entity<ArchEComponent> _, ref MixedEvent ev) => Assert.Fail());
            // Mono End
        }

        private void OnA(EntityUid uid, ArchAComponent comp, ref ArchTestEvent args)
        {
            args.Count++;
            Act(uid, removeOther: typeof(ArchBComponent));
        }

        private void OnB(EntityUid uid, ArchBComponent comp, ref ArchTestEvent args)
        {
            args.Count++;
            LastB = comp;
            Act(uid, removeOther: typeof(ArchAComponent));
        }

        private void OnC(EntityUid uid, ArchCComponent comp, ref ArchTestEvent args)
        {
            args.Count++;
            if (Mode == TestMode.Delete)
                Del(uid);
        }

        private void OnOrderedA(EntityUid uid, ArchAComponent comp, ref ArchOrderedTestEvent args)
        {
            args.Count++;
            Act(uid, removeOther: typeof(ArchBComponent));
        }

        private void OnOrderedB(EntityUid uid, ArchBComponent comp, ref ArchOrderedTestEvent args)
        {
            LastB = comp; // Mono
            args.Count++;
            Act(uid, removeOther: typeof(ArchAComponent));
        }

        private void Act(EntityUid uid, System.Type removeOther)
        {
            switch (Mode)
            {
                case TestMode.RemoveOther:
                    RemComp(uid, removeOther);
                    break;
                case TestMode.AddCu:
                    EnsureComp<ArchCComponent>(uid);
                    break;
                case TestMode.Delete:
                    Del(uid);
                    break;
            }
        }
    }

    [ByRefEvent]
    internal struct ArchTestEvent
    {
        public int Count;
    }

    [ByRefEvent]
    internal struct ArchOrderedTestEvent
    {
        public int Count;
    }

    internal sealed partial class ArchAComponent : Component;

    internal sealed partial class ArchBComponent : Component;

    internal sealed partial class ArchCComponent : Component;

    // Mono Start
    internal sealed partial class ArchDComponent : Component;
    internal sealed partial class ArchEComponent : Component;

    [ByRefEvent]
    private struct BroadcastOnlyEvent
    {
        public int Count;
    }

    [ByRefEvent]
    private struct MixedEvent
    {
        public int Order;
    }
    // Mono End
}
