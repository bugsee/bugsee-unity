using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;

namespace Bugsee.WrapperPolicy.Tests
{
    /// <summary>
    /// The data flow of the 3D scene read: the tree walk records the renderers it meets and where the budget stopped it, and the scene read
    /// reads those and walks only the rest. The walkers here are a small model of ManagedViewWalker (an explicit stack of frames, a node budget,
    /// inactive subtrees skipped, the first renderer of each object); the property checked is that the fed order is the order the scene read used
    /// to produce by walking every transform itself, for every possible place the budget can stop the tree.
    /// </summary>
    public class ManagedViewSceneFeedTests
    {
        sealed class Node
        {
            public string Name;
            public bool Active = true;
            public int Renderer = -1; // -1: none
            public bool Destroyed;
            public readonly List<Node> Children = new List<Node>();
            public Node Add(string name, bool active = true, int renderer = -1)
            {
                var n = new Node { Name = name, Active = active, Renderer = renderer };
                Children.Add(n);
                return n;
            }
        }

        sealed class Scene
        {
            public readonly List<Node> Roots = new List<Node>();
        }

        // ---- the scene read as it was: every transform of every scene, pre-order, inactive subtrees skipped ----
        static List<int> FullWalk(IList<Scene> scenes, int fromScene = 0)
        {
            var result = new List<int>();
            var units = new List<Node>();
            var next = new List<int>();
            for (var i = scenes.Count - 1; i >= fromScene; i--)
                for (var k = scenes[i].Roots.Count - 1; k >= 0; k--) { units.Add(scenes[i].Roots[k]); next.Add(-1); }
            Drain(units, next, result);
            return result;
        }

        static void Drain(List<Node> units, List<int> next, List<int> result)
        {
            while (units.Count > 0)
            {
                var top = units.Count - 1;
                var t = units[top];
                if (next[top] < 0)
                {
                    if (t == null || t.Destroyed || !t.Active) { units.RemoveAt(top); next.RemoveAt(top); continue; }
                    next[top] = 0;
                    if (t.Renderer >= 0) result.Add(t.Renderer);
                    continue;
                }

                if (t == null || t.Destroyed || next[top] >= t.Children.Count) { units.RemoveAt(top); next.RemoveAt(top); continue; }
                units.Add(t.Children[next[top]++]);
                next.Add(-1);
            }
        }

        struct Frame
        {
            public Node Transform;
            public List<Node> Roots;
            public int Next;
            public int Count;
            public int Slice; // the slice Count was read in
        }

        // How often the model asked a node for its child count in the last TreeWalk (the real walk's Transform.childCount calls).
        static int _childCountReads;

        // ---- the tree walk with the feed: `budget` nodes may be taken (the scene nodes and the root cost one each, like the real walk's) ----
        // `sliceNodes`: a slice ends after that many nodes (the real walk's clock); `betweenSlices` runs where the game's frames run, with the
        // number of the slice that follows. Like the real walk, a frame asks its transform for the child count once per slice it is looked at in,
        // not once per child: inside a slice nothing but the walk runs.
        static ManagedViewSceneFeed<int, Node, Node> TreeWalk(
            IList<Scene> scenes, int budget, int maxDepth = 24, Action<Node> beforeVisit = null, int sliceNodes = int.MaxValue, Action<int> betweenSlices = null)
        {
            var feed = new ManagedViewSceneFeed<int, Node, Node>();
            var taken = 0;
            var slice = 1;
            var nodesInSlice = 0;
            _childCountReads = 0;
            void NodeDone()
            {
                if (++nodesInSlice < sliceNodes) return;
                nodesInSlice = 0;
                slice++;
                betweenSlices?.Invoke(slice);
            }
            var seen = new HashSet<Node>();
            var stack = new List<Frame>();
            var sceneIndex = 0;
            bool Exhausted() => taken >= budget;

            void Cut(Node refused)
            {
                if (!feed.BeginCut(sceneIndex)) return;
                if (refused != null) feed.AddRemaining(refused, -1);
                for (var i = stack.Count - 1; i >= 0; i--)
                {
                    var f = stack[i];
                    if (f.Roots != null)
                    {
                        for (var k = f.Next; k < f.Roots.Count; k++)
                            if (f.Roots[k] != null && !f.Roots[k].Destroyed) feed.AddRemaining(f.Roots[k], -1);
                    }
                    else if (f.Transform != null && !f.Transform.Destroyed)
                    {
                        feed.AddRemaining(f.Transform, f.Next);
                    }
                }
            }

            void Visit(Node go, int depth, int parentDepthBase)
            {
                if (go == null || go.Destroyed || !go.Active) return;
                if (!seen.Add(go)) { feed.MarkBroken(); return; }
                if (depth > maxDepth || Exhausted())
                {
                    if (Exhausted()) Cut(go); else feed.MarkBroken();
                    return;
                }

                taken++;
                feed.Visited(go.Renderer >= 0, go.Renderer, go, 0);
                _childCountReads++;
                if (go.Children.Count > 0) stack.Add(new Frame { Transform = go, Next = 0, Count = go.Children.Count, Slice = slice });
                _ = parentDepthBase;
            }

            while (true)
            {
                if (stack.Count == 0)
                {
                    if (sceneIndex >= scenes.Count) break;
                    if (Exhausted()) { Cut(null); break; }
                    taken++;
                    stack.Add(new Frame { Roots = scenes[sceneIndex++].Roots, Next = 0 });
                    continue;
                }

                var f = stack[stack.Count - 1];
                var depthOfFrame = stack.Count + 1;
                if (f.Roots != null)
                {
                    if (f.Next >= f.Roots.Count) { stack.RemoveAt(stack.Count - 1); continue; }
                    if (Exhausted()) { Cut(null); stack.RemoveAt(stack.Count - 1); continue; }
                    var root = f.Roots[f.Next++];
                    stack[stack.Count - 1] = f;
                    beforeVisit?.Invoke(root);
                    Visit(root, 3, 0);
                    NodeDone();
                    continue;
                }

                if (f.Slice != slice)
                {
                    // the first look at this transform in this slice
                    if (f.Transform == null || f.Transform.Destroyed) { feed.MarkBroken(); stack.RemoveAt(stack.Count - 1); continue; }
                    _childCountReads++;
                    var count = f.Transform.Children.Count;
                    if (count < f.Count) feed.MarkBroken();
                    f.Count = count;
                    f.Slice = slice;
                    stack[stack.Count - 1] = f;
                }

                if (f.Next >= f.Count) { stack.RemoveAt(stack.Count - 1); continue; }
                if (Exhausted()) { Cut(null); stack.RemoveAt(stack.Count - 1); continue; }
                var child = f.Transform.Children[f.Next++]; // (out of range would throw: the count must hold for the slice)
                stack[stack.Count - 1] = f;
                beforeVisit?.Invoke(child);
                Visit(child, depthOfFrame + 1, 0);
                NodeDone();
            }

            return feed;
        }

        // ---- the scene read with the feed ----
        static List<int> FedWalk(IList<Scene> scenes, ManagedViewSceneFeed<int, Node, Node> feed)
        {
            var result = new List<int>();
            if (feed.Broken) return FullWalk(scenes);
            foreach (var e in feed.Renderers) result.Add(e.Renderer);
            if (feed.Cut)
            {
                var units = new List<Node>();
                var next = new List<int>();
                for (var i = scenes.Count - 1; i >= feed.ResumeSceneIndex; i--)
                    for (var k = scenes[i].Roots.Count - 1; k >= 0; k--) { units.Add(scenes[i].Roots[k]); next.Add(-1); }
                feed.FillResumeStack(units, next);
                Drain(units, next, result);
            }

            return result;
        }

        static Scene Sample()
        {
            // root A (renderer 0) { B (1) { D (2), E { F (3) } }, C inactive (4) { G (5) } }, root H { I (6), J (7) }, root K (8)
            var s = new Scene();
            var a = new Node { Name = "A", Renderer = 0 }; s.Roots.Add(a);
            var b = a.Add("B", renderer: 1); b.Add("D", renderer: 2); b.Add("E").Add("F", renderer: 3);
            a.Add("C", active: false, renderer: 4).Add("G", renderer: 5);
            var h = new Node { Name = "H" }; s.Roots.Add(h); h.Add("I", renderer: 6); h.Add("J", renderer: 7);
            s.Roots.Add(new Node { Name = "K", Renderer = 8 });
            return s;
        }

        static int CountNodes(IList<Scene> scenes)
        {
            var n = 0;
            void Go(Node x) { n++; foreach (var c in x.Children) Go(c); }
            foreach (var s in scenes) foreach (var r in s.Roots) Go(r);
            return n;
        }

        [Test]
        public void An_uncut_tree_hands_over_every_renderer_in_the_order_the_scene_read_walks()
        {
            var scenes = new List<Scene> { Sample() };
            var feed = TreeWalk(scenes, 1000);
            Assert.That(feed.Broken, Is.False);
            Assert.That(feed.Cut, Is.False);
            Assert.That(feed.Renderers.Select(e => e.Renderer), Is.EqualTo(new[] { 0, 1, 2, 3, 6, 7, 8 }));
            Assert.That(FedWalk(scenes, feed), Is.EqualTo(FullWalk(scenes)));
        }

        [Test]
        public void Units_count_only_the_objects_the_tree_visited()
        {
            var scenes = new List<Scene> { Sample() };
            Assert.That(TreeWalk(scenes, 1000).Units, Is.EqualTo(9)); // C and G are inactive
        }

        [Test]
        public void Wherever_the_budget_cuts_the_tree_the_fed_walk_equals_the_full_walk()
        {
            var scenes = new List<Scene> { Sample() };
            var total = CountNodes(scenes) + scenes.Count + 1;
            for (var budget = 0; budget <= total + 2; budget++)
            {
                var feed = TreeWalk(scenes, budget);
                Assert.That(feed.Broken, Is.False, "budget " + budget);
                Assert.That(FedWalk(scenes, feed), Is.EqualTo(FullWalk(scenes)), "budget " + budget);
            }
        }

        [Test]
        public void Several_scenes_and_a_cut_between_scenes_resume_at_the_first_scene_not_started()
        {
            var scenes = new List<Scene>();
            var id = 0;
            for (var s = 0; s < 4; s++)
            {
                var scene = new Scene();
                for (var r = 0; r < 3; r++)
                {
                    var root = new Node { Name = "r", Renderer = id++ };
                    scene.Roots.Add(root);
                    for (var c = 0; c < 3; c++) root.Add("c", renderer: id++).Add("g", active: c != 1, renderer: id++);
                }

                scenes.Add(scene);
            }

            var all = CountNodes(scenes) + scenes.Count + 1;
            for (var budget = 0; budget <= all + 1; budget++)
            {
                var feed = TreeWalk(scenes, budget);
                Assert.That(FedWalk(scenes, feed), Is.EqualTo(FullWalk(scenes)), "budget " + budget);
            }

            // a cut that stops before the second scene starts leaves the scenes from index 1 to the scene read
            var cutEarly = TreeWalk(scenes, 19); // the first scene's whole cost: its scene node and 6 active nodes in each of 3 roots
            Assert.That(cutEarly.Cut, Is.True);
            Assert.That(cutEarly.ResumeSceneIndex, Is.EqualTo(1));
            Assert.That(cutEarly.RemainingCount, Is.EqualTo(0));
        }

        [Test]
        public void A_cut_lists_the_open_frames_from_the_innermost_out_and_the_scene_roots_last()
        {
            var scenes = new List<Scene> { Sample() };
            // budget 3: the scene node, A and B are taken; B's first child is not
            var feed = TreeWalk(scenes, 3);
            Assert.That(feed.Cut, Is.True);
            var nodes = new List<Node>();
            var next = new List<int>();
            feed.FillResumeStack(nodes, next);
            // the stack's top is the next to read: B's children from 0, then A's from 1, then the scene's roots H and K (K is the bottom)
            Assert.That(nodes.Select(n => n.Name), Is.EqualTo(new[] { "K", "H", "A", "B" }));
            Assert.That(next, Is.EqualTo(new[] { -1, -1, 1, 0 }));
        }

        [Test]
        public void A_node_the_budget_refused_is_read_before_the_open_frames()
        {
            var feed = new ManagedViewSceneFeed<int, string, string>();
            Assert.That(feed.BeginCut(1), Is.True);
            feed.AddRemaining("refused", -1);
            feed.AddRemaining("parent", 3);
            feed.AddRemaining("root", -1);
            var nodes = new List<string>();
            var next = new List<int>();
            feed.FillResumeStack(nodes, next);
            Assert.That(nodes, Is.EqualTo(new[] { "root", "parent", "refused" }));
            Assert.That(next, Is.EqualTo(new[] { -1, 3, -1 }));
        }

        [Test]
        public void A_second_cut_is_ignored()
        {
            var feed = new ManagedViewSceneFeed<int, string, string>();
            Assert.That(feed.BeginCut(2), Is.True);
            feed.AddRemaining("a", -1);
            Assert.That(feed.BeginCut(0), Is.False);
            Assert.That(feed.ResumeSceneIndex, Is.EqualTo(2));
            Assert.That(feed.RemainingCount, Is.EqualTo(1));
        }

        [Test]
        public void A_broken_tree_cannot_be_cut_and_the_scene_read_walks_everything()
        {
            var feed = new ManagedViewSceneFeed<int, string, string>();
            feed.MarkBroken();
            Assert.That(feed.BeginCut(0), Is.False);
            Assert.That(feed.Cut, Is.False);
            Assert.That(feed.Broken, Is.True);
        }

        [Test]
        public void Levels_below_the_depth_limit_break_the_feed_and_the_walk_is_the_full_one()
        {
            var s = new Scene();
            var n = new Node { Name = "r", Renderer = 0 };
            s.Roots.Add(n);
            var cur = n;
            for (var i = 1; i <= 30; i++) cur = cur.Add("d" + i, renderer: i);
            var scenes = new List<Scene> { s };
            var feed = TreeWalk(scenes, 1000);
            Assert.That(feed.Broken, Is.True);
            Assert.That(feed.Renderers.Count, Is.LessThan(31)); // the tree stopped at its depth limit: the feed is a part, so it is not used
            Assert.That(FullWalk(scenes), Has.Count.EqualTo(31)); // the scene read sees the objects below the tree's depth limit
        }

        [Test]
        public void A_parent_destroyed_between_slices_breaks_the_feed()
        {
            // (the world changes between two slices, never inside one: every node is its own slice here, and B goes after D was read)
            var scenes = new List<Scene> { Sample() };
            var doomed = scenes[0].Roots[0].Children[0];
            Assert.That(doomed.Name, Is.EqualTo("B"));
            string last = null;
            var feed = TreeWalk(scenes, 1000, 24, node => last = node.Name, sliceNodes: 1, betweenSlices: _ =>
            {
                if (last == "D") doomed.Destroyed = true; // B is destroyed after the walk entered it, before its next child
            });
            Assert.That(feed.Broken, Is.True);
        }

        [Test]
        public void An_object_met_twice_because_it_moved_between_slices_breaks_the_feed()
        {
            // X was visited under A, then reparented under the later sibling B: the walk meets it again and skips it (the _seen set)
            var s = new Scene();
            var a = new Node { Name = "A" }; s.Roots.Add(a);
            var b = new Node { Name = "B" }; s.Roots.Add(b);
            var x = a.Add("X", renderer: 1);
            var scenes = new List<Scene> { s };
            var feed = TreeWalk(scenes, 1000, 24, node =>
            {
                if (node.Name == "B") b.Children.Add(x); // moved under B before B's children are read
            });
            Assert.That(feed.Broken, Is.True);
        }

        [Test]
        public void A_sibling_removed_before_the_walk_position_breaks_the_feed()
        {
            // E0..E9 under a container; E2 is destroyed (removed from its parent) after E4 was read: the indexes shift and E5 would be skipped
            var s = new Scene();
            var box = new Node { Name = "box" }; s.Roots.Add(box);
            for (var i = 0; i < 10; i++) box.Add("E" + i, renderer: i);
            var scenes = new List<Scene> { s };
            string last = null;
            var removed = false;
            var feed = TreeWalk(scenes, 1000, 24, node => last = node.Name, sliceNodes: 1, betweenSlices: _ =>
            {
                if (last == "E4" && !removed) { box.Children.RemoveAt(2); removed = true; }
            });
            Assert.That(removed, Is.True);
            Assert.That(feed.Broken, Is.True);
            // and the walk the scene read falls back to sees every object that is left
            Assert.That(FullWalk(scenes), Has.Count.EqualTo(9));
        }

        // ---- slices: the child count is read once per slice, and a tree that changes between two slices is handled as before ----
        // These exercise the model above (TreeWalk), which is written like ManagedViewWalker's StepFrame/Visit: they show that the rule the
        // walker follows (one count per transform per slice, the world changes only between slices) keeps the feed exact. That the walker
        // itself follows the rule is pinned by the source checks in ManagedViewWalkCostTests (Unity code does not run in this project).

        static Scene Wide(int groups, int perGroup)
        {
            var s = new Scene();
            var id = 0;
            for (var g = 0; g < groups; g++)
            {
                var root = new Node { Name = "G" + g, Renderer = id++ };
                s.Roots.Add(root);
                for (var c = 0; c < perGroup; c++)
                {
                    var child = root.Add("c" + c, renderer: id++);
                    if (c % 3 == 0) child.Add("leaf", renderer: id++).Add("deep", renderer: id++);
                }
            }

            return s;
        }

        [Test]
        public void On_a_still_world_every_slice_length_feeds_what_one_slice_feeds_for_every_budget()
        {
            var scenes = new[] { Sample(), Wide(3, 7) };
            var total = CountNodes(scenes) + scenes.Length + 1;
            for (var budget = 0; budget <= total; budget++)
            {
                var whole = TreeWalk(scenes, budget);
                var expected = FedWalk(scenes, whole);
                for (var sliceNodes = 1; sliceNodes <= 9; sliceNodes++)
                {
                    var sliced = TreeWalk(scenes, budget, sliceNodes: sliceNodes);
                    Assert.That(sliced.Broken, Is.EqualTo(whole.Broken), "budget " + budget + " slice " + sliceNodes);
                    Assert.That(sliced.Cut, Is.EqualTo(whole.Cut));
                    Assert.That(sliced.Renderers.Select(e => e.Renderer), Is.EqualTo(whole.Renderers.Select(e => e.Renderer)));
                    Assert.That(FedWalk(scenes, sliced), Is.EqualTo(expected));
                }
            }
        }

        [Test]
        public void The_child_count_is_asked_once_per_node_and_once_more_for_each_later_slice_a_transform_is_looked_at_in()
        {
            var scenes = new[] { Wide(2, 30) };
            var nodes = CountNodes(scenes);
            TreeWalk(scenes, int.MaxValue);
            Assert.That(_childCountReads, Is.EqualTo(nodes), "one slice: the count each node reads of itself, and no second read per child");
            TreeWalk(scenes, int.MaxValue, sliceNodes: 10);
            // about a tenth of the nodes start a slice, and each start re-reads the open transforms (at most the depth of the tree, 4 here)
            Assert.That(_childCountReads, Is.GreaterThan(nodes));
            Assert.That(_childCountReads, Is.LessThanOrEqualTo(nodes + (nodes / 10 + 1) * 4));
        }

        [Test]
        public void A_child_that_goes_away_between_two_slices_breaks_the_feed_and_no_child_is_read_past_the_end()
        {
            for (var sliceNodes = 1; sliceNodes <= 8; sliceNodes++)
                for (var at = 2; at <= 8; at++)
                {
                    var scenes = new[] { Wide(2, 9) };
                    var first = scenes[0].Roots[0];
                    var removed = false;
                    ManagedViewSceneFeed<int, Node, Node> feed = null;
                    Assert.DoesNotThrow(() => feed = TreeWalk(scenes, int.MaxValue, sliceNodes: sliceNodes, betweenSlices: slice =>
                    {
                        if (slice != at || removed || first.Children.Count == 0) return;
                        first.Children.RemoveAt(0); // an earlier sibling is destroyed: the indexes the walk holds have shifted
                        removed = true;
                    }), "slice " + sliceNodes + " at " + at);
                    if (!removed) continue;
                    // The walk had not reached the group (the feed is exact: the scene read finds what the tree fed), was inside it (broken:
                    // the scene is walked in full) or was past it (the tree fed the child that is gone now; the real scene read drops a
                    // destroyed renderer when it reads the entry).
                    var left = FullWalk(scenes);
                    var fed = FedWalk(scenes, feed);
                    Assert.That(left.Except(fed), Is.Empty, "nothing that is still there is missing from what the scene read gets (slice " + sliceNodes + " at " + at + ")");
                    Assert.That(fed.Except(left).Count(), Is.LessThanOrEqualTo(3), "at most the removed child's own renderers are extra");
                    if (feed.Broken) Assert.That(fed, Is.EqualTo(left), "a broken feed is not used: the scene is walked in full");
                }

            // the case itself, pinned: the walk is in the middle of the first group when its first child goes away
            var pinned = new[] { Wide(1, 9) };
            var broken = TreeWalk(pinned, int.MaxValue, sliceNodes: 4, betweenSlices: slice => { if (slice == 2) pinned[0].Roots[0].Children.RemoveAt(0); });
            Assert.That(broken.Broken, Is.True, "the count dropped under an open transform: the feed no longer is the scene read's order");
        }

        [Test]
        public void A_child_added_between_two_slices_is_walked_from_the_next_slice_on_and_the_feed_stays_exact()
        {
            var scenes = new[] { Wide(1, 6) };
            var root = scenes[0].Roots[0];
            var feed = TreeWalk(scenes, int.MaxValue, sliceNodes: 3, betweenSlices: slice => { if (slice == 2) root.Add("late", renderer: 900); });
            Assert.That(feed.Broken, Is.False, "children are appended: the indexes the walk holds are still right");
            Assert.That(feed.Renderers.Select(e => e.Renderer), Does.Contain(900));
            Assert.That(feed.Renderers.Select(e => e.Renderer), Is.EqualTo(FullWalk(scenes)));
        }

        [Test]
        public void Objects_without_renderers_and_inactive_objects_add_no_entry()
        {
            var feed = new ManagedViewSceneFeed<string, string, string>();
            feed.Visited(false, null, "plain", 1);
            feed.Visited(true, "r", "owner", 2);
            Assert.That(feed.Units, Is.EqualTo(2));
            Assert.That(feed.Renderers, Has.Count.EqualTo(1));
            Assert.That(feed.Renderers[0].Id, Is.EqualTo(2));
            Assert.That(feed.Renderers[0].Renderer, Is.EqualTo("r"));
            Assert.That(feed.Renderers[0].Owner, Is.EqualTo("owner"), "the scene read asks the object for its layer");
            feed.AddRemaining("node", 2);
            feed.Release();
            Assert.That(feed.Renderers, Is.Empty, "the walk is over: nothing it listed is held");
            Assert.That(feed.RemainingCount, Is.EqualTo(0));
            Assert.That(feed.Units, Is.EqualTo(2), "the counts stay");
        }

        [Test]
        public void The_renderer_list_starts_at_the_size_asked_for_and_still_grows()
        {
            var feed = new ManagedViewSceneFeed<int, int, int>(ManagedViewSnapshotSizing.FeedCapacity(1500, 1500));
            Assert.That(feed.Renderers.Capacity, Is.EqualTo(1500));
            Assert.That(new ManagedViewSceneFeed<int, int, int>().Renderers.Capacity, Is.EqualTo(256), "what it always started with");
            var small = new ManagedViewSceneFeed<int, int, int>(4);
            for (var i = 0; i < 100; i++) small.Visited(true, i, i, i);
            Assert.That(small.Renderers, Has.Count.EqualTo(100));
            Assert.That(small.Renderers[99].Owner, Is.EqualTo(99));
        }

        [Test]
        public void A_tree_of_many_thousands_of_objects_cut_at_the_node_limit_hands_over_the_rest_in_order()
        {
            // More objects than the ceiling, whatever it is: each root holds 421 of them.
            var scene = new Scene();
            var id = 0;
            for (var r = 0; r < ManagedViewBudget.DefaultMaxNodes / 421 + 3; r++)
            {
                var root = new Node { Name = "r" + r, Renderer = id++ };
                scene.Roots.Add(root);
                for (var c = 0; c < 20; c++)
                {
                    var child = root.Add("c", renderer: id++);
                    for (var g = 0; g < 20; g++) child.Add("g", renderer: g % 3 == 0 ? -1 : id++);
                }
            }

            var scenes = new List<Scene> { scene };
            Assert.That(CountNodes(scenes), Is.GreaterThan(ManagedViewBudget.DefaultMaxNodes + 400));
            var feed = TreeWalk(scenes, ManagedViewBudget.DefaultMaxNodes);
            Assert.That(feed.Cut, Is.True);
            Assert.That(feed.Units, Is.LessThanOrEqualTo(ManagedViewBudget.DefaultMaxNodes).And.GreaterThan(ManagedViewBudget.DefaultMaxNodes - 3), "the tree read up to the ceiling (the root and the scene node are two of its nodes)");
            Assert.That(FedWalk(scenes, feed), Is.EqualTo(FullWalk(scenes)));
        }
    }
}
