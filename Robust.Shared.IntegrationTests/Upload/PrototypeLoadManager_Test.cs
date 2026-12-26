using NUnit.Framework;
using Robust.Shared.ContentPack; // Mono
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Localization;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization.Manager;
using Robust.Shared.Serialization.Manager.Attributes;
using Robust.Shared.Upload;
using Robust.Shared.Utility;
using Robust.UnitTesting.Server; // Mono

namespace Robust.UnitTesting.Shared.Upload;

[TestFixture]
internal sealed class PrototypeLoadManager_Test : OurRobustUnitTest
{
    protected override Type[] ExtraComponents => [typeof(UploadTestTargetComponent)];

    private const string FirstId = "first";
    private const string SecondId = "second";
    private const string UploadTestIdA = "UploadTestA";
    private const string UploadTestIdB = "UploadTestB";

    private IComponentFactory _facts = default!;
    private IPrototypeManager _prototype = default!;
    private TestPrototypeLoadManager _prototypeLoad = default!;

    [OneTimeSetUp]
    public void Setup()
    {
        IoCManager.Resolve<ISerializationManager>().Initialize();
        IoCManager.Resolve<ILocalizationManager>().Initialize();
        _prototype = IoCManager.Resolve<IPrototypeManager>();
        _prototype.RegisterKind(typeof(PrototypeUploadTestPrototype));

        _facts = IoCManager.Resolve<IComponentFactory>();

        _prototypeLoad = new TestPrototypeLoadManager();
        IoCManager.InjectDependencies(_prototypeLoad);
        _prototypeLoad.Initialize();
    }

    [Test]
    public void TestBadPrototypeUploadIsDropped()
    {
        const string badFirstPrototype = @"- type: prototypeUploadTest
  id: first
  number: not an integer";

        const string firstPrototype = @"- type: prototypeUploadTest
  id: first
  number: 5";

        const string badSecondPrototype = @"- type: prototypeUploadTest
  id: second
  number: not an integer";

        const string partiallyBadPrototype = @"- type: prototypeUploadTest
  id: first
  number: 10
- type: prototypeUploadTest
  id: second
  number: not an integer";

        const string invalidPathPrototype = @"- type: prototypeUploadTest
  id: second
  path: Textures/not-a-real-upload-test-file.png";

        const string secondPrototype = @"- type: prototypeUploadTest
  id: second";

        Assert.That(_prototypeLoad.TryLoad(badFirstPrototype), Is.False);
        Assert.That(_prototypeLoad.LoadedPrototypes, Is.Empty);
        Assert.That(_prototype.HasIndex<PrototypeUploadTestPrototype>(FirstId), Is.False);

        Assert.That(_prototypeLoad.TryLoad(firstPrototype), Is.True);
        Assert.That(_prototypeLoad.LoadedPrototypes, Has.Count.EqualTo(1));
        Assert.That(_prototype.HasIndex<PrototypeUploadTestPrototype>(FirstId), Is.True);
        Assert.That(_prototype.Index<PrototypeUploadTestPrototype>(FirstId).Number, Is.EqualTo(5));

        Assert.That(_prototypeLoad.TryLoad(badFirstPrototype), Is.False);
        Assert.That(_prototypeLoad.LoadedPrototypes, Has.Count.EqualTo(1));
        Assert.That(_prototype.HasIndex<PrototypeUploadTestPrototype>(FirstId), Is.True);
        Assert.That(_prototype.Index<PrototypeUploadTestPrototype>(FirstId).Number, Is.EqualTo(5));

        Assert.That(_prototypeLoad.TryLoad(badSecondPrototype), Is.False);
        Assert.That(_prototypeLoad.LoadedPrototypes, Has.Count.EqualTo(1));
        Assert.That(_prototype.HasIndex<PrototypeUploadTestPrototype>(FirstId), Is.True);
        Assert.That(_prototype.HasIndex<PrototypeUploadTestPrototype>(SecondId), Is.False);

        Assert.That(_prototypeLoad.TryLoad(partiallyBadPrototype), Is.False);
        Assert.That(_prototypeLoad.LoadedPrototypes, Has.Count.EqualTo(1));
        Assert.That(_prototype.Index<PrototypeUploadTestPrototype>(FirstId).Number, Is.EqualTo(5));
        Assert.That(_prototype.HasIndex<PrototypeUploadTestPrototype>(SecondId), Is.False);

        Assert.That(_prototypeLoad.TryLoad(invalidPathPrototype), Is.False);
        Assert.That(_prototypeLoad.LoadedPrototypes, Has.Count.EqualTo(1));
        Assert.That(_prototype.HasIndex<PrototypeUploadTestPrototype>(FirstId), Is.True);
        Assert.That(_prototype.HasIndex<PrototypeUploadTestPrototype>(SecondId), Is.False);

        Assert.That(_prototypeLoad.TryLoad(secondPrototype), Is.True);
        Assert.That(_prototypeLoad.LoadedPrototypes, Has.Count.EqualTo(2));
        Assert.That(_prototype.HasIndex<PrototypeUploadTestPrototype>(FirstId), Is.True);
        Assert.That(_prototype.HasIndex<PrototypeUploadTestPrototype>(SecondId), Is.True);
    }

    [Test]
    public void TestUploadWithCrossReferencingPrototypes()
    {
        const string upload = @$"
- type: entity
  id: {UploadTestIdA}
  components:
  - type: UploadTestTarget
    target: {UploadTestIdB}
- type: entity
  id: {UploadTestIdB}
  components:
  - type: UploadTestTarget
    target: {UploadTestIdA}
";

        Assert.That(_prototypeLoad.TryLoad(upload), Is.True);
        Assert.That(_prototype.HasIndex<EntityPrototype>(UploadTestIdA), Is.True);
        Assert.That(_prototype.HasIndex<EntityPrototype>(UploadTestIdB), Is.True);

        var a = _prototype.Index<EntityPrototype>(UploadTestIdA);
        var b = _prototype.Index<EntityPrototype>(UploadTestIdB);
        Assert.That(a.Components.TryGetComponent(_facts, out UploadTestTargetComponent? compA), Is.True);
        Assert.That(b.Components.TryGetComponent(_facts, out UploadTestTargetComponent? compB), Is.True);
        Assert.That(compA!.Target, Is.EqualTo(new EntProtoId(UploadTestIdB)));
        Assert.That(compB!.Target, Is.EqualTo(new EntProtoId(UploadTestIdA)));
    }

    private sealed class TestPrototypeLoadManager : SharedPrototypeLoadManager
    {
        public bool TryLoad(string prototype) => TryLoadPrototypeData(prototype);

        public override void SendGamePrototype(string prototype)
        {
            TryLoadPrototypeData(prototype);
        }
    }
}

// Mono Start
[TestFixture]
internal sealed class PackagedPrototypeUploadTest
{
    [Test]
    public void ValidateStrippedResources()
    {
        using var root = new MemoryContentRoot();
        root.AddOrUpdateFile(new ResPath("server-resource-paths.txt"),
            "/Audio/test.ogg\n/Textures/icon.png\n/Textures/test.rsi/meta.json\n/Textures/test.rsi/valid.png");
        var sim = RobustServerSimulation.NewSimulation()
            .RegisterReflection(factory => factory.LoadAssemblies(typeof(PackagedPrototypeUploadTest).Assembly))
            .AddRoot(resources => resources.AddRoot(ResPath.Root, root))
            .RegisterPrototypes(factory => factory.RegisterKind(typeof(PrototypeUploadTestPrototype)))
            .InitializeInstance();
        var prototypes = sim.Resolve<IPrototypeManagerInternal>();

        void Upload(string fields)
        {
            var changed = new Dictionary<Type, HashSet<string>>();
            prototypes.LoadString($"- type: prototypeUploadTest\n  id: upload\n  {fields}", true, changed);
            prototypes.ReloadPrototypesOrThrow(changed);
        }

        Upload("path: /Audio/test.ogg");
        Upload("path: /Textures/");
        Upload("path: test.rsi");
        Upload("sprite: icon.png");
        Upload("sprite: {sprite: test.rsi, state: valid}");
        Assert.That(sim.Resolve<IResourceManager>().ContentFileExists("/Audio/test.ogg"), Is.False);
        Assert.Throws<PrototypeLoadException>(() => Upload("path: /Audio/Test.ogg"));
        Assert.Throws<PrototypeLoadException>(() => Upload("path: ''"));
        Assert.Throws<PrototypeLoadException>(() => Upload("path: /Texture/"));
        Assert.Throws<PrototypeLoadException>(() => Upload("path: missing.rsi"));
        Assert.Throws<PrototypeLoadException>(() => Upload("sprite: {sprite: test.rsi, state: missing}"));
        Assert.Throws<PrototypeLoadException>(() => Upload("sprite: {sprite: test.rsi, state: /Textures/icon}"));
        root.AddOrUpdateFile(new ResPath("Uploaded/test.ogg"), "");
        Upload("path: /Uploaded/test.ogg");
    }
}
// Mono End

[Prototype]
internal sealed partial class PrototypeUploadTestPrototype : IPrototype
{
    [IdDataField]
    public string ID { get; private set; } = default!;

    [DataField]
    public int Number { get; private set; }

    [DataField]
    public ResPath? Path { get; private set; }

    // Mono Start
    [DataField]
    public SpriteSpecifier? Sprite { get; private set; }
    // Mono End
}

internal sealed partial class UploadTestTargetComponent : Component
{
    [DataField]
    public EntProtoId Target;
}
