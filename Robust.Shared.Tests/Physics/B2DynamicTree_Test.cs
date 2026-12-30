using System.Numerics;
using NUnit.Framework;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
// SCM-start
using Robust.Shared.Physics.BroadPhase;
using Robust.Shared.Physics.Dynamics;
// SCM-end

namespace Robust.Shared.Tests.Physics
{
    [TestFixture]
    [TestOf(typeof(B2DynamicTree<>))]
    internal sealed class B2DynamicTree_Test
    {
        private static Box2[] aabbs1 =
        {
            ((Box2) default).Enlarged(1), //2x2 square
            ((Box2) default).Enlarged(2), //4x4 square
            new(-3, 3, -3, 3), // point off to the bottom left
            new(-3, -3, -3, -3), // point off to the top left
            new(3, 3, 3, 3), // point off to the bottom right
            new(3, -3, 3, -3), // point off to the top right
            ((Box2) default).Enlarged(1), //2x2 square
            ((Box2) default).Enlarged(2), //4x4 square
            ((Box2) default).Enlarged(1), //2x2 square
            ((Box2) default).Enlarged(2), //4x4 square
            ((Box2) default).Enlarged(1), //2x2 square
            ((Box2) default).Enlarged(2), //4x4 square
            ((Box2) default).Enlarged(1), //2x2 square
            ((Box2) default).Enlarged(2), //4x4 square
            ((Box2) default).Enlarged(3), //6x6 square
            new(-3, 3, -3, 3), // point off to the bottom left
            new(-3, -3, -3, -3), // point off to the top left
            new(3, 3, 3, 3), // point off to the bottom right
            new(3, -3, 3, -3), // point off to the top right
        };

        [Test]
        public void ClearReleasesOnlyAllocatedLeaves()
        {
            var tree = new B2DynamicTree<string>(capacity: 4);
            var expected = new HashSet<string>();

            // Do some bullshit to spam the tree.
            for (var i = 0; i < 100; i++)
            {
                var value = i.ToString();
                var id = tree.CreateProxy(Box2.UnitCentered.Translated(new Vector2(i, 0)), uint.MaxValue, value);
                if (i % 3 == 0)
                    tree.DestroyProxy(id);
                else
                    expected.Add(value);
            }

            tree.Rebuild(true);
            var capacity = tree.Capacity;
            var removed = new HashSet<string>();
            tree.Clear(ref removed, static (ref HashSet<string> values, in string value) =>
                Assert.That(values.Add(value), Is.True, "Each live leaf must be released exactly once"));
            Assert.That(removed, Is.EquivalentTo(expected));
            Assert.That(tree.NodeCount, Is.Zero);
            Assert.That(tree.ProxyCount, Is.Zero);
            Assert.That(tree.Capacity, Is.EqualTo(capacity));
            tree.Clear(ref removed, static (ref HashSet<string> values, in string value) => Assert.Fail("Already empty"));
            tree.Query(_ => { Assert.Fail("Cleared tree must not return leaves"); return false; }, Box2.UnitCentered.Enlarged(6767));

            var proxy = tree.CreateProxy(Box2.UnitCentered, uint.MaxValue, "new");
            tree.MoveProxy(proxy, Box2.UnitCentered.Enlarged(1));
            Assert.That(tree.GetUserData(proxy), Is.EqualTo("new"));
            tree.Rebuild(true);
            tree.DestroyProxy(proxy);
            Assert.That(tree.NodeCount, Is.Zero);
        }

        // SCM-start
        [Test]
        public void EqualCostMovesPreserveTraversalAndCategoryMasks()
        {
            var tree = new B2DynamicTree<int>();
            var box = Box2.UnitCentered;
            var a = tree.CreateProxy(box, 1, 1);
            var b = tree.CreateProxy(box, 2, 2);
            tree.CreateProxy(box, 4, 3);

            List<int> Query(uint mask)
            {
                var hits = new List<int>();
                tree.Query(box, mask, (_, value) =>
                {
                    hits.Add(value);
                    return true;
                });
                return hits;
            }

            Assert.That(Query(7), Is.EqualTo(new[] { 2, 3, 1 }));
            tree.MoveProxy(a, box);
            Assert.That(Query(7), Is.EqualTo(new[] { 1, 2, 3 }));
            tree.DestroyProxy(b);
            tree.CreateProxy(box, 8, 4);
            Assert.That(Query(15), Is.EqualTo(new[] { 1, 4, 3 }));
            Assert.That(Query(8), Is.EqualTo(new[] { 4 }));
        }

        [Test]
        public void ParallelRayOnFixtureEdgeMatchesUnboundedTraversal()
        {
            IBroadPhase tree = new DynamicTreeBroadPhase();
            var edge = new FixtureProxy(default, new(), new(), new Box2(0, 8, 1, 9), "edge", new(), 0);
            var far = new FixtureProxy(default, new(), new(), new Box2(-1, 10, 1, 11), "far", new(), 0);
            tree.AddProxy(ref edge);
            tree.AddProxy(ref far);
            var ray = new Ray(Vector2.Zero, Vector2.UnitY);
            var hits = new List<string>();
            bool Record(in FixtureProxy proxy, in Vector2 hit, float distance)
            {
                if (distance > 1f)
                    return true;

                hits.Add(proxy.FixtureId);
                return true;
            }

            tree.QueryRay(Record, ray);
            var expected = hits.ToArray();
            hits.Clear();
            tree.QueryRay(Record, ray, 1f);
            Assert.That(hits, Is.EqualTo(expected));
        }

        [Test]
        public void FiniteRayPreservesHitOrderAndIncludesEndpoint()
        {
            var tree = new B2DynamicTree<int>();
            for (var i = 0; i < 32; i++)
                tree.CreateProxy(Box2.UnitCentered.Translated(new Vector2(i)), 1, i);

            var ray = new Ray(Vector2.Zero, Vector2.Normalize(Vector2.One));
            var all = new List<(int Id, float Distance)>();
            var segment = new List<(int Id, float Distance)>();
            bool Record(ref List<(int, float)> hits, DynamicTree.Proxy proxy, in Vector2 hit, float distance)
            {
                hits.Add((tree.GetUserData(proxy), distance));
                return true;
            }

            tree.RayCast(ref all, Record, ray);
            Assert.That(all.Count, Is.EqualTo(32));
            var limit = all.Single(x => x.Id == 3).Distance;
            tree.RayCast(ref segment, Record, ray, limit);
            Assert.That(segment, Is.EqualTo(all.Where(x => x.Distance <= limit)));
            Assert.That(segment.Count, Is.EqualTo(4));

            segment.Clear();
            tree.RayCast(ref segment, Record, ray, 0f);
            Assert.That(segment, Is.EqualTo(new[] { (0, 0f) }));
        }
        // SCM-end

        [Test]
        public void InvalidIndicesThrow()
        {
            var tree = new B2DynamicTree<int>();
            Assert.Throws<IndexOutOfRangeException>(() =>
                tree.PartitionMid(new DynamicTree.Proxy[64], new Vector2[4], 64));
        }

        [Test]
        public void AddAndQuery()
        {
            var dt = new B2DynamicTree<int>();

            for (var i = 0; i < aabbs1.Length; ++i)
            {
                dt.CreateProxy(aabbs1[i], uint.MaxValue, i);
            }

            var point = new Vector2(0, 0);
            var box2 = Box2.CenteredAround(point, new Vector2(0.1f, 0.1f));

            var results = new HashSet<int>();

            dt.Query(proxy =>
            {
                results.Add(dt.GetUserData(proxy));
                return true;
            }, box2);

            Assert.Multiple(() =>
            {
                for (var i = 0; i < aabbs1.Length; i++)
                {
                    var aabb = aabbs1[i];

                    if (aabb.Intersects(box2))
                    {
                        Assert.That(results, Does.Contain(i));
                    }
                }
            });
        }

        [Test]
        public void RebuildFullPreservesQueries()
        {
            var dt = new B2DynamicTree<int>();

            for (var i = 0; i < aabbs1.Length; ++i)
            {
                dt.CreateProxy(aabbs1[i], uint.MaxValue, i);
            }

            dt.Rebuild(true);

            var point = new Vector2(0, 0);
            var box = Box2.CenteredAround(point, new Vector2(0.1f, 0.1f));
            var results = new HashSet<int>();

            dt.Query(proxy =>
            {
                results.Add(dt.GetUserData(proxy));
                return true;
            }, box);

            Assert.Multiple(() =>
            {
                for (var i = 0; i < aabbs1.Length; i++)
                {
                    if (aabbs1[i].Intersects(box))
                    {
                        Assert.That(results, Does.Contain(i));
                    }
                }
            });
        }
    }
}
