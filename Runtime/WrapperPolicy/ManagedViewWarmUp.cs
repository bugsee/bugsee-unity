namespace Bugsee.WrapperPolicy
{
    /// <summary>
    /// Runs the worker's half of a managed view capture once on a small made-up snapshot, so the first real capture does not pay for
    /// the first use of that code inside its deadlines. An IL2CPP player initialises a method's metadata and a class's statics the
    /// first time they run and reads the code from storage the first time it is touched; on a slow phone, seconds after a cold start,
    /// that made the first capture's worker several times slower than the ones after it (measurements: DESIGN.md, "The capture's write
    /// path"). Everything here is the code a capture runs: the snapshot, the writer with names, components, boxes, a secure rectangle
    /// and a deadline, the scene's conversion and its JSON, and the tree-only text the reply timer would close. Nothing is kept.
    /// </summary>
    public static class ManagedViewWarmUp
    {
        const int Nodes = 48;
        const int SceneObjects = 24;

        /// <summary>Call on a worker thread, once. Returns the characters written.</summary>
        public static int Run()
        {
            var json = Write();
            return json == null ? 0 : json.Length;
        }

        // The reply of the made-up snapshot (the tests read it: it must stay a whole reply that uses every part of the writer).
        internal static string Write()
        {
            var snapshot = new ManagedViewSnapshot(Nodes);
            var root = snapshot.Add(ManagedViewSnapshot.NoParent, 0, null, "UnityPlayer", null);
            snapshot.SetBounds(root, 0, 0, 1080, 1920);
            var parent = snapshot.Add(root, 1, "scene-1", "Scene", "Scene");
            for (var i = 2; i < Nodes; i++)
            {
                var node = snapshot.Add(parent, -1000 - i, null, i % 3 == 0 ? "Image" : "MeshRenderer", i % 4 == 0 ? null : (i % 3 == 1 ? "Say \"hi\"" : "Object"));
                snapshot.AddComponent(node, "MeshFilter");
                if (i % 2 == 0) snapshot.AddComponent(node, "MeshRenderer");
                if (i % 5 != 0) snapshot.SetBounds(node, i * 20.25f, i * 31.5f, 64, 48.125f);
                if (i % 7 == 0) parent = node;
            }

            snapshot.SetTruncated(parent);
            snapshot.AddSecureRects(new[] { 0, 0, 200, 200 }, 1);

            var scene = new ManagedViewSceneSnapshot();
            var view = new float[16];
            view[0] = 1; view[5] = 1; view[10] = -1; view[15] = 1; // a camera at the origin looking along +Z
            var projection = new float[16];
            projection[0] = 1.732f; projection[5] = 1.732f; projection[10] = -1.0006f; projection[11] = -0.6002f; projection[14] = -1;
            scene.AddCamera(1, new[] { 0f, 0f, 0f, 0f, 0f, 0f, 1f }, view, projection, 0.3f, 1000f, 0f, new[] { 0f, 0f, 1f, 1f }, -1, true, false, false);
            var matrix = new float[16];
            for (var i = 0; i < SceneObjects; i++)
            {
                // Boxes in front of the camera, every second one turned about Y (a rotation is written), sizes above and below 1.
                var turned = i % 2 == 1;
                matrix[0] = turned ? 0.8f : 1f; matrix[1] = 0; matrix[2] = turned ? 0.6f : 0f; matrix[3] = (i % 5 - 2) * 0.75f;
                matrix[4] = 0; matrix[5] = 1; matrix[6] = 0; matrix[7] = (i % 3 - 1) * 0.5f;
                matrix[8] = turned ? -0.6f : 0f; matrix[9] = 0; matrix[10] = turned ? 0.8f : 1f; matrix[11] = 6f + i;
                scene.AddObject(100 + i, (SceneObjectKind)(i % 8), i % 4, 0, matrix, 0, 0.5f, 0, 0.25f + i, 1.5f, 0.0125f);
            }

            scene.Seen = SceneObjects;
            scene.Frame = 1;
            scene.TimeScale = 1f;
            snapshot.Scene = scene;

            var closed = 0;
            var checks = 0;
            var options = new ManagedViewWriteOptions
            {
                OnTreeComplete = prefix => closed = prefix.Close().Length,
                SceneFactory = () => ManagedViewSceneBuilder.Build(scene, () => false, new ManagedViewSceneDocument()),
                SceneExpired = () => false,
            };
            var chars = new JsonCharBuffer(ManagedViewSnapshotJson.EstimateChars(snapshot, options));
            var json = ManagedViewSnapshotJson.Write(snapshot, chars, new ManagedViewWriteScratch(), () => ++checks < 0, out _, out _, options);
            snapshot.Reset();
            scene.Reset();
            return closed == 0 ? null : json;
        }
    }
}
