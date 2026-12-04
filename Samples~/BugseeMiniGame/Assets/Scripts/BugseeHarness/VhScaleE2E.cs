using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using Bugsee.Internal;
using Bugsee.WrapperPolicy;
using UnityEngine;

namespace Bugsee.Sample
{
    /// <summary>
    /// Measurement scenario for the managed view hierarchy capture (BUGSEE_E2E_SCENARIO=vhscale, or vhscaleunsliced). For each N of
    /// 500, 1500, 5000 and 20000 it builds a synthetic scene (N objects under groups, about 60% cheap 3D renderers on a shared mesh and
    /// material and 40% uGUI-style RectTransforms under an overlay canvas, some rotated), records the frame time while idle, then asks
    /// the native SDK for the managed view hierarchy <c>Runs</c> times with <c>Bugsee.CaptureViewHierarchy()</c> and logs for each capture
    /// the numbers the wrapper recorded (<see cref="ManagedViewDiagnostics"/>: main-thread ms, slices, worker ms, total ms to reply, nodes,
    /// chars, truncated, outcome) and the frame-time percentiles of the frames from the call until 300 ms after the reply. It ends with one
    /// <c>[VHSCALE] summary</c> line per N (idle against capture-window percentiles, pooled over the runs). Works in release builds
    /// (the numbers come from the diagnostics class, not from a log line). <c>vhscaleunsliced</c> takes the whole snapshot in one frame
    /// (a 1 s slice) to show what slicing buys. Not self-checking: it logs measurements, no PASS/FAIL.
    /// <c>vhscaleupload</c> (<see cref="RunUpload"/>) builds the same kind of scene for each N (default 2000, 5000, 20000), lets it stand and uploads
    /// ONE manual report per N titled <c>e2e-vhscale-&lt;N&gt;-&lt;runId&gt;</c>, so the stored view tree (with its 3D scene block) can be opened in the web viewer.
    /// Every capture line also counts the reply's tree nodes, its scene objects and the scene objects without a tree node (<c>boxesWithoutNode</c>, which
    /// must be 0: the viewer links a box and its row by the id). <c>vhscalepause</c> (<see cref="RunPause"/>) times the one read no frame slices: what a
    /// pause of the player does to a running capture.
    /// </summary>
    static class VhScaleE2E
    {
        static readonly int[] DefaultCounts = { 500, 1500, 5000, 20000 };
        static int[] Counts = DefaultCounts;
        const int Runs = 8;
        const int IdleFrames = 300;
        const float AfterReplySeconds = 0.3f;

        /// <summary>
        /// Parses the optional object-count list (comma separated, e.g. "1000,5000"); null or unusable gives the default 500, 1500, 5000, 20000.
        /// 0 (<c>vhscale</c>, <c>vhscaleunsliced</c>, <c>vhscalepause</c>) is the sample's own world as it stands: no synthetic object, the camera untouched.
        /// </summary>
        public static int[] ParseCounts(string list, int[] fallback = null)
        {
            fallback = fallback ?? DefaultCounts;
            if (string.IsNullOrEmpty(list)) return fallback;
            var parsed = new List<int>();
            foreach (var part in list.Split(','))
                if (int.TryParse(part.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 0) parsed.Add(n);
            return parsed.Count == 0 ? fallback : parsed.ToArray();
        }

        public static readonly int[] DefaultUploadCounts = { 2000, 5000, 20000 };

        /// <summary>Parses the optional list of node ceilings (comma separated; 0 is the SDK's own); null or unusable gives null (the SDK's own only).</summary>
        public static int[] ParseCeilings(string list)
        {
            if (string.IsNullOrEmpty(list)) return null;
            var parsed = new List<int>();
            foreach (var part in list.Split(','))
                if (int.TryParse(part.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 0) parsed.Add(n);
            return parsed.Count == 0 ? null : parsed.ToArray();
        }

        /// <summary>
        /// Builds a synthetic scene of N objects in front of the main camera (spread and sized so the viewer shows a picture), waits for it to stand,
        /// asks for one managed view hierarchy capture (logged as <c>[VHSCALE] upload n=..</c>) and uploads one manual report titled
        /// <c>e2e-vhscale-N-runId</c>. <paramref name="sliceMs"/> is the main-thread slice of the walk (default 1000: the whole snapshot in one frame, so the
        /// tree is read to its end, its deadline or its node ceiling and the scene read gets to run; 0 keeps the SDK's 5% slices, on which a phone spends the tree's
        /// whole window on the tree). <paramref name="maxNodes"/> above 0 is the tree's node ceiling for these captures instead of the SDK's own (1500 is the cap
        /// the tree had before, for a report to compare with). Logs <c>[VHSCALE] upload requested</c> per report and <c>[VHSCALE] upload done</c> at the end.
        /// </summary>
        static bool _uploadRunning;

        public static IEnumerator RunUpload(string runId, int[] counts, double sliceMs = 1000, int maxNodes = 0)
        {
            // a second start (the Launch action resets the scenario timer while it runs) would build a second fixture on top of the first
            if (_uploadRunning) { Debug.Log("[VHSCALE] upload already running, second start ignored"); yield break; }
            _uploadRunning = true;
            var list = counts ?? DefaultUploadCounts;
            Debug.Log("[VHSCALE] upload start launched=" + Bugsee.IsLaunched + " dev=" + Debug.isDebugBuild + " unity=" + Application.unityVersion
                + " screen=" + Screen.width + "x" + Screen.height + " counts=" + string.Join(",", list) + " sliceMs=" + sliceMs + " maxNodes=" + maxNodes);
            ManagedViewDiagnostics.LogEveryCapture = true;
            ManagedViewDiagnostics.SliceMsOverride = sliceMs;
            var ceilingBefore = ManagedViewDiagnostics.MaxNodesOverride;
            if (maxNodes > 0) ManagedViewDiagnostics.MaxNodesOverride = maxNodes;
            // The scene read visits renderers in hierarchy order and spends its budget on what it meets first: the sample's own world (hidden from the
            // camera by the synthetic layer mask, so never "visible") would eat it before it reaches the synthetic objects. Switch those roots off while
            // the scenes stand (the roots with a camera or an audio listener and the harness's own stay), and restore them at the end.
            var hidden = HideOtherRoots();
            try
            {
                foreach (var n in list)
                {
                    if (n <= 0) continue; // (a report of the sample's own world is any manual report)
                    var root = Build(n, true);
                    yield return new WaitForSecondsRealtime(4f);
                    // settled: 60 frames in a row under 40 ms (the scene's creation and its GC spikes are over), at most 20 s
                    var calm = 0;
                    var settleStart = Time.realtimeSinceStartup;
                    while (calm < 60 && Time.realtimeSinceStartup - settleStart < 20f)
                    {
                        yield return null;
                        calm = Time.unscaledDeltaTime * 1000f < 40f ? calm + 1 : 0;
                    }
                    Debug.Log("[VHSCALE] upload n=" + n + " settled=" + (calm >= 60) + " waitedS=" + F(Time.realtimeSinceStartup - settleStart) + " frameMs=" + F(Time.unscaledDeltaTime * 1000f));
                    var before = ManagedViewDiagnostics.Count;
                    Bugsee.CaptureViewHierarchy();
                    var started = Time.realtimeSinceStartup;
                    while (ManagedViewDiagnostics.Count == before && Time.realtimeSinceStartup - started < 15f) yield return null;
                    var st = ManagedViewDiagnostics.Count > before ? ManagedViewDiagnostics.Last : null;
                    Debug.Log("[VHSCALE] upload n=" + n + (st == null ? " NO CAPTURE RECORDED" : " outcome=" + st.Outcome + " nodes=" + st.Nodes + " chars=" + st.Chars
                        + " truncated=" + st.Truncated + " scene=" + st.Scene + " sceneObjects=" + st.SceneObjects + " sceneCameras=" + st.SceneCameras
                        + " sceneChars=" + st.SceneChars + " sceneTruncated=" + st.SceneTruncated + " totalMs=" + F(st.TotalMs)));
                    yield return new WaitForSecondsRealtime(1f);
                    var title = "e2e-vhscale-" + n + "-" + runId;
                    Bugsee.Upload(title, "synthetic scene of " + n + " objects, managed view hierarchy with the 3D scene block");
                    Debug.Log("[VHSCALE] upload requested " + title);
                    yield return new WaitForSecondsRealtime(20f);
                    UnityEngine.Object.Destroy(root);
                    yield return new WaitForSecondsRealtime(1f);
                }
            }
            finally
            {
                foreach (var go in hidden) if (go != null) go.SetActive(true);
                ManagedViewDiagnostics.SliceMsOverride = 0;
                ManagedViewDiagnostics.MaxNodesOverride = ceilingBefore;
                ManagedViewDiagnostics.LogEveryCapture = false;
                RestoreCamera();
                _uploadRunning = false;
                Debug.Log("[VHSCALE] upload done");
            }
        }

        static List<GameObject> HideOtherRoots()
        {
            var hidden = new List<GameObject>();
            var me = UnityEngine.Object.FindObjectOfType<BugseeSampleBootstrap>();
            var mine = me != null ? me.transform.root.gameObject : null;
            for (var i = 0; i < UnityEngine.SceneManagement.SceneManager.sceneCount; i++)
                foreach (var go in UnityEngine.SceneManagement.SceneManager.GetSceneAt(i).GetRootGameObjects())
                    if (go != mine && go.activeSelf && go.GetComponentInChildren<Camera>(true) == null && go.GetComponentInChildren<AudioListener>(true) == null)
                    {
                        go.SetActive(false);
                        hidden.Add(go);
                    }
            return hidden;
        }

        /// <param name="ceilings">
        /// The tree's node ceilings to measure on each scene, one after the other (<see cref="ManagedViewDiagnostics.MaxNodesOverride"/>; 0 is the
        /// SDK's own). Null: the SDK's own only. "1500,0" compares the cap the tree had before with the ceiling it has now, on the same scene in one launch.
        /// </param>
        /// <param name="checkWriter">
        /// True: every reply is also written by the reference writer and the two texts are compared (<see cref="ManagedViewDiagnostics.CheckWriter"/>);
        /// the counts are logged per capture and at the end. The comparison runs on the worker after the reply and allocates what the old
        /// writer did, so the heap and the worker times of such a run are not measurements.
        /// </param>
        public static IEnumerator Run(bool unsliced, int[] counts = null, int[] ceilings = null, bool checkWriter = false)
        {
            Counts = counts ?? DefaultCounts;
            if (ceilings == null || ceilings.Length == 0) ceilings = new[] { 0 };
            var ceilingBefore = ManagedViewDiagnostics.MaxNodesOverride;
            var gcModeAtStart = GcMode();
            Debug.Log("[VHSCALE] start launched=" + Bugsee.IsLaunched + " dev=" + Debug.isDebugBuild + " unity=" + Application.unityVersion
                + " refresh=" + RefreshHz() + " target=" + Application.targetFrameRate + " vsync=" + QualitySettings.vSyncCount
                + " screen=" + Screen.width + "x" + Screen.height + " runs=" + Runs + " unsliced=" + unsliced
                + " ceilings=" + string.Join(",", ceilings) + " defaultCeiling=" + ManagedViewBudget.DefaultMaxNodes
                + " checkWriter=" + checkWriter + " warmUpMs=" + F(ManagedViewDiagnostics.WarmUpMs));
            CheckProjection();
            yield return MicroCost();
            RestoreCamera(); // (MicroCost's synthetic scene set the camera to draw only its layer: N=0 measures the world the game draws)
            ManagedViewDiagnostics.LogEveryCapture = true;
            ManagedViewDiagnostics.KeepReplies = true; // (a reference to each reply, read after the capture's window: no allocation inside it)
            ManagedViewDiagnostics.CheckWriter = checkWriter;
            var checksBefore = ManagedViewDiagnostics.WriterChecks; // (the counters are the process's: this run reports its own)
            var mismatchesBefore = ManagedViewDiagnostics.WriterMismatches;
            ManagedViewDiagnostics.SliceMsOverride = unsliced ? 1000 : 0;
            try
            {
                foreach (var n in Counts)
                {
                    var root = n > 0 ? Build(n) : null; // (0: the sample's own world, the camera as the game set it)
                    yield return new WaitForSecondsRealtime(3f);
                    var idle = new List<float>();
                    for (var i = 0; i < IdleFrames; i++) { yield return null; idle.Add(Time.unscaledDeltaTime * 1000f); }
                    Debug.Log("[VHSCALE] n=" + n + " idle " + Percentiles(idle));
                    // What the managed heap in use grows by over 30 frames with nothing captured and the collector off (the game's own
                    // allocations): the capture's heapKB below is measured the same way, so this is its noise floor.
                    var gcModeIdle = GcOff();
                    var idleHeap = HeapNow();
                    for (var i = 0; i < 30; i++) yield return null;
                    var idleHeapKb = (HeapNow() - idleHeap) / 1024.0;
                    GcRestore(gcModeIdle);
                    Debug.Log("[VHSCALE] n=" + n + " idle heap growth over 30 frames, collector off: " + F(idleHeapKb) + " KB");

                    foreach (var ceiling in ceilings)
                    {
                        ManagedViewDiagnostics.MaxNodesOverride = ceiling;
                        var pooled = new List<float>();
                        var pooledWalk = new List<float>();
                        var mains = new List<double>();
                        var totals = new List<double>();
                        for (var run = 1; run <= Runs; run++)
                        {
                            var before = ManagedViewDiagnostics.Count;
                            var frames = new List<float>(512);
                            var walkFrames = new List<float>(64); // the frames from the call until the reply: the walk's slices are in these
                            // The managed heap the capture allocates on both threads (the snapshot, the tree, the JSON and its copies): what the heap in
                            // use grows by from the call to the frame that sees the reply, with the collector off in between so nothing is freed under the count.
                            // Odd runs start with nothing kept from the capture before (what a report's one capture allocates); even runs use the
                            // arrays the odd run left (a second capture inside the 30 s the arrays are kept).
                            var fresh = run % 2 == 1;
                            if (fresh) ManagedViewDiagnostics.DropBuffers();
                            var keptBefore = ManagedViewDiagnostics.KeptBufferBytes;
                            GC.Collect();
                            yield return null;
                            var gcMode = GcOff();
                            var heapBefore = HeapNow();
                            var heapKb = -1.0;
                            var calledAt = Time.realtimeSinceStartup;
                            Bugsee.CaptureViewHierarchy();
                            var repliedAt = -1f;
                            ManagedViewCaptureStats observed = null;
                            string reply = null;
                            while (Time.realtimeSinceStartup - calledAt < 5f)
                            {
                                yield return null;
                                frames.Add(Time.unscaledDeltaTime * 1000f);
                                if (repliedAt < 0) walkFrames.Add(Time.unscaledDeltaTime * 1000f);
                                if (repliedAt < 0 && ManagedViewDiagnostics.Count > before)
                                {
                                    heapKb = (HeapNow() - heapBefore) / 1024.0;
                                    GcRestore(gcMode);
                                    repliedAt = Time.realtimeSinceStartup;
                                    observed = ManagedViewDiagnostics.Last; // kept now: a capture the SDK starts later must not replace it
                                    reply = ManagedViewDiagnostics.LastReply;
                                }
                                if (repliedAt >= 0 && Time.realtimeSinceStartup - repliedAt >= AfterReplySeconds) break;
                            }

                            if (repliedAt < 0) GcRestore(gcMode);

                            var st = observed;
                            if (repliedAt < 0 || st == null || ManagedViewDiagnostics.Count != before + 1)
                            {
                                Debug.Log("[VHSCALE] n=" + n + " ceiling=" + ceiling + " run=" + run + " NO REPLY RECORDED (or another capture intervened)");
                            }
                            else
                            {
                                CountLinks(reply, out var replyNodes, out var replySceneObjects, out var withoutNode);
                                Debug.Log("[VHSCALE] n=" + n + " ceiling=" + ceiling + " run=" + run + " outcome=" + st.Outcome + " nodes=" + st.Nodes + " chars=" + st.Chars
                                    + " mainMs=" + F(st.MainMs) + " slices=" + st.Slices + " maxSliceMs=" + F(st.MaxSliceMs) + " workerMs=" + F(st.WorkerMs)
                                    + " workerStartMs=" + F(st.WorkerStartMs) + " treeWrittenMs=" + F(st.TreeWrittenMs)
                                    + " totalMs=" + F(st.TotalMs) + " truncated=" + st.Truncated + " cut=" + st.Cut
                                    + " snapshotSlots=" + st.SnapshotCapacity + " snapshotKB=" + F(st.SnapshotBytes / 1024.0) + " heapKB=" + F(heapKb)
                                    + " fresh=" + fresh + " keptBeforeKB=" + F(keptBefore / 1024.0) + " keptAfterKB=" + F(ManagedViewDiagnostics.KeptBufferBytes / 1024.0)
                                    + " bufferReused=" + st.BufferReused + " bufferEstimate=" + st.BufferEstimate + " bufferCapacity=" + st.BufferCapacity
                                    + " handOffMs=" + F(st.HandOffMs) + " replyCallMs=" + F(st.ReplyCallMs)
                                    + (checkWriter ? " writerChecks=" + (ManagedViewDiagnostics.WriterChecks - checksBefore) + " writerMismatches=" + (ManagedViewDiagnostics.WriterMismatches - mismatchesBefore) : "")
                                    + " scene=" + st.Scene + " sceneObjects=" + st.SceneObjects + " sceneCameras=" + st.SceneCameras + " sceneChars=" + st.SceneChars
                                    + " sceneUnits=" + st.SceneUnits + " sceneRenderers=" + st.SceneRenderers + " sceneMainMs=" + F(st.SceneMainMs) + " sceneWorkerMs=" + F(st.SceneWorkerMs) + " sceneTruncated=" + st.SceneTruncated
                                    + " usPerNode=" + (st.Nodes > 0 ? (st.MainMs * 1000.0 / st.Nodes).ToString("F2", CultureInfo.InvariantCulture) : "n/a")
                                    + " replyNodes=" + replyNodes + " replySceneObjects=" + replySceneObjects + " boxesWithoutNode=" + withoutNode
                                    + " maxShare=" + Optional(st, "MaxShare") + " raisedSlices=" + Optional(st, "RaisedSlices") + " estimatedUnits=" + Optional(st, "EstimatedUnits")
                                    + " msPerUnit=" + Optional(st, "MsPerUnit")
                                    + " walkFrameMax=" + F(Max(walkFrames)) + " walkFrameList=" + string.Join(",", walkFrames.ConvertAll(x => x.ToString("F1", CultureInfo.InvariantCulture)))
                                    + " frames " + Percentiles(frames) + " walkFrames " + Percentiles(walkFrames));
                                mains.Add(st.MainMs);
                                totals.Add(st.TotalMs);
                            }

                            pooled.AddRange(frames);
                            pooledWalk.AddRange(walkFrames);
                            yield return new WaitForSecondsRealtime(1.5f);
                        }

                        Debug.Log("[VHSCALE] summary n=" + n + " ceiling=" + ceiling + " idle " + Percentiles(idle) + " | capture-window " + Percentiles(pooled) + " | walk-window " + Percentiles(pooledWalk)
                            + " | mainMs median=" + F(Median(mains)) + " max=" + F(Max(mains)) + " | totalMs median=" + F(Median(totals)) + " max=" + F(Max(totals))
                            + " | monoHeapKB=" + (UnityEngine.Profiling.Profiler.GetMonoHeapSizeLong() / 1024) + " monoUsedKB=" + (UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong() / 1024));
                    }

                    ManagedViewDiagnostics.MaxNodesOverride = ceilingBefore;
                    if (root != null) UnityEngine.Object.Destroy(root);
                    RestoreCamera(); // (a 0 after this N measures the world the game draws)
                    yield return null;
                }
            }
            finally
            {
                ManagedViewDiagnostics.SliceMsOverride = 0;
                ManagedViewDiagnostics.MaxNodesOverride = ceilingBefore;
                ManagedViewDiagnostics.LogEveryCapture = false;
                ManagedViewDiagnostics.KeepReplies = false;
                ManagedViewDiagnostics.CheckWriter = false;
                GcRestore(gcModeAtStart); // (a capture that never replied, or a scenario stopped mid-capture, left the collector off)
                RestoreCamera();
                if (checkWriter)
                    Debug.Log("[VHSCALE] writer check: compared=" + (ManagedViewDiagnostics.WriterChecks - checksBefore) + " mismatched=" + (ManagedViewDiagnostics.WriterMismatches - mismatchesBefore)
                        + (ManagedViewDiagnostics.WriterChecks == checksBefore ? " (nothing compared: inconclusive)" : "")
                        + (ManagedViewDiagnostics.WriterMismatch == null ? "" : " first: " + ManagedViewDiagnostics.WriterMismatch));
                Debug.Log("[VHSCALE] done");
            }
        }

        static long HeapNow() => GC.GetTotalMemory(false);

        // The collector's mode as it is (a player only: the Editor does not support switching it, and reads as enabled).
        static UnityEngine.Scripting.GarbageCollector.Mode GcMode()
        {
            try { return UnityEngine.Scripting.GarbageCollector.GCMode; }
            catch (Exception) { return UnityEngine.Scripting.GarbageCollector.Mode.Enabled; }
        }

        // Switches the collector off and returns the mode it was in, for GcRestore.
        static UnityEngine.Scripting.GarbageCollector.Mode GcOff()
        {
            var was = GcMode();
            GcRestore(UnityEngine.Scripting.GarbageCollector.Mode.Disabled);
            return was;
        }

        static void GcRestore(UnityEngine.Scripting.GarbageCollector.Mode mode)
        {
            try { UnityEngine.Scripting.GarbageCollector.GCMode = mode; }
            catch (Exception) { }
        }

        // Every 3D scene object of a reply must have the tree node with its id (specs: sdk/viewtree-scene, rule 10; the viewer links a box and
        // its row by it). Counts the reply's tree nodes, its scene objects and the scene objects with no node; -1 each for no reply. The scene is
        // the root's last key, after the tree; a name that holds the text "id":" is escaped in the JSON, so the pattern only finds the keys.
        internal static void CountLinks(string json, out int treeNodes, out int sceneObjects, out int withoutNode)
        {
            treeNodes = sceneObjects = withoutNode = -1;
            if (json == null) return;
            var sceneAt = json.LastIndexOf(",\"scene\":{", StringComparison.Ordinal);
            var tree = sceneAt < 0 ? json : json.Substring(0, sceneAt);
            var ids = new HashSet<string>();
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(tree, "\"id\":\"([^\"]*)\"")) ids.Add(m.Groups[1].Value);
            treeNodes = ids.Count;
            sceneObjects = 0;
            withoutNode = 0;
            if (sceneAt < 0) return;
            var objectsAt = json.IndexOf("\"objects\":[", sceneAt, StringComparison.Ordinal);
            if (objectsAt < 0) return;
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(json.Substring(objectsAt), "\"id\":\"([^\"]*)\""))
            {
                sceneObjects++;
                if (!ids.Contains(m.Groups[1].Value)) withoutNode++;
            }
        }

        /// <summary>
        /// <c>vhscalepause</c>: times the one read of the managed view hierarchy that no frame slices, the one a pause of the player makes
        /// (MainThreadDispatcher.OnApplicationPause: the rest of the walk is read at once). For each N (the synthetic objects on top of the sample's
        /// own world; 0: that world alone, the camera untouched) it asks for a capture <c>Runs</c> times and, in the first frame the capture runs, does what the pause does without pausing
        /// the player (<see cref="ManagedViewDiagnostics.FlushAsOnPause"/>: the same read on the same thread; works on every platform), timing that
        /// call. Logs <c>[VHSCALE] pause n=.. run=..</c> per capture (callMs: the whole unsliced read) with the reply's tree nodes, scene objects and
        /// scene objects without a node, and a <c>[VHSCALE] pause summary</c> per N.
        /// </summary>
        public static IEnumerator RunPause(int[] counts)
        {
            if (counts == null || counts.Length == 0) counts = new[] { 0, 5000 };
            Debug.Log("[VHSCALE] pause start launched=" + Bugsee.IsLaunched + " dev=" + Debug.isDebugBuild + " unity=" + Application.unityVersion
                + " screen=" + Screen.width + "x" + Screen.height + " counts=" + string.Join(",", counts) + " runs=" + Runs + " flushTreeMs=" + F(ManagedViewRequests.FlushTreeMs));
            ManagedViewDiagnostics.LogEveryCapture = true;
            ManagedViewDiagnostics.KeepReplies = true;
            GameObject root = null;
            try
            {
                foreach (var n in counts)
                {
                    root = n > 0 ? Build(n) : null;
                    yield return new WaitForSecondsRealtime(4f);
                    var calls = new List<double>();
                    var totals = new List<double>();
                    for (var run = 1; run <= Runs; run++)
                    {
                        var before = ManagedViewDiagnostics.Count;
                        Bugsee.CaptureViewHierarchy();
                        // Android asks from its UI thread, so the capture starts in a later frame; iOS starts it inside the call.
                        for (var waited = 0; waited < 60 && !ManagedViewDiagnostics.IsCapturing && ManagedViewDiagnostics.Count == before; waited++) yield return null;
                        if (!ManagedViewDiagnostics.IsCapturing)
                        {
                            // the capture never started, or already replied (iOS answers a tiny scene inside the request): no pause to time
                            Debug.Log("[VHSCALE] pause n=" + n + " run=" + run + " skipped: no capture running at the pause");
                            yield return new WaitForSecondsRealtime(1.5f);
                            continue;
                        }

                        var sw = System.Diagnostics.Stopwatch.StartNew();
                        ManagedViewDiagnostics.FlushAsOnPause();
                        sw.Stop();
                        var callMs = sw.Elapsed.TotalMilliseconds;
                        // (a walk that had already been handed to the worker reads nothing at the pause: such a run is not a pause timing)
                        var flushed = callMs >= 0.5;
                        var started = Time.realtimeSinceStartup;
                        while (ManagedViewDiagnostics.Count == before && Time.realtimeSinceStartup - started < 5f) yield return null;
                        var st = ManagedViewDiagnostics.Count == before + 1 ? ManagedViewDiagnostics.Last : null;
                        if (st == null)
                        {
                            Debug.Log("[VHSCALE] pause n=" + n + " run=" + run + " NO REPLY RECORDED (or another capture intervened)");
                        }
                        else
                        {
                            CountLinks(ManagedViewDiagnostics.LastReply, out var treeNodes, out var sceneObjects, out var withoutNode);
                            Debug.Log("[VHSCALE] pause n=" + n + " run=" + run + " outcome=" + st.Outcome + " nodes=" + st.Nodes + " callMs=" + F(callMs)
                                + " mainMs=" + F(st.MainMs) + " slices=" + st.Slices + " maxSliceMs=" + F(st.MaxSliceMs) + " sceneMainMs=" + F(st.SceneMainMs)
                                + " handOffMs=" + F(st.HandOffMs) + " totalMs=" + F(st.TotalMs) + " truncated=" + st.Truncated + " scene=" + st.Scene
                                + " sceneObjects=" + st.SceneObjects + " sceneTruncated=" + st.SceneTruncated
                                + " replyNodes=" + treeNodes + " replySceneObjects=" + sceneObjects + " boxesWithoutNode=" + withoutNode + " flushed=" + flushed);
                            if (flushed)
                            {
                                calls.Add(callMs);
                                totals.Add(st.TotalMs);
                            }
                        }

                        yield return new WaitForSecondsRealtime(1.5f);
                    }

                    Debug.Log("[VHSCALE] pause summary n=" + n + " callMs median=" + F(Median(calls)) + " max=" + F(Max(calls))
                        + " | totalMs median=" + F(Median(totals)) + " max=" + F(Max(totals)));
                    if (root != null) UnityEngine.Object.Destroy(root);
                    RestoreCamera();
                    root = null;
                    yield return null;
                }
            }
            finally
            {
                if (root != null) UnityEngine.Object.Destroy(root);
                ManagedViewDiagnostics.KeepReplies = false;
                ManagedViewDiagnostics.LogEveryCapture = false;
                RestoreCamera();
                Debug.Log("[VHSCALE] done");
            }
        }


        // The wrapper projects box corners with the camera's matrices copied once (ManagedViewProjection) instead of one
        // Camera.WorldToScreenPoint call per corner; this compares the two on this device.
        static void CheckProjection()
        {
            var cam = Camera.main;
            if (cam == null) { Debug.Log("[VHSCALE] projection check skipped: no main camera"); return; }
            var view = cam.worldToCameraMatrix;
            var proj = cam.projectionMatrix;
            var v = new float[16];
            var q = new float[16];
            for (var r = 0; r < 4; r++)
            for (var c = 0; c < 4; c++) { v[r * 4 + c] = view[r, c]; q[r * 4 + c] = proj[r, c]; }
            var px = cam.pixelRect;
            var mine = new ManagedViewProjection(v, q, px.x, px.y, px.width, px.height);
            var rnd = new System.Random(7);
            var maxDiff = 0f;
            var disagree = 0;
            const int points = 2000;
            for (var i = 0; i < points; i++)
            {
                var p = cam.transform.position + cam.transform.forward * (float)(rnd.NextDouble() * 60 - 10)
                    + cam.transform.right * (float)(rnd.NextDouble() * 80 - 40) + cam.transform.up * (float)(rnd.NextDouble() * 60 - 30);
                var u = cam.WorldToScreenPoint(p);
                var ok = mine.TryProject(p.x, p.y, p.z, out var sx, out var sy);
                if (ok != (u.z > 0f)) { disagree++; continue; }
                if (ok) maxDiff = Mathf.Max(maxDiff, Mathf.Abs(sx - u.x), Mathf.Abs(sy - u.y));
            }

            Debug.Log("[VHSCALE] projection check ortho=" + cam.orthographic + " points=" + points + " maxDiffPx=" + maxDiff.ToString("F4", CultureInfo.InvariantCulture)
                + " frontTestDisagreements=" + disagree);
        }

        // The main-thread cost of each Unity read the walk makes, in microseconds per call, over 1000 objects of the synthetic mix: shows
        // what a node costs and which read dominates (the walk's per-node cost bounds how much the 5% slices can take).
        static IEnumerator MicroCost()
        {
            var root = Build(1000);
            yield return null;
            var all = new List<GameObject>();
            var stack = new Stack<Transform>();
            stack.Push(root.transform);
            while (stack.Count > 0)
            {
                var t = stack.Pop();
                all.Add(t.gameObject);
                for (var i = 0; i < t.childCount; i++) stack.Push(t.GetChild(i));
            }

            var comps = new List<Component>();
            var cam = Camera.main;
            long sink = 0;
            var sw = new System.Diagnostics.Stopwatch();
            var lines = new List<string>();
            void Time(string label, Action<GameObject> read)
            {
                for (var warm = 0; warm < 2; warm++)
                {
                    sw.Restart();
                    foreach (var go in all) read(go);
                    sw.Stop();
                }

                lines.Add(label + "=" + (sw.Elapsed.TotalMilliseconds * 1000.0 / all.Count).ToString("F2", CultureInfo.InvariantCulture));
            }

            Time("activeInHierarchy", go => sink += go.activeInHierarchy ? 1 : 0);
            Time("GetInstanceID", go => sink += go.GetInstanceID());
            Time("GetHashCode", go => sink += go.GetHashCode());
            Time("name", go => sink += go.name.Length);
            Time("transform", go => sink += go.transform != null ? 1 : 0);
            Time("GetComponents", go => { go.GetComponents(typeof(Component), comps); sink += comps.Count; comps.Clear(); });
            Time("TryGetComponent<Canvas>", go => sink += go.TryGetComponent<Canvas>(out _) ? 1 : 0);
            Time("TryGetComponent<Renderer>", go => sink += go.TryGetComponent<Renderer>(out _) ? 1 : 0);
            Time("Renderer.bounds", go => { if (go.TryGetComponent<Renderer>(out var r)) sink += (long)r.bounds.size.x; });
            Time("GetWorldCorners", go => { if (go.transform is RectTransform rt) { rt.GetWorldCorners(Corners4); sink += (long)Corners4[0].x; } });
            Time("OwnCorners", go => { if (go.transform is RectTransform rt) { OwnCorners(rt, Corners12); sink += (long)Corners12[0]; } });
            Time("childCount", go => sink += go.transform.childCount);
            Time("GetChild", go => { var t = go.transform; if (t.childCount > 0) sink += t.GetChild(0).GetInstanceID(); });
            Time("GetType().Name", go => { if (go.TryGetComponent<Transform>(out var tr)) sink += tr.GetType().Name.Length; });
            CheckReads(all);
            PrefixCloseCost();
            Debug.Log("[VHSCALE] cost us/call over " + all.Count + " objects: " + string.Join(" ", lines) + " (sink " + sink + ")");
            Alternatives(all, cam);
            UnityEngine.Object.Destroy(root);
            yield return null;
        }

        // What the reply timer does at its deadline when the worker has written the tree but not the scene: closes the published prefix into a
        // string (two copies of the tree's text). Wall time and the managed heap it allocated, for the tree of 1500, 4000 and 8000 nodes
        // (about 190 characters a node), best and worst of five, ms. Logged as `[VHSCALE] prefix close`.
        static void PrefixCloseCost()
        {
            var sw = new System.Diagnostics.Stopwatch();
            var lines = new List<string>();
            foreach (var nodes in new[] { 1500, 4000, 8000 })
            {
                var chars = new char[nodes * 190];
                for (var i = 0; i < chars.Length; i++) chars[i] = (char)('a' + i % 26);
                var prefix = new global::Bugsee.WrapperPolicy.ManagedViewJsonPrefix(chars, chars.Length - 1);
                double best = double.MaxValue, worst = 0;
                long heap = 0;
                for (var pass = 0; pass < 5; pass++)
                {
                    var before = GC.GetTotalMemory(false);
                    sw.Restart();
                    var text = prefix.Close();
                    sw.Stop();
                    heap = GC.GetTotalMemory(false) - before;
                    var ms = sw.Elapsed.TotalMilliseconds;
                    if (ms < best) best = ms;
                    if (ms > worst) worst = ms;
                    if (text.Length != chars.Length) Debug.Log("[VHSCALE] prefix close: wrong length");
                }

                lines.Add(nodes + " nodes " + (chars.Length * 2 / 1024) + " KB text: " + F(best) + ".." + F(worst) + " ms, last pass heap delta, collector on, so a collection in it hides the growth: " + heap / 1024 + " KB");
            }

            Debug.Log("[VHSCALE] prefix close " + string.Join("; ", lines));
        }

        // The walk's managed per-node work against what it replaced, in nanoseconds per call on this device (best of three passes), over
        // the same objects. Old way then new way: cmp.unityNull / cmp.refNull, cmp.GetType+Dictionary / cmp.GetType+TypeCache / cmp.is ...
        // else TypeCache (the same named components in all three) (cmp.GetType alone and cmp.is x4, the four type tests the walk made per component, are the parts), seen.HashSet /
        // seen.IdSet, the two budget rows, the two box rows. The clock and the go/transform rows are single reads the walk makes, or could
        // make instead (activeSelf). Logged as `[VHSCALE] alt ns/call`.
        static void Alternatives(List<GameObject> all, Camera cam)
        {
            var comps = new List<Component>();
            var scratch = new List<Component>();
            var ids = new int[all.Count];
            for (var i = 0; i < all.Count; i++)
            {
                ids[i] = all[i].GetInstanceID();
                all[i].GetComponents(typeof(Component), scratch);
                comps.AddRange(scratch);
            }

            var lines = new List<string>();
            long sink = 0;
            var sw = new System.Diagnostics.Stopwatch();
            void Best(string label, int calls, Action pass)
            {
                var best = double.MaxValue;
                for (var rep = 0; rep < 3; rep++)
                {
                    sw.Restart();
                    pass();
                    sw.Stop();
                    best = Math.Min(best, sw.Elapsed.TotalMilliseconds);
                }

                lines.Add(label + "=" + (best * 1e6 / Math.Max(calls, 1)).ToString("F0", CultureInfo.InvariantCulture));
            }

            // Unity's == (asks the object whether its native half exists) against a reference comparison, per component
            Best("cmp.unityNull", comps.Count, () => { for (var i = 0; i < comps.Count; i++) if (comps[i] == null) sink++; });
            Best("cmp.refNull", comps.Count, () => { for (var i = 0; i < comps.Count; i++) if ((object)comps[i] == null) sink++; });
            // the type of a component and what it is called: GetType alone, with the old Dictionary<Type, string>, with the per-type cache
            Best("cmp.GetType", comps.Count, () => { for (var i = 0; i < comps.Count; i++) if (comps[i].GetType() == null) sink++; });
            // The three rows that find a component's name read the same components, the ones the walk names (no transform, no canvas
            // renderer: the walk leaves those out before it asks for a type), so they do the same work. Per component of the whole list, as the other rows.
            var named = comps.FindAll(c => !(c is Transform) && !(c is CanvasRenderer));
            var names = new Dictionary<Type, string>();
            Best("cmp.GetType+Dictionary", comps.Count, () =>
            {
                for (var i = 0; i < named.Count; i++)
                {
                    var type = named[i].GetType();
                    if (!names.TryGetValue(type, out var name)) { name = type.Name; names[type] = name; }
                    sink += name.Length;
                }
            });
            var cache = new ManagedViewTypeCache(t => typeof(Renderer).IsAssignableFrom(t) ? 4 : 0);
            Best("cmp.GetType+TypeCache", comps.Count, () => { for (var i = 0; i < named.Count; i++) sink += cache.Of(named[i].GetType()).Name.Length; });
            Best("cmp.is MeshFilter|MeshRenderer else TypeCache", comps.Count, () =>
            {
                for (var i = 0; i < named.Count; i++)
                {
                    var c = named[i];
                    if (c is MeshFilter) sink += 10;
                    else if (c is MeshRenderer) sink += 12;
                    else sink += cache.Of(c.GetType()).Name.Length;
                }
            });
            Best("cmp.is x4", comps.Count, () =>
            {
                for (var i = 0; i < comps.Count; i++)
                {
                    var c = comps[i];
                    if (c is Transform) continue;
                    if (c is CanvasRenderer) continue;
                    if (c is Canvas) sink++;
                    if (c is Renderer) sink++;
                }
            });
            // the set of ids read
            Best("seen.HashSet", ids.Length, () => { var set = new HashSet<int>(ids.Length); for (var i = 0; i < ids.Length; i++) if (set.Add(ids[i])) sink++; });
            Best("seen.IdSet", ids.Length, () => { var set = new ManagedViewIdSet(ids.Length); for (var i = 0; i < ids.Length; i++) if (set.Add(ids[i])) sink++; });
            // the clock, as the slice and the budget ask it (a delegate that calls a delegate), and bare
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Func<double> now = () => clock.ElapsedTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            var limit = double.MaxValue;
            Func<bool> expired = () => now() >= limit;
            const int reads = 20000;
            Best("clock.delegates", reads, () => { for (var i = 0; i < reads; i++) if (expired()) sink++; });
            Best("clock.bare", reads, () => { for (var i = 0; i < reads; i++) sink += System.Diagnostics.Stopwatch.GetTimestamp() & 1; });
            var budget = new ManagedViewBudget(maxNodes: int.MaxValue, expired: expired);
            Best("budget.IsExhausted+TryTake", reads, () => { for (var i = 0; i < reads; i++) if (!budget.IsExhausted && budget.TryTake(1)) sink++; });
            Best("budget.IsExhausted+TryTakeAfterCheck", reads, () => { for (var i = 0; i < reads; i++) if (!budget.IsExhausted && budget.TryTakeAfterCheck(1)) sink++; });
            if (cam != null)
            {
                // a renderer's box on screen: eight corners through TryProject (and the Dictionary<Camera, ...> lookup per node), and TryProjectBox
                var view = cam.worldToCameraMatrix;
                var proj = cam.projectionMatrix;
                var v = new float[16];
                var q = new float[16];
                for (var r = 0; r < 4; r++)
                for (var c = 0; c < 4; c++) { v[r * 4 + c] = view[r, c]; q[r * 4 + c] = proj[r, c]; }
                var px = cam.pixelRect;
                var projection = new ManagedViewProjection(v, q, px.x, px.y, px.width, px.height);
                var byCamera = new Dictionary<Camera, ManagedViewProjection> { { cam, projection } };
                var corners = new Vector3[8];
                var f = cam.transform.position + cam.transform.forward * 20f;
                Best("box.8xTryProject+Dictionary", ids.Length, () =>
                {
                    for (var i = 0; i < ids.Length; i++)
                    {
                        if (cam == null) continue;
                        byCamera.TryGetValue(cam, out var p);
                        var k = 0;
                        for (var sx = -1; sx <= 1; sx += 2)
                        for (var sy = -1; sy <= 1; sy += 2)
                        for (var sz = -1; sz <= 1; sz += 2)
                            corners[k++] = new Vector3(f.x + sx * 0.5f, f.y + sy * 0.5f, f.z + sz * 0.5f);
                        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
                        for (var n = 0; n < 8; n++)
                        {
                            if (!p.TryProject(corners[n].x, corners[n].y, corners[n].z, out var x, out var y)) break;
                            if (float.IsNaN(x) || float.IsNaN(y)) break;
                            if (x < minX) minX = x;
                            if (x > maxX) maxX = x;
                            if (y < minY) minY = y;
                            if (y > maxY) maxY = y;
                        }

                        sink += (long)(maxX - minX) + (long)(maxY - minY);
                    }
                });
                Best("box.TryProjectBox", ids.Length, () =>
                {
                    for (var i = 0; i < ids.Length; i++)
                        if (projection.TryProjectBox(f.x, f.y, f.z, 0.5f, 0.5f, 0.5f, out var minX, out var minY, out var maxX, out var maxY)) sink += (long)(maxX - minX) + (long)(maxY - minY);
                });
            }

            // the native reads the walk could swap or drop: activeSelf for activeInHierarchy, the layer, a second childCount
            Best("go.activeInHierarchy", all.Count, () => { for (var i = 0; i < all.Count; i++) if (all[i].activeInHierarchy) sink++; });
            Best("go.activeSelf", all.Count, () => { for (var i = 0; i < all.Count; i++) if (all[i].activeSelf) sink++; });
            Best("go.layer", all.Count, () => { for (var i = 0; i < all.Count; i++) sink += all[i].layer; });
            Best("go.unityNull", all.Count, () => { for (var i = 0; i < all.Count; i++) if (all[i] == null) sink++; });
            var transforms = all.ConvertAll(go => go.transform);
            Best("transform.childCount", transforms.Count, () => { for (var i = 0; i < transforms.Count; i++) sink += transforms[i].childCount; });
            Best("transform.gameObject", transforms.Count, () => { for (var i = 0; i < transforms.Count; i++) if ((object)transforms[i].gameObject != null) sink++; });
            Debug.Log("[VHSCALE] alt ns/call over " + all.Count + " objects, " + comps.Count + " components: " + string.Join(" ", lines) + " (sink " + sink + ")");
        }

        const int SyntheticLayer = 31;
        static int? _cullingBefore;
        static Camera _cullingCamera;

        static void RestoreCamera()
        {
            if (_cullingBefore != null && _cullingCamera != null) _cullingCamera.cullingMask = _cullingBefore.Value;
            _cullingBefore = null;
            _cullingCamera = null;
        }

        static readonly Vector3[] Corners4 = new Vector3[4];
        static readonly float[] Corners12 = new float[12];

        static void OwnCorners(RectTransform rt, float[] into)
        {
            var r = rt.rect;
            var m = rt.localToWorldMatrix;
            ManagedViewCorners.World(
                m.m00, m.m01, m.m02, m.m03, m.m10, m.m11, m.m12, m.m13, m.m20, m.m21, m.m22, m.m23, m.m30, m.m31, m.m32, m.m33,
                r.x, r.y, r.xMax, r.yMax, into);
        }

        // The four world corners (ManagedViewCorners against RectTransform.GetWorldCorners, compared bit for bit) must match on this device. The id
        // comparison is informational: GetHashCode is not the instance id in a player.
        static void CheckReads(List<GameObject> all)
        {
            int idDiff = 0, rects = 0, cornerDiff = 0; // idDiff: GetHashCode against GetInstanceID, logged to show they are NOT the same value in a player
            foreach (var go in all)
            {
                if (go.GetHashCode() != go.GetInstanceID()) idDiff++;
                if (!(go.transform is RectTransform rt)) continue;
                rects++;
                rt.GetWorldCorners(Corners4);
                OwnCorners(rt, Corners12);
                for (var i = 0; i < 4; i++)
                    if (BitConverter.SingleToInt32Bits(Corners4[i].x) != BitConverter.SingleToInt32Bits(Corners12[i * 3])
                        || BitConverter.SingleToInt32Bits(Corners4[i].y) != BitConverter.SingleToInt32Bits(Corners12[i * 3 + 1])
                        || BitConverter.SingleToInt32Bits(Corners4[i].z) != BitConverter.SingleToInt32Bits(Corners12[i * 3 + 2])) { cornerDiff++; break; }
            }

            Debug.Log("[VHSCALE] reads check " + (cornerDiff == 0 ? "PASS" : "FAIL") + " objects=" + all.Count + " idMismatches=" + idDiff
                + " rectTransforms=" + rects + " cornerMismatches=" + cornerDiff);
        }

        static string RefreshHz()
        {
#if UNITY_2022_2_OR_NEWER
            return Screen.currentResolution.refreshRateRatio.value.ToString("F1", CultureInfo.InvariantCulture);
#else
            return Screen.currentResolution.refreshRate.ToString(CultureInfo.InvariantCulture);
#endif
        }

        // spread: the objects keep their drawn size under nested group parents (each local scale is divided by the parent's), so a big scene does not shrink to
        // nothing and the viewer shows a picture; the measurement scenarios keep the original compounding scales.
        static GameObject Build(int n, bool spread = false)
        {
            var root = new GameObject("VhScaleRoot") { layer = SyntheticLayer };
            var cam = Camera.main;
            if (cam == null)
            {
                var c = new GameObject("VhScaleCamera");
                c.transform.SetParent(root.transform);
                cam = c.AddComponent<Camera>();
                c.tag = "MainCamera";
            }

            // The synthetic objects live on their own layer and the main camera draws only that layer while they exist, so the sample's own
            // world (models, effects) does not set the frame time: what is measured is the capture's effect on a steady frame.
            if (_cullingBefore == null) { _cullingBefore = cam.cullingMask; cam.cullingMask = 1 << SyntheticLayer; _cullingCamera = cam; }
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            var mesh = cube.GetComponent<MeshFilter>().sharedMesh;
            // One instanced material: the renderers cost a few draw calls, so the frame time measures the capture, not the synthetic scene.
            var material = new Material(cube.GetComponent<MeshRenderer>().sharedMaterial) { enableInstancing = true };
            UnityEngine.Object.Destroy(cube);

            var canvasGo = new GameObject("VhScaleCanvas", typeof(RectTransform));
            canvasGo.transform.SetParent(root.transform, false);
            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;

            var camT = cam.transform;
            Transform world = root.transform;
            Transform ui = canvasGo.transform;
            var rnd = new System.Random(n);
            for (var i = 0; i < n; i++)
            {
                var group = i % 8 == 0;
                if (i % 5 < 3)
                {
                    var go = new GameObject(group ? "Group3D" + i : "Mesh" + i) { layer = SyntheticLayer };
                    go.AddComponent<MeshFilter>().sharedMesh = mesh;
                    var mr = go.AddComponent<MeshRenderer>();
                    mr.sharedMaterial = material;
                    var t = go.transform;
                    t.SetParent(i % 8 < 5 && i % 8 != 0 ? world : root.transform, false);
                    t.position = camT.position + camT.forward * (8 + rnd.Next(30)) + camT.right * (float)(rnd.NextDouble() * 12 - 6) + camT.up * (float)(rnd.NextDouble() * 8 - 4);
                    t.rotation = Quaternion.Euler(rnd.Next(360), rnd.Next(360), rnd.Next(360));
                    var size = 0.2f + (float)rnd.NextDouble();
                    if (spread)
                    {
                        var parentScale = t.parent.lossyScale.x;
                        t.localScale = Vector3.one * (size / (parentScale > 0.0001f ? parentScale : 1f));
                    }
                    else t.localScale = Vector3.one * size;
                    if (group) world = t;
                }
                else
                {
                    var go = new GameObject(group ? "Panel" + i : "Element" + i, typeof(RectTransform), typeof(CanvasRenderer));
                    var t = (RectTransform)go.transform;
                    t.SetParent(i % 8 != 0 ? ui : canvasGo.transform, false);
                    t.anchoredPosition = new Vector2(rnd.Next(-400, 400), rnd.Next(-800, 800));
                    t.sizeDelta = new Vector2(20 + rnd.Next(300), 20 + rnd.Next(200));
                    t.localRotation = Quaternion.Euler(0, 0, rnd.Next(4) == 0 ? rnd.Next(360) : 0);
                    if (group) ui = t;
                }
            }

            return root;
        }

        static string Percentiles(List<float> ms)
        {
            if (ms.Count == 0) return "frames=0";
            var a = ms.ToArray();
            Array.Sort(a);
            return "frames=" + a.Length + " p50=" + F(a[a.Length / 2]) + " p95=" + F(a[(int)(a.Length * 0.95)]) + " p99=" + F(a[Math.Min(a.Length - 1, (int)(a.Length * 0.99))])
                + " max=" + F(a[a.Length - 1]);
        }

        static double Median(List<double> v)
        {
            if (v.Count == 0) return 0;
            var a = v.ToArray();
            Array.Sort(a);
            return a[a.Length / 2];
        }

        // A field of the capture's statistics that an older package may not have (the harness also measures origin/main): "n/a" there.
        static string Optional(ManagedViewCaptureStats st, string field)
        {
            var f = typeof(ManagedViewCaptureStats).GetField(field);
            if (f == null) return "n/a";
            var v = f.GetValue(st);
            return v is double d ? d.ToString("F4", CultureInfo.InvariantCulture) : Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        static double Max(List<float> v)
        {
            var m = 0.0;
            foreach (var x in v) if (x > m) m = x;
            return m;
        }

        static double Max(List<double> v)
        {
            var m = 0.0;
            foreach (var x in v) if (x > m) m = x;
            return m;
        }

        static string F(double v) => v.ToString("F2", CultureInfo.InvariantCulture);
    }
}
