using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using Bugsee.Contracts.Options;
using NUnit.Framework;

namespace Bugsee.WrapperPolicy.Tests
{
    /// <summary>
    /// The scene block of the managed view hierarchy (specs: sdk/viewtree-scene). The scenes are built the way Unity hands them over (left-handed, +Y
    /// up, cameras that look along +Z, OpenGL-style projection matrices), with matrices written by an independent implementation here, so the
    /// conversion to the wire's convention is checked against the numbers the spec's handedness fixture prescribes.
    /// </summary>
    public class ManagedViewSceneTests
    {
        // ---- Unity-side matrices, row-major 4x4 ----

        static double[] Rotation(double x, double y, double z, double w) => new[]
        {
            1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w),
            2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w),
            2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y),
        };

        // Unity's Quaternion.Euler(0, degrees, 0): the rotation about +Y, which turns +Z (forward) towards +X (right).
        static double[] AboutY(double degrees) => new[] { 0, Math.Sin(degrees * Math.PI / 360), 0, Math.Cos(degrees * Math.PI / 360) };

        static float[] Trs(double[] q, double tx, double ty, double tz, double sx = 1, double sy = 1, double sz = 1)
        {
            var r = Rotation(q[0], q[1], q[2], q[3]);
            return new[]
            {
                (float)(r[0] * sx), (float)(r[1] * sy), (float)(r[2] * sz), (float)tx,
                (float)(r[3] * sx), (float)(r[4] * sy), (float)(r[5] * sz), (float)ty,
                (float)(r[6] * sx), (float)(r[7] * sy), (float)(r[8] * sz), (float)tz,
                0, 0, 0, 1,
            };
        }

        // worldToCameraMatrix: the inverse of the camera's rigid transform, then Z flipped (the camera space looks along -Z).
        static float[] View(double[] q, double tx, double ty, double tz)
        {
            var r = Rotation(q[0], q[1], q[2], q[3]);
            var inv = new double[12];
            for (var i = 0; i < 3; i++)
            for (var j = 0; j < 3; j++)
                inv[i * 4 + j] = r[j * 3 + i]; // transpose
            for (var i = 0; i < 3; i++) inv[i * 4 + 3] = -(inv[i * 4] * tx + inv[i * 4 + 1] * ty + inv[i * 4 + 2] * tz);
            var m = new float[16];
            for (var i = 0; i < 3; i++)
            for (var j = 0; j < 4; j++)
                m[i * 4 + j] = (float)(inv[i * 4 + j] * (i == 2 ? -1 : 1));
            m[15] = 1;
            return m;
        }

        // Matrix4x4.Perspective(fov, aspect, near, far)
        static float[] Perspective(double fovDegrees, double aspect, double near, double far)
        {
            var t = Math.Tan(fovDegrees * Math.PI / 360);
            var m = new float[16];
            m[0] = (float)(1 / (aspect * t));
            m[5] = (float)(1 / t);
            m[10] = (float)(-(far + near) / (far - near));
            m[11] = (float)(-2 * far * near / (far - near));
            m[14] = -1;
            return m;
        }

        // Matrix4x4.Ortho for a camera whose orthographicSize (half the height) is `half`.
        static float[] Ortho(double half, double aspect, double near, double far)
        {
            var m = new float[16];
            m[0] = (float)(1 / (half * aspect));
            m[5] = (float)(1 / half);
            m[10] = (float)(-2 / (far - near));
            m[11] = (float)(-(far + near) / (far - near));
            m[15] = 1;
            return m;
        }

        static readonly double[] Identity = { 0, 0, 0, 1 };

        static void AddCamera(
            ManagedViewSceneSnapshot s, int id, double[] q, double px, double py, double pz, float[] projection, bool ortho,
            float near, float far, float depth, float[] rect, int mask = -1, bool main = false, bool texture = false)
        {
            var pose = new[] { (float)px, (float)py, (float)pz, (float)q[0], (float)q[1], (float)q[2], (float)q[3] };
            s.AddCamera(id, pose, View(q, px, py, pz), projection, near, far, depth, rect, mask, main, texture, ortho);
        }

        static void AddBox(ManagedViewSceneSnapshot s, int id, float[] matrix, float lx, float ly, float lz, int layer = 0, SceneObjectKind kind = SceneObjectKind.Mesh) =>
            s.AddObject(id, kind, layer, 0, matrix, 0, 0, 0, lx, ly, lz);

        // The handedness fixture of the spec, in Unity's own space: camera 1 at the origin looking along +Z, camera 2 ten metres to the
        // left of box A and five ahead, turned 90 degrees about Y so it looks along +X; box A 1x2x3 five metres ahead and turned 30 degrees
        // about Y (far end to the right); box B a 1 m cube five ahead and two to the right.
        static ManagedViewSceneSnapshot Fixture()
        {
            var s = new ManagedViewSceneSnapshot { Seen = 2, Frame = 77, TimeScale = 1f };
            AddCamera(s, 1, Identity, 0, 0, 0, Perspective(60, 1.0, 0.3, 1000), false, 0.3f, 1000f, 0f, new[] { 0f, 0f, 1f, 1f }, main: true);
            AddCamera(s, 2, AboutY(90), -10, 0, 5, Ortho(2, 1.0, 0.3, 100), true, 0.3f, 100f, 1f, new[] { 0f, 0f, 0.5f, 0.5f });
            AddBox(s, 10, Trs(AboutY(30), 0, 0, 5), 1, 2, 3);
            AddBox(s, 11, Trs(Identity, 2, 0, 5), 1, 1, 1);
            return s;
        }

        static JsonElement SceneOf(ManagedViewSceneSnapshot snapshot, int maxObjects = ManagedViewSceneJson.DefaultMaxObjects, Func<bool> expired = null, int maxChars = ManagedViewSceneJson.DefaultMaxChars)
        {
            var doc = ManagedViewSceneBuilder.Build(snapshot, expired);
            var sb = new JsonCharBuffer().Append("{");
            ManagedViewSceneJson.Write(sb, doc, maxObjects, maxChars, expired, out _, out _);
            sb.Append('}');
            return JsonDocument.Parse(sb.ToString().Replace("{,", "{")).RootElement.GetProperty("scene");
        }

        static double[] Numbers(JsonElement e) => e.EnumerateArray().Select(x => x.GetDouble()).ToArray();

        static JsonElement ById(JsonElement array, string id) => array.EnumerateArray().First(x => x.GetProperty("id").GetString() == id);

        // q and -q are one rotation.
        static void AssertRotation(JsonElement owner, params double[] expected)
        {
            Assert.That(owner.TryGetProperty("rotation", out var r), Is.True, "a rotation is written");
            var q = Numbers(r);
            var sign = Math.Sign(q.Zip(expected, (a, b) => a * b).Sum());
            for (var i = 0; i < 4; i++) Assert.That(q[i] * sign, Is.EqualTo(expected[i]).Within(1e-4), "component " + i);
        }

        static void AssertVec(JsonElement e, params double[] expected)
        {
            var v = Numbers(e);
            for (var i = 0; i < expected.Length; i++) Assert.That(v[i], Is.EqualTo(expected[i]).Within(1e-3), "component " + i);
        }

        // ---- the handedness fixture ----

        [Test]
        public void TheHandednessFixtureEmitsTheValuesTheSpecPrescribes()
        {
            var scene = SceneOf(Fixture());
            Assert.That(scene.GetProperty("version").GetInt32(), Is.EqualTo(1));
            Assert.That(scene.GetProperty("selection").GetString(), Is.EqualTo("visible"));
            var cameras = scene.GetProperty("cameras");
            var objects = scene.GetProperty("objects");

            var cam1 = ById(cameras, "1");
            AssertVec(cam1.GetProperty("position"), 0, 0, 0);
            Assert.That(cam1.TryGetProperty("rotation", out _), Is.False, "no rotation for the identity");
            Assert.That(cam1.GetProperty("projection").GetString(), Is.EqualTo("perspective"));
            Assert.That(cam1.GetProperty("fov_y").GetDouble(), Is.EqualTo(60).Within(1e-3));
            Assert.That(cam1.GetProperty("near").GetDouble(), Is.EqualTo(0.3).Within(1e-4));
            Assert.That(cam1.GetProperty("far").GetDouble(), Is.EqualTo(1000).Within(1e-3));
            Assert.That(cam1.TryGetProperty("viewport", out _), Is.False, "full screen: no viewport");
            Assert.That(cam1.GetProperty("main").GetBoolean(), Is.True);
            Assert.That(cam1.GetProperty("target").GetString(), Is.EqualTo("screen"));

            var cam2 = ById(cameras, "2");
            AssertVec(cam2.GetProperty("position"), -10, 0, -5);
            AssertRotation(cam2, 0, -0.7071, 0, 0.7071);
            Assert.That(cam2.GetProperty("projection").GetString(), Is.EqualTo("orthographic"));
            Assert.That(cam2.GetProperty("ortho_height").GetDouble(), Is.EqualTo(4).Within(1e-3));
            AssertVec(cam2.GetProperty("viewport"), 0, 0.5, 0.5, 0.5);
            Assert.That(cam2.TryGetProperty("main", out _), Is.False);

            var a = ById(objects, "10");
            AssertVec(a.GetProperty("center"), 0, 0, -5);
            AssertRotation(a, 0, -0.2588, 0, 0.9659);
            AssertVec(a.GetProperty("size"), 1, 2, 3);
            var b = ById(objects, "11");
            AssertVec(b.GetProperty("center"), 2, 0, -5);
            Assert.That(b.TryGetProperty("rotation", out _), Is.False);
            AssertVec(b.GetProperty("size"), 1, 1, 1);

            // The two square ends of box A, rebuilt from the wire values alone (right-handed: a rotation about +Y by theta takes +Z to (sin, 0, cos)).
            var q = Numbers(a.GetProperty("rotation"));
            var theta = 2 * Math.Atan2(q[1], q[3]);
            double endX = Math.Sin(theta) * 1.5, endZ = Math.Cos(theta) * 1.5;
            Assert.That(endX, Is.EqualTo(-0.75).Within(1e-3), "the near end is on the left");
            Assert.That(-5 + endZ, Is.EqualTo(-3.701).Within(1e-3), "the near end is the one closer to camera 1");
        }

        [Test]
        public void ACameraThatLooksAlongPlusZInUnityLooksAlongMinusZOnTheWire()
        {
            // Unity: a camera turned 90 degrees about Y looks along +X. On the wire (glTF) its rotation takes -Z to +X.
            var scene = SceneOf(Fixture());
            var q = Numbers(ById(scene.GetProperty("cameras"), "2").GetProperty("rotation"));
            var r = Rotation(q[0], q[1], q[2], q[3]);
            // forward = R * (0, 0, -1)
            Assert.That(-r[2], Is.EqualTo(1).Within(1e-3), "x of the forward direction");
            Assert.That(-r[5], Is.EqualTo(0).Within(1e-3));
            Assert.That(-r[8], Is.EqualTo(0).Within(1e-3));
        }

        [Test]
        public void ARotatedAndNonUniformlyScaledParentGivesAnOrientedBoxWithMeasuredSizes()
        {
            var s = new ManagedViewSceneSnapshot();
            AddCamera(s, 1, Identity, 0, 0, 0, Perspective(60, 1.0, 0.3, 1000), false, 0.3f, 1000f, 0f, new[] { 0f, 0f, 1f, 1f });
            // scale (2, 1, 0.5), turned 45 degrees about Y, at (1, 1, 6); local bounds centered at (0.5, 0, 0), 1 x 1 x 1.
            s.AddObject(5, SceneObjectKind.Mesh, 0, 0, Trs(AboutY(45), 1, 1, 6, 2, 1, 0.5), 0.5f, 0, 0, 1, 1, 1);
            var o = ById(SceneOf(s).GetProperty("objects"), "5");
            AssertVec(o.GetProperty("size"), 2, 1, 0.5);
            // local center (0.5, 0, 0) is 1 unit along the scaled local X, which Unity turned 45 degrees towards +Z.
            var c = Math.Sqrt(0.5);
            AssertVec(o.GetProperty("center"), 1 + c, 1, -(6 - c));
        }

        [Test]
        public void AMirroredObjectIsWrittenWithAbsoluteSizesAndAProperRotation()
        {
            var s = new ManagedViewSceneSnapshot();
            AddCamera(s, 1, Identity, 0, 0, 0, Perspective(60, 1.0, 0.3, 1000), false, 0.3f, 1000f, 0f, new[] { 0f, 0f, 1f, 1f });
            AddBox(s, 5, Trs(AboutY(20), 0, 0, 6, -2, 1, 1), 1, 1, 1);
            var o = ById(SceneOf(s).GetProperty("objects"), "5");
            AssertVec(o.GetProperty("size"), 2, 1, 1);
            var q = Numbers(o.GetProperty("rotation"));
            Assert.That(Math.Sqrt(q.Sum(v => v * v)), Is.EqualTo(1).Within(1e-3), "a unit quaternion");
            // The axes must be the source object's own: rebuilt from the wire quaternion and mirrored back (S R S), the first two columns equal the
            // normalized columns of the Unity matrix (the third is the one the reflection flips, which the symmetric box does not show).
            var r = Rotation(q[0], q[1], q[2], q[3]);
            var src = Trs(AboutY(20), 0, 0, 6, -2, 1, 1); // the object's own matrix, scale (-2, 1, 1)
            for (var col = 0; col < 2; col++)
            for (var row = 0; row < 3; row++)
            {
                var mirrored = r[row * 3 + col] * (row == 2 ? -1 : 1) * (col == 2 ? -1 : 1);
                Assert.That(mirrored, Is.EqualTo(src[row * 4 + col] / (col == 0 ? 2f : 1f)).Within(1e-3), "axis " + col + " component " + row);
            }
        }

        // ---- selection, order, attribution ----

        [Test]
        public void OnlyObjectsInsideTheViewVolumeOfACameraThatDrawsTheirLayerAreSent()
        {
            var s = new ManagedViewSceneSnapshot { Seen = 6 };
            AddCamera(s, 1, Identity, 0, 0, 0, Perspective(60, 1.0, 0.3, 100), false, 0.3f, 100f, 0f, new[] { 0f, 0f, 1f, 1f }, mask: 1 << 3);
            AddBox(s, 1, Trs(Identity, 0, 0, 10), 1, 1, 1, layer: 3);          // in front, on the drawn layer
            AddBox(s, 2, Trs(Identity, 0, 0, -10), 1, 1, 1, layer: 3);         // behind the camera
            AddBox(s, 3, Trs(Identity, 0, 0, 10), 1, 1, 1, layer: 4);          // in front, a layer the camera does not draw
            AddBox(s, 4, Trs(Identity, 500, 0, 10), 1, 1, 1, layer: 3);        // far to the side
            AddBox(s, 5, Trs(Identity, 0, 0, 500), 1, 1, 1, layer: 3);         // beyond the far plane
            AddBox(s, 6, Trs(Identity, 5.9, 0, 10), 4, 1, 1, layer: 3);        // its center is outside, its extent reaches in
            var scene = SceneOf(s);
            var ids = scene.GetProperty("objects").EnumerateArray().Select(o => o.GetProperty("id").GetString()).OrderBy(x => x).ToArray();
            Assert.That(ids, Is.EqualTo(new[] { "1", "6" }));
            Assert.That(scene.GetProperty("objects_seen").GetInt32(), Is.EqualTo(6));
            Assert.That(scene.GetProperty("objects_qualified").GetInt32(), Is.EqualTo(2));
            Assert.That(scene.GetProperty("objects_sent").GetInt32(), Is.EqualTo(2));
            Assert.That(scene.TryGetProperty("truncated", out _), Is.False);
        }

        [Test]
        public void ObjectsAreSentLargestOnScreenFirstAndOneCameraIsNamedOnlyWhenItAloneDrewIt()
        {
            var s = Fixture();
            AddBox(s, 12, Trs(Identity, 0, 0, 200), 1, 1, 1); // small on screen: far away
            AddBox(s, 13, Trs(Identity, 0, 0, 3), 1, 1, 1);   // big on screen: close
            var scene = SceneOf(s);
            var ids = scene.GetProperty("objects").EnumerateArray().Select(o => o.GetProperty("id").GetString()).ToList();
            Assert.That(ids.IndexOf("13"), Is.LessThan(ids.IndexOf("12")));
            Assert.That(ids.IndexOf("10"), Is.LessThan(ids.IndexOf("12")));
            var far = ById(scene.GetProperty("objects"), "12");
            Assert.That(far.GetProperty("camera").GetString(), Is.EqualTo("1"), "only camera 1 sees an object 200 m ahead of it");
            Assert.That(ById(scene.GetProperty("objects"), "10").TryGetProperty("camera", out _), Is.False, "two cameras drew box A");
        }

        [Test]
        public void ASecondRendererOnOneGameObjectDoesNotRepeatTheId()
        {
            var s = Fixture();
            AddBox(s, 10, Trs(Identity, 0, 0, 5), 4, 4, 4);
            var scene = SceneOf(s);
            Assert.That(scene.GetProperty("objects").EnumerateArray().Count(o => o.GetProperty("id").GetString() == "10"), Is.EqualTo(1));
            Assert.That(scene.GetProperty("objects_qualified").GetInt32(), Is.EqualTo(2));
        }

        [Test]
        public void ASecondRendererQualifiesWhenTheFirstOneOfTheGameObjectIsOutsideEveryView()
        {
            var s = Fixture();
            AddBox(s, 40, Trs(Identity, 0, 0, -50), 1, 1, 1); // behind the camera
            AddBox(s, 40, Trs(Identity, 0, 0, 8), 1, 1, 1);   // the same GameObject's other renderer, in view
            var scene = SceneOf(s);
            Assert.That(ById(scene.GetProperty("objects"), "40").GetProperty("center")[2].GetDouble(), Is.EqualTo(-8).Within(1e-3));
        }

        [Test]
        public void ACanvasDrawnByACameraThatIsNotInTheSceneNamesNoCamera()
        {
            var s = Fixture();
            s.AddObject(41, SceneObjectKind.Ui, 5, 9999, Trs(Identity, 0, 0, 4), 0, 0, 0, 2, 1, 0);
            var o = ById(SceneOf(s).GetProperty("objects"), "41");
            Assert.That(o.TryGetProperty("camera", out var c) ? c.GetString() : null, Is.Not.EqualTo("9999"));
        }

        [Test]
        public void AFinishedTreeIsNotMarkedTruncatedWhenOnlyTheSceneIsCutOff()
        {
            var snapshot = TreeSnapshot();
            snapshot.Scene = new ManagedViewSceneSnapshot();
            snapshot.TreeComplete = true;
            double now = 1000;
            var src = new SlowSource(snapshot);
            var worker = new List<Action>();
            var engine = new ManagedViewCaptureEngine(
                () => now, worker.Add, (d, a) => new Timer(_ => { }, null, Timeout.Infinite, Timeout.Infinite),
                b => src, x => { }, () => 1.0, _ => { });
            var replies = new List<string>();
            engine.Submit(new ManagedViewRequests.Once(replies.Add), 1000.0, () => 1f, false, SceneGraphCapture.SceneWithNames);
            now = 1100; engine.Pump();
            now = 1300; engine.Pump(); // past the snapshot deadline, the scene still unread
            Assert.That(worker.Count, Is.EqualTo(1));
            worker[0]();
            Assert.That(JsonDocument.Parse(replies[0]).RootElement.TryGetProperty("truncated", out _), Is.False);
        }

        [TestCase(true, 0)]
        [TestCase(false, 1)]
        public void TheLastSliceRuleUsesTheSceneDeadlineForAJobWithAScene(bool withScene, int handedOff)
        {
            var snapshot = TreeSnapshot();
            if (withScene) snapshot.Scene = new ManagedViewSceneSnapshot();
            double now = 1000;
            var worker = new List<Action>();
            var engine = new ManagedViewCaptureEngine(
                () => now, worker.Add, (d, a) => new Timer(_ => { }, null, Timeout.Infinite, Timeout.Infinite),
                b => new SlowSource(snapshot), x => { }, () => 1.0, _ => { });
            engine.Submit(new ManagedViewRequests.Once(_ => { }), 1000.0, () => 1f, false, withScene ? SceneGraphCapture.SceneWithNames : SceneGraphCapture.StructureWithNames);
            now = 1100; engine.Pump();
            now = 1180; engine.Pump();
            now = 1230; engine.Pump(); // the next frame would land at 1280: past 250 ms, inside 290 ms
            Assert.That(worker.Count, Is.EqualTo(handedOff));
        }

        sealed class SlowSource : IManagedViewSource
        {
            readonly ManagedViewSnapshot _s;
            public SlowSource(ManagedViewSnapshot s) { _s = s; }
            public ManagedViewSnapshot Snapshot => _s;
            public bool Step(Func<bool> sliceExpired) => false;
            public void Abandon() { }
        }

        [Test]
        public void NonFiniteObjectsAndCamerasAreLeftOutAndNotCounted()
        {
            var s = Fixture();
            AddBox(s, 20, Trs(Identity, float.NaN, 0, 5), 1, 1, 1);
            AddBox(s, 21, Trs(Identity, 0, 0, 5), -1, 1, 1);
            AddBox(s, 22, Trs(Identity, 0, 0, 5, 0, 1, 1), 1, 1, 1); // collapsed to a plane by a zero scale
            AddCamera(s, 3, Identity, float.PositiveInfinity, 0, 0, Perspective(60, 1.0, 0.3, 100), false, 0.3f, 100f, 2f, new[] { 0f, 0f, 1f, 1f });
            AddCamera(s, 4, Identity, 0, 0, 0, Perspective(60, 1.0, 0.3, 100), false, 0f, 100f, 3f, new[] { 0f, 0f, 1f, 1f }); // near 0 for a perspective camera
            var scene = SceneOf(s);
            Assert.That(scene.GetProperty("cameras").GetArrayLength(), Is.EqualTo(2));
            Assert.That(scene.GetProperty("objects").GetArrayLength(), Is.EqualTo(2));
            Assert.That(scene.GetProperty("objects_qualified").GetInt32(), Is.EqualTo(2));
        }

        [Test]
        public void AFlatObjectKeepsAZeroExtent()
        {
            var s = Fixture();
            s.AddObject(30, SceneObjectKind.Ui, 5, 0, Trs(Identity, 0, 0, 4), 0, 0, 0, 2, 1, 0);
            var o = ById(SceneOf(s).GetProperty("objects"), "30");
            AssertVec(o.GetProperty("size"), 2, 1, 0);
            Assert.That(o.GetProperty("kind").GetString(), Is.EqualTo("ui"));
            Assert.That(o.GetProperty("layer").GetInt32(), Is.EqualTo(5));
        }

        [Test]
        public void ACameraThatRendersIntoATextureIsEmittedAsOneAndNeverTheMainView()
        {
            var s = Fixture();
            AddCamera(s, 9, Identity, 0, 50, 0, Perspective(40, 1.0, 0.5, 100), false, 0.5f, 100f, -5f, new[] { 0f, 0f, 1f, 1f }, texture: true);
            var scene = SceneOf(s);
            var cam = ById(scene.GetProperty("cameras"), "9");
            Assert.That(cam.GetProperty("target").GetString(), Is.EqualTo("texture"));
            Assert.That(cam.GetProperty("order").GetInt32(), Is.LessThan(ById(scene.GetProperty("cameras"), "1").GetProperty("order").GetInt32()));
            Assert.That(scene.GetProperty("cameras").EnumerateArray().Count(c => c.TryGetProperty("main", out _)), Is.EqualTo(1));
        }

        [Test]
        public void ACanvasDrawnByACameraThatIsNotEmittedNamesNoCameraEvenWhenAnotherOneSeesIt()
        {
            var s = Fixture();
            s.AddObject(42, SceneObjectKind.Ui, 5, 7777, Trs(Identity, 0, 0, 4), 0, 0, 0, 2, 1, 0);
            Assert.That(ById(SceneOf(s).GetProperty("objects"), "42").TryGetProperty("camera", out _), Is.False);
        }

        [Test]
        public void AShearedObjectKeepsAllItsCornersInsideTheEmittedBox()
        {
            var s = Fixture();
            // columns (1,0,0), (1,1,0), (0,0,1): a unit cube sheared in x by y
            var m = new float[] { 1, 1, 0, 0, 0, 1, 0, 0, 0, 0, 1, 6, 0, 0, 0, 1 };
            s.AddObject(43, SceneObjectKind.Mesh, 0, 0, m, 0, 0, 0, 2, 2, 2);
            var o = ById(SceneOf(s).GetProperty("objects"), "43");
            var size = Numbers(o.GetProperty("size"));
            Assert.That(size[0], Is.EqualTo(4).Within(1e-3), "x reaches 1 + 1 on each side of the center");
            Assert.That(size[1], Is.EqualTo(2).Within(1e-3));
        }

        [Test]
        public void AnOffCenterOrthographicWindowIsSentAsItsMatrix()
        {
            var s = new ManagedViewSceneSnapshot();
            var p = Ortho(2, 1.0, 0.3, 100);
            p[3] = -1f; // Matrix4x4.Ortho(0, 4, -2, 2, ...)
            AddCamera(s, 1, Identity, 0, 0, 0, p, true, 0.3f, 100f, 0f, new[] { 0f, 0f, 1f, 1f });
            Assert.That(SceneOf(s).GetProperty("cameras")[0].TryGetProperty("projection_matrix", out _), Is.True);
        }

        [Test]
        public void TheCharacterCapHoldsForTheWholeSceneIncludingItsClosingCounts()
        {
            var s = new ManagedViewSceneSnapshot();
            AddCamera(s, 1, Identity, 0, 0, 0, Perspective(60, 1.0, 0.3, 1000), false, 0.3f, 1000f, 0f, new[] { 0f, 0f, 1f, 1f });
            for (var i = 0; i < 100; i++) AddBox(s, 100 + i, Trs(Identity, 0, 0, 5 + i), 1, 1, 1);
            var sb = new JsonCharBuffer();
            ManagedViewSceneJson.Write(sb, ManagedViewSceneBuilder.Build(s), 1000, 2500, null, out _, out var truncated);
            Assert.That(sb.Length, Is.LessThanOrEqualTo(2500));
            Assert.That(truncated, Is.True);
        }

        [Test]
        public void AHeaderAndCamerasThatFillTheCapMeanNoSceneAtAll()
        {
            var sb = new JsonCharBuffer().Append("{\"x\":1");
            var before = sb.ToString();
            var wrote = ManagedViewSceneJson.Write(sb, ManagedViewSceneBuilder.Build(Fixture()), 100, 1, null, out var sent, out _);
            Assert.That(wrote, Is.False);
            Assert.That(sent, Is.EqualTo(0));
            Assert.That(sb.ToString(), Is.EqualTo(before), "nothing of the scene is left behind");
        }

        [Test]
        public void TheFinishedTreeIsHandedOverBeforeTheSceneIsBuilt()
        {
            string tree = null;
            var opts = new ManagedViewWriteOptions
            {
                OnTreeWritten = j => tree = j,
                SceneFactory = () =>
                {
                    Assert.That(tree, Is.Not.Null, "the tree is already out when the scene work starts");
                    return ManagedViewSceneBuilder.Build(Fixture());
                },
            };
            var full = ManagedViewTreeJson.Write(TreeSnapshot().ToTree(), null, 0, 1f, null, out _, out _, opts);
            var doc = JsonDocument.Parse(tree).RootElement;
            Assert.That(doc.TryGetProperty("scene", out _), Is.False, "the fallback is the tree alone");
            Assert.That(doc.GetProperty("subitems").GetArrayLength(), Is.EqualTo(2));
            Assert.That(JsonDocument.Parse(full).RootElement.TryGetProperty("scene", out _), Is.True);
        }

        [Test]
        public void ASmallOffCenterOffsetThatShowsInSixDecimalsIsSent()
        {
            var s = new ManagedViewSceneSnapshot();
            var p = Ortho(2, 1.0, 0.3, 100);
            p[3] = 0.00005f;
            AddCamera(s, 1, Identity, 0, 0, 0, p, true, 0.3f, 100f, 0f, new[] { 0f, 0f, 1f, 1f });
            Assert.That(SceneOf(s).GetProperty("cameras")[0].TryGetProperty("projection_matrix", out _), Is.True);
        }

        [Test]
        public void MoreCamerasThanTheLimitMakeTheSceneIncomplete()
        {
            var s = new ManagedViewSceneSnapshot();
            for (var i = 0; i < ManagedViewSceneBuilder.MaxCameras + 5; i++)
                AddCamera(s, i + 1, Identity, 0, 0, 0, Perspective(60, 1.0, 0.3, 100), false, 0.3f, 100f, i, new[] { 0f, 0f, 1f, 1f });
            var scene = SceneOf(s);
            Assert.That(scene.GetProperty("cameras").GetArrayLength(), Is.EqualTo(ManagedViewSceneBuilder.MaxCameras));
            Assert.That(scene.TryGetProperty("truncated", out _) || scene.TryGetProperty("skipped", out _), Is.True);
        }

        [Test]
        public void ARowLongerThanTheReserveStillRespectsTheCap()
        {
            var doc = new ManagedViewSceneDocument { Qualified = 1 };
            doc.Objects.Add(new SceneObjectDoc { Id = 1, CX = 1e100, CY = 1e100, CZ = 1e100, SX = 1e100, SY = 1e100, SZ = 1e100, QW = 1 });
            var sb = new JsonCharBuffer();
            ManagedViewSceneJson.Write(sb, doc, 10, 700, null, out var sent, out var truncated);
            Assert.That(sb.Length, Is.LessThanOrEqualTo(700));
            Assert.That(sent, Is.EqualTo(0));
            Assert.That(truncated, Is.True);
        }

        [Test]
        public void TheDeadlineTimerFiringWhileTheSceneIsBeingBuiltAnswersTheFinishedTreeOnce()
        {
            var sawTreeFallback = false;
            for (var fireAt = 1; fireAt <= 80; fireAt++)
            {
                var snapshot = TreeSnapshot();
                snapshot.TreeComplete = true;
                snapshot.Scene = new ManagedViewSceneSnapshot();
                AddCamera(snapshot.Scene, 1, Identity, 0, 0, 0, Perspective(60, 1.0, 0.3, 1000), false, 0.3f, 1000f, 0f, new[] { 0f, 0f, 1f, 1f });
                for (var i = 0; i < 600; i++) AddBox(snapshot.Scene, 100 + i, Trs(Identity, 0, 0, 5 + i * 0.1), 1, 1, 1);
                Action timer = null;
                var clockReads = 0;
                var replies = new List<string>();
                var worker = new List<Action>();
                ManagedViewCaptureEngine engine = null;
                engine = new ManagedViewCaptureEngine(
                    () => { if (++clockReads == fireAt && timer != null) timer(); return 1000.0; },
                    worker.Add, (d, a) => { timer = a; return new Timer(_ => { }, null, Timeout.Infinite, Timeout.Infinite); },
                    b => new SceneSource(snapshot), x => { }, () => 1.0, _ => { });
                engine.Submit(new ManagedViewRequests.Once(replies.Add), 1000.0, () => 1f, false, SceneGraphCapture.SceneWithNames);
                engine.Pump();
                foreach (var w in worker.ToArray()) w();
                Assert.That(replies.Count, Is.EqualTo(1), "fire at read " + fireAt + ": answered exactly once");
                if (replies[0] != null)
                {
                    var root = JsonDocument.Parse(replies[0]).RootElement; // valid JSON either way
                    if (!root.TryGetProperty("scene", out _) && root.GetProperty("subitems").GetArrayLength() == 2) sawTreeFallback = true;
                }
            }

            Assert.That(sawTreeFallback, Is.True, "a timer that fires during the scene work answers the finished tree, not null");
        }

        [Test]
        public void ARequestAtAnotherLevelIsNotAnsweredByARunningCapture()
        {
            var snapshot = TreeSnapshot();
            snapshot.Scene = Fixture();
            var sources = new List<SlowSource>();
            var engine = new ManagedViewCaptureEngine(
                () => 1000.0, a => { }, (d, a) => new Timer(_ => { }, null, Timeout.Infinite, Timeout.Infinite),
                b => { var src = new SlowSource(snapshot); sources.Add(src); return src; }, x => { }, () => 1.0, _ => { });
            var first = new List<string>();
            var second = new List<string>();
            engine.Submit(new ManagedViewRequests.Once(first.Add), 1000.0, () => 1f, false, SceneGraphCapture.SceneWithNames);
            engine.Submit(new ManagedViewRequests.Once(second.Add), 1000.0, () => 1f, false, SceneGraphCapture.StructureWithNames);
            Assert.That(sources.Count, Is.EqualTo(2), "the request at another level started its own capture");
            Assert.That(first, Is.EqualTo(new string[] { null }), "the capture at the old level was answered null, not given to the new request");
        }

        [Test]
        public void AnOffCenterProjectionIsSentAsItsMatrix()
        {
            var s = new ManagedViewSceneSnapshot();
            var p = Perspective(60, 1.0, 0.3, 1000);
            p[2] = 0.2f; // lens shift
            AddCamera(s, 1, Identity, 0, 0, 0, p, false, 0.3f, 1000f, 0f, new[] { 0f, 0f, 1f, 1f });
            var cam = SceneOf(s).GetProperty("cameras")[0];
            var m = Numbers(cam.GetProperty("projection_matrix"));
            Assert.That(m.Length, Is.EqualTo(16));
            Assert.That(m[2 * 4 + 0], Is.EqualTo(0.2).Within(1e-5), "column-major: the element m02 is entry 8");
            Assert.That(m[0], Is.EqualTo(p[0]).Within(1e-5));
        }

        // ---- limits ----

        [Test]
        public void ALimitBelowTheQualifiedCountTruncatesAndKeepsTheLargest()
        {
            var s = new ManagedViewSceneSnapshot { Seen = 50 };
            AddCamera(s, 1, Identity, 0, 0, 0, Perspective(60, 1.0, 0.3, 1000), false, 0.3f, 1000f, 0f, new[] { 0f, 0f, 1f, 1f });
            for (var i = 0; i < 50; i++) AddBox(s, 100 + i, Trs(Identity, 0, 0, 5 + i), 1, 1, 1);
            var scene = SceneOf(s, maxObjects: 10);
            Assert.That(scene.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(scene.GetProperty("objects_qualified").GetInt32(), Is.EqualTo(50));
            Assert.That(scene.GetProperty("objects_sent").GetInt32(), Is.EqualTo(10));
            Assert.That(scene.GetProperty("objects").GetArrayLength(), Is.EqualTo(10));
            var ids = scene.GetProperty("objects").EnumerateArray().Select(o => o.GetProperty("id").GetString()).ToArray();
            Assert.That(ids, Is.EqualTo(Enumerable.Range(100, 10).Select(i => i.ToString()).ToArray()), "the nearest ten");
        }

        [Test]
        public void ACharacterLimitStopsTheObjectsAndSaysSo()
        {
            var s = new ManagedViewSceneSnapshot();
            AddCamera(s, 1, Identity, 0, 0, 0, Perspective(60, 1.0, 0.3, 1000), false, 0.3f, 1000f, 0f, new[] { 0f, 0f, 1f, 1f });
            for (var i = 0; i < 200; i++) AddBox(s, 100 + i, Trs(Identity, 0, 0, 5 + i), 1, 1, 1);
            var scene = SceneOf(s, maxChars: 3000);
            Assert.That(scene.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(scene.GetProperty("objects_sent").GetInt32(), Is.GreaterThan(0).And.LessThan(200));
            Assert.That(scene.GetProperty("objects_qualified").GetInt32(), Is.EqualTo(200));
        }

        [Test]
        public void ADeadlineOnTheWorkerStopsTheObjectsAndSaysTheCountIsNotKnown()
        {
            var s = new ManagedViewSceneSnapshot();
            AddCamera(s, 1, Identity, 0, 0, 0, Perspective(60, 1.0, 0.3, 1000), false, 0.3f, 1000f, 0f, new[] { 0f, 0f, 1f, 1f });
            for (var i = 0; i < 1000; i++) AddBox(s, 100 + i, Trs(Identity, 0, 0, 5 + i * 0.5), 1, 1, 1);
            var scene = SceneOf(s, expired: () => true);
            Assert.That(scene.GetProperty("truncated").GetBoolean() || scene.TryGetProperty("skipped", out _), Is.True);
            Assert.That(scene.GetProperty("objects_sent").GetInt32(), Is.LessThan(1000));
        }

        [Test]
        public void ASceneTheMainThreadCouldNotFinishIsTruncatedWithoutAQualifiedCount()
        {
            var s = Fixture();
            s.Incomplete = true;
            var scene = SceneOf(s);
            Assert.That(scene.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(scene.TryGetProperty("objects_qualified", out _), Is.False);
            Assert.That(scene.TryGetProperty("objects_seen", out _), Is.False);
            Assert.That(scene.GetProperty("objects_sent").GetInt32(), Is.EqualTo(2));
        }

        [Test]
        public void AnIncompleteSceneWithNothingReadSaysTimeBudget()
        {
            var s = new ManagedViewSceneSnapshot { Incomplete = true, Skipped = ManagedViewSceneSnapshot.SkippedTimeBudget };
            var scene = SceneOf(s);
            Assert.That(scene.GetProperty("skipped").GetString(), Is.EqualTo("time_budget"));
            Assert.That(scene.GetProperty("objects").GetArrayLength(), Is.EqualTo(0));
            Assert.That(scene.GetProperty("cameras").GetArrayLength(), Is.EqualTo(0));
        }

        [Test]
        public void WithNoCameraTheSceneIsEmptyAndCompleteWithTheReasonNoCamera()
        {
            var s = new ManagedViewSceneSnapshot { Seen = 4 };
            AddBox(s, 1, Trs(Identity, 0, 0, 5), 1, 1, 1);
            var scene = SceneOf(s);
            Assert.That(scene.GetProperty("skipped").GetString(), Is.EqualTo("no_camera"));
            Assert.That(scene.GetProperty("objects_qualified").GetInt32(), Is.EqualTo(0));
            Assert.That(scene.GetProperty("objects").GetArrayLength(), Is.EqualTo(0));
            Assert.That(scene.TryGetProperty("truncated", out _), Is.False);
        }

        [Test]
        public void LayerNamesAndFrameAreWrittenWhenKnown()
        {
            var s = Fixture();
            s.LayerNames = new string[32];
            s.LayerNames[0] = "Default";
            s.LayerNames[5] = "UI";
            var scene = SceneOf(s);
            Assert.That(scene.GetProperty("layer_names").GetProperty("5").GetString(), Is.EqualTo("UI"));
            Assert.That(scene.GetProperty("layer_names").EnumerateObject().Count(), Is.EqualTo(2));
            Assert.That(scene.GetProperty("frame").GetInt32(), Is.EqualTo(77));
            Assert.That(scene.GetProperty("time_scale").GetDouble(), Is.EqualTo(1));
        }

        // ---- the wire ----

        [Test]
        public void NumbersAreWrittenWithADotWhateverTheLocale()
        {
            var old = Thread.CurrentThread.CurrentCulture;
            try
            {
                Thread.CurrentThread.CurrentCulture = new CultureInfo("de-DE");
                var sb = new JsonCharBuffer();
                var doc = ManagedViewSceneBuilder.Build(Fixture());
                ManagedViewSceneJson.Write(sb, doc, 100, 100000, null, out _, out _);
                var text = sb.ToString();
                Assert.That(text, Does.Contain("\"near\":0.3,").And.Contain("\"center\":[2,0,-5]").And.Contain("\"rotation\":[0,-0.2588"));
                Assert.That(text, Does.Not.Contain("0,3,").And.Not.Contain("0,2588"));
            }
            finally { Thread.CurrentThread.CurrentCulture = old; }
        }

        [TestCase(1.23456, 3, true, "1.235")]
        [TestCase(0.0123456, 3, true, "0.012346")]
        [TestCase(0.00001234567, 3, true, "0.000012346")]
        [TestCase(1234567.8912, 3, true, "1234567.891")]
        [TestCase(-0.0001, 3, true, "-0.0001")]
        [TestCase(0.0, 3, true, "0")]
        [TestCase(0.70711, 5, false, "0.70711")]
        public void NumbersKeepTheSpecsPrecision(double v, int decimals, bool significant, string expected) =>
            Assert.That(ManagedViewSceneJson.Num(v, decimals, significant), Is.EqualTo(expected));

        // ---- inside the reply ----

        static ManagedViewSnapshot TreeSnapshot()
        {
            var t = new ManagedViewSnapshot(4);
            var root = t.Add(ManagedViewSnapshot.NoParent, 0, null, "UnityPlayer", null);
            t.SetBounds(root, 0, 0, 1080, 2400);
            var a = t.Add(root, 10, null, "MeshRenderer", "Secret crate");
            t.AddComponent(a, "MeshRenderer");
            t.SetBounds(a, 100, 100, 200, 200);          // under the secure rectangle
            var b = t.Add(root, 11, null, "MeshRenderer", "Public crate");
            t.AddComponent(b, "MeshRenderer");
            t.SetBounds(b, 800, 1800, 100, 100);
            return t;
        }

        static readonly int[] Secure = { 0, 0, 500, 500 };

        [Test]
        public void TheSceneSitsOnTheRootNextToTheTree()
        {
            var t = TreeSnapshot();
            var opts = new ManagedViewWriteOptions { Scene = ManagedViewSceneBuilder.Build(Fixture()) };
            var json = ManagedViewTreeJson.Write(t.ToTree(), Secure, 1, 1f, null, out _, out _, opts);
            var root = JsonDocument.Parse(json).RootElement;
            Assert.That(root.GetProperty("scene").GetProperty("version").GetInt32(), Is.EqualTo(1));
            Assert.That(root.GetProperty("subitems").GetArrayLength(), Is.EqualTo(2));
            Assert.That(opts.SceneWritten, Is.True);
            Assert.That(opts.SceneSent, Is.EqualTo(2));
            Assert.That(root.GetProperty("subitems")[0].TryGetProperty("scene", out _), Is.False, "the key is on the root only");
        }

        [Test]
        public void TheTreeIsByteIdenticalWithoutAScene()
        {
            var plain = ManagedViewTreeJson.Write(TreeSnapshot().ToTree(), Secure, 1, 1f);
            var withOptions = ManagedViewTreeJson.Write(TreeSnapshot().ToTree(), Secure, 1, 1f, null, out _, out _, new ManagedViewWriteOptions());
            Assert.That(withOptions, Is.EqualTo(plain));
        }

        [Test]
        public void ASceneIsNotWrittenWhenTheRootHasNoBounds()
        {
            var t = new ManagedViewSnapshot(4);
            t.Add(ManagedViewSnapshot.NoParent, 0, null, "UnityPlayer", null);
            var json = ManagedViewTreeJson.Write(t.ToTree(), null, 0, 1f, null, out _, out _, new ManagedViewWriteOptions { Scene = ManagedViewSceneBuilder.Build(Fixture()) });
            Assert.That(json, Does.Not.Contain("\"scene\""));
        }

        [Test]
        public void ADeadlineThatCutTheTreeLeavesTheSceneOut()
        {
            var calls = 0;
            var big = new ManagedViewSnapshot(4);
            var root = big.Add(ManagedViewSnapshot.NoParent, 0, null, "UnityPlayer", null);
            big.SetBounds(root, 0, 0, 100, 100);
            for (var i = 0; i < 100; i++) big.Add(root, 10 + i, null, "Node", "n");
            var opts = new ManagedViewWriteOptions { Scene = ManagedViewSceneBuilder.Build(Fixture()) };
            var json = ManagedViewTreeJson.Write(big.ToTree(), null, 0, 1f, () => ++calls > 1, out _, out var cut, opts);
            Assert.That(cut, Is.True);
            Assert.That(json, Does.Not.Contain("\"scene\""));
            Assert.That(opts.SceneWritten, Is.False);
            JsonDocument.Parse(json);
        }

        [Test]
        public void WithoutPositionsNoBoundsAreWrittenAnywhereAndTheSameNamesAreWithheld()
        {
            var all = ManagedViewTreeJson.Write(TreeSnapshot().ToTree(), Secure, 1, 1f, null, out var securedAll, out _, new ManagedViewWriteOptions());
            var names = ManagedViewTreeJson.Write(TreeSnapshot().ToTree(), Secure, 1, 1f, null, out var securedNames, out _, new ManagedViewWriteOptions { EmitBounds = false });
            Assert.That(names, Does.Not.Contain("bounds"));
            Assert.That(names, Does.Not.Contain("\"scene\""));
            Assert.That(names, Does.Not.Contain("[0,0,0,0]"));
            Assert.That(names, Does.Not.Contain("Secret"), "a name the secure rectangle withholds stays withheld without the geometry");
            Assert.That(names, Does.Contain("Public crate"));
            Assert.That(all, Does.Not.Contain("Secret"));
            Assert.That(securedNames, Is.EqualTo(securedAll));
            Assert.That(NameSet(names), Is.EqualTo(NameSet(all)));
        }

        [Test]
        public void ANodeWhoseGeometryIsUnknownWritesNoBoundsRatherThanZeros()
        {
            var t = new ManagedViewSnapshot(4);
            var root = t.Add(ManagedViewSnapshot.NoParent, 0, null, "UnityPlayer", null);
            t.SetBounds(root, 0, 0, 1080, 2400);
            t.Add(root, 10, null, "Empty", null); // no geometry anywhere below it
            var json = ManagedViewTreeJson.Write(t.ToTree(), null, 0, 1f);
            var kid = JsonDocument.Parse(json).RootElement.GetProperty("subitems")[0];
            Assert.That(kid.TryGetProperty("bounds", out _), Is.False);
            Assert.That(json, Does.Not.Contain("[0,0,0,0]"));
        }

        static string[] NameSet(string json)
        {
            var names = new List<string>();
            void Walk(JsonElement e)
            {
                if (e.TryGetProperty("options", out var o) && o.TryGetProperty("name", out var n)) names.Add(n.GetString());
                if (e.TryGetProperty("subitems", out var kids)) foreach (var k in kids.EnumerateArray()) Walk(k);
            }

            Walk(JsonDocument.Parse(json).RootElement);
            names.Sort(StringComparer.Ordinal);
            return names.ToArray();
        }

        [Test]
        public void ASecureRectangleCoveringTheWholeScreenLeavesTheSceneGeometryAndWritesNoLabelsInIt()
        {
            var t = TreeSnapshot();
            var opts = new ManagedViewWriteOptions { Scene = ManagedViewSceneBuilder.Build(Fixture()) };
            var json = ManagedViewTreeJson.Write(t.ToTree(), new[] { -10, -10, 5000, 5000 }, 1, 1f, null, out _, out _, opts);
            var root = JsonDocument.Parse(json).RootElement;
            var open = ManagedViewTreeJson.Write(TreeSnapshot().ToTree(), null, 0, 1f, null, out _, out _, new ManagedViewWriteOptions { Scene = ManagedViewSceneBuilder.Build(Fixture()) });
            Assert.That(JsonDocument.Parse(open).RootElement.GetProperty("scene").GetRawText(), Is.EqualTo(root.GetProperty("scene").GetRawText()),
                "the scene is the same with and without the rectangle");
            foreach (var o in root.GetProperty("scene").GetProperty("objects").EnumerateArray())
            {
                Assert.That(o.TryGetProperty("name", out _), Is.False);
                Assert.That(o.TryGetProperty("options", out _), Is.False);
            }

            Assert.That(root.GetProperty("scene").GetProperty("objects")[0].GetProperty("size").GetArrayLength(), Is.EqualTo(3), "the geometry is untouched");
            Assert.That(json, Does.Not.Contain("crate"));
        }

        // ---- the engine ----

        sealed class SceneSource : IManagedViewSource
        {
            readonly ManagedViewSnapshot _snapshot;
            public SceneSource(ManagedViewSnapshot s) { _snapshot = s; }
            public ManagedViewSnapshot Snapshot => _snapshot;
            public bool Step(Func<bool> sliceExpired) => true;
            public void Abandon() { }
        }

        [Test]
        public void TheEngineWritesTheSceneOfTheSnapshotAndReportsItsNumbers()
        {
            var snapshot = TreeSnapshot();
            snapshot.Scene = Fixture();
            var worker = new List<Action>();
            var stats = new List<ManagedViewCaptureStats>();
            SceneGraphCapture seen = SceneGraphCapture.None;
            var engine = new ManagedViewCaptureEngine(
                () => 1000.0, worker.Add, (d, a) => new Timer(_ => { }, null, Timeout.Infinite, Timeout.Infinite),
                budget => { seen = budget.Level; return new SceneSource(snapshot); }, x => { }, () => 1.0, stats.Add);
            var replies = new List<string>();
            engine.Submit(new ManagedViewRequests.Once(replies.Add), 1000.0, () => 1f, false, SceneGraphCapture.SceneWithNames);
            engine.Pump();
            Assert.That(worker.Count, Is.EqualTo(1));
            worker[0]();
            Assert.That(seen, Is.EqualTo(SceneGraphCapture.SceneWithNames));
            Assert.That(replies.Count, Is.EqualTo(1));
            Assert.That(JsonDocument.Parse(replies[0]).RootElement.GetProperty("scene").GetProperty("objects").GetArrayLength(), Is.EqualTo(2));
            Assert.That(stats[0].Scene, Is.True);
            Assert.That(stats[0].SceneObjects, Is.EqualTo(2));
            Assert.That(stats[0].SceneCameras, Is.EqualTo(2));
        }

        [Test]
        public void WithASceneTheTreeStopsEarlyEnoughToLeaveTheSceneItsShare()
        {
            // AU-377, AU-379..381: a slow state (5% slices of 25..150 ms frames) used up the whole tree window on 46..134 nodes and the scene
            // got 0 or 1 objects. The tree now stops at TreeWithSceneDeadlineMs and the scene has until SceneReadDeadlineMs.
            double now = 1000;
            ManagedViewBudget budget = null;
            var engine = new ManagedViewCaptureEngine(
                () => now, a => { }, (d, a) => new Timer(_ => { }, null, Timeout.Infinite, Timeout.Infinite),
                b => { budget = b; return new SceneSource(TreeSnapshot()); }, x => { }, () => 1.0, _ => { });
            engine.Submit(new ManagedViewRequests.Once(_ => { }), 1000.0, () => 1f, false, SceneGraphCapture.SceneWithNames);
            Assert.That(budget.IsExhausted, Is.False, "the walk's first read, right at the request");
            now = 1000 + ManagedViewRequests.TreeWithSceneDeadlineMs - 1;
            Assert.That(budget.IsExhausted, Is.False);
            now = 1000 + ManagedViewRequests.TreeWithSceneDeadlineMs + 1;
            Assert.That(budget.IsExhausted, Is.True, "the tree is cut so that the scene gets its time");
            Assert.That(budget.SceneExpired, Is.False);
            now = 1000 + ManagedViewRequests.SceneReadDeadlineMs + 1;
            Assert.That(budget.SceneExpired, Is.True);
            Assert.That(ManagedViewRequests.TreeWithSceneDeadlineMs, Is.LessThan(ManagedViewRequests.SnapshotDeadlineMs));
            Assert.That(ManagedViewRequests.SceneReadDeadlineMs - ManagedViewRequests.TreeWithSceneDeadlineMs, Is.GreaterThanOrEqualTo(ManagedViewRequests.TreeWithSceneDeadlineMs * 0.8), "the scene's window is about the tree's");
            Assert.That(ManagedViewRequests.SceneReadDeadlineMs, Is.LessThan(ManagedViewRequests.SceneBuildDeadlineMs));
            Assert.That(ManagedViewRequests.SceneBuildDeadlineMs, Is.LessThan(ManagedViewRequests.WriteDeadlineMs));
        }

        [Test]
        public void ARequestThatWaitedForASlowFrameStillGetsItsTreeTime()
        {
            Assert.That(ManagedViewRequests.TreeEndWithSceneMs(0), Is.EqualTo(ManagedViewRequests.TreeWithSceneDeadlineMs));
            Assert.That(ManagedViewRequests.TreeEndWithSceneMs(120), Is.EqualTo(120 + ManagedViewRequests.TreeMinWithSceneMs));
            Assert.That(ManagedViewRequests.TreeEndWithSceneMs(240), Is.EqualTo(ManagedViewRequests.SnapshotDeadlineMs));
            double now = 1000;
            ManagedViewBudget budget = null;
            var engine = new ManagedViewCaptureEngine(
                () => now, a => { }, (d, a) => new Timer(_ => { }, null, Timeout.Infinite, Timeout.Infinite),
                b => { budget = b; return new SceneSource(TreeSnapshot()); }, x => { }, () => 1.0, _ => { });
            engine.Submit(new ManagedViewRequests.Once(_ => { }), 1000.0, () => 1f, false, SceneGraphCapture.SceneWithNames);
            now = 1000 + 160; // the walk's first read comes a frame late
            Assert.That(budget.IsExhausted, Is.False, "the tree is not cut before it read anything");
            now = 1000 + 250;
            Assert.That(budget.IsExhausted, Is.False);
            now = 1000 + 261;
            Assert.That(budget.IsExhausted, Is.True);
        }

        [Test]
        public void WithNoCameraTheTreeKeepsTheWholeWindow()
        {
            double now = 1000;
            ManagedViewBudget budget = null;
            var engine = new ManagedViewCaptureEngine(
                () => now, a => { }, (d, a) => new Timer(_ => { }, null, Timeout.Infinite, Timeout.Infinite),
                b => { budget = b; b.KeepWholeTreeWindow(); return new SceneSource(TreeSnapshot()); }, x => { }, () => 1.0, _ => { });
            engine.Submit(new ManagedViewRequests.Once(_ => { }), 1000.0, () => 1f, false, SceneGraphCapture.SceneWithNames);
            now = 1000 + ManagedViewRequests.SnapshotDeadlineMs - 1;
            Assert.That(budget.IsExhausted, Is.False, "no scene to read: the tree is not cut at 150 ms");
            now = 1000 + ManagedViewRequests.TreeWithSceneDeadlineMs + 20;
            Assert.That(budget.TryTake(2), Is.True, "a node is still taken after the 150 ms the scene split would have cut at");
            now = 1000 + ManagedViewRequests.SnapshotDeadlineMs + 1;
            Assert.That(budget.TryTake(2), Is.False);
            Assert.That(budget.IsExhausted, Is.True);
        }

        [Test]
        public void WithoutASceneTheTreeKeepsTheWholeWindow()
        {
            double now = 1000;
            ManagedViewBudget budget = null;
            var engine = new ManagedViewCaptureEngine(
                () => now, a => { }, (d, a) => new Timer(_ => { }, null, Timeout.Infinite, Timeout.Infinite),
                b => { budget = b; return new SceneSource(TreeSnapshot()); }, x => { }, () => 1.0, _ => { });
            engine.Submit(new ManagedViewRequests.Once(_ => { }), 1000.0, () => 1f, false, SceneGraphCapture.StructureWithNames);
            now = 1000 + ManagedViewRequests.SnapshotDeadlineMs - 1;
            Assert.That(budget.IsExhausted, Is.False);
            Assert.That(budget.Level, Is.EqualTo(SceneGraphCapture.StructureWithNames));
        }

        [Test]
        public void ASceneTooBigToWriteInsideTheRequestIsNotWrittenThere()
        {
            var snapshot = TreeSnapshot();
            snapshot.Scene = new ManagedViewSceneSnapshot();
            for (var i = 0; i < ManagedViewRequests.InlineMaxNodes + 1; i++) AddBox(snapshot.Scene, i + 1, Trs(Identity, 0, 0, 5), 1, 1, 1);
            var worker = new List<Action>();
            var engine = new ManagedViewCaptureEngine(
                () => 1000.0, worker.Add, (d, a) => new Timer(_ => { }, null, Timeout.Infinite, Timeout.Infinite),
                b => new SceneSource(snapshot), x => { }, () => 1.0, _ => { });
            var replies = new List<string>();
            engine.Submit(new ManagedViewRequests.Once(replies.Add), 1000.0, () => 1f, true, SceneGraphCapture.SceneWithNames);
            Assert.That(replies, Is.Empty, "inline only for a small snapshot, scene included");
            Assert.That(worker.Count, Is.EqualTo(1));
        }

        // ---- the option ----

        [TestCase(null, SceneGraphCapture.Scene, true)]
        [TestCase("Scene", SceneGraphCapture.Scene, true)]
        [TestCase("SceneWithNames", SceneGraphCapture.SceneWithNames, true)]
        [TestCase("Structure", SceneGraphCapture.Structure, true)]
        [TestCase("StructureWithNames", SceneGraphCapture.StructureWithNames, true)]
        [TestCase("none", SceneGraphCapture.None, true)]
        [TestCase("scene_with_names", SceneGraphCapture.SceneWithNames, true)]
        [TestCase("Structure-With-Names", SceneGraphCapture.StructureWithNames, true)]
        [TestCase(" scene ", SceneGraphCapture.Scene, true)]
        [TestCase("Everything", SceneGraphCapture.None, false)]
        [TestCase("Names", SceneGraphCapture.None, false)]
        [TestCase("WithNames", SceneGraphCapture.None, false)]
        [TestCase("SceneWithName", SceneGraphCapture.None, false)]
        [TestCase("", SceneGraphCapture.None, false)]
        [TestCase(2, SceneGraphCapture.None, false)]
        public void TheOptionValueIsReadByName(object value, SceneGraphCapture expected, bool recognized)
        {
            Assert.That(SceneGraphCaptureOption.Parse(value, out var ok), Is.EqualTo(expected));
            Assert.That(ok, Is.EqualTo(recognized));
        }

        [Test]
        public void TheEnumValuesAreReadAsTheyAre()
        {
            foreach (SceneGraphCapture level in Enum.GetValues(typeof(SceneGraphCapture)))
            {
                Assert.That(SceneGraphCaptureOption.Parse(level, out var known), Is.EqualTo(level));
                Assert.That(known, Is.True);
            }

            bool ok;
            Assert.That(SceneGraphCaptureOption.Parse((SceneGraphCapture)9, out ok), Is.EqualTo(SceneGraphCapture.None));
            Assert.That(ok, Is.False);
        }

        [Test]
        public void TheLaunchOptionIsStoredByConstantNameUnderTheUnityPrefix()
        {
            Assert.That(Options.CaptureSceneGraph, Is.EqualTo("com.bugsee.option.unity.capture-scene-graph"));
            var map = new AndroidLaunchOptions { CaptureSceneGraph = SceneGraphCapture.StructureWithNames }.ToDictionary();
            Assert.That(map[Options.CaptureSceneGraph], Is.EqualTo("StructureWithNames"));
            var ios = new IOSLaunchOptions { CaptureSceneGraph = SceneGraphCapture.None }.ToDictionary();
            Assert.That(ios[Options.CaptureSceneGraph], Is.EqualTo("None"));
            var built = new OptionsBuilder().CaptureSceneGraph(SceneGraphCapture.SceneWithNames).Build();
            Assert.That(built[Options.CaptureSceneGraph], Is.EqualTo("SceneWithNames"));
            Assert.That(new OptionsBuilder().CaptureSceneGraph(SceneGraphCapture.Scene).Build()[Options.CaptureSceneGraph], Is.EqualTo("Scene"));
            Assert.That(new OptionsBuilder().CaptureSceneGraph(SceneGraphCapture.Structure).Build()[Options.CaptureSceneGraph], Is.EqualTo("Structure"));
            foreach (SceneGraphCapture level in Enum.GetValues(typeof(SceneGraphCapture)))
                Assert.That(SceneGraphCaptureOption.Parse(SceneGraphCaptureOption.ToWire(level), out _), Is.EqualTo(level));
        }

        [Test]
        public void AnUndefinedLevelIsNeverWrittenAsALevel()
        {
            var wire = SceneGraphCaptureOption.ToWire((SceneGraphCapture)5);
            Assert.That(wire, Is.EqualTo("5"));
            Assert.That(SceneGraphCaptureOption.Parse(wire, out var ok), Is.EqualTo(SceneGraphCapture.None));
            Assert.That(ok, Is.False);
            Assert.That(SceneGraphCaptureOption.SendsNames((SceneGraphCapture)5), Is.False);
            Assert.That(SceneGraphCaptureOption.SendsPositions((SceneGraphCapture)5), Is.False);
        }

        [Test]
        public void TheDefaultSendsPositionsAndNoNames()
        {
            Assert.That(SceneGraphCaptureOption.Default, Is.EqualTo(SceneGraphCapture.Scene));
            Assert.That(SceneGraphCaptureOption.SendsNames(SceneGraphCaptureOption.Default), Is.False);
            Assert.That(SceneGraphCaptureOption.SendsPositions(SceneGraphCaptureOption.Default), Is.True);
            Assert.That(new ManagedViewBudget().Level, Is.EqualTo(SceneGraphCapture.Scene), "a budget made without a level is the default one, not one with names");
        }

        // The two facets of every level: names and positions are chosen independently.
        [TestCase(SceneGraphCapture.None, false, false)]
        [TestCase(SceneGraphCapture.Structure, false, false)]
        [TestCase(SceneGraphCapture.StructureWithNames, true, false)]
        [TestCase(SceneGraphCapture.Scene, false, true)]
        [TestCase(SceneGraphCapture.SceneWithNames, true, true)]
        public void EveryLevelSaysWhetherItSendsNamesAndPositions(SceneGraphCapture level, bool names, bool positions)
        {
            Assert.That(SceneGraphCaptureOption.SendsNames(level), Is.EqualTo(names));
            Assert.That(SceneGraphCaptureOption.SendsPositions(level), Is.EqualTo(positions));
        }

        // A project that stored the level as a number (a serialized enum field) under the first names, NamesOnly = 1 and All = 2, still
        // gets what those sent: the tree with names, and the tree with names plus positions. The new levels took new numbers.
        [Test]
        public void TheNumbersOfTheEarlierValuesStillMeanWhatTheySent()
        {
            Assert.That((int)SceneGraphCapture.None, Is.EqualTo(0));
            Assert.That((int)SceneGraphCapture.StructureWithNames, Is.EqualTo(1), "was NamesOnly");
            Assert.That((int)SceneGraphCapture.SceneWithNames, Is.EqualTo(2), "was All");
            Assert.That((int)SceneGraphCapture.Structure, Is.EqualTo(3));
            Assert.That((int)SceneGraphCapture.Scene, Is.EqualTo(4));
            Assert.That(SceneGraphCaptureOption.SendsNames((SceneGraphCapture)1) && !SceneGraphCaptureOption.SendsPositions((SceneGraphCapture)1), Is.True);
            Assert.That(SceneGraphCaptureOption.SendsNames((SceneGraphCapture)2) && SceneGraphCaptureOption.SendsPositions((SceneGraphCapture)2), Is.True);
        }

        // The names builds before the rename wrote. Each is read as what it sent then (both sent names), never as more.
        [TestCase("NamesOnly", SceneGraphCapture.StructureWithNames)]
        [TestCase("names_only", SceneGraphCapture.StructureWithNames)]
        [TestCase("Names-Only", SceneGraphCapture.StructureWithNames)]
        [TestCase("All", SceneGraphCapture.SceneWithNames)]
        [TestCase("all", SceneGraphCapture.SceneWithNames)]
        public void TheEarlierValueNamesAreReadAsWhatTheySent(string value, SceneGraphCapture expected)
        {
            Assert.That(SceneGraphCaptureOption.Parse(value, out var ok), Is.EqualTo(expected));
            Assert.That(ok, Is.True);
            Assert.That(SceneGraphCaptureOption.ToWire(expected), Is.Not.EqualTo(value), "the earlier name is read, never written");
        }

        [Test]
        public void TheValueNamesAWarningListsAreTheEnumNames()
        {
            // (every name once; the list is in the order of the levels, the enum's numbers are not: see TheNumbersOfTheEarlierValuesStillMeanWhatTheySent)
            Assert.That(SceneGraphCaptureOption.ValueNames.Split(new[] { ", " }, StringSplitOptions.None), Is.EquivalentTo(Enum.GetNames(typeof(SceneGraphCapture))));
        }

        // What reaches the reply at each level, through the engine: the same snapshot every time, one that holds names, boxes and a scene
        // and says it may emit them all (as if a walk had read everything). The level of the capture alone decides what is written.
        [TestCase(SceneGraphCapture.Structure, false, false)]
        [TestCase(SceneGraphCapture.StructureWithNames, true, false)]
        [TestCase(SceneGraphCapture.Scene, false, true)]
        [TestCase(SceneGraphCapture.SceneWithNames, true, true)]
        public void TheReplyCarriesNamesOnlyAtTheWithNamesLevels(SceneGraphCapture level, bool names, bool positions)
        {
            var snapshot = TreeSnapshot();
            snapshot.Scene = Fixture();
            var worker = new List<Action>();
            var engine = new ManagedViewCaptureEngine(
                () => 1000.0, worker.Add, (d, a) => new Timer(_ => { }, null, Timeout.Infinite, Timeout.Infinite),
                b => new SceneSource(snapshot), x => { }, () => 1.0, _ => { });
            var replies = new List<string>();
            engine.Submit(new ManagedViewRequests.Once(replies.Add), 1000.0, () => 1f, false, level);
            engine.Pump();
            foreach (var w in worker.ToArray()) w();
            Assert.That(replies.Count, Is.EqualTo(1));
            var json = replies[0];
            JsonDocument.Parse(json);
            Assert.That(json.Contains("\"name\""), Is.EqualTo(names));
            Assert.That(json.Contains("Public crate"), Is.EqualTo(names));
            Assert.That(json.Contains("Secret crate"), Is.EqualTo(names));
            Assert.That(json.Contains("\"bounds\""), Is.EqualTo(positions));
            Assert.That(JsonDocument.Parse(json).RootElement.TryGetProperty("scene", out _), Is.EqualTo(positions), "the scene block goes with the positions");
            var marked = JsonDocument.Parse(json).RootElement.TryGetProperty("names_omitted", out var marker);
            Assert.That(marked, Is.EqualTo(!names), "the root says when the reply was made without names, and only then");
            if (marked) Assert.That(marker.ValueKind, Is.EqualTo(JsonValueKind.True));
            Assert.That(json, Does.Contain("\"components\":\"MeshRenderer\""), "the component type names are in every tree");
            Assert.That(json, Does.Contain("\"class_name\":\"MeshRenderer\""), "a node without a name is still labelled by its class");
        }

        [Test]
        public void AWalkThatReadNoNamesWritesNoneWhateverTheLevel()
        {
            var snapshot = TreeSnapshot();
            snapshot.EmitNames = false;
            var worker = new List<Action>();
            var engine = new ManagedViewCaptureEngine(
                () => 1000.0, worker.Add, (d, a) => new Timer(_ => { }, null, Timeout.Infinite, Timeout.Infinite),
                b => new SceneSource(snapshot), x => { }, () => 1.0, _ => { });
            var replies = new List<string>();
            engine.Submit(new ManagedViewRequests.Once(replies.Add), 1000.0, () => 1f, false, SceneGraphCapture.SceneWithNames);
            engine.Pump();
            foreach (var w in worker.ToArray()) w();
            Assert.That(replies.Count, Is.EqualTo(1));
            Assert.That(replies[0], Does.Not.Contain("crate"));
        }

        [Test]
        public void WithoutNamesTheTreeIsTheSameJsonMinusTheNameKeys()
        {
            var with = ManagedViewTreeJson.Write(TreeSnapshot().ToTree(), null, 0, 1f, null, out _, out _, new ManagedViewWriteOptions());
            var without = ManagedViewTreeJson.Write(TreeSnapshot().ToTree(), null, 0, 1f, null, out _, out _, new ManagedViewWriteOptions { EmitNames = false });
            Assert.That(without, Does.Not.Contain("\"name\""));
            Assert.That(without.Replace(",\"names_omitted\":true", string.Empty),
                Is.EqualTo(with.Replace("\"name\":\"Secret crate\",", string.Empty).Replace("\"name\":\"Public crate\",", string.Empty)), "apart from the root's marker");
            foreach (var node in JsonDocument.Parse(without).RootElement.GetProperty("subitems").EnumerateArray())
            {
                Assert.That(node.GetProperty("class_name").GetString(), Is.EqualTo("MeshRenderer"));
                Assert.That(node.GetProperty("options").GetProperty("components").GetString(), Is.EqualTo("MeshRenderer"));
                Assert.That(node.GetProperty("options").TryGetProperty("name", out _), Is.False);
            }
        }

        // The marker of a reply without names (specs: sdk/wrapper-data-requests): on the root, only there, only when true.
        [Test]
        public void TheRootSaysWhenNamesWereOmittedAndOnlyTheRoot()
        {
            Assert.That(ManagedViewTreeJson.NamesOmittedKey, Is.EqualTo("names_omitted"), "the wire name: a spec key, pinned");
            var without = ManagedViewTreeJson.Write(TreeSnapshot().ToTree(), null, 0, 1f, null, out _, out _, new ManagedViewWriteOptions { EmitNames = false });
            var root = JsonDocument.Parse(without).RootElement;
            Assert.That(root.GetProperty("names_omitted").ValueKind, Is.EqualTo(JsonValueKind.True));
            foreach (var node in root.GetProperty("subitems").EnumerateArray())
                Assert.That(node.TryGetProperty("names_omitted", out _), Is.False, "a root-only key");
            Assert.That(without.Split(new[] { "names_omitted" }, StringSplitOptions.None).Length, Is.EqualTo(2), "written once");
        }

        [Test]
        public void AReplyWithNamesCarriesNoMarker_AsEveryReplyBeforeTheMarkerExisted()
        {
            var with = ManagedViewTreeJson.Write(TreeSnapshot().ToTree(), null, 0, 1f, null, out _, out _, new ManagedViewWriteOptions());
            var plain = ManagedViewTreeJson.Write(TreeSnapshot().ToTree(), null, 0, 1f);
            Assert.That(with, Does.Not.Contain("names_omitted"));
            Assert.That(plain, Does.Not.Contain("names_omitted"), "the writer without options writes the tree it always wrote");
            Assert.That(with, Is.EqualTo(plain));
        }

        [Test]
        public void TheMarkerIsThereWhateverElseTheRootCarries()
        {
            // With a secure rectangle over everything, with positions left out, on a tree cut by its deadline and beside a scene block.
            var secured = ManagedViewTreeJson.Write(TreeSnapshot().ToTree(), new[] { 0, 0, 5000, 5000 }, 1, 1f, null, out _, out _, new ManagedViewWriteOptions { EmitNames = false });
            Assert.That(JsonDocument.Parse(secured).RootElement.GetProperty("names_omitted").GetBoolean(), Is.True);
            var structure = ManagedViewTreeJson.Write(TreeSnapshot().ToTree(), null, 0, 1f, null, out _, out _, new ManagedViewWriteOptions { EmitNames = false, EmitBounds = false });
            Assert.That(JsonDocument.Parse(structure).RootElement.GetProperty("names_omitted").GetBoolean(), Is.True);
            Assert.That(structure, Does.Not.Contain("bounds"));
            // (the writer asks its deadline every 16th node: a tree big enough to be asked, and so to be cut)
            var big = new ManagedViewSnapshot(4);
            var bigRoot = big.Add(ManagedViewSnapshot.NoParent, 0, null, "UnityPlayer", null);
            big.SetBounds(bigRoot, 0, 0, 100, 100);
            for (var i = 0; i < 40; i++) big.Add(bigRoot, 10 + i, null, "Node", "n" + i);
            var cut = JsonDocument.Parse(ManagedViewTreeJson.Write(big.ToTree(), null, 0, 1f, () => true, out _, out var wasCut, new ManagedViewWriteOptions { EmitNames = false })).RootElement;
            Assert.That(wasCut, Is.True, "the deadline did cut this tree");
            Assert.That(cut.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(cut.GetProperty("names_omitted").GetBoolean(), Is.True);
            Assert.That(cut.GetProperty("subitems").GetArrayLength(), Is.LessThan(40));
            string treeOnly = null;
            var opts = new ManagedViewWriteOptions { EmitNames = false, Scene = ManagedViewSceneBuilder.Build(Fixture()), OnTreeWritten = j => treeOnly = j };
            var withScene = JsonDocument.Parse(ManagedViewTreeJson.Write(TreeSnapshot().ToTree(), null, 0, 1f, null, out _, out _, opts)).RootElement;
            Assert.That(withScene.GetProperty("names_omitted").GetBoolean(), Is.True);
            Assert.That(withScene.TryGetProperty("scene", out _), Is.True);
            Assert.That(JsonDocument.Parse(treeOnly).RootElement.GetProperty("names_omitted").GetBoolean(), Is.True, "the tree-only fallback says it too");
        }

        [Test]
        public void ANodeWithNeitherNameNorComponentsWritesNoOptionsAndIsLabelledGameObject()
        {
            var t = new ManagedViewSnapshot(4);
            var root = t.Add(ManagedViewSnapshot.NoParent, 0, null, "UnityPlayer", null);
            t.SetBounds(root, 0, 0, 100, 100);
            t.Add(root, 7, null, null, "Hero 1");
            var json = ManagedViewTreeJson.Write(t.ToTree(), null, 0, 1f, null, out _, out _, new ManagedViewWriteOptions { EmitNames = false });
            var kid = JsonDocument.Parse(json).RootElement.GetProperty("subitems")[0];
            Assert.That(kid.GetProperty("class_name").GetString(), Is.EqualTo("GameObject"));
            Assert.That(kid.TryGetProperty("options", out _), Is.False);
            Assert.That(json, Does.Not.Contain("Hero"));
        }

        [Test]
        public void WithoutNamesASecureRectangleStillWithholdsTheComponentLists()
        {
            var json = ManagedViewTreeJson.Write(TreeSnapshot().ToTree(), Secure, 1, 1f, null, out var secured, out _, new ManagedViewWriteOptions { EmitNames = false });
            var withNames = ManagedViewTreeJson.Write(TreeSnapshot().ToTree(), Secure, 1, 1f, null, out var securedWithNames, out _, new ManagedViewWriteOptions());
            Assert.That(secured, Is.EqualTo(securedWithNames), "the same nodes are protected");
            var kids = JsonDocument.Parse(json).RootElement.GetProperty("subitems");
            Assert.That(kids[0].TryGetProperty("options", out _), Is.False, "under the rectangle: no component list either");
            Assert.That(kids[1].GetProperty("options").GetProperty("components").GetString(), Is.EqualTo("MeshRenderer"));
            Assert.That(withNames, Does.Contain("Public crate"));
        }

        [Test]
        public void TheSceneIsBuiltOnlyOnceTheTreeHasBeenWrittenInFull()
        {
            var built = 0;
            var opts = new ManagedViewWriteOptions { SceneFactory = () => { built++; return ManagedViewSceneBuilder.Build(Fixture()); } };
            var big = new ManagedViewSnapshot(4);
            var root = big.Add(ManagedViewSnapshot.NoParent, 0, null, "UnityPlayer", null);
            big.SetBounds(root, 0, 0, 100, 100);
            for (var i = 0; i < 100; i++) big.Add(root, 10 + i, null, "Node", "n");
            ManagedViewTreeJson.Write(big.ToTree(), null, 0, 1f, () => true, out _, out var cut, opts);
            Assert.That(cut, Is.True);
            Assert.That(built, Is.EqualTo(0), "a cut tree never pays for the scene");
            var json = ManagedViewTreeJson.Write(TreeSnapshot().ToTree(), null, 0, 1f, null, out _, out _, opts);
            Assert.That(built, Is.EqualTo(1));
            Assert.That(JsonDocument.Parse(json).RootElement.GetProperty("scene").GetProperty("objects_sent").GetInt32(), Is.EqualTo(2));
        }

        [Test]
        public void TheOptionReachesNativeUnchangedOnBothPlatforms()
        {
            var options = new Dictionary<string, object> { [Options.CaptureSceneGraph] = "SceneWithNames" };
            Assert.That(OptionPlatformGate.ForIos(options)[Options.CaptureSceneGraph], Is.EqualTo("SceneWithNames"));
            Assert.That(OptionPlatformGate.ForAndroid(options)[Options.CaptureSceneGraph], Is.EqualTo("SceneWithNames"));
        }
    }
}
