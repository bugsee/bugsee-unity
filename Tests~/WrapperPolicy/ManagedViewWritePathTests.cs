using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Bugsee.Contracts.Options;
using Bugsee.WrapperPolicy;
using NUnit.Framework;

namespace Bugsee.Tests
{
    /// <summary>
    /// The write path of a managed view capture: the reply written from the snapshot's arrays into one character buffer
    /// (<see cref="ManagedViewSnapshotJson"/>) is character for character what the tree writer gives, the pieces the buffer appends are
    /// what the formatting calls give, the arrays kept between captures are bounded and hold nothing of the capture before, and the
    /// engine's worker allocates the reply and nothing per node.
    /// </summary>
    [TestFixture]
    public class ManagedViewWritePathTests
    {
        // ---- inputs ----

        static readonly string[] Texts =
        {
            null, "", "MeshRenderer", "MeshFilter", "Image", "Canvas", "GameObject", "Player (1)", "scene-12", "a\"b", "back\\slash", "line\nbreak",
            "tab\there", "\r\b\f", "\u0001\u001f", "\u00e9 \u00fc \u6f22\u5b57", "pair " + (char)0xd83d + (char)0xde00 + " ok", "lone high " + (char)0xd83d, (char)0xde00 + " lone low",
            ((char)0xd83d).ToString(), ((char)0xde00).ToString(), "quote at end\"", "\\", " ", "</script>", "\u007f\u0080\u2028", "ends high" + (char)0xd83d,
        };

        static readonly float[] Coordinates =
        {
            0f, -0f, 1f, 0.5f, 0.005f, -0.004f, 12.345f, 1079.99f, 2400f, -350.25f, 1e7f, 9999999f, 1e9f, -3e12f, float.MaxValue, float.NaN,
            float.PositiveInfinity, float.NegativeInfinity, 0.125f, 0.375f, 1e-8f,
        };

        static string Text(Random rnd) => rnd.Next(3) == 0 ? Texts[rnd.Next(Texts.Length)] : Texts[2 + rnd.Next(5)];

        static float Coordinate(Random rnd) =>
            rnd.Next(6) == 0 ? Coordinates[rnd.Next(Coordinates.Length)] : (float)Math.Round(rnd.NextDouble() * 3000 - 400, rnd.Next(4));

        // A snapshot as nothing but its contract allows: a parent comes before its children, and that is all (the nodes of one parent are
        // not next to each other), with every kind of string, box and flag.
        static ManagedViewSnapshot RandomSnapshot(Random rnd, int nodes, bool rootBox = true, bool chain = false)
        {
            var s = new ManagedViewSnapshot(4);
            var root = s.Add(ManagedViewSnapshot.NoParent, 0, null, "UnityPlayer", rnd.Next(4) == 0 ? "root" : null);
            if (rootBox) s.SetBounds(root, 0, 0, 1080, 2400);
            for (var i = 1; i < nodes; i++)
            {
                int parent;
                if (chain) parent = rnd.Next(8) == 0 ? rnd.Next(i) : i - 1;
                else
                {
                    var pick = rnd.Next(10);
                    parent = pick < 4 ? i - 1 : pick < 7 ? rnd.Next(i) : rnd.Next(Math.Min(i, 4));
                }

                var id = rnd.Next(5) == 0 ? (long)rnd.Next(int.MinValue, int.MaxValue) * rnd.Next(1, 1000) : rnd.Next(-30000, 30000);
                var node = s.Add(parent, id, rnd.Next(12) == 0 ? "scene-" + rnd.Next(100) : (rnd.Next(40) == 0 ? Text(rnd) ?? "" : null), Text(rnd), Text(rnd));
                var shown = rnd.Next(8) == 0 ? rnd.Next(12) : rnd.Next(3);
                for (var k = 0; k < shown; k++) s.AddComponent(node, Text(rnd));
                if (rnd.Next(4) != 0) s.SetBounds(node, Coordinate(rnd), Coordinate(rnd), Math.Abs(Coordinate(rnd)), Math.Abs(Coordinate(rnd)));
                if (rnd.Next(15) == 0) s.SetTruncated(node);
            }

            if (rnd.Next(10) == 0) s.SetTruncated(0);
            var rects = rnd.Next(3);
            for (var r = 0; r < rects; r++)
            {
                var left = rnd.Next(-200, 1000);
                var top = rnd.Next(-200, 2000);
                s.AddSecureRects(new[] { left, top, left + rnd.Next(1, 900), top + rnd.Next(1, 900) }, 1);
            }

            var scales = new[] { 1f, 1f, 2f, 3f, 2.625f, 0f, float.NaN, float.PositiveInfinity, -1f };
            s.PixelsPerNativeUnit = scales[rnd.Next(scales.Length)];
            return s;
        }

        // A snapshot as the walk fills it (the same shape the node-ceiling tests use), with names or without.
        internal static ManagedViewSnapshot Filled(int nodes, bool names = false)
        {
            var s = new ManagedViewSnapshot(512);
            var root = s.Add(ManagedViewSnapshot.NoParent, 0, null, "UnityPlayer", null);
            s.SetBounds(root, 0, 0, 1080, 2400);
            var scene = s.Add(root, 7, "scene-7", "Scene", names ? "MiniGame" : null);
            var parent = scene;
            for (var i = 0; i < nodes; i++)
            {
                var node = s.Add(parent, -(1000 + i * 2), null, i % 3 == 0 ? "Image" : "MeshRenderer", names ? "Object " + (i % 50) : null);
                s.AddComponent(node, i % 3 == 0 ? "Image" : "MeshFilter");
                if (i % 3 != 0) s.AddComponent(node, "MeshRenderer");
                if (i % 4 != 3) s.SetBounds(node, i % 1000 + 0.25f, i % 2000 + 0.5f, 10 + i % 50, 20.125f);
                if (i % 9 == 0) parent = node;
                else if (i % 40 == 0) parent = scene;
            }

            return s;
        }

        // A 3D scene of `objects` boxes in front of one camera (Unity's own space), with every kind of row.
        internal static ManagedViewSceneSnapshot Scene(int objects, Random rnd = null, bool wild = false)
        {
            rnd = rnd ?? new Random(5);
            var s = new ManagedViewSceneSnapshot { Seen = objects, Frame = 77, TimeScale = 1f };
            var projection = new float[16];
            var t = Math.Tan(60 * Math.PI / 360);
            projection[0] = (float)(1 / t); projection[5] = (float)(1 / t); projection[10] = -1.0006f; projection[11] = -0.6002f; projection[14] = -1;
            if (wild) { projection[2] = 0.125f; projection[6] = -0.03125f; } // an off-center projection: the matrix is written (six decimals)
            var view = new float[16];
            view[0] = 1; view[5] = 1; view[10] = -1; view[15] = 1;
            s.AddCamera(1, new[] { 0f, 0, 0, 0, 0, 0, 1 }, view, projection, 0.3f, 1000f, 0f, new[] { 0f, 0f, 1f, 1f }, -1, true, false, false);
            if (wild) s.AddCamera(2, new[] { 0.5f, 1e-6f, -3f, 0, 0.7071068f, 0, 0.7071068f }, view, projection, 0.3f, 1e9f, 1f, new[] { 0.25f, 0.125f, 0.5f, 0.3333333f }, -1, false, true, false);
            if (wild) s.LayerNames = new[] { "Default", null, "", "Water \"deep\"", "UI" };
            for (var i = 0; i < objects; i++)
            {
                var a = rnd.NextDouble() * Math.PI;
                var c = (float)Math.Cos(a); var sn = (float)Math.Sin(a);
                var z = 5f + (float)rnd.NextDouble() * 200f;
                var x = (float)(rnd.NextDouble() - 0.5) * z * 0.8f;
                var y = (float)(rnd.NextDouble() - 0.5) * z * 0.8f;
                var scale = 1f;
                if (wild)
                {
                    switch (rnd.Next(8))
                    {
                        case 0: scale = 1e-4f; break;                      // sizes below 1: five significant digits
                        case 1: scale = 1e5f; z = 400f; break;             // large
                        case 2: x = 0f; y = 0f; c = 1f; sn = 0f; break;    // an identity rotation: no "rotation" key
                        case 3: z = 5e8f; break;                           // beyond the far plane of camera 1
                        case 4: x = float.NaN; break;                      // not a number: no row
                    }
                }

                var m = new[] { c * scale, 0, sn * scale, x, 0, scale, 0, y, -sn * scale, 0, c * scale, z, 0, 0, 0, 1 };
                s.AddObject(100 + i, (SceneObjectKind)(i % 8), i % 5, wild && i % 7 == 0 ? 2 : 0, m, 0, 0.5f, 0, 1 + i % 3, 2, 0.25f);
            }

            return s;
        }

        sealed class Written
        {
            public string Json;
            public int Protected;
            public bool Cut;
            public bool SceneWritten, SceneTruncated;
            public int SceneSent, SceneChars;
            public string TreeOnly;
        }

        static Func<bool> ExpiresAt(int call)
        {
            if (call < 0) return null;
            var asked = 0;
            return () => ++asked >= call;
        }

        static ManagedViewWriteOptions Options(bool bounds, bool names, ManagedViewSceneDocument scene, int maxObjects, int maxChars) =>
            new ManagedViewWriteOptions { EmitBounds = bounds, EmitNames = names, Scene = scene, MaxSceneObjects = maxObjects, MaxSceneChars = maxChars };

        static Written FromArrays(ManagedViewSnapshot s, ManagedViewWriteOptions options, int expiresAt, JsonCharBuffer sb = null, ManagedViewWriteScratch scratch = null)
        {
            var w = new Written();
            if (options != null) options.OnTreeComplete = prefix => w.TreeOnly = prefix.Close();
            w.Json = ManagedViewSnapshotJson.Write(
                s, sb ?? new JsonCharBuffer(), scratch ?? new ManagedViewWriteScratch(), ExpiresAt(expiresAt), out w.Protected, out w.Cut, options);
            Collect(w, options);
            return w;
        }

        static Written FromTree(ManagedViewSnapshot s, ManagedViewWriteOptions options, int expiresAt, bool formatted)
        {
            var w = new Written();
            if (options != null)
            {
                options.Formatted = formatted;
                options.OnTreeWritten = json => w.TreeOnly = json;
            }

            w.Json = ManagedViewTreeJson.Write(s.ToTree(), s.SecureRects, s.SecureCount, s.PixelsPerNativeUnit, ExpiresAt(expiresAt), out w.Protected, out w.Cut, options);
            Collect(w, options);
            return w;
        }

        static void Collect(Written w, ManagedViewWriteOptions options)
        {
            if (options == null) return;
            w.SceneWritten = options.SceneWritten;
            w.SceneTruncated = options.SceneTruncated;
            w.SceneSent = options.SceneSent;
            w.SceneChars = options.SceneChars;
        }

        static void AssertSame(Written fromArrays, Written reference, string what)
        {
            if (fromArrays.Json != reference.Json)
            {
                var a = fromArrays.Json ?? "(null)";
                var b = reference.Json ?? "(null)";
                var at = 0;
                while (at < a.Length && at < b.Length && a[at] == b[at]) at++;
                var from = Math.Max(0, at - 60);
                Assert.Fail(what + ": the texts differ at " + at + "\n  arrays:    ..." + a.Substring(from, Math.Min(140, a.Length - from)) + "\n  reference: ..." + b.Substring(from, Math.Min(140, b.Length - from)));
            }

            Assert.That(fromArrays.Protected, Is.EqualTo(reference.Protected), what + ": protected nodes");
            Assert.That(fromArrays.Cut, Is.EqualTo(reference.Cut), what + ": cut");
            Assert.That(fromArrays.SceneWritten, Is.EqualTo(reference.SceneWritten), what + ": scene written");
            Assert.That(fromArrays.SceneTruncated, Is.EqualTo(reference.SceneTruncated), what + ": scene truncated");
            Assert.That(fromArrays.SceneSent, Is.EqualTo(reference.SceneSent), what + ": scene objects sent");
            Assert.That(fromArrays.SceneChars, Is.EqualTo(reference.SceneChars), what + ": scene characters");
            Assert.That(fromArrays.TreeOnly, Is.EqualTo(reference.TreeOnly), what + ": the tree-only text");
        }

        // ---- the reply is the same text ----

        [Test]
        public void TheReplyFromTheArraysIsTheReplyFromTheTree()
        {
            var rnd = new Random(20261203);
            var scratch = new ManagedViewWriteScratch();
            var sb = new JsonCharBuffer();
            for (var round = 0; round < 2500; round++)
            {
                var nodes = round % 50 == 0 ? rnd.Next(500, 3000) : rnd.Next(1, 120);
                var chain = round % 7 == 3;
                var s = RandomSnapshot(rnd, nodes, rootBox: rnd.Next(12) != 0, chain: chain);
                var bounds = rnd.Next(4) != 0;
                var names = rnd.Next(2) == 0;
                ManagedViewSceneDocument doc = null;
                if (rnd.Next(3) == 0) doc = ManagedViewSceneBuilder.Build(Scene(rnd.Next(0, 40), rnd, wild: true));
                var maxObjects = rnd.Next(4) == 0 ? rnd.Next(0, 12) : ManagedViewSceneJson.DefaultMaxObjects;
                var maxChars = rnd.Next(4) == 0 ? rnd.Next(200, 4000) : ManagedViewSceneJson.DefaultMaxChars;
                var expiresAt = rnd.Next(3) == 0 ? rnd.Next(1, 3 + nodes / 16) : -1;
                var plain = round % 5 == 0 && doc == null; // no options at all: the plain tree
                var what = "round " + round + " (" + nodes + " nodes" + (chain ? ", chain" : "") + ", bounds " + bounds + ", names " + names + ", scene " + (doc != null) + ", expires at " + expiresAt + ")";

                // The same buffer and scratch for every snapshot, as a capture's worker has them: nothing of the snapshot before shows.
                var fromArrays = FromArrays(s, plain ? null : Options(bounds, names, doc, maxObjects, maxChars), expiresAt, sb, scratch);
                AssertSame(fromArrays, FromTree(s, plain ? null : Options(bounds, names, doc, maxObjects, maxChars), expiresAt, formatted: false), what);
                if (!plain) AssertSame(fromArrays, FromTree(s, Options(bounds, names, doc, maxObjects, maxChars), expiresAt, formatted: true), what + ", formatted reference");
                // (and once more from the same snapshot: the boxes the writer resolved in place do not change a second write)
                if (round % 9 == 0) AssertSame(FromArrays(s, plain ? null : Options(bounds, names, doc, maxObjects, maxChars), expiresAt), fromArrays, what + ", written twice");
            }
        }

        [TestCase(0)]
        [TestCase(37)]
        [TestCase(1729)]
        [TestCase(ManagedViewBudget.DefaultMaxNodes - 2)]
        public void AWalkShapedSnapshotIsWrittenTheSameWithAndWithoutNamesAndScene(int nodes)
        {
            foreach (var names in new[] { false, true })
            foreach (var sceneObjects in new[] { -1, 0, 300 })
            {
                var s = Filled(nodes, names);
                var doc = sceneObjects < 0 ? null : ManagedViewSceneBuilder.Build(Scene(sceneObjects));
                var what = nodes + " nodes, names " + names + ", scene objects " + sceneObjects;
                var fromArrays = FromArrays(s, Options(true, names, doc, 5000, 1000000), -1);
                AssertSame(fromArrays, FromTree(s, Options(true, names, doc, 5000, 1000000), -1, formatted: false), what);
                AssertSame(fromArrays, FromTree(s, Options(true, names, doc, 5000, 1000000), -1, formatted: true), what + ", formatted reference");
                Assert.That(JsonDocument.Parse(fromArrays.Json, new JsonDocumentOptions { MaxDepth = 256 }).RootElement.GetProperty("class_name").GetString(), Is.EqualTo("UnityPlayer"));
                if (doc != null) Assert.That(fromArrays.SceneSent, Is.EqualTo(sceneObjects));
            }
        }

        [Test]
        public void ADeadlineAtEveryNodeCutsTheSameWay()
        {
            // 400 nodes: the writer asks at the 16th, 32nd, ... node; a deadline at each of those calls cuts both writers at the same place.
            var rnd = new Random(7);
            var s = RandomSnapshot(rnd, 400);
            var doc = ManagedViewSceneBuilder.Build(Scene(20));
            for (var call = 1; call <= 27; call++)
            {
                var fromArrays = FromArrays(s, Options(true, true, doc, 5000, 1000000), call);
                AssertSame(fromArrays, FromTree(s, Options(true, true, doc, 5000, 1000000), call, formatted: false), "deadline at call " + call);
                Assert.That(fromArrays.Cut, Is.EqualTo(call <= 25), "call " + call + " of 25");
                Assert.That(fromArrays.SceneWritten, Is.EqualTo(!fromArrays.Cut), "a cut tree carries no scene");
                JsonDocument.Parse(fromArrays.Json, new JsonDocumentOptions { MaxDepth = 256 }); // whole JSON either way
            }
        }

        [Test]
        public void ATreeDeeperThanTheWriteBoundStopsAtTheSameLevel()
        {
            var s = new ManagedViewSnapshot(4);
            s.Add(ManagedViewSnapshot.NoParent, 0, null, "UnityPlayer", null);
            for (var i = 1; i < 300; i++)
            {
                s.Add(i - 1, i, null, "Level", null);
                if (i == 299) s.SetBounds(i, 10, 20, 30, 40); // the only box: far below the bound, so no node above it gets one from it
                if (i == 40) { var side = s.Add(i, 9000, null, "Side", null); s.SetBounds(side, 1, 2, 3, 4); i++; s.Add(side - 1, i, null, "Level", null); }
            }

            var fromArrays = FromArrays(s, Options(true, true, null, 0, 0), -1);
            AssertSame(fromArrays, FromTree(s, Options(true, true, null, 0, 0), -1, formatted: false), "a chain of 300");
            var depth = 0;
            var e = JsonDocument.Parse(fromArrays.Json, new JsonDocumentOptions { MaxDepth = 256 }).RootElement;
            while (e.TryGetProperty("subitems", out var kids)) { depth++; e = kids[kids.GetArrayLength() - 1]; }
            Assert.That(depth, Is.EqualTo(ManagedViewSnapshotJson.MaxWriteDepth - 1), "the node at the bound is written without its children");
        }

        [Test]
        public void AnEmptySnapshotHasNoReply()
        {
            Assert.That(ManagedViewSnapshotJson.Write(new ManagedViewSnapshot()), Is.Null);
            Assert.That(ManagedViewTreeJson.Write(new ManagedViewSnapshot().ToTree(), null, 0, 1f), Is.Null);
        }

        [Test]
        public void TheTreeIsPublishedBeforeTheSceneAndStaysReadableWhileTheSceneIsWritten()
        {
            var s = Filled(200);
            var sb = new JsonCharBuffer(64); // far too small: the array is replaced many times while the tree and the scene are written
            ManagedViewJsonPrefix prefix = null;
            string closedBeforeScene = null;
            var options = new ManagedViewWriteOptions
            {
                OnTreeComplete = p => prefix = p,
                SceneFactory = () =>
                {
                    closedBeforeScene = prefix.Close(); // what the reply timer would answer now
                    return ManagedViewSceneBuilder.Build(Scene(400));
                },
            };
            var json = ManagedViewSnapshotJson.Write(s, sb, new ManagedViewWriteScratch(), null, out _, out _, options);
            var treeOnly = ManagedViewSnapshotJson.Write(Filled(200), new ManagedViewWriteOptions());
            Assert.That(closedBeforeScene, Is.EqualTo(treeOnly), "the tree as it stands, closed");
            Assert.That(prefix.Close(), Is.EqualTo(treeOnly), "the same after the scene was appended (the array it was published in is not written again below its length)");
            Assert.That(prefix.Length, Is.EqualTo(treeOnly.Length - 1));
            Assert.That(json.StartsWith(treeOnly.Substring(0, treeOnly.Length - 1) + ",\"scene\":{", StringComparison.Ordinal), Is.True);
            Assert.That(options.SceneSent, Is.EqualTo(400));
        }

        [Test]
        public void ASceneThatDoesNotFitIsCutBackToTheTreeNotBelowIt()
        {
            var s = Filled(20);
            ManagedViewJsonPrefix prefix = null;
            var options = new ManagedViewWriteOptions { OnTreeComplete = p => prefix = p, Scene = ManagedViewSceneBuilder.Build(Scene(5)), MaxSceneChars = 1 };
            var json = ManagedViewSnapshotJson.Write(s, options);
            Assert.That(options.SceneWritten, Is.False);
            Assert.That(json, Is.EqualTo(prefix.Close()));
        }

        // ---- the pieces the buffer appends ----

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

        [Test]
        public void AQuotedLiteralIsTheWireLiteral()
        {
            foreach (var s in Texts)
            {
                var sb = new JsonCharBuffer().Append('[');
                sb.AppendQuoted(s);
                Assert.That(sb.ToString(), Is.EqualTo("[" + JsonWire.String(s)), "sample " + (s ?? "null"));
            }

            // Every character on its own, between two others, first and last: against the wire's writer and an escape written out here.
            for (var c = 0; c <= 0xffff; c++)
            {
                foreach (var s in new[] { "a" + (char)c + "b", ((char)c).ToString(), (char)c + "tail", "head" + (char)c, "" + (char)c + (char)c })
                {
                    var written = new JsonCharBuffer().AppendQuoted(s).ToString();
                    if (written != JsonWire.String(s) || written != ReferenceLiteral(s)) Assert.Fail("char " + c.ToString("x4") + " in a string of " + s.Length);
                }
            }

            // Surrogates next to each other in every order.
            var kinds = new[] { (char)0xd83d, (char)0xde00, 'x', '"', (char)7 };
            foreach (var a in kinds) foreach (var b in kinds) foreach (var c3 in kinds) foreach (var d in kinds)
            {
                var s = new string(new[] { a, b, c3, d });
                Assert.That(new JsonCharBuffer().AppendQuoted(s).ToString(), Is.EqualTo(JsonWire.String(s)));
            }
        }

        [Test]
        public void AListAppendedPartByPartIsTheJoinedLiteral()
        {
            var rnd = new Random(11);
            for (var round = 0; round < 20000; round++)
            {
                var parts = new string[rnd.Next(2, 9)];
                for (var k = 0; k < parts.Length; k++) parts[k] = Texts[rnd.Next(Texts.Length)];
                var sb = new JsonCharBuffer().Append('"');
                for (var k = 0; k < parts.Length; k++)
                {
                    if (k > 0) sb.Append(',');
                    sb.AppendEscaped(parts[k]);
                }

                Assert.That(sb.Append('"').ToString(), Is.EqualTo(JsonWire.String(string.Join(",", parts))));
            }
        }

        [Test]
        public void AWholeNumberIsWrittenAsToStringWritesIt()
        {
            var values = new List<long> { 0, 1, -1, 9, 10, -10, 99, 100, 12345, -12345, int.MaxValue, int.MinValue, long.MaxValue, long.MinValue, long.MinValue + 1, 1000000000000L, -24638 };
            var rnd = new Random(3);
            for (var i = 0; i < 20000; i++) values.Add((long)(rnd.NextDouble() * Math.Pow(10, rnd.Next(1, 19))) * (rnd.Next(2) == 0 ? 1 : -1));
            for (var p = 1L; p > 0 && p < long.MaxValue / 10; p *= 10) { values.Add(p); values.Add(p - 1); values.Add(-p); }
            foreach (var v in values)
                Assert.That(new JsonCharBuffer().Append('x').AppendWhole(v).ToString(), Is.EqualTo("x" + v.ToString(CultureInfo.InvariantCulture)));
        }

        static string FormattedCoordinate(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value)) value = 0f;
            var text = Math.Round(value, 2).ToString("0.##", CultureInfo.InvariantCulture);
            return text == "-0" ? "0" : text;
        }

        [Test]
        public void ACoordinateIsWrittenAsTheFormatWroteIt()
        {
            var sb = new JsonCharBuffer();
            Action<float> check = v =>
            {
                sb.Clear();
                ManagedViewSnapshotJson.Coordinate(sb, v);
                var written = sb.ToString();
                if (written != FormattedCoordinate(v)) Assert.Fail("value " + v.ToString("R", CultureInfo.InvariantCulture) + ": wrote " + written + ", the format gives " + FormattedCoordinate(v));
                Assert.That(ManagedViewTreeJson.FormattedNumber(v), Is.EqualTo(written));
            };
            foreach (var v in Coordinates) check(v);
            foreach (var v in new[] { 0.004f, 0.006f, -0.005f, 0.015f, 0.025f, 1.005f, 2.675f, 99.995f, 99.994f, 1e7f - 1f, 16777216f, 8388607.5f, 4194303.75f, 2097151.9f, float.Epsilon, float.MinValue }) check(v);
            var rnd = new Random(20261203);
            for (var i = 0; i < 400000; i++)
            {
                switch (i % 5)
                {
                    case 0: check((float)(rnd.NextDouble() * 6000 - 2000)); break;                           // screen coordinates
                    case 1: check(rnd.Next(-400000, 400000) / 100f); break;                                   // on the two-decimal grid
                    case 2: check((rnd.Next(-400000, 400000) + 0.5f) / 100f); break;                          // near the rounding midpoints
                    case 3: check((float)((rnd.NextDouble() - 0.5) * Math.Pow(10, rnd.Next(-6, 12)))); break; // every magnitude
                    default: check(BitConverter.Int32BitsToSingle(rnd.Next(int.MinValue, int.MaxValue))); break; // any bit pattern
                }
            }
        }

        [Test]
        public void ASceneNumberIsWrittenAsTheFormatWroteIt()
        {
            var sb = new JsonCharBuffer();
            long byHand = 0, formatted = 0;
            Action<double, int, bool> check = (v, decimals, significant) =>
            {
                sb.Clear();
                ManagedViewSceneJson.AppendNum(sb, v, decimals, significant);
                var written = sb.ToString();
                var expected = ManagedViewSceneJson.Num(v, decimals, significant);
                if (written != expected)
                    Assert.Fail("value " + v.ToString("R", CultureInfo.InvariantCulture) + " at " + decimals + (significant ? " (significant)" : "") + ": wrote " + written + ", the format gives " + expected);
                if (Math.Abs(v) < 1e4) byHand++; else formatted++;
            };
            var edge = new[]
            {
                0.0, -0.0, 1, -1, 0.5, -0.5, 0.0005, -0.0005, 0.00049999, 0.0015, 0.0025, 1.0005, 2.6745, 2.6755, 0.1, 0.2, 0.3, 1e-9, 1e-10, 4.9e-10, 5.1e-10, 1e-12,
                -1e-12, 0.99999, 0.999995, 0.9999949, 9.9999e-5, 1e-5, 123456.789, 1e6, 1e7, 1e8, 99999999.9995, 1e9, 1e10, 1e11, 1e13, 1e14, 1e15, 1e16, 1e17, 1e20,
                1e300, -1e300, double.MaxValue, double.MinValue, double.Epsilon, double.NaN, double.PositiveInfinity, double.NegativeInfinity, 0.7071067811865476,
                Math.PI, Math.E, 1.0 / 3, 2.0 / 3, 59.99999999, 60.0000001, 1000, 0.3, 179.9995, 1e-4, 9.99995e-5, 0.00010000499,
            };
            foreach (var decimals in new[] { 0, 3, 4, 5, 6, 9 })
            foreach (var significant in new[] { false, true })
            {
                foreach (var v in edge) { check(v, decimals, significant); check(-v, decimals, significant); check((float)v, decimals, significant); }
            }

            var rnd = new Random(20261203);
            var shapes = new[] { (3, true), (3, false), (4, false), (5, false), (6, false) }; // positions and sizes, quaternions, the projection matrix
            for (var i = 0; i < 1500000; i++)
            {
                var (decimals, significant) = shapes[i % shapes.Length];
                double v;
                switch (i % 7)
                {
                    case 0: v = (rnd.NextDouble() - 0.5) * 2000; break;                                              // world coordinates
                    case 1: v = (float)((rnd.NextDouble() - 0.5) * 2); break;                                         // a quaternion component, a float
                    case 2: v = rnd.Next(-2000000, 2000000) / Math.Pow(10, decimals); break;                          // on the grid of the places
                    case 3: v = (rnd.Next(-2000000, 2000000) + 0.5) / Math.Pow(10, decimals); break;                  // at the rounding midpoints
                    case 4: v = (rnd.NextDouble() - 0.5) * Math.Pow(10, rnd.Next(-12, 18)); break;                    // every magnitude
                    case 5: v = BitConverter.Int32BitsToSingle(rnd.Next(int.MinValue, int.MaxValue)); break;          // any float
                    default: v = BitConverter.Int64BitsToDouble(((long)rnd.Next() << 32) ^ ((long)rnd.Next() << 1) ^ rnd.Next(2)); break; // any double
                }

                check(v, decimals, significant);
            }

            Assert.That(byHand, Is.GreaterThan(600000), "most values are written by hand");
            Assert.That(formatted, Is.GreaterThan(100000), "and the large ones still go through the format");
        }

        [Test]
        public void ADecimalBeyondTheHandWrittenRangeIsLeftToTheCaller()
        {
            var sb = new JsonCharBuffer().Append("x");
            Assert.That(sb.TryAppendDecimal(JsonCharBuffer.MaxHandWrittenUnits / 1000, 3), Is.False);
            Assert.That(sb.TryAppendDecimal(double.NaN, 3), Is.False);
            Assert.That(sb.TryAppendDecimal(double.PositiveInfinity, 0), Is.False);
            Assert.That(sb.TryAppendDecimal(1.5, 10), Is.False, "ten places are not in the table");
            Assert.That(sb.TryAppendDecimal(1.5, -1), Is.False);
            Assert.That(sb.ToString(), Is.EqualTo("x"), "nothing was appended");
            Assert.That(sb.TryAppendDecimal(JsonCharBuffer.MaxHandWrittenUnits / 1000 - 1, 3), Is.True);
            Assert.That(sb.ToString(), Is.EqualTo("x99999999999"));
        }

        [Test]
        public void TheSceneBlockIsTheSameInPlaceAndFormatted()
        {
            var rnd = new Random(99);
            for (var round = 0; round < 300; round++)
            {
                var doc = ManagedViewSceneBuilder.Build(Scene(rnd.Next(0, 200), rnd, wild: true));
                var maxObjects = rnd.Next(3) == 0 ? rnd.Next(0, 50) : 5000;
                var maxChars = rnd.Next(3) == 0 ? rnd.Next(100, 20000) : 1000000;
                var inPlace = new JsonCharBuffer().Append("{\"x\":1");
                var wroteInPlace = ManagedViewSceneJson.Write(inPlace, doc, maxObjects, maxChars, null, out var sentInPlace, out var truncatedInPlace);
                var formatted = new JsonCharBuffer().Append("{\"x\":1");
                var wroteFormatted = ManagedViewSceneJson.Write(formatted, doc, maxObjects, maxChars, null, out var sentFormatted, out var truncatedFormatted, formatted: true);
                Assert.That(inPlace.ToString(), Is.EqualTo(formatted.ToString()), "round " + round);
                Assert.That(wroteInPlace, Is.EqualTo(wroteFormatted));
                Assert.That(sentInPlace, Is.EqualTo(sentFormatted));
                Assert.That(truncatedInPlace, Is.EqualTo(truncatedFormatted));
                if (wroteInPlace) JsonDocument.Parse(inPlace.ToString() + "}");
            }
        }

        [Test]
        public void ASceneBuiltIntoAUsedDocumentIsTheSceneBuiltIntoANewOne()
        {
            var rnd = new Random(4);
            var used = new ManagedViewSceneDocument();
            for (var round = 0; round < 40; round++)
            {
                var seed = rnd.Next();
                var objects = rnd.Next(0, 300);
                var fresh = ManagedViewSceneBuilder.Build(Scene(objects, new Random(seed), wild: true));
                var again = ManagedViewSceneBuilder.Build(Scene(objects, new Random(seed), wild: true), null, used);
                Assert.That(again, Is.SameAs(used));
                var a = new JsonCharBuffer();
                var b = new JsonCharBuffer();
                ManagedViewSceneJson.Write(a, fresh, 5000, 1000000, null, out _, out _);
                ManagedViewSceneJson.Write(b, again, 5000, 1000000, null, out _, out _);
                Assert.That(b.ToString(), Is.EqualTo(a.ToString()), "round " + round);
            }

            // A scene with no camera after one with objects: nothing of the scene before is left in the document.
            var empty = ManagedViewSceneBuilder.Build(new ManagedViewSceneSnapshot(), null, used);
            Assert.That(empty.Objects.Count, Is.EqualTo(0));
            Assert.That(empty.Cameras.Count, Is.EqualTo(0));
            Assert.That(empty.Skipped, Is.EqualTo(ManagedViewSceneSnapshot.SkippedNoCamera));
            Assert.That(empty.LayerNames, Is.Null);
        }

        [Test]
        public void TheBufferGrowsAndKeepsItsText()
        {
            var sb = new JsonCharBuffer(1);
            Assert.That(sb.Capacity, Is.EqualTo(JsonCharBuffer.MinCapacity));
            var expected = new StringBuilder();
            for (var i = 0; i < 5000; i++)
            {
                sb.Append("ab").Append('c').AppendWhole(i).Append(new[] { 'x', 'y', 'z' }, 1, 2);
                expected.Append("abc").Append(i.ToString(CultureInfo.InvariantCulture)).Append("yz");
            }

            Assert.That(sb.ToString(), Is.EqualTo(expected.ToString()));
            Assert.That(sb.Length, Is.EqualTo(expected.Length));
            Assert.That(sb[0], Is.EqualTo('a'));
            sb.Length = 3;
            Assert.That(sb.ToString(), Is.EqualTo("abc"));
            Assert.Throws<ArgumentOutOfRangeException>(() => sb.Length = 4, "the text cannot be made longer by its length");
            Assert.Throws<ArgumentOutOfRangeException>(() => { var c = sb[3]; });
            var capacity = sb.Capacity;
            sb.EnsureCapacity(capacity + 10);
            Assert.That(sb.Capacity, Is.EqualTo(capacity + 10), "asked for a size: given that size");
            Assert.That(sb.ToString(), Is.EqualTo("abc"));
            sb.Clear();
            Assert.That(sb.Length, Is.EqualTo(0));
            Assert.That(sb.Append((string)null).Append("").Length, Is.EqualTo(0));
        }

        [TestCase(0, false)]
        [TestCase(40, false)]
        [TestCase(1729, false)]
        [TestCase(1729, true)]
        [TestCase(ManagedViewBudget.DefaultMaxNodes - 2, false)]
        public void TheEstimateIsCloseAboveTheReply(int nodes, bool names)
        {
            foreach (var sceneObjects in new[] { -1, 0, 150, 5000 })
            {
                var s = Filled(nodes, names);
                var options = new ManagedViewWriteOptions { EmitNames = names };
                if (sceneObjects >= 0)
                {
                    s.Scene = Scene(sceneObjects);
                    var scene = s.Scene;
                    options.SceneFactory = () => ManagedViewSceneBuilder.Build(scene);
                }

                var estimate = ManagedViewSnapshotJson.EstimateChars(s, options);
                var sb = new JsonCharBuffer(estimate);
                var json = ManagedViewSnapshotJson.Write(s, sb, new ManagedViewWriteScratch(), null, out _, out _, options);
                var what = nodes + " nodes, names " + names + ", scene objects " + sceneObjects + ": " + json.Length + " characters, estimated " + estimate;
                Assert.That(sb.Capacity, Is.EqualTo(Math.Max(estimate, JsonCharBuffer.MinCapacity)), what + " (the buffer did not have to grow)");
                Assert.That(estimate, Is.LessThan(json.Length * 1.4 + 2048), what);
            }
        }

        // ---- the arrays kept between captures ----

        [Test]
        public void AUsedSnapshotIsEmptyAndWritesLikeANewOne()
        {
            var rnd = new Random(31);
            var used = new ManagedViewSnapshot(4);
            for (var round = 0; round < 60; round++)
            {
                // Fill the used snapshot with one capture, empty it, fill it with the next: the reply is the one a new snapshot gives.
                var seed = rnd.Next();
                Fill(used, new Random(seed), rnd.Next(1, 400));
                used.Scene = new ManagedViewSceneSnapshot();
                ManagedViewSnapshotJson.Write(used, new ManagedViewWriteOptions()); // (the write resolves boxes into the snapshot)
                used.Reset();
                Assert.That(used.Count, Is.EqualTo(0));
                Assert.That(used.SecureCount, Is.EqualTo(0));
                Assert.That(used.Scene, Is.Null);
                Assert.That(used.TreeComplete, Is.False);
                Assert.That(used.EmitNames && used.EmitBounds, Is.True);
                Assert.That(used.PixelsPerNativeUnit, Is.EqualTo(1f));
                Assert.That(used.AnyTruncated, Is.False);
                Assert.That(used.NoteRenderSize(100, 200), Is.False, "the render size of the capture before is forgotten");
                used.Reset();
                foreach (var text in used.Names) Assert.That(text, Is.Null, "no object name of the capture before stays referenced");
                foreach (var text in used.ClassNames) Assert.That(text, Is.Null);
                foreach (var text in used.IdTexts) Assert.That(text, Is.Null);
                foreach (var text in used.ComponentNames) Assert.That(text, Is.Null);

                var nextSeed = rnd.Next();
                var nodes = rnd.Next(1, 400);
                Fill(used, new Random(nextSeed), nodes);
                var fresh = new ManagedViewSnapshot(4);
                Fill(fresh, new Random(nextSeed), nodes);
                Assert.That(ManagedViewSnapshotJson.Write(used, new ManagedViewWriteOptions()), Is.EqualTo(ManagedViewSnapshotJson.Write(fresh, new ManagedViewWriteOptions())), "round " + round);
                used.Reset();
            }
        }

        // A capture's worth of nodes into `s` (which must be empty), from the walk's own calls.
        static void Fill(ManagedViewSnapshot s, Random rnd, int nodes)
        {
            var root = s.Add(ManagedViewSnapshot.NoParent, 0, null, "UnityPlayer", null);
            if (rnd.Next(5) != 0) s.SetBounds(root, 0, 0, 1080, 2400);
            for (var i = 1; i < nodes; i++)
            {
                var node = s.Add(rnd.Next(i), rnd.Next(-30000, 30000), rnd.Next(20) == 0 ? "scene-" + i : null, Text(rnd), Text(rnd));
                var shown = rnd.Next(4);
                for (var k = 0; k < shown; k++) s.AddComponent(node, Text(rnd));
                if (rnd.Next(3) != 0) s.SetBounds(node, Coordinate(rnd), Coordinate(rnd), 10, 20);
                if (rnd.Next(10) == 0) s.SetTruncated(node);
            }

            if (rnd.Next(2) == 0) s.AddSecureRects(new[] { 0, 0, 500, 500 }, 1);
            s.NoteRenderSize(1080, 2400);
            s.PixelsPerNativeUnit = rnd.Next(2) == 0 ? 2f : 1f;
            s.EmitNames = rnd.Next(2) == 0;
            s.TreeComplete = true;
        }

        [Test]
        public void AUsedSceneSnapshotIsEmpty()
        {
            var scene = Scene(300, new Random(1), wild: true);
            scene.Incomplete = true;
            scene.Skipped = ManagedViewSceneSnapshot.SkippedTimeBudget;
            scene.MainMs = 5;
            scene.ReadUnits = 7;
            scene.ReadRenderers = 9;
            var capacity = scene.ObjectCapacity;
            Assert.That(capacity, Is.GreaterThanOrEqualTo(300));
            scene.Reset();
            Assert.That(scene.ObjectCapacity, Is.EqualTo(capacity), "the rows are kept");
            Assert.That(scene.ObjectCount, Is.EqualTo(0));
            Assert.That(scene.CameraCount, Is.EqualTo(0));
            Assert.That(scene.Seen, Is.EqualTo(0));
            Assert.That(scene.Incomplete, Is.False);
            Assert.That(scene.Skipped, Is.Null);
            Assert.That(scene.MainMs, Is.EqualTo(0));
            Assert.That(scene.ReadUnits + scene.ReadRenderers, Is.EqualTo(0));
            Assert.That(scene.Frame, Is.EqualTo(-1));
            Assert.That(scene.TimeScale, Is.EqualTo(-1f));
            Assert.That(scene.LayerNames, Is.Null);
            var fresh = new ManagedViewSceneSnapshot();
            Assert.That(fresh.ObjectCapacity, Is.EqualTo(ManagedViewSceneSnapshot.MinObjectCapacity));
            Assert.That(new ManagedViewSceneSnapshot(3).ObjectCapacity, Is.EqualTo(ManagedViewSceneSnapshot.MinObjectCapacity));
            Assert.That(new ManagedViewSceneSnapshot(5000).ObjectCapacity, Is.EqualTo(5000));
        }

        [Test]
        public void TheSceneRowsStartAtThePreviousCapturesCount()
        {
            Assert.That(ManagedViewSnapshotSizing.SceneObjectCapacity(0), Is.EqualTo(256));
            Assert.That(ManagedViewSnapshotSizing.SceneObjectCapacity(-5), Is.EqualTo(256));
            Assert.That(ManagedViewSnapshotSizing.SceneObjectCapacity(200), Is.EqualTo(256));
            Assert.That(ManagedViewSnapshotSizing.SceneObjectCapacity(800), Is.EqualTo(900));
            Assert.That(ManagedViewSnapshotSizing.SceneObjectCapacity(4972), Is.EqualTo(4972 + 621));
            Assert.That(ManagedViewSnapshotSizing.SceneObjectCapacity(int.MaxValue), Is.EqualTo(ManagedViewSnapshotSizing.MaxSceneObjectCapacity));
        }

        [Test]
        public void TheBuffersKeepOneOfEachWithinTheirLimits()
        {
            var buffers = new ManagedViewBuffers();
            Assert.That(buffers.KeptBytes, Is.EqualTo(0));

            // Nothing kept: new ones of the size asked for.
            var snapshot = buffers.RentSnapshot(600);
            Assert.That(snapshot.Capacity, Is.EqualTo(600));
            snapshot.Scene = buffers.RentScene();
            Assert.That(snapshot.Scene.ObjectCapacity, Is.EqualTo(ManagedViewSceneSnapshot.MinObjectCapacity));
            var chars = buffers.RentChars(5000, out var reused);
            Assert.That(reused, Is.False);
            Assert.That(chars.Capacity, Is.EqualTo(5000));
            var scratch = buffers.RentScratch();
            var document = buffers.RentDocument();

            // A capture's worth of use, then everything goes back.
            Fill(snapshot, new Random(1), 500);
            var scene = snapshot.Scene;
            for (var i = 0; i < 700; i++) scene.AddObject(i, SceneObjectKind.Mesh, 0, 0, new float[16], 0, 0, 0, 1, 1, 1);
            ManagedViewSnapshotJson.Write(snapshot, chars, scratch, null, out _, out _, new ManagedViewWriteOptions());
            ManagedViewSceneBuilder.Build(Scene(50), null, document);
            buffers.Return(chars);
            buffers.Return(scratch);
            buffers.Return(document);
            buffers.Return(snapshot);
            Assert.That(snapshot.Count, Is.EqualTo(0), "given back empty");
            Assert.That(snapshot.Scene, Is.Null);
            Assert.That(scene.ObjectCount, Is.EqualTo(0));
            Assert.That(document.Objects.Count, Is.EqualTo(0));
            Assert.That(buffers.KeptBytes, Is.GreaterThan(0));
            Assert.That(buffers.KeptBytes, Is.LessThanOrEqualTo(ManagedViewBuffers.MaxKeptBytes));

            // The next capture gets the same objects when they are big enough.
            Assert.That(buffers.RentSnapshot(512), Is.SameAs(snapshot));
            Assert.That(buffers.RentSnapshot(512), Is.Not.SameAs(snapshot), "one of each: it is taken");
            Assert.That(buffers.RentScene(), Is.SameAs(scene), "the scene before held 700 objects: its 1024 rows are enough for 787");
            var again = buffers.RentChars(4000, out reused);
            Assert.That(again, Is.SameAs(chars));
            Assert.That(reused, Is.True);
            Assert.That(again.Length, Is.EqualTo(0), "handed out empty");
            Assert.That(buffers.RentScratch(), Is.SameAs(scratch));
            Assert.That(buffers.RentDocument(), Is.SameAs(document));
            Assert.That(buffers.KeptBytes, Is.EqualTo(0), "everything is out");

            // A little under what is asked (up to an eighth): used as it is, a capture of a few more nodes keeps the buffer.
            buffers.Return(chars);
            var near = buffers.RentChars(chars.Capacity + chars.Capacity / 10, out reused);
            Assert.That(near, Is.SameAs(chars));
            Assert.That(reused, Is.True);

            // Too small for what is asked: a new one of that size, and the small one is let go.
            buffers.Return(chars);
            var asked = chars.Capacity + chars.Capacity / 4;
            var bigger = buffers.RentChars(asked, out reused);
            Assert.That(bigger, Is.Not.SameAs(chars));
            Assert.That(reused, Is.False);
            Assert.That(bigger.Capacity, Is.EqualTo(asked));
            Assert.That(buffers.KeptBytes, Is.EqualTo(0));
            buffers.Return(snapshot);
            Assert.That(buffers.RentSnapshot(snapshot.Capacity + 1).Capacity, Is.EqualTo(snapshot.Capacity + 1));
            Assert.That(buffers.KeptBytes, Is.EqualTo(0));

            // Nulls are nothing.
            buffers.Return((ManagedViewSnapshot)null);
            buffers.Return((JsonCharBuffer)null);
            buffers.Return((ManagedViewWriteScratch)null);
            buffers.Return((ManagedViewSceneDocument)null);
            Assert.That(buffers.KeptBytes, Is.EqualTo(0));
        }

        [Test]
        public void ArraysBeyondTheLimitsAreNotKept()
        {
            var buffers = new ManagedViewBuffers();
            buffers.Return(new JsonCharBuffer(ManagedViewBuffers.MaxKeptChars + 1));
            Assert.That(buffers.KeptBytes, Is.EqualTo(0));
            buffers.Return(new JsonCharBuffer(ManagedViewBuffers.MaxKeptChars));
            Assert.That(buffers.KeptBytes, Is.EqualTo(ManagedViewBuffers.MaxKeptChars * 2L));

            buffers = new ManagedViewBuffers();
            buffers.Return(new ManagedViewSnapshot(ManagedViewBuffers.MaxKeptNodes + 1));
            Assert.That(buffers.KeptBytes, Is.EqualTo(0));
            var atLimit = new ManagedViewSnapshot(ManagedViewBuffers.MaxKeptNodes);
            buffers.Return(atLimit);
            Assert.That(buffers.KeptBytes, Is.EqualTo(atLimit.AllocatedBytes));
            buffers = new ManagedViewBuffers();

            // A snapshot within the node limit whose component names outgrew two a slot is not kept either.
            var wide = new ManagedViewSnapshot(ManagedViewBuffers.MaxKeptNodes);
            wide.Add(ManagedViewSnapshot.NoParent, 0, null, "UnityPlayer", null);
            for (var i = 1; i < ManagedViewBuffers.MaxKeptNodes; i++)
            {
                var node = wide.Add(0, i, null, "Node", null);
                for (var k = 0; k < 8; k++) wide.AddComponent(node, "C");
            }

            buffers.Return(wide);
            Assert.That(buffers.KeptBytes, Is.EqualTo(0));

            var bigScene = new ManagedViewSnapshot(8) { Scene = new ManagedViewSceneSnapshot(ManagedViewBuffers.MaxKeptSceneObjects + 1) };
            buffers.Return(bigScene);
            Assert.That(buffers.KeptBytes, Is.EqualTo(bigScene.AllocatedBytes), "the snapshot is kept, its oversized scene is not");
            Assert.That(buffers.RentScene().ObjectCapacity, Is.EqualTo(ManagedViewSceneSnapshot.MinObjectCapacity));
            buffers = new ManagedViewBuffers();

            var scratch = new ManagedViewWriteScratch();
            ManagedViewSnapshotJson.Write(Filled(ManagedViewBuffers.MaxKeptNodes + 10), new JsonCharBuffer(), scratch, null, out _, out _, null);
            buffers.Return(scratch);
            Assert.That(buffers.KeptBytes, Is.EqualTo(0));

            var document = ManagedViewSceneBuilder.Build(Scene(ManagedViewBuffers.MaxKeptSceneObjects + 1));
            buffers.Return(document);
            Assert.That(buffers.KeptBytes, Is.EqualTo(0));

            // Everything at its limit is what MaxKeptBytes says, about 1.1 MB.
            Assert.That(ManagedViewBuffers.MaxKeptBytes, Is.InRange(1000000L, 1150000L));
        }

        [Test]
        public void TheNextSceneStartsAtTheSizeOfTheOneGivenBack()
        {
            var buffers = new ManagedViewBuffers();
            var snapshot = new ManagedViewSnapshot(8) { Scene = new ManagedViewSceneSnapshot() };
            for (var i = 0; i < 4000; i++) snapshot.Scene.AddObject(i, SceneObjectKind.Mesh, 0, 0, new float[16], 0, 0, 0, 1, 1, 1);
            Assert.That(snapshot.Scene.ObjectCapacity, Is.EqualTo(4096), "grown by doubling from 256");
            buffers.Return(snapshot);
            // Too big to keep, but its count is remembered: the next scene's rows are allocated once, at 4000 plus an eighth.
            Assert.That(buffers.RentScene().ObjectCapacity, Is.EqualTo(4500));
            // A capture without a scene in between does not forget it.
            buffers.Return(new ManagedViewSnapshot(8));
            Assert.That(buffers.RentScene().ObjectCapacity, Is.EqualTo(4500));
            buffers.Return(new ManagedViewSnapshot(8) { Scene = new ManagedViewSceneSnapshot() });
            Assert.That(buffers.RentScene().ObjectCapacity, Is.EqualTo(ManagedViewSceneSnapshot.MinObjectCapacity), "an empty scene since: back to the minimum");
        }

        [Test]
        public void DropLetsGoOfEverythingAndTheIdleDropOnlyWhenNothingMoved()
        {
            var buffers = new ManagedViewBuffers();
            Action fill = () =>
            {
                buffers.Return(new JsonCharBuffer(1000));
                buffers.Return(new ManagedViewWriteScratch());
                buffers.Return(new ManagedViewSceneDocument());
                buffers.Return(new ManagedViewSnapshot(600) { Scene = new ManagedViewSceneSnapshot() });
            };
            fill();
            Assert.That(buffers.KeptBytes, Is.GreaterThan(0));
            buffers.Drop();
            Assert.That(buffers.KeptBytes, Is.EqualTo(0));

            Action take = () =>
            {
                buffers.RentSnapshot(8);
                buffers.RentScene();
                buffers.RentChars(8, out _);
                buffers.RentScratch();
                buffers.RentDocument();
            };
            take();
            fill();
            var uses = buffers.Uses;
            buffers.Return(buffers.RentChars(10, out _)); // another capture came
            Assert.That(buffers.DropIfIdle(uses), Is.False, "used since: kept");
            Assert.That(buffers.KeptBytes, Is.GreaterThan(0));
            Assert.That(buffers.DropIfIdle(buffers.Uses), Is.True);
            Assert.That(buffers.KeptBytes, Is.EqualTo(0));
        }

        [Test]
        public void WhatACaptureHeldWhileMemoryRanLowIsNotKeptWhenItComesBack()
        {
            // Application.lowMemory in the middle of a capture: the worker gives its arrays back a moment later. They must not sit in the
            // pool again as if nothing had happened; the capture after that allocates its own and those are kept as usual.
            var buffers = new ManagedViewBuffers();
            var snapshot = buffers.RentSnapshot(600);
            snapshot.Scene = buffers.RentScene();
            var chars = buffers.RentChars(1000, out _);
            var scratch = buffers.RentScratch();
            var document = buffers.RentDocument();
            buffers.Drop();
            buffers.Return(chars);
            buffers.Return(scratch);
            buffers.Return(document);
            buffers.Return(snapshot);
            Assert.That(buffers.KeptBytes, Is.EqualTo(0), "taken before the drop: let go");

            var next = buffers.RentSnapshot(600);
            Assert.That(next, Is.Not.SameAs(snapshot));
            next.Scene = buffers.RentScene();
            var nextChars = buffers.RentChars(1000, out var reused);
            Assert.That(reused, Is.False);
            Assert.That(nextChars, Is.Not.SameAs(chars));
            var nextScratch = buffers.RentScratch();
            var nextDocument = buffers.RentDocument();
            buffers.Return(nextChars);
            buffers.Return(nextScratch);
            buffers.Return(nextDocument);
            buffers.Return(next);
            Assert.That(buffers.KeptBytes, Is.GreaterThan(0), "taken after it: kept");
            Assert.That(buffers.RentSnapshot(8), Is.SameAs(next));
        }

        [Test]
        public void ALateCaptureThatCameBackAfterANewerOneTookArraysIsStillLetGo()
        {
            // Capture A is late (its worker is still running), memory runs low, capture B takes arrays in the new generation, then A gives
            // its arrays back: they were taken before the drop, whatever B took since.
            var buffers = new ManagedViewBuffers();
            var a = buffers.RentChars(1000, out _);
            var aScratch = buffers.RentScratch();
            var aDocument = buffers.RentDocument();
            var aSnapshot = buffers.RentSnapshot(600);
            aSnapshot.Scene = buffers.RentScene();
            buffers.Drop();
            var b = buffers.RentChars(1000, out _);
            var bScratch = buffers.RentScratch();
            var bDocument = buffers.RentDocument();
            var bSnapshot = buffers.RentSnapshot(600);
            bSnapshot.Scene = buffers.RentScene();
            buffers.Return(a);
            buffers.Return(aScratch);
            buffers.Return(aDocument);
            buffers.Return(aSnapshot);
            Assert.That(buffers.KeptBytes, Is.EqualTo(0), "A's were taken before the drop");
            buffers.Return(b);
            buffers.Return(bScratch);
            buffers.Return(bDocument);
            buffers.Return(bSnapshot);
            Assert.That(buffers.KeptBytes, Is.GreaterThan(0), "B's are kept");
            Assert.That(buffers.RentChars(10, out var reused), Is.SameAs(b));
            Assert.That(reused, Is.True);
            Assert.That(buffers.RentSnapshot(8), Is.SameAs(bSnapshot));
        }

        [Test]
        public void AKeptBufferHoldsNothingOfTheReplyItWasUsedFor()
        {
            var buffers = new ManagedViewBuffers();
            var chars = buffers.RentChars(4000, out _);
            var json = ManagedViewSnapshotJson.Write(Filled(20, names: true), chars, new ManagedViewWriteScratch(), null, out _, out _, new ManagedViewWriteOptions());
            Assert.That(json, Does.Contain("Object 7"));
            Assert.That(new string(chars.Chars, 0, chars.Length), Is.EqualTo(json));
            buffers.Return(chars);
            Assert.That(chars.Length, Is.EqualTo(0));
            foreach (var c in chars.Chars) if (c != 0) Assert.Fail("a kept buffer still holds text of the reply (an object's name must not outlive it)");
            Assert.That(buffers.RentChars(100, out var reused), Is.SameAs(chars));
            Assert.That(reused, Is.True);
        }

        // ---- the engine's worker ----

        sealed class Source : IManagedViewSource
        {
            public ManagedViewSnapshot Snap;
            public ManagedViewSnapshot Snapshot => Snap;
            public bool Step(Func<bool> sliceExpired) => true;
            public void Abandon() { }
        }

        sealed class Timer : IDisposable
        {
            public double Delay;
            public Action Action;
            public bool Disposed;
            public void Dispose() => Disposed = true;
        }

        sealed class Rig
        {
            public double Now = 1000;
            public readonly List<Action> Worker = new List<Action>();
            public readonly List<Timer> Timers = new List<Timer>();
            public readonly List<ManagedViewCaptureStats> Stats = new List<ManagedViewCaptureStats>();
            public readonly List<string> Replies = new List<string>();
            public readonly ManagedViewBuffers Buffers;
            public readonly ManagedViewCaptureEngine Engine;
            public Func<ManagedViewSnapshot> Fill;
            public ManagedViewSnapshot Last;
            public Action OnClock; // called at every read of the clock (the engine reads it at each deadline check)

            public Rig(bool withBuffers = true)
            {
                Buffers = withBuffers ? new ManagedViewBuffers() : null;
                Engine = new ManagedViewCaptureEngine(
                    () => { OnClock?.Invoke(); return Now; }, Worker.Add,
                    (delay, action) => { var t = new Timer { Delay = delay, Action = action }; Timers.Add(t); return t; },
                    budget => new Source { Snap = Last = Fill() }, s => { }, () => 1.0, Stats.Add, Buffers);
            }

            public void Ask(SceneGraphCapture level = SceneGraphCapture.Scene)
            {
                Engine.Submit(new ManagedViewRequests.Once(Replies.Add), Now, () => 1f, false, level);
                Engine.Pump();
            }

            public void RunWorker()
            {
                var work = Worker.ToArray();
                Worker.Clear();
                foreach (var w in work) w();
                Engine.Pump();
            }

            public void Capture(SceneGraphCapture level = SceneGraphCapture.Scene)
            {
                Ask(level);
                RunWorker();
            }
        }

        // What the walker does at its start: the snapshot and the scene's rows come from the buffers.
        static ManagedViewSnapshot Rented(ManagedViewBuffers buffers, int nodes, int sceneObjects, bool names = false)
        {
            var filled = Filled(nodes, names);
            var s = buffers == null ? new ManagedViewSnapshot(filled.Count) : buffers.RentSnapshot(filled.Count);
            Assert.That(s.Count, Is.EqualTo(0), "a rented snapshot is empty");
            Copy(filled, s);
            s.EmitNames = names;
            if (sceneObjects >= 0)
            {
                s.Scene = buffers == null ? new ManagedViewSceneSnapshot() : buffers.RentScene();
                Assert.That(s.Scene.ObjectCount + s.Scene.CameraCount, Is.EqualTo(0), "rented rows are empty");
                CopyScene(Scene(sceneObjects), s.Scene);
            }

            return s;
        }

        static void Copy(ManagedViewSnapshot from, ManagedViewSnapshot to)
        {
            for (var i = 0; i < from.Count; i++)
            {
                var node = to.Add(from.Parents[i], from.Ids[i], from.IdTexts[i], from.ClassNames[i], from.Names[i]);
                for (var k = 0; k < from.ComponentCounts[i]; k++) to.AddComponent(node, from.ComponentNames[from.ComponentStarts[i] + k]);
                if (from.HasBoundsFlags[i]) to.SetBounds(node, from.Boxes[i * 4], from.Boxes[i * 4 + 1], from.Boxes[i * 4 + 2], from.Boxes[i * 4 + 3]);
                if (from.TruncatedFlags[i]) to.SetTruncated(node);
            }
        }

        static void CopyScene(ManagedViewSceneSnapshot from, ManagedViewSceneSnapshot to)
        {
            to.Seen = from.Seen; to.Frame = from.Frame; to.TimeScale = from.TimeScale; to.LayerNames = from.LayerNames;
            for (var i = 0; i < from.CameraCount; i++)
            {
                var pose = new float[7]; var view = new float[16]; var projection = new float[16];
                for (var k = 0; k < 7; k++) pose[k] = from.CameraPose(i, k);
                for (var k = 0; k < 16; k++) { view[k] = from.CameraView(i, k); projection[k] = from.CameraProjection(i, k); }
                to.AddCamera(from.CameraId(i), pose, view, projection, from.CameraScalar(i, 0), from.CameraScalar(i, 1), from.CameraScalar(i, 2),
                    new[] { from.CameraScalar(i, 3), from.CameraScalar(i, 4), from.CameraScalar(i, 5), from.CameraScalar(i, 6) }, from.CameraMask(i),
                    from.CameraIsMain(i), from.CameraRendersToTexture(i), from.CameraIsOrthographic(i));
            }

            var matrix = new float[16];
            for (var i = 0; i < from.ObjectCount; i++)
            {
                for (var k = 0; k < 12; k++) matrix[k] = from.ObjectMatrix(i, k);
                to.AddObject(from.ObjectId(i), from.ObjectKind(i), from.ObjectLayer(i), from.ObjectCamera(i), matrix,
                    from.ObjectBox(i, 0), from.ObjectBox(i, 1), from.ObjectBox(i, 2), from.ObjectBox(i, 3), from.ObjectBox(i, 4), from.ObjectBox(i, 5));
            }
        }

        static string Reference(int nodes, int sceneObjects, bool names = false)
        {
            var options = new ManagedViewWriteOptions { EmitNames = names, Formatted = true };
            if (sceneObjects >= 0) options.Scene = ManagedViewSceneBuilder.Build(Scene(sceneObjects));
            return ManagedViewTreeJson.Write(Filled(nodes, names).ToTree(), null, 0, 1f, null, out _, out _, options);
        }

        [Test]
        public void CaptureAfterCaptureUsesTheSameArraysAndGivesTheSameReplies()
        {
            var rig = new Rig();
            var shapes = new[] { (300, 40, false), (900, 200, true), (20, -1, false), (900, 0, false), (5, 3, true), (1000, 300, false), (300, 40, false) };
            for (var round = 0; round < shapes.Length; round++)
            {
                var (nodes, sceneObjects, names) = shapes[round];
                rig.Fill = () => Rented(rig.Buffers, nodes, sceneObjects, names);
                rig.Capture(names ? SceneGraphCapture.SceneWithNames : SceneGraphCapture.Scene);
                Assert.That(rig.Replies.Count, Is.EqualTo(round + 1));
                Assert.That(rig.Replies[round], Is.EqualTo(Reference(nodes, sceneObjects, names)), "capture " + round);
                Assert.That(rig.Stats[round].Outcome, Is.EqualTo("reply"));
                Assert.That(rig.Stats[round].Nodes, Is.EqualTo(nodes + 2));
                Assert.That(rig.Stats[round].Scene, Is.EqualTo(sceneObjects >= 0));
                Assert.That(rig.Last.Count, Is.EqualTo(0), "the snapshot went back to the buffers, emptied");
            }

            Assert.That(rig.Stats[1].BufferReused, Is.False, "a bigger reply than the kept buffer holds: a new one");
            Assert.That(rig.Stats[2].BufferReused, Is.True);
            Assert.That(rig.Stats[6].BufferReused, Is.True);
            Assert.That(rig.Stats[6].BufferCapacity, Is.GreaterThanOrEqualTo(rig.Stats[6].BufferEstimate));
            Assert.That(rig.Buffers.KeptBytes, Is.InRange(1L, ManagedViewBuffers.MaxKeptBytes));
        }

        [Test]
        public void WithoutBuffersTheEngineLeavesTheSnapshotAlone()
        {
            var rig = new Rig(withBuffers: false);
            rig.Fill = () => Rented(null, 100, 10);
            rig.Capture();
            Assert.That(rig.Replies[0], Is.EqualTo(Reference(100, 10)));
            Assert.That(rig.Last.Count, Is.EqualTo(102), "nobody emptied it");
            Assert.That(rig.Stats[0].BufferReused, Is.False);
            Assert.That(rig.Timers.Count, Is.EqualTo(1), "only the reply timer: nothing to drop later");
        }

        [Test]
        public void ACaptureOfABigSceneKeepsNothingBeyondTheLimits()
        {
            var rig = new Rig();
            rig.Fill = () => Rented(rig.Buffers, ManagedViewBudget.DefaultMaxNodes - 2, 3000);
            rig.Capture();
            Assert.That(rig.Replies[0], Is.EqualTo(Reference(ManagedViewBudget.DefaultMaxNodes - 2, 3000)));
            // Only the pieces that are small whatever the scene: here nothing but an empty scene document's worth.
            Assert.That(rig.Buffers.KeptBytes, Is.EqualTo(0), "8000 nodes, 1.4 MB of reply and 3000 scene rows are all beyond what is kept");
            rig.Capture();
            Assert.That(rig.Stats[1].BufferReused, Is.False);
            Assert.That(rig.Replies[1], Is.EqualTo(rig.Replies[0]));
        }

        [Test]
        public void TheKeptArraysAreDroppedWhenNoCaptureComesForAWhile()
        {
            var rig = new Rig();
            rig.Fill = () => Rented(rig.Buffers, 300, 40);
            rig.Capture();
            var drop = rig.Timers[rig.Timers.Count - 1];
            Assert.That(drop.Delay, Is.EqualTo(ManagedViewBuffers.IdleDropMs));
            Assert.That(rig.Buffers.KeptBytes, Is.GreaterThan(0));

            // A second capture inside the window: the first timer is cancelled, and even if it still fires it drops nothing.
            rig.Capture();
            Assert.That(drop.Disposed, Is.True);
            drop.Action();
            Assert.That(rig.Buffers.KeptBytes, Is.GreaterThan(0), "used since that timer was started");
            Assert.That(rig.Stats[1].BufferReused, Is.True);

            var second = rig.Timers[rig.Timers.Count - 1];
            Assert.That(second, Is.Not.SameAs(drop));
            Assert.That(second.Disposed, Is.False);
            second.Action(); // 30 s later, nothing captured since
            Assert.That(rig.Buffers.KeptBytes, Is.EqualTo(0));

            rig.Capture();
            Assert.That(rig.Stats[2].BufferReused, Is.False, "allocated again");
            Assert.That(rig.Replies[2], Is.EqualTo(rig.Replies[0]));
        }

        [Test]
        public void ADropTimerThatFindsTheArraysUsedStartsAnotherUntilTheyAreDropped()
        {
            var rig = new Rig();
            rig.Fill = () => Rented(rig.Buffers, 300, 40);
            rig.Capture();
            var first = rig.Timers[rig.Timers.Count - 1];
            Assert.That(first.Delay, Is.EqualTo(ManagedViewBuffers.IdleDropMs));
            var timersAfterCapture = rig.Timers.Count;

            // A capture that takes a snapshot and never reaches its worker (the app quits, the level changes, the walk throws): nothing
            // starts a new timer for it, and the one that is running finds the arrays used since it was started.
            rig.Ask();
            rig.Engine.Abort();
            rig.Worker.Clear(); // (it never runs)
            Assert.That(rig.Timers.Count, Is.EqualTo(timersAfterCapture + 1), "only that capture's reply timer");
            first.Action();
            Assert.That(rig.Buffers.KeptBytes, Is.GreaterThan(0), "not idle for the whole 30 s: kept for now");
            var second = rig.Timers[rig.Timers.Count - 1];
            Assert.That(rig.Timers.Count, Is.EqualTo(timersAfterCapture + 2), "and another timer watches them");
            Assert.That(second.Delay, Is.EqualTo(ManagedViewBuffers.IdleDropMs));
            Assert.That(second.Disposed, Is.False);

            second.Action();
            Assert.That(rig.Buffers.KeptBytes, Is.EqualTo(0), "nothing used them since: dropped");
            Assert.That(rig.Timers.Count, Is.EqualTo(timersAfterCapture + 2), "nothing is kept, so nothing is watched");

            // A stale timer (one a newer capture's timer replaced, still firing) changes nothing either way.
            rig.Capture();
            var third = rig.Timers[rig.Timers.Count - 1];
            first.Action();
            Assert.That(rig.Buffers.KeptBytes, Is.GreaterThan(0));
            var fourth = rig.Timers[rig.Timers.Count - 1];
            Assert.That(fourth, Is.Not.SameAs(third), "the stale timer put a new one in place of the capture's");
            Assert.That(third.Disposed, Is.True);
            fourth.Action();
            Assert.That(rig.Buffers.KeptBytes, Is.EqualTo(0), "which drops them when its 30 s pass without a capture");
        }

        [Test]
        public void LowMemoryDuringACaptureKeepsNothingOfIt()
        {
            var rig = new Rig();
            rig.Fill = () => Rented(rig.Buffers, 300, 40);
            rig.Capture();
            Assert.That(rig.Buffers.KeptBytes, Is.GreaterThan(0));
            rig.Ask();                 // the walk took the kept snapshot and handed it to the worker
            var running = rig.Last;
            var runningScene = running.Scene;
            rig.Buffers.Drop();        // Application.lowMemory
            Assert.That(rig.Buffers.KeptBytes, Is.EqualTo(0));
            rig.RunWorker();           // the worker writes the reply and gives everything back
            Assert.That(rig.Replies[1], Is.EqualTo(rig.Replies[0]));
            // (what the worker took after the drop, the reply's buffer and scratch, is its own new allocation and is kept as usual)
            Assert.That(rig.Buffers.RentSnapshot(8), Is.Not.SameAs(running), "the snapshot of the capture that was running is let go");
            Assert.That(rig.Buffers.RentScene(), Is.Not.SameAs(runningScene), "and so are its scene rows");
            rig.Capture();
            Assert.That(rig.Buffers.KeptBytes, Is.GreaterThan(0), "the next capture's are kept as usual");
        }

        [Test]
        public void ReplyTimersOnTheirOwnThreadsNeverGiveATornOrForeignReply()
        {
            // Real threads: the worker on the pool, and the reply timer fired from another pool thread a random moment later, capture
            // after capture without a pause, so a timer may be closing the tree's text while its worker finishes, gives the buffer back
            // and the next capture's worker writes into it. Every capture gets exactly one reply, and it is the whole reply, the finished
            // tree, or null: never a mix, never text of another capture (the captures alternate between two scenes).
            var buffers = new ManagedViewBuffers();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var random = new Random(17);
            var timers = new List<System.Threading.Timer>();
            ManagedViewCaptureEngine engine = null;
            Func<ManagedViewSnapshot> fill = null;
            engine = new ManagedViewCaptureEngine(
                () => clock.Elapsed.TotalMilliseconds,
                work => System.Threading.ThreadPool.QueueUserWorkItem(_ => work()),
                (delay, action) =>
                {
                    // The reply timer (400 ms asked) fires within 3 ms instead; the 30 s drop timer fires within 20 ms.
                    int due;
                    lock (random) due = delay > 1000 ? random.Next(0, 20) : random.Next(0, 4);
                    var timer = new System.Threading.Timer(_ => action(), null, due, System.Threading.Timeout.Infinite);
                    lock (timers) timers.Add(timer);
                    return timer;
                },
                budget => new Source { Snap = fill() }, s => { }, () => 1000.0, stats => { }, buffers);

            var shapes = new[] { (260, 700), (410, 150) };
            var whole = new[] { Reference(260, 700), Reference(410, 150) };
            var treeOnly = new[]
            {
                ManagedViewSnapshotJson.Write(Filled(260), new ManagedViewWriteOptions { EmitNames = false }),
                ManagedViewSnapshotJson.Write(Filled(410), new ManagedViewWriteOptions { EmitNames = false }),
            };
            int wholes = 0, trees = 0, nulls = 0;
            for (var round = 0; round < 400; round++)
            {
                var which = round % 2;
                fill = () => Rented(buffers, shapes[which].Item1, shapes[which].Item2);
                var replies = new List<string>();
                using (var replied = new System.Threading.ManualResetEventSlim())
                {
                    engine.Submit(new ManagedViewRequests.Once(json => { lock (replies) replies.Add(json); replied.Set(); }), clock.Elapsed.TotalMilliseconds, () => 1f, false, SceneGraphCapture.Scene);
                    engine.Pump();
                    Assert.That(replied.Wait(5000), Is.True, "round " + round + ": no reply");
                }

                string reply;
                lock (replies)
                {
                    Assert.That(replies.Count, Is.EqualTo(1), "round " + round);
                    reply = replies[0];
                }

                if (reply == null) nulls++;
                else if (reply == whole[which]) wholes++;
                else if (reply == treeOnly[which]) trees++;
                else Assert.Fail("round " + round + ": a reply of " + reply.Length + " characters that is neither the whole reply (" + whole[which].Length + ") nor the finished tree (" + treeOnly[which].Length + ")");
                engine.Pump(); // (the settled capture is let go, as the next frame would)
            }

            System.Threading.Thread.Sleep(50);
            lock (timers) foreach (var t in timers) t.Dispose();
            Assert.That(wholes + trees + nulls, Is.EqualTo(400));
            Assert.That(wholes, Is.GreaterThan(0), "some workers beat their timer");
            TestContext.Progress.WriteLine("reply timers on their own threads: " + wholes + " whole, " + trees + " tree only, " + nulls + " null");
        }

        [Test]
        public void TheTimerAnswersTheFinishedTreeWhileTheSceneIsStillBeingWritten()
        {
            var treeOnly = ManagedViewSnapshotJson.Write(Filled(300), new ManagedViewWriteOptions { EmitNames = false }); // (the default level sends no names)
            var whole = Reference(300, 2000);
            Assert.That(whole, Is.Not.EqualTo(treeOnly));

            // The worker reads the clock at every deadline check: while it writes the tree, when the tree is written (it publishes the tree
            // there), and while it builds and writes the scene. The reply timer is fired at each of those reads in turn, as it would fire
            // on its own thread at any moment of the write. Before the tree is finished there is nothing to answer with (null); from then
            // until the worker replies it answers with the finished tree; after that the worker's reply stands. Never anything else, and
            // the buffer the worker goes on writing the scene into is whole for the capture after.
            int nulls = 0, trees = 0, wholes = 0;
            for (var at = 1; ; at++)
            {
                var rig = new Rig();
                rig.Fill = () => Rented(rig.Buffers, 300, 2000);
                rig.Ask();
                var deadline = rig.Timers[0];
                Assert.That(deadline.Delay, Is.EqualTo(ManagedViewRequests.ReplyDeadlineMs));
                var reads = 0;
                var fired = false;
                rig.OnClock = () =>
                {
                    if (fired || ++reads < at) return;
                    fired = true;
                    deadline.Action();
                };
                rig.RunWorker();
                rig.OnClock = null;
                Assert.That(rig.Replies.Count, Is.EqualTo(1), "one reply, timer at clock read " + at);
                Assert.That(rig.Stats.Count, Is.EqualTo(1));
                if (!fired)
                {
                    Assert.That(rig.Replies[0], Is.EqualTo(whole), "the timer never fired: the worker's reply");
                    break;
                }

                var reply = rig.Replies[0];
                if (reply == null)
                {
                    Assert.That(trees + wholes, Is.EqualTo(0), "null only before the tree is finished (read " + at + ")");
                    Assert.That(rig.Stats[0].Outcome, Is.EqualTo("deadline"));
                    nulls++;
                }
                else if (reply == treeOnly)
                {
                    Assert.That(wholes, Is.EqualTo(0), "the tree only before the worker replied (read " + at + ")");
                    Assert.That(rig.Stats[0].Outcome, Is.EqualTo("reply"));
                    Assert.That(rig.Stats[0].Scene, Is.False, "the reply that won carries no scene");
                    trees++;
                }
                else
                {
                    Assert.That(reply, Is.EqualTo(whole), "read " + at);
                    wholes++;
                }

                // Whatever the timer did, the worker gave its arrays back in order: the next capture is whole.
                rig.Capture();
                Assert.That(rig.Replies[1], Is.EqualTo(whole), "the capture after a timer at read " + at);
                Assert.That(rig.Stats[1].Scene, Is.True);
            }

            Assert.That(nulls, Is.GreaterThan(5), "the timer was tried while the tree was written");
            Assert.That(trees, Is.GreaterThan(5), "and while the scene was built and written");
        }

        [Test]
        public void ATimerThatFiresBeforeTheTreeIsWrittenAnswersNull()
        {
            var rig = new Rig();
            rig.Fill = () => Rented(rig.Buffers, 300, 50);
            rig.Ask();
            rig.Timers[0].Action(); // 400 ms and the worker has not started
            Assert.That(rig.Replies.Count, Is.EqualTo(1));
            Assert.That(rig.Replies[0], Is.Null);
            Assert.That(rig.Stats[0].Outcome, Is.EqualTo("deadline"));
            // The worker finds the capture settled: it writes nothing, and the snapshot it was handed still goes back.
            var handed = rig.Last;
            rig.RunWorker();
            Assert.That(rig.Replies.Count, Is.EqualTo(1));
            Assert.That(handed.Count, Is.EqualTo(0));
            Assert.That(rig.Buffers.RentSnapshot(8), Is.SameAs(handed));
        }

        [Test]
        public void TheWriterCheckComparesEveryReplyWithTheReferenceWriter()
        {
            var rig = new Rig();
            Assert.That(rig.Engine.CheckWriter, Is.False, "off unless a measurement turns it on");
            rig.Fill = () => Rented(rig.Buffers, 400, 120, names: true);
            rig.Capture(SceneGraphCapture.SceneWithNames);
            Assert.That(rig.Engine.WriterChecks, Is.EqualTo(0));

            rig.Engine.CheckWriter = true;
            rig.Capture(SceneGraphCapture.SceneWithNames);
            rig.Fill = () => Rented(rig.Buffers, 50, -1);
            rig.Capture(SceneGraphCapture.Structure);
            rig.Fill = () => Rented(rig.Buffers, 3000, 2500);
            rig.Capture();
            Assert.That(rig.Engine.WriterChecks, Is.EqualTo(3));
            Assert.That(rig.Engine.WriterMismatches, Is.EqualTo(0));
            Assert.That(rig.Engine.WriterMismatch, Is.Null);
            Assert.That(rig.Replies[3], Is.EqualTo(Reference(3000, 2500)));

            // A write that met a deadline is not compared: the reference writer is not timed.
            rig.Fill = () => Rented(rig.Buffers, 400, 120);
            rig.Ask();
            rig.Now += ManagedViewRequests.WriteDeadlineMs + 1;
            rig.RunWorker();
            Assert.That(rig.Stats[4].Cut, Is.True);
            Assert.That(rig.Engine.WriterChecks, Is.EqualTo(3));
        }

        [Test]
        public void TheStatisticsSayWhenTheWorkerWasHandedTheSnapshotAndHowLongTheReplyCallTook()
        {
            var rig = new Rig();
            rig.Fill = () => Rented(rig.Buffers, 100, 10);
            rig.Engine.Submit(new ManagedViewRequests.Once(json => { rig.Now += 7; rig.Replies.Add(json); }), rig.Now, () => 1f, false, SceneGraphCapture.Scene);
            rig.Now += 20;
            rig.Engine.Pump();   // the walk ends 20 ms after the request: handed to the worker
            rig.Now += 15;       // the pool takes 15 ms to start it
            rig.RunWorker();
            var st = rig.Stats[0];
            Assert.That(st.HandOffMs, Is.EqualTo(20));
            Assert.That(st.WorkerStartMs, Is.EqualTo(35));
            Assert.That(st.ReplyCallMs, Is.EqualTo(7), "the time inside the reply callback (the JNI call on Android)");
            Assert.That(st.TotalMs, Is.EqualTo(42), "and it is part of the total");
            Assert.That(st.BufferEstimate, Is.GreaterThan(st.Chars));
            Assert.That(st.BufferCapacity, Is.EqualTo(st.BufferEstimate), "a new buffer of the estimated size, which the reply did not outgrow");
        }

        [Test]
        public void TheWarmUpIsSmall()
        {
            // It runs on a pool thread at every launch with the view hierarchy on, in a game that may be short of memory: what it
            // allocates is garbage of a few tens of KB, and it keeps nothing.
            ManagedViewWarmUp.Run(); // (the first run also loads the code)
            var before = GC.GetAllocatedBytesForCurrentThread();
            ManagedViewWarmUp.Run();
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            TestContext.Progress.WriteLine("warm-up allocates " + allocated + " bytes");
            Assert.That(allocated, Is.LessThan(256 * 1024));
        }

        [Test]
        public void TheWarmUpWritesAWholeReplyThroughEveryPartOfTheWriter()
        {
            var json = ManagedViewWarmUp.Write();
            Assert.That(ManagedViewWarmUp.Run(), Is.EqualTo(json.Length));
            var root = JsonDocument.Parse(json).RootElement;
            int nodes = 0, named = 0, withComponents = 0, withBounds = 0, truncated = 0, withoutLabels = 0;
            Action<JsonElement> count = null;
            count = e =>
            {
                nodes++;
                if (e.TryGetProperty("bounds", out _)) withBounds++;
                if (e.TryGetProperty("truncated", out _)) truncated++;
                if (e.TryGetProperty("options", out var o))
                {
                    if (o.TryGetProperty("name", out _)) named++;
                    if (o.TryGetProperty("components", out _)) withComponents++;
                }
                else withoutLabels++;
                if (e.TryGetProperty("subitems", out var kids)) foreach (var k in kids.EnumerateArray()) count(k);
            };
            count(root);
            Assert.That(nodes, Is.EqualTo(48));
            Assert.That(named, Is.GreaterThan(10), "names (the escaping path too: some have quotes)");
            Assert.That(json, Does.Contain("Say \\\"hi\\\""));
            Assert.That(withComponents, Is.GreaterThan(10), "component lists of one and of two names");
            Assert.That(json, Does.Contain("\"components\":\"MeshFilter,MeshRenderer\""));
            Assert.That(withBounds, Is.GreaterThan(10));
            Assert.That(truncated, Is.EqualTo(1));
            Assert.That(withoutLabels, Is.GreaterThan(1), "nodes under the secure rectangle lose their labels (the overlap test runs)");
            var scene = root.GetProperty("scene");
            Assert.That(scene.GetProperty("objects").GetArrayLength(), Is.EqualTo(24), "every box is in front of the camera");
            Assert.That(scene.GetProperty("cameras").GetArrayLength(), Is.EqualTo(1));
            Assert.That(json, Does.Contain("\"rotation\":["));
            // (the warm-up runs the code a capture runs, not a variant of it; the writer itself is compared with the reference by the tests above)
            Assert.That(json.Length, Is.GreaterThan(4000));
        }

        [Test]
        public void TheWalkTakesItsSnapshotFromTheBuffersAndLowMemoryDropsThem()
        {
            // Source-text guard: the engine's worker gives the snapshot back to ManagedViewHierarchy.Buffers when the reply is written, so
            // the walk must take it (and the scene's rows) there, and Application.lowMemory must let go of what is kept.
            var dir = TestContext.CurrentContext.TestDirectory;
            while (dir != null && !System.IO.File.Exists(System.IO.Path.Combine(dir, "package.json"))) dir = System.IO.Path.GetDirectoryName(dir);
            Assert.That(dir, Is.Not.Null, "the package root");
            var source = System.IO.File.ReadAllText(System.IO.Path.Combine(dir, "Runtime", "Internal", "ManagedViewHierarchy.cs"));
            // (loose on purpose: the walk's own code changes often; what must hold is where the snapshot comes from and that it is dropped)
            Assert.That(source, Does.Contain("Finished, Buffers)"), "the engine gives the snapshot back to the same buffers");
            Assert.That(source, Does.Contain("Buffers.RentSnapshot("));
            Assert.That(source, Does.Contain("Buffers.RentScene("));
            Assert.That(source, Does.Not.Contain("new ManagedViewSnapshot("), "a snapshot made apart from the buffers would be given to them all the same");
            Assert.That(source, Does.Not.Contain("new ManagedViewSceneSnapshot("));
            var lowMemory = source.IndexOf("static void OnLowMemory()", StringComparison.Ordinal);
            Assert.That(lowMemory, Is.GreaterThan(0));
            Assert.That(source.Substring(lowMemory, 400), Does.Contain("Buffers.Drop();"));
            // The comparison with the reference writer and the skipped warm-up are the sample's measurement switches: off unless it sets them.
            var diagnostics = System.IO.File.ReadAllText(System.IO.Path.Combine(dir, "Runtime", "Internal", "ManagedViewDiagnostics.cs"));
            Assert.That(diagnostics, Does.Contain("public static volatile bool CheckWriter;"));
            Assert.That(diagnostics, Does.Contain("public static volatile bool SkipWarmUp;"));
        }

        [Test]
        public void TheWorkerAllocatesTheReplyAndNothingPerNode()
        {
            // The bytes the worker thread allocates for one capture, measured as the runtime counts them. With the arrays kept from the
            // capture before, that is the reply string (two bytes a character) and a few small objects; before, a 1500-node capture with a
            // 150-object scene allocated about 1.5 MB here (the node objects, the builder's chunks, the tree-only copy, a string per number).
            var rig = new Rig();
            rig.Fill = () => Rented(rig.Buffers, 1500, 150);
            rig.Capture(); // the first capture allocates the arrays
            for (var round = 0; round < 3; round++)
            {
                rig.Ask();
                var before = GC.GetAllocatedBytesForCurrentThread();
                rig.RunWorker();
                var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                var reply = rig.Replies[rig.Replies.Count - 1];
                Assert.That(rig.Stats[rig.Stats.Count - 1].BufferReused, Is.True);
                // (24 KB for what a capture allocates whatever its size: the options and closures, the scene's camera planes and id set, the statistics)
                Assert.That(allocated, Is.LessThan(reply.Length * 2L + 24576), "round " + round + ": " + allocated + " bytes for a reply of " + reply.Length + " characters");
            }

            // Without kept arrays (a capture beyond their limits): the buffer, the reply, the index arrays and the scene's rows, still nothing per node.
            var big = new Rig(withBuffers: false);
            big.Fill = () => Rented(null, ManagedViewBudget.DefaultMaxNodes - 2, 5000);
            big.Capture();
            big.Ask();
            var start = GC.GetAllocatedBytesForCurrentThread();
            big.RunWorker();
            var total = GC.GetAllocatedBytesForCurrentThread() - start;
            var text = big.Replies[1];
            var stats = big.Stats[1];
            Assert.That(stats.Nodes, Is.EqualTo(ManagedViewBudget.DefaultMaxNodes));
            Assert.That(stats.SceneObjects, Is.EqualTo(5000));
            var expected = text.Length * 2L + stats.BufferCapacity * 2L + stats.Nodes * (long)ManagedViewWriteScratch.BytesPerNode + 5000 * 104L + 16384 * 4L;
            Assert.That(total, Is.LessThan(expected + 65536), total + " bytes for " + text.Length + " characters, 8000 nodes and 5000 scene objects");
            Assert.That(total, Is.LessThan(8700000), "8000 nodes with a 5000-object scene: about 8 MB where it was 15 MB");
        }
    }
}
