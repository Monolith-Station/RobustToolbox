// Mono Start
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using Moq;
using NUnit.Framework;
using Robust.Shared.ContentPack;
using Robust.Shared.IoC;
using Robust.Shared.Log;
using Robust.Shared.Maths;
using Robust.Shared.Reflection;

namespace Robust.Shared.Tests.ContentPack;

[TestFixture]
[TestOf(typeof(ModLoader))]
internal sealed class ModLoaderTest
{
    [TestCase(false)]
    [TestCase(true)]
    public void StreamUsesSelectedLoadContext(bool isolated)
    {
        var deps = new DependencyCollection();
        deps.RegisterInstance<IResourceManagerInternal>(Mock.Of<IResourceManagerInternal>());
        deps.RegisterInstance<IReflectionManager>(Mock.Of<IReflectionManager>());
        deps.RegisterInstance<ILogManager>(Mock.Of<ILogManager>(log => log.GetSawmill("res.mod") == Mock.Of<ISawmill>()));
        deps.Register<ModLoader>();
        deps.BuildGraph();
        using var loader = deps.Resolve<ModLoader>();
        loader.SetUseLoadContext(isolated);

        var original = typeof(Vector2i).Assembly;
        using var stream = File.OpenRead(original.Location);
        loader.LoadGameAssembly(stream, skipVerify: true);
        var loaded = loader.LoadedModules.Single();

        if (isolated)
        {
            Assert.That(AssemblyLoadContext.GetLoadContext(loaded), Is.Not.SameAs(AssemblyLoadContext.Default));
            Assert.That(loaded, Is.Not.SameAs(original));
        }
        else
        {
            Assert.That(AssemblyLoadContext.GetLoadContext(loaded), Is.SameAs(AssemblyLoadContext.Default));
            Assert.That(loaded, Is.SameAs(original));
        }
    }
}
// Mono End
