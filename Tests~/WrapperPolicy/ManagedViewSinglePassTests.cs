using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Bugsee.Contracts.Options;
using Bugsee.WrapperPolicy;
using NUnit.Framework;

namespace Bugsee.WrapperPolicy.Tests
{
    /// <summary>
    /// The managed view hierarchy is read in one walk: every node the walk takes becomes a tree node, and when the object has a renderer or a
    /// world-space canvas the same visit adds its 3D scene object under the node's id (<see cref="ManagedViewSnapshot.AddSceneObject"/>), so
    /// every box of the scene has its row in the tree (specs: sdk/viewtree-scene, rule 10), and a walk the budget cuts leaves the same objects
    /// out of both, which both say (<see cref="ManagedViewSnapshot.MarkSceneIncompleteWhereTreeIs"/>). The walk lists every root object first
    /// and goes down into their subtrees the smallest first (<see cref="ManagedViewRootOrder"/>).
    ///
    /// The walker itself is Unity code (Runtime/Internal/ManagedViewHierarchy.cs; its call sites are pinned by ManagedViewWalkCostTests). Here
    /// a model of its order over random hierarchies, cut at random points by the real budget, fills a snapshot through the same snapshot calls,
    /// and the real worker (the engine, the scene builder, the writers) turns it into the reply that is checked.
    /// </summary>
    public class ManagedViewSinglePassTests
    {
        // ---------------------------------------------------------------- the root order

        [Test]
        public void TheSmallestSubtreeComesFirst_EqualsKeepTheirOrder_AnUnknownSizeComesLast()
        {
            var order = new ManagedViewRootOrder(2);
            var sizes = new[] { 1274, 3, 40, 3, int.MaxValue, 1, 0, -5, 40 };
            for (var i = 0; i < sizes.Length; i++) Assert.That(order.Add(sizes[i]), Is.EqualTo(i));
            order.Sort();
            var got = Enumerable.Range(0, order.Count).Select(order.At).ToArray();
            // 1, 0 and -5 all count as 1 (a root object is one transform at least), in the order they were added; then 3, 3; 40, 40; 1274; unknown.
            Assert.That(got, Is.EqualTo(new[] { 5, 6, 7, 1, 3, 2, 8, 0, 4 }));
        }

        [Test]
        public void TheOrderIsAPermutationSortedBySize_ForAnyInput()
        {
            var random = new Random(4711);
            var order = new ManagedViewRootOrder();
            for (var round = 0; round < 200; round++)
            {
                order.Clear();
                var n = random.Next(0, 3000);
                var sizes = new int[n];
                for (var i = 0; i < n; i++) sizes[i] = random.Next(4) == 0 ? random.Next(1, 4) : random.Next(1, 20000);
                foreach (var size in sizes) order.Add(size);
                order.Sort();
                var seen = new bool[n];
                var previous = -1;
                var previousSize = 0;
                for (var p = 0; p < n; p++)
                {
                    var k = order.At(p);
                    Assert.That(seen[k], Is.False);
                    seen[k] = true;
                    Assert.That(sizes[k], Is.GreaterThanOrEqualTo(previousSize));
                    if (sizes[k] == previousSize) Assert.That(k, Is.GreaterThan(previous), "equals keep the order they were added in");
                    previous = k;
                    previousSize = sizes[k];
                }
            }
        }

        [Test]
        public void TheOrderIsUsedAgainWithoutAllocating()
        {
            var order = new ManagedViewRootOrder(64);
            for (var i = 0; i < 64; i++) order.Add(64 - i);
            order.Sort();
            order.Clear();
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var round = 0; round < 100; round++)
            {
                for (var i = 0; i < 64; i++) order.Add((i * 7919) % 97 + 1);
                order.Sort();
                for (var p = 0; p < order.Count; p++) order.At(p);
                order.Clear();
            }

            Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.EqualTo(0), "no allocation per root object or per walk once it has the room");
        }

        [Test]
        public void TheOrderIsReadOnlySortedAndAddedToOnlyAfterAClear()
        {
            var order = new ManagedViewRootOrder();
            order.Add(3);
            Assert.Throws<InvalidOperationException>(() => order.At(0));
            order.Sort();
            Assert.Throws<InvalidOperationException>(() => order.Add(1));
            Assert.Throws<ArgumentOutOfRangeException>(() => order.At(1));
            order.Clear();
            Assert.That(order.Count, Is.EqualTo(0));
            Assert.That(order.Add(9), Is.EqualTo(0));
        }

        // ---------------------------------------------------------------- the snapshot's guarantees

        [Test]
        public void ASceneObjectTakesTheIdOfItsNode_AndOnlyAnObjectsNodeHasOne()
        {
            var s = new ManagedViewSnapshot(4) { Scene = new ManagedViewSceneSnapshot() };
            var root = s.Add(ManagedViewSnapshot.NoParent, 0, null, "UnityPlayer", null);
            var scene = s.Add(root, 7, "scene-7", "Scene", null);
            var crate = s.Add(scene, -13420, null, "SkinnedMeshRenderer", null);
            s.AddSceneObject(crate, SceneObjectKind.Skinned, 0, 0, Matrix(0, 0, 10), 0, 0, 0, 1, 1, 1);
            Assert.That(s.Scene.ObjectCount, Is.EqualTo(1));
            Assert.That(s.Scene.ObjectId(0), Is.EqualTo(-13420), "the node's id (a negative instance id too)");
            Assert.Throws<ArgumentOutOfRangeException>(() => s.AddSceneObject(root, SceneObjectKind.Mesh, 0, 0, Matrix(0, 0, 10), 0, 0, 0, 1, 1, 1), "the root is the player, not an object");
            Assert.Throws<ArgumentException>(() => s.AddSceneObject(scene, SceneObjectKind.Mesh, 0, 0, Matrix(0, 0, 10), 0, 0, 0, 1, 1, 1), "a scene's node is not an object's");
            Assert.Throws<ArgumentOutOfRangeException>(() => s.AddSceneObject(3, SceneObjectKind.Mesh, 0, 0, Matrix(0, 0, 10), 0, 0, 0, 1, 1, 1), "a node not (yet) in the tree");
            Assert.Throws<ArgumentOutOfRangeException>(() => s.AddSceneObject(-1, SceneObjectKind.Mesh, 0, 0, Matrix(0, 0, 10), 0, 0, 0, 1, 1, 1));
            Assert.That(s.Scene.ObjectCount, Is.EqualTo(1), "nothing was added by the refused calls");
            var noScene = new ManagedViewSnapshot(4);
            noScene.Add(ManagedViewSnapshot.NoParent, 0, null, "UnityPlayer", null);
            var n = noScene.Add(0, 5, null, "X", null);
            Assert.Throws<InvalidOperationException>(() => noScene.AddSceneObject(n, SceneObjectKind.Mesh, 0, 0, Matrix(0, 0, 10), 0, 0, 0, 1, 1, 1));
        }

        [Test]
        public void ATruncatedTreeMakesTheSceneIncomplete_ButNotOneWithNoCamera()
        {
            ManagedViewSnapshot Make(bool truncated, string skipped)
            {
                var s = new ManagedViewSnapshot(4) { Scene = new ManagedViewSceneSnapshot { Skipped = skipped } };
                s.Add(ManagedViewSnapshot.NoParent, 0, null, "UnityPlayer", null);
                var n = s.Add(0, 5, null, "X", null);
                if (truncated) s.SetTruncated(n);
                return s;
            }

            var cut = Make(true, null);
            cut.MarkSceneIncompleteWhereTreeIs();
            Assert.That(cut.Scene.Incomplete, Is.True);
            var whole = Make(false, null);
            whole.MarkSceneIncompleteWhereTreeIs();
            Assert.That(whole.Scene.Incomplete, Is.False);
            var noCamera = Make(true, ManagedViewSceneSnapshot.SkippedNoCamera);
            noCamera.MarkSceneIncompleteWhereTreeIs();
            Assert.That(noCamera.Scene.Incomplete, Is.False, "with no camera nothing qualifies: a complete, empty scene wherever the walk stopped");
            var structure = new ManagedViewSnapshot(4);
            structure.Add(ManagedViewSnapshot.NoParent, 0, null, "UnityPlayer", null);
            structure.SetTruncated(0);
            Assert.DoesNotThrow(structure.MarkSceneIncompleteWhereTreeIs);
        }

        // ---------------------------------------------------------------- a model of the walk over random hierarchies

        sealed class Obj
        {
            public int Id;
            public bool Active = true;
            public bool Renderer;      // a renderer drawn last frame
            public bool HiddenRenderer; // a renderer not drawn (culled, disabled): in the tree, not in the scene
            public bool WorldCanvas;   // a root canvas the world draws
            public readonly List<Obj> Children = new List<Obj>();

            public int Size()
            {
                var n = 1;
                foreach (var c in Children) n += c.Size();
                return n;
            }
        }

        sealed class World
        {
            public readonly List<List<Obj>> Scenes = new List<List<Obj>>();
            public int Count;
        }

        static World RandomWorld(Random random, int objects)
        {
            var world = new World();
            var nextId = 1;
            var scenes = random.Next(1, 4);
            var all = new List<Obj>();
            for (var s = 0; s < scenes; s++) world.Scenes.Add(new List<Obj>());
            for (var i = 0; i < objects; i++)
            {
                var o = new Obj
                {
                    Id = random.Next(3) == 0 ? -(nextId++) : nextId++, // instance ids of runtime objects are negative
                    Active = random.Next(25) != 0,
                };
                var kind = random.Next(10);
                if (kind < 4) o.Renderer = true;
                else if (kind == 4) o.HiddenRenderer = true;
                else if (kind == 5) o.WorldCanvas = true;
                // a root object, or a child of an earlier object: deep chains, wide fans and one huge root all occur
                if (all.Count == 0 || random.Next(12) == 0) world.Scenes[random.Next(scenes)].Add(o);
                else
                {
                    var shape = random.Next(3);
                    var parent = shape == 0 ? all[all.Count - 1] : shape == 1 ? all[random.Next(Math.Min(all.Count, 3))] : all[random.Next(all.Count)];
                    parent.Children.Add(o);
                }

                all.Add(o);
            }

            world.Count = objects;
            return world;
        }

        static float[] Matrix(float x, float y, float z) => new[] { 1f, 0, 0, x, 0, 1, 0, y, 0, 0, 1, z, 0, 0, 0, 1 };

        // A camera at the origin looking along +Z (Unity's worldToCameraMatrix flips Z) with Matrix4x4.Perspective(60, 1, 0.3, 1000).
        static void AddCamera(ManagedViewSceneSnapshot scene)
        {
            var t = Math.Tan(60 * Math.PI / 360);
            var projection = new float[16];
            projection[0] = (float)(1 / t);
            projection[5] = (float)(1 / t);
            projection[10] = (float)(-1000.3 / 999.7);
            projection[11] = (float)(-2 * 1000 * 0.3 / 999.7);
            projection[14] = -1;
            scene.AddCamera(999999, new float[] { 0, 0, 0, 0, 0, 0, 1 }, new float[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, -1, 0, 0, 0, 0, 1 }, projection,
                0.3f, 1000f, 0f, new float[] { 0, 0, 1, 1 }, -1, true, false, false);
        }

        struct Open
        {
            public Obj Owner;          // null: a scene's root list
            public List<Obj> Roots;
            public int Next;
            public int Node;
            public int Depth;
        }

        /// <summary>
        /// The walker's order and cut rules (Runtime/Internal/ManagedViewHierarchy.cs) over a model hierarchy: the root, one node per scene, every
        /// root object of every scene, then the root objects' subtrees the smallest first, depth-first inside each; the budget asked before every
        /// node; a node's scene object added in its visit. Returns the objects visited in order.
        /// </summary>
        static List<Obj> Walk(World world, ManagedViewSnapshot snapshot, ManagedViewBudget budget, bool sceneObjects)
        {
            var visited = new List<Obj>();
            var root = snapshot.Add(ManagedViewSnapshot.NoParent, 0, null, "UnityPlayer", null);
            snapshot.SetBounds(root, 0, 0, 1000, 1000);
            budget.TryTake(1);
            var stack = new List<Open>();
            var deferred = new List<Open>();
            var order = new ManagedViewRootOrder();
            var sceneIndex = 0;

            // false when the budget refused the object (the caller marks its own node truncated)
            bool Visit(Obj o, int depth, int parent)
            {
                if (!o.Active) return false;
                if (!budget.TryTakeAfterCheck(depth)) return true;
                var node = snapshot.Add(parent, o.Id, null, o.Renderer || o.HiddenRenderer ? "MeshRenderer" : o.WorldCanvas ? "Canvas" : "GameObject", "n" + o.Id);
                snapshot.SetBounds(node, 10, 10, 20, 20);
                visited.Add(o);
                if (sceneObjects)
                {
                    if (o.Renderer) snapshot.AddSceneObject(node, SceneObjectKind.Mesh, 0, 0, Matrix(0, 0, 10), 0, 0, 0, 1, 1, 1);
                    if (o.WorldCanvas) snapshot.AddSceneObject(node, SceneObjectKind.Ui, 5, 0, Matrix(0, 0, 10), 0, 0, 0, 2, 1, 0);
                }

                if (o.Children.Count > 0) stack.Add(new Open { Owner = o, Node = node, Depth = depth });
                return false;
            }

            while (true)
            {
                if (stack.Count == 0)
                {
                    var started = false;
                    while (sceneIndex < world.Scenes.Count)
                    {
                        if (budget.IsExhausted || !budget.TryTake(2)) { snapshot.SetTruncated(root); break; }
                        var node = snapshot.Add(root, 100000000 + sceneIndex, "scene-" + sceneIndex, "Scene", null);
                        stack.Add(new Open { Roots = world.Scenes[sceneIndex++], Node = node, Depth = 2 });
                        started = true;
                        break;
                    }

                    if (started) continue;
                    if (order.Count == 0) break;
                    order.Sort();
                    for (var i = order.Count - 1; i >= 0; i--) stack.Add(deferred[order.At(i)]);
                    deferred.Clear();
                    order.Clear();
                    continue;
                }

                var top = stack.Count - 1;
                var f = stack[top];
                var list = f.Roots ?? f.Owner.Children;
                if (f.Next >= list.Count) { stack.RemoveAt(top); continue; }
                if (budget.IsExhausted) { snapshot.SetTruncated(f.Node); stack.RemoveAt(top); continue; }
                var child = list[f.Next++];
                stack[top] = f;
                var open = stack.Count;
                if (Visit(child, f.Roots != null ? 3 : f.Depth + 1, f.Node)) snapshot.SetTruncated(f.Node);
                if (f.Roots != null && stack.Count > open)
                {
                    var frame = stack[stack.Count - 1];
                    stack.RemoveAt(stack.Count - 1);
                    order.Add(frame.Owner.Size());
                    deferred.Add(frame);
                }
            }

            snapshot.TreeComplete = true;
            return visited;
        }

        static readonly SceneGraphCapture[] Levels =
            { SceneGraphCapture.Structure, SceneGraphCapture.StructureWithNames, SceneGraphCapture.Scene, SceneGraphCapture.SceneWithNames };

        sealed class Source : IManagedViewSource
        {
            readonly ManagedViewSnapshot _snapshot;
            public Source(ManagedViewSnapshot s) { _snapshot = s; }
            public ManagedViewSnapshot Snapshot => _snapshot;
            public bool Step(Func<bool> sliceExpired) => true;
            public void Abandon() { }
        }

        // The real worker: the engine hands the snapshot over, writes the reply (tree, then the 3D scene built from the snapshot) and answers.
        static string Reply(ManagedViewSnapshot snapshot, SceneGraphCapture level)
        {
            var replies = new List<string>();
            var engine = new ManagedViewCaptureEngine(
                () => 1000.0, a => a(), (d, a) => new Timer(_ => { }, null, Timeout.Infinite, Timeout.Infinite),
                _ => new Source(snapshot), _ => { }, () => 1.0, _ => { });
            engine.Submit(new ManagedViewRequests.Once(replies.Add), 1000.0, () => 1f, false, level);
            engine.Pump();
            Assert.That(replies.Count, Is.EqualTo(1));
            return replies[0];
        }

        static void Collect(JsonElement node, HashSet<string> ids, ref bool truncated)
        {
            ids.Add(node.GetProperty("id").GetString());
            if (node.TryGetProperty("truncated", out var t) && t.GetBoolean()) truncated = true;
            if (!node.TryGetProperty("subitems", out var kids)) return;
            foreach (var k in kids.EnumerateArray()) Collect(k, ids, ref truncated);
        }

        [Test]
        public void EverySceneObjectHasItsTreeNode_AtEveryLevel_WhereverTheWalkIsCut()
        {
            var random = new Random(20261204);
            var checkedCuts = 0;
            var checkedWhole = 0;
            var checkedObjects = 0;
            for (var round = 0; round < 400; round++)
            {
                var world = RandomWorld(random, random.Next(1, 1500));
                // The cut: the node ceiling at any point, or the clock at any check, or neither; with the default depth or a shallow one.
                var cutKind = random.Next(4);
                var cutAt = random.Next(1, world.Count + 40);
                var depth = random.Next(5) == 0 ? random.Next(3, 8) : ManagedViewBudget.DefaultMaxDepth;
                foreach (var level in Levels)
                {
                    var withScene = SceneGraphCaptureOption.SendsPositions(level);
                    var snapshot = new ManagedViewSnapshot(16)
                    {
                        EmitBounds = withScene, EmitNames = SceneGraphCaptureOption.SendsNames(level),
                    };
                    if (withScene)
                    {
                        snapshot.Scene = new ManagedViewSceneSnapshot();
                        AddCamera(snapshot.Scene);
                    }

                    var checks = 0;
                    var budget = new ManagedViewBudget(
                        maxNodes: cutKind == 0 ? cutAt : ManagedViewBudget.DefaultMaxNodes, maxDepth: depth,
                        expired: cutKind == 1 ? () => ++checks > cutAt : (Func<bool>)null, level: level);
                    var visited = Walk(world, snapshot, budget, withScene);
                    var expectedObjects = visited.Count(o => o.Renderer || o.WorldCanvas);
                    var treeCut = snapshot.AnyTruncated;
                    Assert.That(treeCut, Is.EqualTo(budget.Truncated), "the tree is flagged exactly when the budget left something out");

                    var json = Reply(snapshot, level);
                    using (var doc = JsonDocument.Parse(json))
                    {
                        var rootElement = doc.RootElement;
                        var ids = new HashSet<string>();
                        var truncated = false;
                        Collect(rootElement, ids, ref truncated);
                        Assert.That(truncated, Is.EqualTo(treeCut), "the reply's tree says it is cut exactly when the walk was");
                        Assert.That(ids.Count, Is.EqualTo(snapshot.Count), "every node is written (no write deadline here)");
                        if (!withScene)
                        {
                            Assert.That(rootElement.TryGetProperty("scene", out _), Is.False, level + ": no scene block");
                            continue;
                        }

                        var scene = rootElement.GetProperty("scene");
                        var objects = scene.GetProperty("objects");
                        foreach (var o in objects.EnumerateArray())
                            Assert.That(ids.Contains(o.GetProperty("id").GetString()), Is.True, "round " + round + " " + level + ": scene object " + o.GetProperty("id").GetString() + " has a tree node");
                        Assert.That(objects.GetArrayLength(), Is.EqualTo(expectedObjects), "every visited object with a box is in the scene, and nothing else");
                        checkedObjects += expectedObjects;
                        var qualified = scene.TryGetProperty("objects_qualified", out var q) ? q.GetInt32() : -1;
                        var sceneTruncated = scene.TryGetProperty("truncated", out var st) && st.GetBoolean();
                        var skipped = scene.TryGetProperty("skipped", out var sk) ? sk.GetString() : null;
                        if (treeCut)
                        {
                            checkedCuts++;
                            Assert.That(qualified, Is.EqualTo(-1), "a cut walk does not know how many qualified");
                            if (expectedObjects > 0) Assert.That(sceneTruncated, Is.True, "the scene says it is cut where the tree does");
                            else Assert.That(skipped, Is.EqualTo(ManagedViewSceneSnapshot.SkippedTimeBudget));
                        }
                        else
                        {
                            checkedWhole++;
                            Assert.That(qualified, Is.EqualTo(expectedObjects), "a walk read whole knows its scene");
                            Assert.That(sceneTruncated, Is.False);
                            Assert.That(skipped, Is.Null);
                        }
                    }
                }
            }

            Assert.That(checkedCuts, Is.GreaterThan(100), "cut walks were checked");
            Assert.That(checkedWhole, Is.GreaterThan(100), "whole walks were checked");
            Assert.That(checkedObjects, Is.GreaterThan(10000));
        }

        [Test]
        public void AReplyCutByTheWriteDeadlineHasNoSceneBlock_SoNoBoxWithoutItsNode()
        {
            var random = new Random(77);
            for (var round = 0; round < 300; round++)
            {
                var world = RandomWorld(random, random.Next(1, 800));
                var snapshot = new ManagedViewSnapshot(16) { EmitNames = false, Scene = new ManagedViewSceneSnapshot() };
                AddCamera(snapshot.Scene);
                Walk(world, snapshot, new ManagedViewBudget(level: SceneGraphCapture.Scene), true);
                var at = random.Next(0, 80);
                var calls = 0;
                Func<bool> expired = () => ++calls > at;
                var options = new ManagedViewWriteOptions
                {
                    EmitNames = false, SceneExpired = expired,
                    SceneFactory = () => ManagedViewSceneBuilder.Build(snapshot.Scene, expired),
                };
                var json = ManagedViewSnapshotJson.Write(snapshot, new JsonCharBuffer(16), new ManagedViewWriteScratch(), expired, out _, out var cut, options);
                using (var doc = JsonDocument.Parse(json))
                {
                    var ids = new HashSet<string>();
                    var truncated = false;
                    Collect(doc.RootElement, ids, ref truncated);
                    if (cut) Assert.That(doc.RootElement.TryGetProperty("scene", out _), Is.False, "a tree cut by the deadline is written without its scene");
                    if (!doc.RootElement.TryGetProperty("scene", out var scene)) continue;
                    foreach (var o in scene.GetProperty("objects").EnumerateArray())
                        Assert.That(ids.Contains(o.GetProperty("id").GetString()), Is.True);
                }
            }
        }

        [Test]
        public void ACutWalkHoldsEverySmallRootObjectWhole_AndTheCutFallsInTheBiggest()
        {
            // The sample's world: 34 root objects, one of them (FieldWorld) 1274 transforms, listed fifth. A slow phone's window used to end
            // inside FieldWorld, and the player, the hills and the pickups listed after it were missing.
            var random = new Random(3);
            var world = new World();
            world.Scenes.Add(new List<Obj>());
            var nextId = 1;
            var sizes = new List<int>();
            for (var r = 0; r < 34; r++)
            {
                var size = r == 4 ? 1274 : random.Next(1, 30);
                var o = new Obj { Id = nextId++, Renderer = true };
                var chain = new List<Obj> { o };
                for (var i = 1; i < size; i++)
                {
                    var c = new Obj { Id = nextId++, Renderer = i % 2 == 0 };
                    chain[random.Next(chain.Count)].Children.Add(c);
                    chain.Add(c);
                }

                world.Scenes[0].Add(o);
                sizes.Add(size);
            }

            world.Count = nextId - 1;
            var small = sizes.Where((s, i) => i != 4).Sum();
            foreach (var ceiling in new[] { 40, small + 2 + 1 + 34, small + 600 })
            {
                var snapshot = new ManagedViewSnapshot(16) { Scene = new ManagedViewSceneSnapshot() };
                AddCamera(snapshot.Scene);
                var visited = Walk(world, snapshot, new ManagedViewBudget(maxNodes: ceiling, level: SceneGraphCapture.Scene), true);
                var ids = new HashSet<int>(visited.Select(o => o.Id));
                for (var r = 0; r < 34; r++) Assert.That(ids.Contains(world.Scenes[0][r].Id), Is.True, "ceiling " + ceiling + ": every root object has its node");
                if (ceiling < small + 37) continue;
                for (var r = 0; r < 34; r++)
                {
                    if (r == 4) continue;
                    var all = new List<Obj>();
                    var todo = new Stack<Obj>();
                    todo.Push(world.Scenes[0][r]);
                    while (todo.Count > 0) { var o = todo.Pop(); all.Add(o); foreach (var c in o.Children) todo.Push(c); }
                    Assert.That(all.All(o => ids.Contains(o.Id)), Is.True, "ceiling " + ceiling + ": root object " + r + " (" + sizes[r] + " transforms) is whole");
                }

                Assert.That(snapshot.AnyTruncated, Is.True, "the cut is in FieldWorld, and it says so");
                var json = Reply(snapshot, SceneGraphCapture.Scene);
                using (var doc = JsonDocument.Parse(json))
                {
                    var treeIds = new HashSet<string>();
                    var truncated = false;
                    Collect(doc.RootElement, treeIds, ref truncated);
                    foreach (var o in doc.RootElement.GetProperty("scene").GetProperty("objects").EnumerateArray())
                        Assert.That(treeIds.Contains(o.GetProperty("id").GetString()), Is.True);
                    Assert.That(doc.RootElement.GetProperty("scene").GetProperty("truncated").GetBoolean(), Is.True);
                }
            }
        }

        [Test]
        public void AWalkReadWholeIsTheSameTreeInTheNewOrder()
        {
            // Only the order between root objects' subtrees changed: the children of every node are in hierarchy order, so a tree read whole
            // is the same tree (the snapshot lists the nodes in another order; the writer builds each node's children in the order they came).
            var random = new Random(11);
            for (var round = 0; round < 50; round++)
            {
                var world = RandomWorld(random, random.Next(1, 600));
                var snapshot = new ManagedViewSnapshot(16) { EmitNames = true };
                Walk(world, snapshot, new ManagedViewBudget(level: SceneGraphCapture.StructureWithNames), false);
                var json = ManagedViewSnapshotJson.Write(snapshot, new JsonCharBuffer(16), new ManagedViewWriteScratch(), null, out _, out _, new ManagedViewWriteOptions());
                using (var doc = JsonDocument.Parse(json))
                {
                    var scenes = doc.RootElement.GetProperty("subitems").EnumerateArray().ToList();
                    Assert.That(scenes.Count, Is.EqualTo(world.Scenes.Count));
                    for (var s = 0; s < scenes.Count; s++) AssertSameOrder(scenes[s], world.Scenes[s]);
                }
            }
        }

        static void AssertSameOrder(JsonElement node, List<Obj> children)
        {
            var active = children.Where(c => c.Active).ToList();
            if (active.Count == 0)
            {
                Assert.That(node.TryGetProperty("subitems", out _), Is.False);
                return;
            }

            var written = node.GetProperty("subitems").EnumerateArray().ToList();
            Assert.That(written.Select(w => w.GetProperty("id").GetString()), Is.EqualTo(active.Select(c => c.Id.ToString(System.Globalization.CultureInfo.InvariantCulture))));
            for (var i = 0; i < active.Count; i++) AssertSameOrder(written[i], active[i].Children);
        }
    }
}
