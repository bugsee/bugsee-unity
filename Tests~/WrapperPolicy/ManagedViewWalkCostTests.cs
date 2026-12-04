using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Bugsee.WrapperPolicy;
using NUnit.Framework;

namespace Bugsee.WrapperPolicy.Tests
{
    /// <summary>
    /// The pieces the managed view walk's per-node path was moved onto (the id set, the per-type cache, the box projection, the budget's
    /// second take): each must answer exactly what the code it replaced answered, since the reply must not change.
    /// </summary>
    public class ManagedViewWalkCostTests
    {
        // ---------------------------------------------------------------- the id set (was a HashSet<int>)

        [Test]
        public void TheIdSetAnswersWhatAHashSetAnswers_ForInstanceIdLikeValuesAndForRandomOnes()
        {
            var rnd = new Random(11);
            var ids = new List<int> { 0, 0, int.MinValue, int.MaxValue, -1, 1, int.MinValue, -1 };
            for (var i = 0; i < 4000; i++) ids.Add(-1000 - 2 * (i % 1800));      // runtime objects: negative, close together, with repeats
            for (var i = 0; i < 4000; i++) ids.Add(20000 + 4 * rnd.Next(1500));  // scene objects
            for (var i = 0; i < 4000; i++) ids.Add(rnd.Next(int.MinValue, int.MaxValue));

            foreach (var expected in new[] { 0, 100, 1502, 100000 })
            {
                var set = new ManagedViewIdSet(expected);
                var reference = new HashSet<int>();
                foreach (var id in ids)
                {
                    Assert.That(set.Contains(id), Is.EqualTo(reference.Contains(id)), "Contains " + id);
                    Assert.That(set.Add(id), Is.EqualTo(reference.Add(id)), "Add " + id);
                    Assert.That(set.Contains(id), Is.True);
                }

                Assert.That(set.Count, Is.EqualTo(reference.Count));
                foreach (var id in reference) Assert.That(set.Contains(id), Is.True);
                Assert.That(set.Contains(123456789), Is.EqualTo(reference.Contains(123456789)));
            }
        }

        [Test]
        public void TheIdSetStartsSmall_IsSizedForWhatIsExpected_AndStaysAtMostHalfFull()
        {
            Assert.That(new ManagedViewIdSet().Capacity, Is.EqualTo(ManagedViewIdSet.MinSlots));
            Assert.That(new ManagedViewIdSet(-5).Capacity, Is.EqualTo(ManagedViewIdSet.MinSlots));
            Assert.That(new ManagedViewIdSet(100).Capacity, Is.EqualTo(256));
            Assert.That(new ManagedViewIdSet(129).Capacity, Is.EqualTo(512));
            // the walk's biggest tree: 1502 ids in 16 KB, where a HashSet<int> of that capacity holds about 27 KB
            var big = new ManagedViewIdSet(ManagedViewSnapshotSizing.Capacity(1500, ManagedViewBudget.DefaultMaxNodes));
            Assert.That(big.Capacity, Is.EqualTo(4096));
            for (var i = 1; i <= 1502; i++) big.Add(-i * 2);
            Assert.That(big.Capacity, Is.EqualTo(4096), "a set sized for the tree does not grow while the tree is read");

            var grown = new ManagedViewIdSet();
            for (var i = 1; i <= 5000; i++)
            {
                grown.Add(i * 7);
                Assert.That(grown.Count * 2, Is.LessThanOrEqualTo(grown.Capacity));
            }

            Assert.That(grown.Count, Is.EqualTo(5000));
        }

        // ---------------------------------------------------------------- the per-type cache (was a Dictionary<Type, string> and four `is` tests)

        class Base { }
        class Derived : Base { }

        [Test]
        public void TheTypeCacheGivesEachTypeItsNameAndKind_AndClassifiesATypeOnce()
        {
            var calls = new List<Type>();
            var cache = new ManagedViewTypeCache(t =>
            {
                calls.Add(t);
                return typeof(Base).IsAssignableFrom(t) ? 4 : 0;
            });

            var types = new[] { typeof(string), typeof(Base), typeof(Derived), typeof(List<int>), typeof(int) };
            for (var round = 0; round < 3; round++)
                foreach (var t in types)
                {
                    var info = cache.Of(t);
                    Assert.That(info.Name, Is.EqualTo(t.Name));
                    Assert.That(info.Kind, Is.EqualTo(typeof(Base).IsAssignableFrom(t) ? 4 : 0));
                    Assert.That(cache.Of(t), Is.SameAs(info), "the same object every time: no string is allocated per component");
                }

            Assert.That(calls, Is.EquivalentTo(types));
            Assert.That(cache.Count, Is.EqualTo(types.Length));
            Assert.That(new ManagedViewTypeCache().Of(typeof(Derived)).Kind, Is.EqualTo(0));
        }

        [Test]
        public void TheTypeCacheIsRightForManyMoreTypesThanItsFastTableHolds_IsBounded_AndCanBeDropped()
        {
            // every type of the core library: far more than the 64 direct slots, so slots are shared and evicted all the time
            var types = typeof(object).Assembly.GetTypes();
            Assert.That(types.Length, Is.GreaterThan(ManagedViewTypeCache.MaxTypes * 2));
            var classified = 0;
            var cache = new ManagedViewTypeCache(t => { classified++; return t.IsValueType ? 1 : 2; });
            for (var round = 0; round < 2; round++)
                for (var i = 0; i < types.Length; i++)
                {
                    var info = cache.Of(types[i]);
                    Assert.That(info.Name, Is.EqualTo(types[i].Name));
                    Assert.That(info.Kind, Is.EqualTo(types[i].IsValueType ? 1 : 2));
                    Assert.That(cache.Count, Is.LessThanOrEqualTo(ManagedViewTypeCache.MaxTypes), "bounded: it starts over when full");
                    // a few hot types asked between the others stay right while the table churns
                    Assert.That(cache.Of(typeof(string)).Name, Is.EqualTo("String"));
                }

            Assert.That(classified, Is.GreaterThan(types.Length), "the bound was reached: types the cache had dropped were classified again");
            cache.Clear();
            Assert.That(cache.Count, Is.EqualTo(0));
            var before = classified;
            Assert.That(cache.Of(typeof(string)).Name, Is.EqualTo("String"));
            Assert.That(classified, Is.EqualTo(before + 1), "after a drop (Application.lowMemory) a type is read again");
        }

        // ---------------------------------------------------------------- the snapshot's append (no slot is cleared twice, the names are one array)

        [Test]
        public void ManyComponentNamesInASnapshotThatStartedSmallComeBackInOrder()
        {
            var s = new ManagedViewSnapshot(4); // the component array starts at 256 names and grows several times
            s.Add(ManagedViewSnapshot.NoParent, 0, null, "UnityPlayer", null);
            for (var i = 1; i <= 400; i++)
            {
                var n = s.Add(0, i, null, "C" + i + "a", "n" + i);
                for (var k = 0; k < i % 11; k++) s.AddComponent(n, "C" + i + (char)('a' + k)); // 0..10 names: none, some, more than the shown limit
            }

            var tree = s.ToTree();
            for (var i = 1; i <= 400; i++)
            {
                var shown = Math.Min(i % 11, ManagedViewSnapshot.MaxShownComponents);
                var expected = shown == 0 ? null : string.Join(",", Enumerable.Range(0, shown).Select(k => "C" + i + (char)('a' + k)));
                Assert.That(tree.Children[i - 1].Components, Is.EqualTo(expected), "node " + i);
            }
        }

        [Test]
        public void ANodeAddedWithoutBoundsHasNone_AlsoAfterTheArraysGrew()
        {
            // Add no longer clears the slots it takes: they must still read as "no bounds, not truncated, no components" in arrays that grew.
            var s = new ManagedViewSnapshot(4);
            s.Add(ManagedViewSnapshot.NoParent, 0, null, "UnityPlayer", null);
            for (var i = 1; i < 300; i++)
            {
                var n = s.Add(0, i, null, "GameObject", "n" + i);
                if (i % 2 == 0) { s.SetBounds(n, 1, 2, 3, 4); s.SetTruncated(n); s.AddComponent(n, "T"); }
            }

            var tree = s.ToTree();
            for (var i = 1; i < 300; i++)
            {
                var node = tree.Children[i - 1];
                Assert.That(node.HasBounds, Is.EqualTo(i % 2 == 0), "node " + i);
                Assert.That(node.Truncated, Is.EqualTo(i % 2 == 0));
                Assert.That(node.Components, Is.EqualTo(i % 2 == 0 ? "T" : null));
                Assert.That(node.IdText, Is.Null);
            }
        }

        // ---------------------------------------------------------------- the box projection (was eight TryProject calls over a corner array)

        static ManagedViewProjection Camera(Random rnd, bool ortho)
        {
            // a view matrix (rotation about y, then a translation) and a perspective or orthographic projection, row-major
            var a = rnd.NextDouble() * Math.PI * 2;
            float c = (float)Math.Cos(a), s = (float)Math.Sin(a);
            var view = new[] { c, 0, -s, (float)(rnd.NextDouble() * 4 - 2), 0, 1, 0, (float)(rnd.NextDouble() * 4 - 2), -s, 0, -c, (float)(rnd.NextDouble() * 4 - 2), 0, 0, 0, 1 };
            float n = 0.3f, f = 100f, t = 0.57f, r = 1.1f;
            var proj = ortho
                ? new[] { 1 / 6f, 0, 0, 0, 0, 1 / 4f, 0, 0, 0, 0, -2 / (f - n), -(f + n) / (f - n), 0, 0, 0, 1 }
                : new[] { 1 / r, 0, 0, 0, 0, 1 / t, 0, 0, 0, 0, -(f + n) / (f - n), -2 * f * n / (f - n), 0, 0, -1, 0 };
            return new ManagedViewProjection(view, proj, 0, 0, 1080, 2340);
        }

        [Test]
        public void TheBoxProjectionIsBitForBitTheEightCornersProjectedOneByOne()
        {
            var rnd = new Random(5);
            int boxes = 0, visible = 0;
            foreach (var ortho in new[] { false, true })
                for (var cam = 0; cam < 20; cam++)
                {
                    var p = Camera(rnd, ortho);
                    for (var i = 0; i < 500; i++)
                    {
                        float cx = (float)(rnd.NextDouble() * 60 - 30), cy = (float)(rnd.NextDouble() * 20 - 10), cz = (float)(rnd.NextDouble() * 60 - 30);
                        float ex = (float)(rnd.NextDouble() * 3), ey = (float)(rnd.NextDouble() * 3), ez = i % 7 == 0 ? 0f : (float)(rnd.NextDouble() * 3);

                        // the walk's old loop
                        var ok = true;
                        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
                        for (var sx = -1; sx <= 1 && ok; sx += 2)
                        for (var sy = -1; sy <= 1 && ok; sy += 2)
                        for (var sz = -1; sz <= 1 && ok; sz += 2)
                        {
                            if (!p.TryProject(cx + sx * ex, cy + sy * ey, cz + sz * ez, out var px, out var py) || float.IsNaN(px) || float.IsNaN(py)) { ok = false; break; }
                            if (px < minX) minX = px;
                            if (px > maxX) maxX = px;
                            if (py < minY) minY = py;
                            if (py > maxY) maxY = py;
                        }

                        var got = p.TryProjectBox(cx, cy, cz, ex, ey, ez, out var bMinX, out var bMinY, out var bMaxX, out var bMaxY);
                        Assert.That(got, Is.EqualTo(ok));
                        boxes++;
                        if (!ok) continue;
                        visible++;
                        Assert.That(BitConverter.SingleToInt32Bits(bMinX), Is.EqualTo(BitConverter.SingleToInt32Bits(minX)));
                        Assert.That(BitConverter.SingleToInt32Bits(bMinY), Is.EqualTo(BitConverter.SingleToInt32Bits(minY)));
                        Assert.That(BitConverter.SingleToInt32Bits(bMaxX), Is.EqualTo(BitConverter.SingleToInt32Bits(maxX)));
                        Assert.That(BitConverter.SingleToInt32Bits(bMaxY), Is.EqualTo(BitConverter.SingleToInt32Bits(maxY)));
                    }
                }

            Assert.That(visible, Is.GreaterThan(boxes / 10), "boxes in front of the camera were compared");
            Assert.That(boxes - visible, Is.GreaterThan(boxes / 10), "and boxes with a corner behind it were refused by both");
        }

        [Test]
        public void ABoxThatDoesNotProjectToNumbersHasNoGeometry()
        {
            var nan = new ManagedViewProjection(
                new float[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, -1, 0, 0, 0, 0, 1 },
                new float[] { float.NaN, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, -1, 0 }, 0, 0, 100, 100);
            Assert.That(nan.TryProjectBox(0, 0, 5, 1, 1, 1, out _, out _, out _, out _), Is.False);
            var zeroW = new ManagedViewProjection(
                new float[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, -1, 0, 0, 0, 0, 1 },
                new float[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0 }, 0, 0, 100, 100);
            Assert.That(zeroW.TryProjectBox(0, 0, 5, 1, 1, 1, out _, out _, out _, out _), Is.False);
        }

        // ---------------------------------------------------------------- the budget's take after a check

        [Test]
        public void TakingAfterACheckCountsNodesAndDepthAsTryTakeDoes_AndDoesNotReadTheClockAgain()
        {
            var clockReads = 0;
            var expired = false;
            var budget = new ManagedViewBudget(maxNodes: 3, maxDepth: 5, expired: () => { clockReads++; return expired; });
            Assert.That(budget.IsExhausted, Is.False);
            Assert.That(clockReads, Is.EqualTo(1));
            Assert.That(budget.TryTakeAfterCheck(1), Is.True);
            Assert.That(clockReads, Is.EqualTo(1), "the clock was read for this node by IsExhausted");
            Assert.That(budget.TryTakeAfterCheck(6), Is.False, "below the depth limit");
            Assert.That(budget.Truncated, Is.True);
            Assert.That(budget.IsExhausted, Is.False, "a deep branch does not stop its shallow siblings");
            Assert.That(budget.TryTakeAfterCheck(2), Is.True);
            Assert.That(budget.TryTakeAfterCheck(2), Is.True);
            Assert.That(budget.Taken, Is.EqualTo(3));
            Assert.That(budget.TryTakeAfterCheck(2), Is.False, "the node count");
            Assert.That(budget.IsExhausted, Is.True);

            // The deadline still ends the walk at the node it is reached on: the walk asks IsExhausted before every node.
            var timed = new ManagedViewBudget(expired: () => expired);
            Assert.That(timed.IsExhausted, Is.False);
            Assert.That(timed.TryTakeAfterCheck(1), Is.True);
            expired = true;
            Assert.That(timed.IsExhausted, Is.True);
            Assert.That(timed.Truncated, Is.True);
        }

        // ---------------------------------------------------------------- the walk itself (Unity code: its text is what can be checked here)

        static string Walker()
        {
            var dir = TestContext.CurrentContext.TestDirectory;
            while (dir != null && !File.Exists(Path.Combine(dir, "package.json"))) dir = Path.GetDirectoryName(dir);
            Assert.That(dir, Is.Not.Null, "the package root");
            return File.ReadAllText(Path.Combine(dir, "Runtime", "Internal", "ManagedViewHierarchy.cs"));
        }

        static string Method(string source, string signature)
        {
            var start = source.IndexOf(signature, StringComparison.Ordinal);
            Assert.That(start, Is.GreaterThanOrEqualTo(0), signature);
            var open = source.IndexOf('{', start);
            var depth = 0;
            for (var i = open; i < source.Length; i++)
            {
                if (source[i] == '{') depth++;
                else if (source[i] == '}' && --depth == 0) return source.Substring(start, i - start + 1);
            }

            throw new InvalidOperationException("unbalanced: " + signature);
        }

        static int Count(string text, string what)
        {
            var n = 0;
            for (var i = text.IndexOf(what, StringComparison.Ordinal); i >= 0; i = text.IndexOf(what, i + what.Length, StringComparison.Ordinal)) n++;
            return n;
        }

        // Object and scene names are an opt-in (the WithNames levels of SceneGraphCapture): at every other level the walk must not read one
        // at all, which is both the privacy rule (nothing that is not sent is collected) and the cost rule (Object.name allocates a string).
        [Test]
        public void TheWalkReadsANameOnlyWhenTheLevelSendsNames()
        {
            var source = Walker();
            Assert.That(source, Does.Contain("_withNames = SceneGraphCaptureOption.SendsNames(budget.Level);"));
            Assert.That(source, Does.Contain("_snapshot.EmitNames = _withNames;"));
            var visit = Method(source, "bool Visit(GameObject go, Transform transform, int depth, CanvasContext canvas, int parent)");
            Assert.That(visit, Does.Contain("var name = _withNames ? go.name : null;"));
            var scenes = Method(source, "bool StartNextScene()");
            Assert.That(scenes, Does.Contain("_withNames ? scene.name : null"));
            // Nowhere else in the file: every `.name` read of a Unity object is one of the two guarded ones.
            var code = System.Text.RegularExpressions.Regex.Replace(source, @"//[^\n]*", string.Empty);
            Assert.That(System.Text.RegularExpressions.Regex.Matches(code, @"\.name\b").Count, Is.EqualTo(2));
            Assert.That(Count(System.Text.RegularExpressions.Regex.Replace(visit, @"//[^\n]*", string.Empty), ".name"), Is.EqualTo(1));
            Assert.That(Count(scenes, ".name"), Is.EqualTo(1));
            // Nor by another door: a scene's path ends in its name, and an object's ToString (also the one a string concatenation calls) gives its name.
            Assert.That(System.Text.RegularExpressions.Regex.IsMatch(code, @"\.path\b"), Is.False, "Scene.path holds the scene's name");
            Assert.That(System.Text.RegularExpressions.Regex.IsMatch(code, @"\b(go|scene|transform|childTransform|root|component|renderer|own)\.ToString\("), Is.False, "ToString of a Unity object is its name");
            Assert.That(System.Text.RegularExpressions.Regex.IsMatch(code, @"""\s*\+\s*(go|scene|transform|childTransform|root|component|renderer|own)\s*[;,)+]"), Is.False, "a Unity object in a string concatenation is its name");
            Assert.That(System.Text.RegularExpressions.Regex.IsMatch(code, @"\b(go|scene|transform|childTransform|root|component|renderer|own)\s*\+\s*"""), Is.False, "a Unity object in a string concatenation is its name");
            Assert.That(code, Does.Not.Contain("$\""), "no interpolated string in the walker: one that holds a Unity object writes its name");
            Assert.That(code, Does.Not.Contain("string.Format("));
            Assert.That(code, Does.Not.Contain("string.Concat("));
        }

        [Test]
        public void TheTreeWalkReadsAChildCountOncePerSliceAndOncePerNode_NotOncePerChild()
        {
            var source = Walker();
            var stepFrame = Method(source, "bool StepFrame()");
            Assert.That(Count(stepFrame, ".childCount"), Is.EqualTo(1));
            Assert.That(stepFrame.IndexOf("if (f.Slice != _slice)", StringComparison.Ordinal), Is.GreaterThan(0));
            Assert.That(stepFrame.IndexOf(".childCount", StringComparison.Ordinal), Is.GreaterThan(stepFrame.IndexOf("if (f.Slice != _slice)", StringComparison.Ordinal)),
                "the count is read where the frame is first looked at in a slice");
            Assert.That(stepFrame.IndexOf("if (f.Next >= f.Count) return false;", StringComparison.Ordinal),
                Is.GreaterThan(stepFrame.IndexOf(".childCount", StringComparison.Ordinal)));
            var visit = Method(source, "bool Visit(GameObject go, Transform transform, int depth, CanvasContext canvas, int parent)");
            Assert.That(Count(visit, ".childCount"), Is.EqualTo(1));
            Assert.That(visit, Does.Contain("Slice = _slice"), "the frame a node pushes holds the count that was just read");
            Assert.That(Method(source, "public bool Step(Func<bool> sliceExpired)"), Does.Contain("_slice++;"), "every slice revalidates");
        }

        [Test]
        public void TheTreeWalkMakesNoNativeCallItDoesNotNeedPerNode()
        {
            var visit = Method(Walker(), "bool Visit(GameObject go, Transform transform, int depth, CanvasContext canvas, int parent)");
            Assert.That(visit, Does.Not.Contain(".layer"), "the layer is the scene read's to ask, of a renderer that is drawn");
            Assert.That(Count(visit, "go.name"), Is.EqualTo(1));
            Assert.That(Count(visit, ".activeInHierarchy"), Is.EqualTo(1));
            Assert.That(Count(visit, "renderer.enabled"), Is.EqualTo(1));
            Assert.That(Count(visit, "renderer.bounds"), Is.EqualTo(1));
            Assert.That(visit, Does.Contain("_budget.TryTakeAfterCheck(depth)"), "the clock was read by IsExhausted in StepFrame");
            Assert.That(visit, Does.Not.Contain("_budget.TryTake(depth)"));
            // every caller of Visit asks IsExhausted first
            var stepFrame = Method(Walker(), "bool StepFrame()");
            Assert.That(Count(stepFrame, "Visit("), Is.EqualTo(2));
            Assert.That(Count(stepFrame, "if (_budget.IsExhausted)"), Is.EqualTo(2));
            // and in that order, in the roots branch and in the child branch: guard, Visit, guard, Visit
            var guard1 = stepFrame.IndexOf("if (_budget.IsExhausted)", StringComparison.Ordinal);
            var visit1 = stepFrame.IndexOf("Visit(", StringComparison.Ordinal);
            var guard2 = stepFrame.IndexOf("if (_budget.IsExhausted)", visit1, StringComparison.Ordinal);
            var visit2 = stepFrame.IndexOf("Visit(", guard2 < 0 ? visit1 + 1 : guard2, StringComparison.Ordinal);
            Assert.That(guard1, Is.GreaterThan(0));
            Assert.That(visit1, Is.GreaterThan(guard1), "the roots branch asks the budget before it visits");
            Assert.That(guard2, Is.GreaterThan(visit1), "the child branch has its own guard");
            Assert.That(visit2, Is.GreaterThan(guard2), "and asks it before it visits");
            var components = Method(Walker(), "static string ReadComponents(GameObject go, ref Transform transform, out Canvas canvas, out Renderer renderer, out Type rendererType)");
            Assert.That(Count(components, "GetComponents("), Is.EqualTo(1));
            Assert.That(Count(components, ".GetType()"), Is.EqualTo(1));
            Assert.That(components.IndexOf(".GetType()", StringComparison.Ordinal), Is.GreaterThan(components.IndexOf("component is MeshRenderer", StringComparison.Ordinal)),
                "GetType is asked only of what the type tests did not settle");
            Assert.That(Count(components, "component is "), Is.EqualTo(3), "MeshFilter, CanvasRenderer, MeshRenderer: everything else is classified once per type");
            // every null test of a Unity object is a reference comparison (`first == null` is a string), but the one of a bare MonoBehaviour
            Assert.That(System.Text.RegularExpressions.Regex.Matches(components, @"\(object\)\w+ == null").Count,
                Is.EqualTo(Count(components, " == null") - Count(components, "first == null") - Count(components, "if (component == null) continue;")),
                "what GetComponents returned is compared by reference, not with Unity's ==");
            Assert.That(Count(components, "if (component == null) continue;"), Is.EqualTo(1));
            Assert.That(components, Does.Not.Contain(" != null"));
        }

        [Test]
        public void TheClockIsStillAskedWhereTheWalkReadSomething()
        {
            var source = Walker();
            var step = Method(source, "public bool Step(Func<bool> sliceExpired)");
            Assert.That(step, Does.Contain("var roots = _stack[_sp - 1].Roots != null;"));
            Assert.That(step, Does.Contain("if (!roots && !_cut && !_stepRead) continue;"),
                "only a transform with no child left, already looked at in this slice, skips the clock: the end of a scene's roots made native calls, so does the unwinding after a budget cut, and so does a first look or a step that threw");
            Assert.That(step.IndexOf("_stepRead = false;", StringComparison.Ordinal), Is.LessThan(step.IndexOf("more = StepFrame();", StringComparison.Ordinal)));
            Assert.That(Count(step, "_stepRead = true;"), Is.EqualTo(1), "a step that threw");
            var refreshed = Method(source, "bool StepFrame()");
            Assert.That(refreshed.IndexOf("_stepRead = true;", StringComparison.Ordinal), Is.GreaterThan(refreshed.IndexOf("if (f.Slice != _slice)", StringComparison.Ordinal)));
            Assert.That(refreshed.IndexOf("_stepRead = true;", StringComparison.Ordinal), Is.LessThan(refreshed.IndexOf("if (f.Next >= f.Count) return false;", StringComparison.Ordinal)), "the first look at a transform in a slice");
            Assert.That(source, Does.Contain("void Cut() => _cut = true;"), "a cut sets the flag at every level, with the 3D scene or without");
            var stepFrame = Method(source, "bool StepFrame()");
            Assert.That(Count(stepFrame, "Cut();"), Is.EqualTo(2), "both budget guards of a step mark the cut");
            Assert.That(Method(source, "bool StartNextScene()"), Does.Contain("Cut();"));
            var visitCut = Method(source, "bool Visit(GameObject go, Transform transform, int depth, CanvasContext canvas, int parent)");
            Assert.That(visitCut, Does.Contain("if (_budget.IsExhausted) Cut();"), "a node the ceiling refused cuts the walk");
            var components = Method(source, "static string ReadComponents(GameObject go, ref Transform transform, out Canvas canvas, out Renderer renderer, out Type rendererType)");
            Assert.That(components, Does.Contain("case KindBareScript:"));
            Assert.That(Method(source, "static int KindOfComponent(Type type)"), Does.Contain("if (type == typeof(MonoBehaviour)) return KindBareScript;"),
                "a missing script (a component that is exactly a MonoBehaviour) keeps its Unity null check");
        }

        // One walk reads the tree and the 3D scene: a node's scene object is added in the visit that added the node, under that node (the
        // snapshot takes the id from it), so every box of the scene has its row in the tree, and nothing else reads the scene a second time.
        [Test]
        public void TheSceneIsReadInTheVisitOfItsNode_UnderItsNode_AndNowhereElse()
        {
            var source = Walker();
            var code = System.Text.RegularExpressions.Regex.Replace(source, @"//[^\n]*", string.Empty);
            Assert.That(code, Does.Not.Contain(".AddObject("), "every scene object goes through ManagedViewSnapshot.AddSceneObject, which takes the id of a node");
            Assert.That(Count(code, "_snapshot.AddSceneObject(node, "), Is.EqualTo(2), "a renderer's and a canvas's, both under the node just added");
            Assert.That(Count(code, "AddSceneObject("), Is.EqualTo(2));
            foreach (var second in new[] { "FindObjectsOfType", "FindObjectsByType", "GetComponentsInChildren", "TryGetComponent", "GetComponent<" })
                Assert.That(code, Does.Not.Contain(second), "no second walk or lookup finds a scene object the tree did not visit: " + second);
            Assert.That(Count(code, "GetRootGameObjects()"), Is.EqualTo(1), "the scenes' roots are listed once, by the walk");

            var visit = Method(source, "bool Visit(GameObject go, Transform transform, int depth, CanvasContext canvas, int parent)");
            var added = visit.IndexOf("node = _snapshot.Add(parent, id, null, className, name);", StringComparison.Ordinal);
            var failed = visit.IndexOf("return true; // left out", added, StringComparison.Ordinal);
            var scene = visit.IndexOf("ReadSceneObject(go, node, own, renderer, rendererType);", StringComparison.Ordinal);
            Assert.That(added, Is.GreaterThan(0));
            Assert.That(failed, Is.GreaterThan(added).And.LessThan(scene), "a node whose read threw returns before its scene object is read");
            Assert.That(scene, Is.GreaterThan(added), "the scene object is read after its node is added");
            Assert.That(scene, Is.LessThan(visit.IndexOf("var kids = transform.childCount;", StringComparison.Ordinal)), "and before the walk goes on to the children");
            Assert.That(visit, Does.Contain("if (_sceneObjects && ((object)renderer != null || (object)own != null))"), "only at a scene level with a camera, only for a node that has one");

            var renderer = Method(source, "void ReadRenderer(ManagedViewSceneSnapshot scene, Renderer r, Type type, GameObject go, int node)");
            Assert.That(renderer, Does.Not.Contain(".GetType()"), "the renderer's type comes from ReadComponents");
            Assert.That(renderer.IndexOf("r.isVisible", StringComparison.Ordinal), Is.LessThan(renderer.IndexOf("go.layer", StringComparison.Ordinal)), "the layer is asked only of a renderer that is drawn");
            Assert.That(renderer, Does.Contain("_snapshot.AddSceneObject(node, kind, layer, 0, matrix, cx, cy, cz, sx, sy, sz);"));
            Assert.That(renderer, Does.Contain("if (scene.ObjectCount >= MaxSceneObjectsRead) { scene.Incomplete = true; return; }"), "the read limit still says the scene is incomplete");
            Assert.That(Method(source, "void ReadSceneObject(GameObject go, int node, Canvas canvas, Renderer renderer, Type rendererType)"), Does.Contain("_snapshot.SetTruncated(node);"),
                "a scene object whose read threw is missing from the scene: its node says so, and so the scene"); 
            var canvas = Method(source, "void ReadCanvas(ManagedViewSceneSnapshot scene, Canvas canvas, GameObject go, int node)");
            Assert.That(canvas, Does.Contain("_snapshot.AddSceneObject(node, SceneObjectKind.Ui, go.layer, drawnBy, Matrix16,"));
            Assert.That(canvas, Does.Contain("if (scene.ObjectCount >= MaxSceneObjectsRead) { scene.Incomplete = true; return; }"));

            // The cameras: before the walk's first node and again when it ends (the selection uses where they ended up).
            var step = Method(source, "public bool Step(Func<bool> sliceExpired)");
            Assert.That(step.IndexOf("BeginScene(_snapshot.Scene);", StringComparison.Ordinal), Is.GreaterThan(0).And.LessThan(step.IndexOf("while (true)", StringComparison.Ordinal)));
            Assert.That(step.IndexOf("EndScene(_snapshot.Scene);", StringComparison.Ordinal), Is.GreaterThan(step.IndexOf("if (!_treeDone) return false;", StringComparison.Ordinal)));
            Assert.That(Method(source, "void BeginScene(ManagedViewSceneSnapshot scene)"), Does.Contain("if (scene.CameraCount == 0) scene.Skipped = ManagedViewSceneSnapshot.SkippedNoCamera;"));
        }

        // Every root object of every scene gets its node first; then the walk goes down into their subtrees, the smallest first.
        [Test]
        public void TheWalkListsEveryRootObjectFirst_ThenGoesDownTheSmallestSubtreeFirst()
        {
            var source = Walker();
            var stepFrame = Method(source, "bool StepFrame()");
            var open = stepFrame.IndexOf("var open = _sp;", StringComparison.Ordinal);
            var visit = stepFrame.IndexOf("if (Visit(root, null, 3, default, node))", StringComparison.Ordinal);
            var defer = stepFrame.IndexOf("if (_sp > open) DeferRoot();", StringComparison.Ordinal);
            Assert.That(open, Is.GreaterThan(0));
            Assert.That(visit, Is.GreaterThan(open));
            Assert.That(defer, Is.GreaterThan(visit), "a root object's frame waits; the walk goes on with the next root object");
            Assert.That(Count(stepFrame, "DeferRoot()"), Is.EqualTo(1), "only a root object's children wait: below it the walk is depth-first");
            Assert.That(Method(source, "public bool Step(Func<bool> sliceExpired)"), Does.Contain("if (!StartNextScene() && !PushDeferredRoots())"),
                "the subtrees go on the stack when every scene's roots are listed (and after a cut, so their nodes are marked truncated)");
            var deferRoot = Method(source, "void DeferRoot()");
            Assert.That(Count(deferRoot, ".hierarchyCount"), Is.EqualTo(1), "one native call per root object for its size");
            Assert.That(deferRoot, Does.Contain("_rootOrder.Add(size)"));
            Assert.That(deferRoot, Does.Contain("_stack[_sp] = default;"));
            var push = Method(source, "bool PushDeferredRoots()");
            Assert.That(push, Does.Contain("if (_deferredNext == 0 && !_rootsSorted) { _rootOrder.Sort(); _rootsSorted = true; }"), "sorted once, before the first subtree");
            Assert.That(push.IndexOf("_rootOrder.Sort();", StringComparison.Ordinal), Is.LessThan(push.IndexOf("var k = _rootOrder.At(_deferredNext++);", StringComparison.Ordinal)),
                "then pushed one at a time, the smallest first: the stack stays as deep as the hierarchy");
            Assert.That(Count(push, "Push("), Is.EqualTo(1));
            Assert.That(push, Does.Contain("Push(_deferred[k]);"));
            // After a cut the waiting subtrees are marked, with no call into Unity.
            var cutAt = push.IndexOf("if (_cut)", StringComparison.Ordinal);
            var cutBranch = push.Substring(cutAt, push.IndexOf("var k = _rootOrder.At(_deferredNext++);", StringComparison.Ordinal) - cutAt);
            Assert.That(cutBranch, Does.Contain("_snapshot.SetTruncated(_deferred[cut].Node);"));
            Assert.That(cutBranch, Does.Not.Contain(".Transform"), "nothing of Unity is asked once the walk is cut");
            // A child that went away between slices shifts the indexes: the frame's node says one was skipped.
            Assert.That(stepFrame, Does.Contain("if (childCount < f.Count && f.Next > 0) _snapshot.SetTruncated(node);"), "only when children were read already: a frame not started reads all that are left");
            // A root object destroyed while it waited took its subtree with it: its frame is dropped without marking the tree cut; any other
            // destroyed frame, and a root's whose children the walk had started, marks its node.
            Assert.That(deferRoot, Does.Contain("frame.Root = true;"));
            Assert.That(stepFrame, Does.Contain("if (f.Transform == null) { if (!f.Root || f.Next > 0) _snapshot.SetTruncated(node); _stepRead = true; return false; }"));
            // A camera enabled after the walk began: looked for once a slice, and the scene is then incomplete, not "no_camera".
            Assert.That(Method(source, "public bool Step(Func<bool> sliceExpired)"), Does.Contain("else if (_snapshot.Scene != null && !_sceneObjects && !_sceneDone) LookForCamera(_snapshot.Scene);"));
            var look = Method(source, "void LookForCamera(ManagedViewSceneSnapshot scene)");
            Assert.That(look, Does.Contain("scene.Skipped = null;"));
            Assert.That(look, Does.Contain("scene.Incomplete = true;"));
            Assert.That(Method(source, "void EndScene(ManagedViewSceneSnapshot scene)"), Does.Contain("if (!_sceneObjects) { LookForCamera(scene); return; }"));
            // A read that throws leaves something out, and a node says so.
            Assert.That(Method(source, "public bool Step(Func<bool> sliceExpired)"), Does.Contain("_snapshot.SetTruncated(_stack[_sp - 1].Node);"));
            var visitThrows = Method(source, "bool Visit(GameObject go, Transform transform, int depth, CanvasContext canvas, int parent)");
            Assert.That(visitThrows, Does.Contain("return true; // left out"));
            Assert.That(visitThrows, Does.Contain("_snapshot.SetTruncated(node);"));
            // The stack, the waiting frames and the order are used again by the next walk (no allocation per root object per capture), within a bound.
            var finish = Method(source, "void Finish()");
            Assert.That(finish, Does.Contain("if (_stack.Length <= KeptFrames) _spareStack = _stack;"));
            Assert.That(finish, Does.Contain("if (_deferred.Length <= KeptFrames) _spareDeferred = _deferred;"));
            Assert.That(finish, Does.Contain("if (_rootOrder.Capacity <= KeptFrames) _spareOrder = _rootOrder;"));
            Assert.That(finish.IndexOf("Array.Clear(_stack", StringComparison.Ordinal), Is.LessThan(finish.IndexOf("_spareStack = _stack", StringComparison.Ordinal)), "emptied before it is kept");
            Assert.That(Method(source, "static void DropTypeCaches()"), Does.Contain("_spareStack = _spareDeferred = null;"), "and let go of on Application.lowMemory");
        }

        [Test]
        public void TheWalkDropsItsTypeCacheWhenMemoryIsLow_AndHoldsNoPerObjectCache()
        {
            var source = Walker();
            Assert.That(source, Does.Contain("Application.lowMemory += OnLowMemory;"));
            var onLowMemory = Method(source, "static void OnLowMemory()");
            Assert.That(onLowMemory, Does.Contain("if (MainThreadDispatcher.IsMainThread) DropTypeCaches();"));
            Assert.That(onLowMemory, Does.Contain("else MainThreadDispatcher.PostIfAlive(DropTypeCaches);"), "the caches are only touched on the main thread");
            var drop = Method(source, "static void DropTypeCaches()");
            Assert.That(drop, Does.Contain("Types.Clear();"));
            Assert.That(drop, Does.Contain("RendererKinds.Clear();"));
            Assert.That(Method(source, "void Finish()"), Does.Contain("Array.Clear(_deferred, 0, _deferred.Length);"), "the root objects' frames are not held after the walk");
            Assert.That(Method(source, "void Finish()"), Does.Contain("Array.Clear(_stack, 0, _stack.Length);"));
        }

        // The share of the frame a slice takes (ManagedViewSliceShare) comes from what the walk reports of its progress (ManagedViewWalkProgress,
        // unit-tested in ManagedViewSliceShareTests). The walker feeds it per root subtree and per object it skips with its subtree, never per
        // node read: the size of a root subtree is the hierarchyCount the walk already reads once per root object for its order, and an object
        // skipped as inactive or below the depth limit is credited with its own hierarchyCount (one call per skipped object: an object pool
        // of thousands of inactive objects would otherwise read as work still to do and raise the share for nothing).
        [Test]
        public void TheWalkReportsItsProgressPerSubtreeAndPerSkippedObject_NeverPerNodeRead()
        {
            var source = Walker();
            Assert.That(source, Does.Contain("sealed class ManagedViewWalker : IManagedViewSource, IManagedViewProgress"));
            var code = System.Text.RegularExpressions.Regex.Replace(source, @"//[^\n]*", string.Empty);
            var visit = Method(code, "bool Visit(GameObject go, Transform transform, int depth, CanvasContext canvas, int parent)");
            var stepFrame = Method(code, "bool StepFrame()");
            Assert.That(stepFrame, Does.Not.Contain("_progress"), "nothing of the progress per step");
            Assert.That(stepFrame, Does.Not.Contain("PassOver("));
            Assert.That(visit, Does.Not.Contain("_progress"), "a read node is counted by the snapshot's node count, not here");
            // The two skips, and only they, credit the skipped object's hierarchy (not a root object: its subtree was never counted).
            Assert.That(Count(visit, "PassOver("), Is.EqualTo(2));
            Assert.That(visit, Does.Contain("if (!go.activeInHierarchy) { if ((object)transform != null) PassOver(transform); return false; }"));
            Assert.That(visit, Does.Contain("if (_budget.IsExhausted) Cut();\n                else if ((object)transform != null) PassOver(transform);"),
                "below the depth limit (not a cut: a cut ends the walk)");
            var passOver = Method(code, "void PassOver(Transform transform)");
            Assert.That(passOver, Does.Contain("_progress.PassedOver(transform.hierarchyCount);"));
            Assert.That(passOver, Does.Contain("catch (Exception)"));
            Assert.That(Count(code, ".hierarchyCount"), Is.EqualTo(2), "a root object's size for the order, and a skipped object's");
            var deferRoot = Method(code, "void DeferRoot()");
            Assert.That(Count(deferRoot, ".hierarchyCount"), Is.EqualTo(1));
            Assert.That(deferRoot, Does.Contain("frame.Units = _progress.RootDeferred(size);"), "the same read gives the order and the units (int.MaxValue: unknown)");
            var push = Method(code, "bool PushDeferredRoots()");
            var cutAt = push.IndexOf("if (_cut)", StringComparison.Ordinal);
            var next = push.IndexOf("var k = _rootOrder.At(_deferredNext++);", StringComparison.Ordinal);
            Assert.That(push.Substring(cutAt, next - cutAt), Does.Not.Contain("_progress"), "after a cut nothing is counted");
            var started = push.IndexOf("_progress.SubtreeStarted(_deferred[k].Units, _snapshot.Count);", StringComparison.Ordinal);
            Assert.That(started, Is.GreaterThan(next).And.LessThan(push.IndexOf("Push(_deferred[k]);", StringComparison.Ordinal)));
            Assert.That(Method(code, "void Finish()"), Does.Contain("_progress.Finish(_snapshot.Count, _treeDone && !_cut);"), "a cut walk is not credited with what it did not read");
            var left = Method(code, "public long UnitsLeft");
            Assert.That(left, Does.Contain("_progress.Left(_snapshot.Count, listing, _budget.MaxNodes, _finished || _treeDone || _cut, _sp == 0)"));
            Assert.That(code, Does.Contain("public long UnitsDone => _progress.Done(_snapshot.Count);"));
        }

        // The engine: the share is worked out once per slice, never for the pause's unsliced read, and the base slice is exactly the old one.
        [Test]
        public void TheEngineRaisesTheShareOnlyForFrameSlices()
        {
            var dir = TestContext.CurrentContext.TestDirectory;
            while (dir != null && !File.Exists(Path.Combine(dir, "package.json"))) dir = Path.GetDirectoryName(dir);
            var engine = File.ReadAllText(Path.Combine(dir, "Runtime", "WrapperPolicy", "ManagedViewCapture.cs"));
            var flush = Method(engine, "public void Flush()");
            Assert.That(flush, Does.Not.Contain("Share"), "a pause is not a slice of a frame: it keeps FlushTreeMs");
            Assert.That(flush, Does.Contain("job.Source.Step(NeverExpired)"));
            var unity = Walker();
            var pump = Method(engine, "void Pump(bool inlineSmall)");
            Assert.That(Count(pump, "_sliceMs()"), Is.EqualTo(1));
            Assert.That(pump, Does.Contain("if (progress != null && !inlineSmall && baseSlice > ManagedViewSliceShare.MinBaseSliceMs)"), "a source without progress, the inline slice inside an iOS request and a frame too short to measure get the base share");
            Assert.That(unity, Does.Contain("const double MinSliceMs = ManagedViewSliceShare.MinBaseSliceMs;"));
            Assert.That(pump, Does.Contain("job.SliceLimit = started + ManagedViewSliceShare.SliceMs(baseSlice, share);"));
            Assert.That(pump, Does.Contain("job.Share.Note(Math.Min(took, granted * 1.5), progress.UnitsDone - unitsBefore);"), "a hitch counts only up to half a slice past the limit");
            Assert.That(Method(unity, "static double SliceMs()"), Does.Contain("* ManagedViewRequests.FrameShare"), "the Unity side gives the base slice, 5% of the measured frame");
        }
    }
}
