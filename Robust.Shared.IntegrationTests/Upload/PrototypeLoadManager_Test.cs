using NUnit.Framework;
using Robust.Shared.Audio; // SCM
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Localization;
using Robust.Shared.Log; // SCM
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization.Manager;
using Robust.Shared.Serialization.Manager.Attributes;
using Robust.Shared.Upload;
using Robust.Shared.Utility;
using Robust.UnitTesting.Pool; // SCM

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
        // SCM-start
        // A rejected upload now rolls back without resetting and discovering every prototype kind.
        _prototype.RegisterKind(typeof(PrototypeUploadTestPrototype), typeof(EntityPrototype), typeof(EntityCategoryPrototype));
        // SCM-end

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

// SCM-start
[TestFixture]
internal sealed class PackagedAudioUploadTest : RobustIntegrationTest
{
    [Test]
    public async Task ServerAcceptsOnlyKnownPackagedSounds()
    {
        const string path = "/Audio/Impacts/packaged.ogg";
        const string uploadedId = "UploadedSounds";
        const string missingId = "MissingSounds";
        var server = StartServer(new ServerIntegrationOptions
        {
            Pool = false,
            ExtraPrototypes = $"""
                - type: audioMetadata
                  id: {path}
                  length: 0.3
                """
        });
        await server.WaitIdleAsync();
        await server.WaitPost(() =>
        {
            var prototypes = server.ResolveDependency<IPrototypeManagerInternal>();
            var original = prototypes.Index<AudioMetadataPrototype>(path);
            var uploads = server.ResolveDependency<IGamePrototypeLoadManager>();
            uploads.SendGamePrototype($"""
                - type: soundCollection
                  id: {uploadedId}
                  files: [{path}]
                """);

            Assert.That(prototypes.Index<SoundCollectionPrototype>(uploadedId).PickFiles,
                Is.EqualTo(new[] { new ResPath(path) }));
            Assert.That(prototypes.Index<AudioMetadataPrototype>(path), Is.SameAs(original));

            var changed = new Dictionary<Type, HashSet<string>>();
            prototypes.LoadString($"""
                - type: soundCollection
                  id: {missingId}
                  files: [/Audio/Impacts/missing.ogg]
                """, true, changed);
            Assert.Throws<PrototypeLoadException>(() => prototypes.ReloadPrototypesOrThrow(changed));
            Assert.That(prototypes.HasIndex<SoundCollectionPrototype>(missingId), Is.False);
        });
    }
}

[TestFixture]
internal sealed class PrototypeUploadRollbackTest : RobustIntegrationTest
{
    [Test]
    public async Task ServerAuditsInvalidDocumentsAndLimitsVariantIds()
    {
        var server = StartServer(new ServerIntegrationOptions { Pool = false, FailureLogLevel = LogLevel.Fatal });
        await server.WaitIdleAsync();
        await server.WaitPost(() =>
        {
            var uploads = (SharedPrototypeLoadManager) server.ResolveDependency<IGamePrototypeLoadManager>();
            var log = Logger.GetSawmill("adminbus");
            using var output = new StringWriter();
            var catcher = new PoolTestLogHandler(null);
            catcher.ActivateContext(output);
            var level = log.Level;
            log.AddHandler(catcher);
            try
            {
                log.Level = LogLevel.Info;
                uploads.SendGamePrototype("- type: entity\n  id: InvalidUpload\n  save: invalid");
                uploads.SendGamePrototype("[");
                var ids = string.Join(", ", Enumerable.Range(1, 33).Select(i => $"AuditVariant{i}"));
                uploads.SendGamePrototype($"- type: entity\n  id: !type:CreateVariants\n    values: [{ids}]");
                var messages = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
                var results = messages.Where(m => m.Contains("result=")).ToArray();
                Assert.That(messages.Count(m => m.EndsWith(" started")), Is.EqualTo(3));
                Assert.That(results, Has.Length.EqualTo(3));
                Assert.That(results[0], Does.Contain("source=server").And.Contain("result=rejected")
                    .And.Contain("entity:InvalidUpload").And.Contain("rollback=scoped").And.Contain("reason="));
                Assert.That(results[1], Does.Contain("result=rejected").And.Contain("bytes=1").And.Contain("count=0"));
                Assert.That(results[2], Does.Contain("result=accepted").And.Contain("count=33")
                    .And.Contain("AuditVariant32,...").And.Not.Contain("AuditVariant33").And.Contain("total="));
                const string lastId = "AuditVariant33";
                Assert.That(server.ProtoMan.HasIndex<EntityPrototype>(lastId), Is.True);
                Assert.That(uploads.LoadedPrototypes, Has.Count.EqualTo(1));
            }
            finally
            {
                log.RemoveHandler(catcher);
                log.Level = level;
            }
        });
    }

    [Test]
    public async Task RejectedEditsPreserveAcceptedPrototypesAndInheritance()
    {
        const string parent = "UploadParent";
        const string other = "UploadOther";
        const string child = "UploadChild";
        const string descendant = "UploadDescendant";
        const string pending = "UploadPending";
        const string accepted = $"""
            - type: entity
              id: {parent}
            - type: entity
              id: {other}
            - type: entity
              id: {child}
              parent: {parent}
            - type: entity
              id: {descendant}
              parent: {child}
            """;
        const string edit = $"""
            - type: entity
              id: {child}
              parent: {other}
            - type: entity
              id: {pending}
              parent: {other}
            - type: soundCollection
              id: {pending}
            """;

        var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        await server.WaitPost(() =>
        {
            var prototypes = server.ProtoMan;
            var uploads = (SharedPrototypeLoadManager) server.ResolveDependency<IGamePrototypeLoadManager>();
            uploads.SendGamePrototype(accepted);
            var original = prototypes.Index<EntityPrototype>(child);
            var originalDescendant = prototypes.Index<EntityPrototype>(descendant);
            var reloads = 0;
            prototypes.PrototypesReloaded += _ => reloads++;

            // Only the expected failures on the isolated server should be quiet.
            var log = Logger.GetSawmill("adminbus");
            var level = log.Level;
            try
            {
                log.Level = LogLevel.Fatal;
                uploads.SendGamePrototype($"- type: !Partial:0 entity\n  id: {child}\n  save: false\n- type: missingKind\n  id: bad");
                Assert.That(prototypes.TryGetMapping<EntityPrototype>(child, out var restored), Is.True);
                Assert.That(restored!.Has("save"), Is.False);
                foreach (var tail in new[]
                         {
                             "\n---\n[",
                             $"\n- type: entity\n  id: !type:CreateVariants\n    values: [{other}, UploadVariant]\n- type: missingKind\n  id: bad",
                             $"\n- type: entity\n  id: {other}\n  parent: {pending}",
                             $"\n- type: entity\n  id: {parent}\n  save: invalid",
                             $"\n- type: entity\n  id: {parent}\n  abstract: true",
                             $"\n- type: entity\n  id: {descendant}",
                             $"\n- type: entity\n  id: {descendant}\n  parent: []",
                             $"\n- type: entity\n  id: {descendant}\n  parent: ''",
                             $"\n- type: !Partial:0 entity\n  id: {descendant}\n  parent: !Remove",
                         })
                {
                    uploads.SendGamePrototype(edit + tail);
                    Assert.That(reloads, Is.Zero, tail);
                    Assert.That(uploads.LoadedPrototypes, Is.EqualTo(new[] { accepted }));
                    Assert.That(prototypes.Index<EntityPrototype>(child), Is.SameAs(original));
                    Assert.That(prototypes.Index<EntityPrototype>(descendant), Is.SameAs(originalDescendant));
                    Assert.That(prototypes.HasMapping<EntityPrototype>(pending), Is.False);
                    Assert.That(prototypes.HasMapping<EntityPrototype>("UploadVariant"), Is.False);
                    Assert.That(prototypes.HasMapping<SoundCollectionPrototype>(pending), Is.False);
                    Assert.That(prototypes.EnumerateAllParents<EntityPrototype>(child).Single().id, Is.EqualTo(parent));
                }
            }
            finally
            {
                log.Level = level;
            }

            // Publishing another change must not revive discarded instances or edges.
            uploads.SendGamePrototype($"- type: entity\n  id: {other}\n  save: false");
            Assert.That(reloads, Is.EqualTo(1));
            Assert.That(prototypes.Index<EntityPrototype>(child), Is.SameAs(original));
            Assert.That(prototypes.HasIndex<EntityPrototype>(pending), Is.False);
            Assert.That(prototypes.TryGetVariantCollection<EntityPrototype>(other, out _), Is.False);

            uploads.SendGamePrototype($"- type: entity\n  id: {parent}\n  save: false");
            Assert.That(reloads, Is.EqualTo(2));
            Assert.That(prototypes.Index<EntityPrototype>(child).Parents, Is.EqualTo(new[] { parent }));
            Assert.That(prototypes.Index<EntityPrototype>(child).MapSavable, Is.False);
            Assert.That(prototypes.Index<EntityPrototype>(descendant).MapSavable, Is.False);

            const string replacement = $"""
                - type: !Partial:0 entity
                  id: {descendant}
                  suffix: Example
                - type: entity
                  id: {child}
                  parent: [{other}]
                  name: &display "Example: /not/an/id"
                  description: *display
                """;
            uploads.SendGamePrototype(replacement);
            var moved = prototypes.Index<EntityPrototype>(child);
            Assert.That(moved.Parents, Is.EqualTo(new[] { other }));
            Assert.That(moved.SetName, Is.EqualTo("Example: /not/an/id"));
            Assert.That(reloads, Is.EqualTo(3));
            var message = uploads.LoadedPrototypes[^1];
            Assert.That(message, Is.Not.EqualTo(replacement));
            uploads.SendGamePrototype($"- type: entity\n  id: {parent}");
            Assert.That(prototypes.Index<EntityPrototype>(child), Is.SameAs(moved));
            uploads.SendGamePrototype($"[{{type: entity, id: {other}}}]");
            Assert.That(prototypes.Index<EntityPrototype>(descendant).MapSavable, Is.True);

            var manager = (IPrototypeManagerInternal) prototypes;
            var history = uploads.CombinedUploads();
            var replay = new List<object>();
            uploads.OnStartReplayRecording(new(), replay);
            Assert.That(replay.Single(), Is.TypeOf<ReplayPrototypeUploadMsg>());
            Assert.That(((ReplayPrototypeUploadMsg) replay[0]).PrototypeData, Is.EqualTo(history));
            var changed = new Dictionary<Type, HashSet<string>>();

            // The unmodified LoadString path matches the stock client and replay loader.
            prototypes.Reset();
            prototypes.LoadString(accepted, true, changed);
            manager.ReloadPrototypesOrThrow(changed);
            changed.Clear();
            prototypes.LoadString(message, true, changed);
            Assert.That(changed[typeof(EntityPrototype)], Is.EquivalentTo(new[] { child, descendant }));
            manager.ReloadPrototypesOrThrow(changed);
            AssertMoved();

            // A late join receives all uploads together, including the flow sequence above.
            prototypes.Reset();
            changed.Clear();
            prototypes.LoadString(history, true, changed);
            manager.ReloadPrototypesOrThrow(changed);
            AssertMoved();

            // A full server rollback also restores the same final mappings, never the temporary entry.
            prototypes.Reset();
            var restoredHistory = manager.TryLoadUpload(history, true, out var error, out _);
            Assert.That(restoredHistory, Is.True, error?.ToString() ?? string.Empty);
            AssertMoved();

            void AssertMoved()
            {
                var current = prototypes.Index<EntityPrototype>(child);
                Assert.That(current.Parents, Is.EqualTo(new[] { other }));
                Assert.That(current.SetName, Is.EqualTo(moved.SetName));
                Assert.That(current.SetDesc, Is.EqualTo(moved.SetName));
                Assert.That(prototypes.Index<EntityPrototype>(descendant).SetSuffix, Is.EqualTo("Example"));
                changed.Clear();
                prototypes.LoadString($"- type: entity\n  id: {parent}\n  save: false", true, changed);
                manager.ReloadPrototypesOrThrow(changed);
                Assert.That(prototypes.Index<EntityPrototype>(child), Is.SameAs(current));
                changed.Clear();
                prototypes.LoadString($"- type: entity\n  id: {other}\n  save: false", true, changed);
                manager.ReloadPrototypesOrThrow(changed);
                Assert.That(prototypes.Index<EntityPrototype>(descendant).MapSavable, Is.False);
            }
        });
    }
}
// SCM-end

[Prototype]
internal sealed partial class PrototypeUploadTestPrototype : IPrototype
{
    [IdDataField]
    public string ID { get; private set; } = default!;

    [DataField]
    public int Number { get; private set; }

    [DataField]
    public ResPath? Path { get; private set; }
}

internal sealed partial class UploadTestTargetComponent : Component
{
    [DataField]
    public EntProtoId Target;
}
