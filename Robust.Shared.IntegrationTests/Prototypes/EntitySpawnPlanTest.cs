// Mono Start
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.IoC;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization.Manager.Attributes;
using Robust.Shared.Timing;
using Robust.UnitTesting.Server;

namespace Robust.Shared.IntegrationTests.Prototypes;

[TestFixture]
internal sealed class EntitySpawnPlanTest
{
    private const string Prototype = "SpawnPlanTest";

    private static ISimulation CreateSimulation()
    {
        return RobustServerSimulation.NewSimulation()
            .RegisterDependencies(deps => deps.Register<IGameTiming, GameTiming>(true))
            .RegisterComponents(factory =>
            {
                factory.RegisterClass<SpawnPlanMarkerComponent>();
                factory.RegisterClass<SpawnPlanExtraComponent>();
            })
            .RegisterPrototypes(prototypes => prototypes.LoadString("""
                - type: entity
                  id: SpawnPlanTest
                  components:
                  - type: SpawnPlanMarker
                    value: 42
                """))
            .InitializeInstance();
    }

    [Test]
    public void WarmSpawnsConstructAndInjectBeforeAdd()
    {
        var sim = CreateSimulation();
        var entities = sim.Resolve<IEntityManager>();
        var factory = sim.Resolve<IComponentFactory>();
        var prototype = sim.Resolve<IPrototypeManager>().Index<EntityPrototype>(Prototype);
        prototype.Components.Add("SpawnPlanExtra", new(new SpawnPlanExtraComponent()));
        var clocks = new List<IGameTiming>();
        entities.ComponentAdded += args =>
        {
            if (args.BaseArgs.Component is SpawnPlanExtraComponent extra)
                clocks.Add(extra.Timing);
        };

        var first = entities.CreateEntityUninitialized(Prototype);
        entities.GetComponent<SpawnPlanMarkerComponent>(first).RuntimeValues.Add(1);
        var second = entities.CreateEntityUninitialized(Prototype);
        var timing = sim.Resolve<IGameTiming>();
        Assert.That(clocks, Is.EqualTo(new[] { timing, timing }));
        Assert.That(entities.GetComponent<SpawnPlanMarkerComponent>(second).RuntimeValues, Is.Empty);
        Assert.That(factory.GetRegistration("SpawnPlanMarker").SpawnInjection, Is.EqualTo(ComponentRegistration.InjectionMode.Empty));
        Assert.That(factory.GetRegistration("SpawnPlanExtra").SpawnInjection, Is.EqualTo(ComponentRegistration.InjectionMode.Required));
    }

    [Test]
    public void TransientComponentDoesntInflateNextSpawn()
    {
        var sim = CreateSimulation();
        var entities = sim.Resolve<IEntityManager>();
        entities.ComponentAdded += AddThenRemove;
        var first = entities.CreateEntityUninitialized(Prototype);
        entities.ComponentAdded -= AddThenRemove;
        var second = entities.CreateEntityUninitialized(Prototype);
        var firstNet = entities.GetComponent<MetaDataComponent>(first).NetComponents;
        var secondNet = entities.GetComponent<MetaDataComponent>(second).NetComponents;
        var natural = new Dictionary<ushort, IComponent>();
        foreach (var (id, component) in firstNet)
            natural.Add(id, component);

        Assert.That(firstNet.Capacity, Is.GreaterThan(natural.Capacity));
        Assert.That(secondNet.Keys, Is.EqualTo(firstNet.Keys));
        Assert.That(secondNet.Capacity, Is.EqualTo(natural.Capacity));

        void AddThenRemove(AddedComponentEventArgs args)
        {
            if (args.BaseArgs.Component is not SpawnPlanMarkerComponent)
                return;

            entities.AddComponent<SpawnPlanExtraComponent>(args.BaseArgs.Owner);
            entities.RemoveComponent<SpawnPlanExtraComponent>(args.BaseArgs.Owner);
        }
    }

    [Test]
    public void OnlyPrototypeComponentsHaveTicksCleared()
    {
        var sim = CreateSimulation();
        var entities = sim.Resolve<IEntityManager>();
        var tick = sim.Resolve<IGameTiming>().CurTick;
        Assert.That(tick, Is.Not.EqualTo(GameTick.Zero));
        entities.ComponentAdded += args =>
        {
            if (args.BaseArgs.Component is SpawnPlanMarkerComponent)
                entities.AddComponent<SpawnPlanExtraComponent>(args.BaseArgs.Owner);
        };

        var first = entities.CreateEntityUninitialized(Prototype);
        var second = entities.CreateEntityUninitialized(Prototype);
        var overrides = new ComponentRegistry
        {
            ["SpawnPlanMarker"] = new(new SpawnPlanMarkerComponent { Value = 99 }),
        };
        var overridden = entities.CreateEntityUninitialized(Prototype, overrides);
        foreach (var uid in new[] { first, second, overridden })
        {
            var marker = entities.GetComponent<SpawnPlanMarkerComponent>(uid);
            var extra = entities.GetComponent<SpawnPlanExtraComponent>(uid);
            Assert.That(marker.Value, Is.EqualTo(uid == overridden ? 99 : 42));
            Assert.That(marker.CreationTick, Is.EqualTo(GameTick.Zero));
            Assert.That(marker.LastModifiedTick, Is.EqualTo(GameTick.Zero));
            Assert.That(extra.CreationTick, Is.EqualTo(tick));
            Assert.That(extra.LastModifiedTick, Is.EqualTo(tick));
        }
    }

    [Test]
    public void CapacityHintRequiresSameRegistryAndNoOverrides()
    {
        var sim = CreateSimulation();
        var entities = sim.Resolve<IEntityManager>();
        var prototype = sim.Resolve<IPrototypeManager>().Index<EntityPrototype>(Prototype);
        prototype.Components.Add("SpawnPlanExtra", new(new SpawnPlanExtraComponent()));
        var initialCapacities = new List<int>();
        entities.EntityAdded += ent => initialCapacities.Add(ent.Comp.NetComponents.Capacity);

        var first = entities.CreateEntityUninitialized(Prototype);
        var capacity = entities.GetComponent<MetaDataComponent>(first).NetComponents.Capacity;
        entities.CreateEntityUninitialized(Prototype);
        entities.CreateEntityUninitialized(Prototype, new ComponentRegistry());
        prototype.Components = new ComponentRegistry
        {
            ["SpawnPlanMarker"] = new(new SpawnPlanMarkerComponent { NetSyncEnabled = false }),
        };
        var replaced = entities.CreateEntityUninitialized(Prototype);

        Assert.That(initialCapacities, Is.EqualTo(new[] { 0, capacity, 0, 0 }));
        Assert.That(entities.HasComponent<SpawnPlanExtraComponent>(replaced), Is.False);
        Assert.That(entities.GetComponent<SpawnPlanMarkerComponent>(replaced).NetSyncEnabled, Is.False);
        Assert.That(entities.GetComponent<MetaDataComponent>(replaced).NetComponents, Has.Count.EqualTo(2));
    }
}

[NetworkedComponent]
internal sealed partial class SpawnPlanMarkerComponent : Component
{
    [DataField] public int Value;
    public List<int> RuntimeValues = [];
}

[NetworkedComponent]
internal sealed partial class SpawnPlanExtraComponent : Component
{
    [Dependency] public IGameTiming Timing = default!;
}
// Mono End
