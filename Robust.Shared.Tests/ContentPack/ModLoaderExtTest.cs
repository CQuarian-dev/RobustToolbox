using System.Reflection;
using Moq;
using NUnit.Framework;
using Robust.Shared.ContentPack;
// SCM-start
using Robust.Shared.IoC;
using Robust.Shared.Log;
using Robust.Shared.Maths;
using Robust.Shared.Reflection;
// SCM-end

namespace Robust.Shared.Tests.ContentPack;

[TestFixture]
[Parallelizable(ParallelScope.All)]
[TestOf(typeof(ModLoaderExt))]
internal sealed class ModLoaderExtTest
{
    private delegate void ContentDelegate();

    // SCM-start
    [TestCase(false)]
    [TestCase(true)]
    [TestOf(typeof(ModLoader))]
    public void StreamLoadRespectsHostAssemblyIdentity(bool useLoadContext)
    {
        var deps = new DependencyCollection();
        deps.RegisterInstance<IResourceManagerInternal>(Mock.Of<IResourceManagerInternal>());
        deps.RegisterInstance<IReflectionManager>(Mock.Of<IReflectionManager>());
        deps.Register<ILogManager, LogManager>();
        deps.Register<ModLoader, ModLoader>();
        deps.BuildGraph();
        try
        {
            var loader = deps.Resolve<ModLoader>();
            loader.SetUseLoadContext(useLoadContext);
            loader.SetEnableSandboxing(true);

            // ContentStart already has the host assembly loaded when the verified stream arrives.
            var host = typeof(Box2).Assembly;
            using var stream = File.OpenRead(host.Location);
            loader.LoadGameAssembly(stream, skipVerify: true);
            var loaded = loader.LoadedModules.Single();
            Assert.That(loaded == host, Is.EqualTo(!useLoadContext));
        }
        finally
        {
            deps.Clear();
        }
    }
    // SCM-end

    [Test]
    [TestCase(typeof(ModLoaderExtTest), true)]
    [TestCase(typeof(ContentDelegate), false)]
    [TestCase(typeof(Action), false)]
    public void TestContentTypeAccess(Type type, bool allowed)
    {
        var modLoader = new Mock<IModLoader>();
        modLoader.Setup(m => m.IsContentAssembly(It.IsAny<Assembly>())).Returns(true);

        Assert.That(modLoader.Object.IsContentTypeAccessAllowed(type), Is.EqualTo(allowed));
    }
}
