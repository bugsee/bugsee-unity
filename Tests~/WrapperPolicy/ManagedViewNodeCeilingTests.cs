using System;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Bugsee.WrapperPolicy;
using NUnit.Framework;

namespace Bugsee.WrapperPolicy.Tests
{
    /// <summary>
    /// The tree's node count is a safety ceiling, not the limit a capture normally meets: time is. These tests hold the ceiling's value and
    /// what depends on it (the snapshot's size, the writer, the truncation flags), and that the writer's hand-written literals are the bytes
    /// the formatted ones were.
    /// </summary>
    public class ManagedViewNodeCeilingTests
    {
        const int Ceiling = ManagedViewBudget.DefaultMaxNodes;

        [Test]
        public void TheCeilingIsTheMeasuredOne()
        {
            // Chosen by measurement (see DESIGN.md, "node ceiling"): changing it changes what a capture may allocate and a report may store.
            Assert.That(ManagedViewBudget.DefaultMaxNodes, Is.EqualTo(8000));
            Assert.That(ManagedViewBudget.DefaultMaxDepth, Is.EqualTo(24));
        }

        [Test]
        public void TimeStopsTheTreeLongBeforeTheCeiling()
        {
            var taken = 0;
            var budget = new ManagedViewBudget(expired: () => taken >= 700); // what a slow phone reads in its window
            Assert.That(budget.MaxNodes, Is.EqualTo(Ceiling));
            while (!budget.IsExhausted && budget.TryTakeAfterCheck(2)) taken++;
            Assert.That(budget.Taken, Is.EqualTo(700));
            Assert.That(budget.Truncated, Is.True, "a tree cut by time says so");
        }

        [Test]
        public void ATreeOfThePreviousCapIsNoLongerCut()
        {
            var budget = new ManagedViewBudget(expired: () => false);
            for (var i = 0; i < 1729; i++) Assert.That(!budget.IsExhausted && budget.TryTakeAfterCheck(2), Is.True); // the sample's scene
            Assert.That(budget.Truncated, Is.False);
        }

        [Test]
        public void AtTheCeilingTheWalkStopsAndSaysSo()
        {
            var budget = new ManagedViewBudget(expired: () => false);
            var taken = 0;
            while (!budget.IsExhausted && budget.TryTakeAfterCheck(2)) taken++;
            Assert.That(taken, Is.EqualTo(Ceiling));
            Assert.That(budget.Taken, Is.EqualTo(Ceiling));
            Assert.That(budget.Truncated, Is.True);
            Assert.That(budget.TryTake(2), Is.False, "the ceiling is permanent");
        }

        // A snapshot as the walk fills it: the root, a scene node and `nodes` objects in a few levels, without names (the default level).
        static ManagedViewSnapshot Filled(int nodes, int capacity)
        {
            var s = new ManagedViewSnapshot(capacity);
            var root = s.Add(ManagedViewSnapshot.NoParent, 0, null, "UnityPlayer", null);
            s.SetBounds(root, 0, 0, 1080, 2400);
            var scene = s.Add(root, 7, "scene-7", "Scene", null);
            var parent = scene;
            for (var i = 0; i < nodes; i++)
            {
                var node = s.Add(parent, -(1000 + i * 2), null, i % 3 == 0 ? "Image" : "MeshRenderer", null);
                s.AddComponent(node, i % 3 == 0 ? "Image" : "MeshFilter");
                if (i % 3 != 0) s.AddComponent(node, "MeshRenderer");
                if (i % 4 != 3) s.SetBounds(node, i % 1000 + 0.25f, i % 2000 + 0.5f, 10 + i % 50, 20.125f);
                if (i % 9 == 0) parent = node;
                else if (i % 40 == 0) parent = scene;
            }

            return s;
        }

        static void Count(JsonElement e, ref int nodes, ref int truncated)
        {
            nodes++;
            if (e.TryGetProperty("truncated", out var t) && t.GetBoolean()) truncated++;
            if (!e.TryGetProperty("subitems", out var kids)) return;
            foreach (var k in kids.EnumerateArray()) Count(k, ref nodes, ref truncated);
        }

        [Test]
        public void ATreeAsBigAsTheCeilingIsWrittenWhole()
        {
            // JsonWire.MaxNodes (4096) bounds the generic value writer (attributes, events); the tree has its own writer and is not cut by it.
            Assert.That(Ceiling, Is.GreaterThan(JsonWire.MaxNodes));
            var s = Filled(Ceiling - 2, 512); // the root and the scene node are two of the ceiling's nodes
            Assert.That(s.Count, Is.EqualTo(Ceiling));
            var json = ManagedViewTreeJson.Write(s.ToTree(), null, 0, 1f, null, out _, out var cut);
            Assert.That(cut, Is.False);
            int nodes = 0, truncated = 0;
            Count(JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 128 }).RootElement, ref nodes, ref truncated);
            Assert.That(nodes, Is.EqualTo(Ceiling));
            Assert.That(truncated, Is.EqualTo(0));
        }

        [Test]
        public void ATreeCutAtTheCeilingCarriesTheFlagWhereItStopped()
        {
            var s = Filled(Ceiling - 2, 512);
            s.SetTruncated(1); // the walk marks the node whose children it left out (here the scene node)
            Assert.That(s.AnyTruncated, Is.True);
            var json = ManagedViewTreeJson.Write(s.ToTree(), null, 0, 1f);
            int nodes = 0, truncated = 0;
            var root = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 128 }).RootElement;
            Count(root, ref nodes, ref truncated);
            Assert.That(nodes, Is.EqualTo(Ceiling));
            Assert.That(truncated, Is.EqualTo(1));
            Assert.That(root.GetProperty("subitems")[0].GetProperty("truncated").GetBoolean(), Is.True);
        }

        [Test]
        public void ASmallSceneDoesNotPayForTheCeiling()
        {
            // The first capture, and any capture after a small one, allocates the 512 slots it always did: 59 bytes a slot and 256 component references.
            foreach (var previous in new[] { 0, 20, 455 })
            {
                var capacity = ManagedViewSnapshotSizing.Capacity(previous, Ceiling);
                Assert.That(capacity, Is.EqualTo(ManagedViewSnapshotSizing.MinCapacity));
                Assert.That(ManagedViewSnapshotSizing.PresizeSeenSet(capacity), Is.False);
                var s = new ManagedViewSnapshot(capacity);
                Assert.That(s.Capacity, Is.EqualTo(512));
                Assert.That(s.AllocatedBytes, Is.EqualTo(512 * ManagedViewSnapshot.BytesPerSlot + 256 * 8));
                Assert.That(new ManagedViewIdSet(0).Capacity, Is.EqualTo(ManagedViewIdSet.MinSlots));
            }

            Assert.That(ManagedViewSnapshotSizing.FeedCapacity(0, Ceiling), Is.EqualTo(ManagedViewSnapshotSizing.MinFeedCapacity));
            Assert.That(ManagedViewSnapshotSizing.FeedCapacity(100, Ceiling), Is.EqualTo(ManagedViewSnapshotSizing.MinFeedCapacity));
        }

        [Test]
        public void ABigSceneIsSizedByItsPreviousCaptureNotByTheCeiling()
        {
            Assert.That(ManagedViewSnapshotSizing.Capacity(1731, Ceiling), Is.EqualTo(1731 + 1731 / 8), "the sample's scene: its size and an eighth");
            Assert.That(ManagedViewSnapshotSizing.Capacity(Ceiling + 2, Ceiling), Is.EqualTo(Ceiling + 2), "never above the ceiling, the root and a scene node");
            Assert.That(ManagedViewSnapshotSizing.Capacity(int.MaxValue, Ceiling), Is.EqualTo(Ceiling + 2));
            Assert.That(ManagedViewSnapshotSizing.FeedCapacity(1270, Ceiling), Is.EqualTo(1270 + 1270 / 8));
            Assert.That(ManagedViewSnapshotSizing.FeedCapacity(int.MaxValue, Ceiling), Is.EqualTo(Ceiling));
            // A snapshot sized for the biggest tree: what the main thread holds while the walk runs.
            var biggest = new ManagedViewSnapshot(ManagedViewSnapshotSizing.Capacity(Ceiling + 2, Ceiling));
            Assert.That(biggest.AllocatedBytes, Is.EqualTo((Ceiling + 2L) * (ManagedViewSnapshot.BytesPerSlot + 16)));
            Assert.That(biggest.AllocatedBytes, Is.LessThan(700 * 1024), "the biggest snapshot stays well under a megabyte");
        }

        [Test]
        public void ASnapshotThatGrowsReportsWhatItHolds()
        {
            var s = Filled(3000, 512);
            Assert.That(s.Capacity, Is.EqualTo(4096), "512 doubled until the tree fits");
            Assert.That(s.AllocatedBytes, Is.GreaterThanOrEqualTo(4096L * ManagedViewSnapshot.BytesPerSlot));
        }

        // ---- the writer's literals ----

        // What the writer did before: the format builds a string per number.
        static string FormattedNumber(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value)) value = 0f;
            var text = Math.Round(value, 2).ToString("0.##", CultureInfo.InvariantCulture);
            return text == "-0" ? "0" : text;
        }

        static string WrittenNumber(float value)
        {
            var sb = new StringBuilder();
            ManagedViewTreeJson.Number(sb, value);
            return sb.ToString();
        }

        [Test]
        public void ACoordinateIsWrittenAsTheFormatWroteIt()
        {
            var edge = new[]
            {
                0f, -0f, 1f, -1f, 0.5f, -0.5f, 0.004f, -0.004f, 0.005f, -0.005f, 0.006f, 0.015f, 0.025f, 0.035f, 0.045f, 1.005f, 2.675f, 1.115f, 9.995f, -9.995f,
                0.1f, 0.01f, 0.99f, 0.999f, 99.99f, 99.995f, 100f, 1080f, 2400f, 2436.5f, 1125.25f, 12.3f, 12.34f, 12.345f, 12.3456f, -3.14159f, 123456.78f,
                9999999f, 9999999.5f, 1e7f, 1.5e7f, -1e7f, 3.4e38f, -3.4e38f, 1e-30f, float.Epsilon, float.NaN, float.PositiveInfinity, float.NegativeInfinity,
                float.MaxValue, float.MinValue, 16777216f, 8388607.5f, 4194303.75f, 2097151.9f,
            };
            foreach (var v in edge) Assert.That(WrittenNumber(v), Is.EqualTo(FormattedNumber(v)), "value " + v.ToString("R", CultureInfo.InvariantCulture));

            var rnd = new Random(20261203);
            for (var i = 0; i < 400000; i++)
            {
                float v;
                switch (i % 5)
                {
                    case 0: v = (float)(rnd.NextDouble() * 6000 - 2000); break;                       // screen coordinates
                    case 1: v = rnd.Next(-400000, 400000) / 100f; break;                               // on the two-decimal grid
                    case 2: v = (rnd.Next(-400000, 400000) + 0.5f) / 100f; break;                      // near the rounding midpoints
                    case 3: v = (float)((rnd.NextDouble() - 0.5) * Math.Pow(10, rnd.Next(-6, 12))); break; // every magnitude
                    default: v = BitConverter.Int32BitsToSingle(rnd.Next(int.MinValue, int.MaxValue)); break; // any bit pattern
                }

                var written = WrittenNumber(v);
                if (written != FormattedNumber(v)) Assert.Fail("value " + v.ToString("R", CultureInfo.InvariantCulture) + ": wrote " + written + ", the format gives " + FormattedNumber(v));
            }
        }

        [Test]
        public void AWholeNumberIsWrittenAsToStringWritesIt()
        {
            var values = new long[] { 0, 1, -1, 9, 10, -10, 99, 100, 12345, -12345, int.MaxValue, int.MinValue, long.MaxValue, long.MinValue, long.MinValue + 1, 1000000000000L, -24638 };
            foreach (var v in values)
            {
                var sb = new StringBuilder("x");
                ManagedViewTreeJson.Whole(sb, v);
                Assert.That(sb.ToString(), Is.EqualTo("x" + v.ToString(CultureInfo.InvariantCulture)));
            }

            var rnd = new Random(7);
            for (var i = 0; i < 20000; i++)
            {
                var v = ((long)rnd.Next(int.MinValue, int.MaxValue) << (i % 33)) ^ rnd.Next();
                var sb = new StringBuilder();
                ManagedViewTreeJson.Whole(sb, v);
                Assert.That(sb.ToString(), Is.EqualTo(v.ToString(CultureInfo.InvariantCulture)));
            }
        }

        [Test]
        public void AnAppendedLiteralIsTheStringLiteral()
        {
            var samples = new[]
            {
                null, "", "MeshRenderer", "MeshFilter,MeshRenderer", "scene-12", "a\"b", "back\\slash", "line\nbreak", "tab\there", "\r\b\f", "\u0001\u001f",
                "\u00e9 \u00fc \u6f22\u5b57", "pair \ud83d\ude00 ok", "lone high " + (char)0xd83d, "lone low " + (char)0xde00 + " x", ((char)0xd83d).ToString(), "" + (char)0xde00 + (char)0xd83d, "quote at end\"", "\\", " ", "</script>", "\u007f\u0080\u2028",
            };
            foreach (var s in samples)
            {
                var sb = new StringBuilder("[");
                JsonWire.AppendString(sb, s);
                Assert.That(sb.ToString(), Is.EqualTo("[" + JsonWire.String(s)), "sample " + (s ?? "null"));
                Assert.That(JsonWire.String(s), Is.EqualTo(s == null ? "null" : ReferenceLiteral(s)), "sample " + (s ?? "null"));
            }

            // Every character on its own and between two others: the plain path and the escaping path must agree with a reference escape.
            for (var c = 0; c < 0x3000; c++)
            {
                var s = "a" + (char)c + "b";
                Assert.That(JsonWire.String(s), Is.EqualTo(ReferenceLiteral(s)), "char " + c.ToString("x4"));
            }
        }

        // The escaping rule as the wire has always had it, written out independently of JsonWire.
        static string ReferenceLiteral(string s)
        {
            var sb = new StringBuilder("\"");
            for (var i = 0; i < s.Length; i++)
            {
                var c = s[i];
                if (c == '\\') sb.Append("\\\\");
                else if (c == '"') sb.Append("\\\"");
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\r') sb.Append("\\r");
                else if (c == '\t') sb.Append("\\t");
                else if (c == '\b') sb.Append("\\b");
                else if (c == '\f') sb.Append("\\f");
                else if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                else if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) sb.Append(c).Append(s[++i]);
                else if (char.IsSurrogate(c)) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                else sb.Append(c);
            }

            return sb.Append('"').ToString();
        }

        // The same tree as Filled(), written node by node with the expressions the writer used before (a string per literal and per number).
        static string OldStyleReply(int nodes)
        {
            var sb = new StringBuilder();
            WriteOld(sb, Filled(nodes, 512).ToTree());
            return sb.ToString();
        }

        static void WriteOld(StringBuilder sb, ManagedViewNode node)
        {
            var has = ManagedViewTreeJson.TryResolveBounds(node, out var x, out var y, out var w, out var h);
            sb.Append('{');
            sb.Append("\"id\":").Append(JsonWire.String(node.IdText ?? node.Id.ToString(CultureInfo.InvariantCulture)));
            sb.Append(",\"class_name\":").Append(JsonWire.String(string.IsNullOrEmpty(node.ClassName) ? "GameObject" : node.ClassName));
            if (has)
                sb.Append(",\"bounds\":[").Append(FormattedNumber(x)).Append(',').Append(FormattedNumber(y)).Append(',').Append(FormattedNumber(w)).Append(',').Append(FormattedNumber(h)).Append(']');
            if (!string.IsNullOrEmpty(node.Components)) sb.Append(",\"options\":{\"components\":").Append(JsonWire.String(node.Components)).Append('}');
            if (node.Truncated) sb.Append(",\"truncated\":true");
            for (var i = 0; i < node.Children.Count; i++)
            {
                sb.Append(i == 0 ? ",\"subitems\":[" : ",");
                WriteOld(sb, node.Children[i]);
            }

            if (node.Children.Count > 0) sb.Append(']');
            sb.Append('}');
        }

        [TestCase(0)]
        [TestCase(37)]
        [TestCase(1729)]
        [TestCase(Ceiling)]
        public void TheReplyIsByteForByteWhatTheFormattedLiteralsGave(int nodes)
        {
            var json = ManagedViewTreeJson.Write(Filled(nodes, 512).ToTree(), null, 0, 1f);
            Assert.That(json, Is.EqualTo(OldStyleReply(nodes)));
        }
    }
}
