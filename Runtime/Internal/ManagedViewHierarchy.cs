using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Bugsee.Contracts.Options;
using Bugsee.WrapperPolicy;
using UnityEngine;
using UnityEngine.SceneManagement;
using Debug = UnityEngine.Debug;

namespace Bugsee.Internal
{
    /// <summary>
    /// Answers the native SDK's <c>requestData("vh")</c>: the Unity scene as the managed view hierarchy of the report
    /// (specs: sdk/wrapper-data-requests). The SDK asks on its main thread when it takes a report snapshot on that thread
    /// or Bugsee.CaptureViewHierarchy runs, and waits 500 ms from when the request returns; a later reply is ignored.
    ///
    /// Only Unity's main thread may read the scene (UnityEngine.Object, Transform, Renderer.bounds, Camera: no thread-safety
    /// flag on their icalls). So the main thread does the minimal read into a <see cref="ManagedViewSnapshot"/> of plain values, in
    /// slices of 5% of a frame, up to 10% when the rest of the walk needs it to end by its deadline (<see cref="ManagedViewWalker"/>,
    /// driven from <see cref="Pump"/>; <see cref="ManagedViewSliceShare"/>), and never waits. The tree and the
    /// JSON, the secure-rectangle test and the string escaping (pure managed code, <see cref="ManagedViewCaptureEngine"/>) run on a
    /// thread-pool thread, which also gives the reply: on Android through an attached JNI scope, on iOS through the P/Invoke
    /// completion (the iOS SDK's pass is claimed atomically and records on whichever thread answers). The capture is answered null
    /// by a timer at 400 ms if it has not replied, so a request is never late. A request made while Unity's main thread is blocked
    /// in a synchronous SDK call (a logged exception) is answered null at once.
    /// </summary>
    static class ManagedViewHierarchy
    {
        static readonly Stopwatch Clock = Stopwatch.StartNew();
        // The arrays a capture works in, kept for the next one within limits (ManagedViewBuffers): the walk takes its snapshot here, the
        // engine's worker the rest, and the worker gives all of it back. Dropped after 30 s without a capture and on Application.lowMemory.
        internal static readonly ManagedViewBuffers Buffers = new ManagedViewBuffers();
        static readonly ManagedViewCaptureEngine Engine = new ManagedViewCaptureEngine(
            NowMs, RunWorker, Schedule, Begin, Seal, SliceMs, Finished, Buffers);

        /// <summary>The sample's writer comparison (ManagedViewDiagnostics.CheckWriter): replies compared with the reference writer, how many differed, and where the first did.</summary>
        internal static int WriterChecks => Engine.WriterChecks;
        internal static int WriterMismatches => Engine.WriterMismatches;
        internal static string WriterMismatch => Engine.WriterMismatch;
        /// <summary>Main thread: a capture is running (requested and not yet replied).</summary>
        internal static bool IsBusy => Engine.IsBusy;
        static double _sliceMs = ManagedViewRequests.SliceMs(60);
        static bool _sceneChanged;
        static int _sliceFrame = -1;
        static string Fmt(double v, string format) => v.ToString(format, System.Globalization.CultureInfo.InvariantCulture);
        static bool _isDebugBuild; // read on the main thread (Begin); Debug.isDebugBuild is a Unity call

        static double NowMs() => Clock.ElapsedTicks * 1000.0 / Stopwatch.Frequency;

        static int _level = (int)SceneGraphCaptureOption.Default;

        /// <summary>What the reply carries; set from the launch options (<see cref="ApplyLaunchOptions"/>), readable from any thread.</summary>
        internal static SceneGraphCapture Level
        {
            get => (SceneGraphCapture)Volatile.Read(ref _level);
            set => Volatile.Write(ref _level, (int)value);
        }

        /// <summary>
        /// Reads <c>com.bugsee.option.unity.capture-scene-graph</c> from the options a launch or relaunch was given (absent: the default,
        /// <c>Scene</c>, which sends no object names; a relaunch that leaves it out resets it, as for every option). Call where the launch's managed hooks are installed.
        /// </summary>
        internal static void ApplyLaunchOptions(IDictionary<string, object> options)
        {
            object raw = null;
            if (options != null) options.TryGetValue(Options.CaptureSceneGraph, out raw);
            var level = SceneGraphCaptureOption.Parse(raw, out var recognized);
            if (!recognized)
                Debug.LogWarning("[Bugsee] " + Options.CaptureSceneGraph + " is \"" + InvariantText.Of(raw) + "\", not one of " + SceneGraphCaptureOption.ValueNames + ": "
                    + "the managed view hierarchy is not sent (an option that asks for less never sends more).");
            Level = level;
            WarmUp(level);
        }

        static int _warmedUp;

        // Once per process, when a launch turns the managed view hierarchy on: the worker's code runs on a small made-up snapshot on a
        // pool thread now, so the first capture does not pay for its first use inside the reply's deadlines (ManagedViewWarmUp).
        static void WarmUp(SceneGraphCapture level)
        {
            if (level == SceneGraphCapture.None || ManagedViewDiagnostics.SkipWarmUp) return;
            if (Interlocked.Exchange(ref _warmedUp, 1) != 0) return;
            try
            {
                RunWorker(() =>
                {
                    var started = NowMs();
                    ManagedViewWarmUp.Run();
                    ManagedViewDiagnostics.NoteWarmUp(NowMs() - started);
                });
            }
            catch (Exception) { /* no pool thread now: the first capture runs the code cold, as it did */ }
        }

        static void RunWorker(Action work) =>
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { work(); }
                catch (Exception) { /* the engine settles its own failures; nothing may escape a pool thread */ }
            });

        static IDisposable Schedule(double delayMs, Action action) =>
            new Timer(_ =>
            {
                try { action(); }
                catch (Exception) { }
            }, null, (long)Math.Ceiling(delayMs), Timeout.Infinite);

        // The base slice, 5% of a frame: of the display's (or Application.targetFrameRate's) frame, or of the game's real frame when that is
        // longer (smoothed, since a game that renders at 30 fps on a 60 Hz display has 33 ms frames, and the hitch this capture must not
        // cause is a share of those). The engine gives a slice up to twice this (10% of the same frame) when the walk needs it
        // (ManagedViewSliceShare), and reads the frame back from it, so both shares are of the frame measured here. That frame includes the
        // walk's own slice (as it did at 5%): 10% of it is about 11% of the frame the game would have had without the capture.
        static double SliceMs()
        {
            if (ManagedViewDiagnostics.SliceMsOverride > 0) return ManagedViewDiagnostics.SliceMsOverride;
            var frameMs = Time.unscaledDeltaTime * 1000.0;
            if (!(frameMs > 0)) return _sliceMs;
            _frameMs = _frameMs <= 0 ? frameMs : _frameMs * 0.7 + frameMs * 0.3;
            return Math.Max(MinSliceMs, Math.Min(_frameMs, MaxFrameMsForSlice) * ManagedViewRequests.FrameShare);
        }

        const double MinSliceMs = ManagedViewSliceShare.MinBaseSliceMs;
        const double MaxFrameMsForSlice = 100; // a 10 fps game gets at most a 5 ms slice (10 ms when the walk needs the 10%)
        static double _frameMs;

        /// <summary>
        /// Called on whichever thread the native SDK asks on. <paramref name="reply"/> runs exactly once, with the JSON
        /// or null (nothing to contribute), on the main thread (a null that needs no work) or a worker thread.
        /// <paramref name="pixelsPerNativeUnit"/> is read on the main thread. <paramref name="replyInlineIfSmall"/>: see
        /// <see cref="ManagedViewCaptureEngine.Submit"/> (iOS only).
        /// </summary>
        public static void Handle(string dataType, Func<float> pixelsPerNativeUnit, Action<string> reply, bool replyInlineIfSmall = false)
        {
            if (reply == null) return;
            IDisposable watchdog = null;
            var once = new ManagedViewRequests.Once(json =>
            {
                var t = Volatile.Read(ref watchdog);
                if (t != null) try { t.Dispose(); } catch (Exception) { }
                ManagedViewDiagnostics.NoteReply(json);
                reply(json);
            });
            var level = Level;
            if (dataType != ManagedViewTreeJson.DataType || level == SceneGraphCapture.None || ManagedViewRequests.IsMainThreadInBlockingNativeCall)
            {
                once.Reply(null);
                return;
            }

            // A request that waits for a main thread that is stalled or paused has no capture yet, so no timer of the engine's: this
            // one makes sure it is still answered inside the SDK's window (never from the main thread's queue after it).
            if (!MainThreadDispatcher.IsMainThread)
                Volatile.Write(ref watchdog, Schedule(ManagedViewRequests.ReplyDeadlineMs, () => once.Reply(null)));

            var askedAt = NowMs();
            MainThreadDispatcher.Run(() =>
            {
                try
                {
                    Engine.MaxNodes = ManagedViewDiagnostics.MaxNodesOverride; // 0 (always, outside the sample's measurement): the default ceiling
                    Engine.CheckWriter = ManagedViewDiagnostics.CheckWriter;   // false (always, outside the sample's measurement)
                    Engine.Submit(once, askedAt, pixelsPerNativeUnit, replyInlineIfSmall, level);
                    if (replyInlineIfSmall) _sliceFrame = Time.frameCount; // the inline slice is this frame's
                }
                catch (Exception ex)
                {
                    // Nothing to contribute: the report still carries the native half.
                    LogLater(ex.Message);
                    once.Reply(null);
                }
            });
        }

        /// <summary>Main thread, every frame (MainThreadDispatcher.Update): one slice of the running capture.</summary>
        internal static void Pump()
        {
            // One slice per frame: an iOS request that took its first slice inline in this frame does not get a second one.
            var frame = Time.frameCount;
            if (frame == _sliceFrame) return;
            _sliceFrame = frame;
            try { Engine.Pump(); }
            catch (Exception ex) { LogLater(ex.Message); }
        }

        /// <summary>Main thread: the app pauses and no frame will pump the walk; the rest of it is read now and the worker finishes the capture.</summary>
        internal static void Flush()
        {
            try { Engine.Flush(); }
            catch (Exception ex) { LogLater(ex.Message); }
        }

        /// <summary>Main thread: the player quits; the running capture is answered null now.</summary>
        internal static void Abort()
        {
            try { Engine.Abort(); }
            catch (Exception ex) { LogLater(ex.Message); }
        }

        static IManagedViewSource Begin(ManagedViewBudget budget)
        {
            _isDebugBuild = Debug.isDebugBuild;
            _frameMs = 0; // the smoothing starts from this capture's own frames
            var hz = Application.targetFrameRate;
#if UNITY_2022_2_OR_NEWER
            var display = Screen.currentResolution.refreshRateRatio.value;
#else
            double display = Screen.currentResolution.refreshRate;
#endif
            if (!(display >= 1.0)) display = 60.0;
            _sliceMs = ManagedViewRequests.SliceMs(hz > 0 ? Math.Min(hz, display) : display);
            return new ManagedViewWalker(budget);
        }

        static int[] _rectScratch;

        // Main thread: the secure rectangles that exist now join those seen earlier in the walk (see ManagedViewSnapshot.AddSecureRects).
        internal static void CollectSecureRects(ManagedViewSnapshot snapshot)
        {
            var count = SecureRectRegistry.Instance.CopyRects(0, ref _rectScratch);
            // The registry holds native pixels, the node boxes are Unity render pixels (Resolution Scaling, Screen.SetResolution, a
            // surface offset, an iOS scale that differs from the screen's): both go into the render pixels before the overlap test.
            if (count > 0)
            {
                global::Bugsee.Bugsee.ConvertSecureRectsToRender(_rectScratch, count);
                // The rectangles an earlier slice kept are in that slice's render space: a changed size covers everything for the rest of the walk.
                if (snapshot.NoteRenderSize(Screen.width, Screen.height))
                {
                    var all = new[] { -SecureRectSpace.Far, -SecureRectSpace.Far, SecureRectSpace.Far, SecureRectSpace.Far };
                    snapshot.AddSecureRects(all, 1);
                }
            }
            snapshot.AddSecureRects(_rectScratch, count);
        }

        static void Seal(ManagedViewSnapshot snapshot)
        {
            CollectSecureRects(snapshot);
            if (_sceneChanged && snapshot.Count > 0) snapshot.SetTruncated(0);
        }

        // Called on whichever thread settled the capture, which may be the SDK's own thread inside a request.
        static void Finished(ManagedViewCaptureStats stats)
        {
            ManagedViewDiagnostics.Record(stats);
            if (!_isDebugBuild && !ManagedViewDiagnostics.LogEveryCapture) return;
            // Logged on the next frame: a Debug.Log is captured by the SDK, and the SDK may be inside requestData right now. This runs on
            // the worker or the timer, so it must not create the dispatcher (a destroyed one is not recreated off the main thread).
            MainThreadDispatcher.PostIfAlive(() =>
            {
                if (stats.Outcome == "reply")
                    Debug.Log("[Bugsee] managed view hierarchy: " + stats.Nodes + " nodes, " + stats.Chars + " chars, walk "
                        + Fmt(stats.MainMs, "F1") + " ms in " + stats.Slices + " slices (longest " + Fmt(stats.MaxSliceMs, "F2")
                        + " ms), write " + Fmt(stats.WorkerMs, "F1") + " ms, total " + Fmt(stats.TotalMs, "F0") + " ms"
                        + (stats.Truncated ? ", truncated" : "") + ", secured " + stats.Secured
                        + (stats.Scene
                            ? "; scene " + stats.SceneObjects + " objects, " + stats.SceneCameras + " cameras, " + stats.SceneChars + " chars (units " + stats.SceneUnits + ", renderers looked at " + stats.SceneRenderers + "), read "
                                + Fmt(stats.SceneMainMs, "F1") + " ms, convert+write " + Fmt(stats.SceneWorkerMs, "F1") + " ms" + (stats.SceneTruncated ? ", truncated" : "")
                            : "; no scene"));
                else if (stats.Outcome.StartsWith("error", StringComparison.Ordinal))
                    Debug.LogWarning("[Bugsee] The managed view hierarchy could not be read: " + stats.Outcome);
                else
                    Debug.Log("[Bugsee] managed view hierarchy: answered null (" + stats.Outcome + ") after " + Fmt(stats.TotalMs, "F0") + " ms");
            });
        }

        static void LogLater(string error)
        {
            MainThreadDispatcher.Post(() => Debug.LogWarning("[Bugsee] The managed view hierarchy could not be read: " + error));
        }

        internal static void NoteSceneChange() => _sceneChanged = true;
        internal static void ClearSceneChange() => _sceneChanged = false;
    }

    /// <summary>
    /// The main-thread half: reads the scene into a <see cref="ManagedViewSnapshot"/> a slice at a time with an explicit stack (no
    /// recursion, so a slice can stop anywhere). Everything it holds across frames is a Unity object that may be destroyed
    /// before the next slice, so the first step that looks at it in a slice checks it (Unity null; inside a slice only the walk
    /// runs, so the answer holds until the slice ends) and a step that throws gives up that object's remaining children and
    /// nothing else. Objects move between slices: the snapshot is not one instant.
    ///
    /// One walk reads the tree and, at the levels with the 3D scene, the scene: a node that has a renderer or a world-space canvas gets
    /// its scene object in the visit that adds the node (<see cref="ManagedViewSnapshot.AddSceneObject"/>, under the node's id), so every
    /// box of the scene has its row in the tree, and a walk that a budget cuts leaves the same objects out of both.
    ///
    /// Order: root objects come before anything below them: every root object of every scene gets its node first (in hierarchy order),
    /// then the walk goes down into the root objects' subtrees, the smaller first (<see cref="ManagedViewRootOrder"/>, by
    /// <c>Transform.hierarchyCount</c>), depth-first inside each. One huge root object no longer takes the window from the rest. Nothing
    /// is guaranteed to fit: a budget spent while the roots are listed leaves later roots out, and one spent early in the descent cuts
    /// whichever subtree is being read. The children of every node are still read in hierarchy order, so the tree is the same as before.
    /// </summary>
    sealed class ManagedViewWalker : IManagedViewSource, IManagedViewProgress
    {
        static readonly float[] CornerValues = new float[12];
        static readonly List<Component> ComponentBuffer = new List<Component>();
        // What a component is to the walk, kept per type with its name (ManagedViewTypeCache: bounded, and dropped on Application.lowMemory).
        const int KindOther = 0, KindTransform = 1, KindCanvasRenderer = 2, KindCanvas = 3, KindRenderer = 4, KindBareScript = 5;
        static readonly ManagedViewTypeCache Types = new ManagedViewTypeCache(KindOfComponent);
        // The two components most objects of a 3D scene carry are recognised by a type test, which costs a fraction of GetType (see ReadComponents).
        static readonly string MeshFilterName = typeof(MeshFilter).Name;
        static readonly string MeshRendererName = typeof(MeshRenderer).Name;
        static readonly string[] NameBuffer = new string[ManagedViewSnapshot.MaxShownComponents];
        static int _nameCount;
        static bool _lowMemoryHooked;
        static readonly float[] ViewScratch = new float[16];
        static readonly float[] ProjectionScratch = new float[16];

        // The canvas a uGUI element sits under: an overlay canvas lays out in screen pixels already, any other is projected by a camera.
        struct CanvasContext
        {
            public bool Valid;
            public bool Projected; // a camera projects the corners (a destroyed one gives no geometry, never wrong geometry)
            public Camera Camera;  // not projected: the corners already are screen pixels
        }

        struct Frame
        {
            public Transform Transform;   // children come from here, or
            public GameObject[] Roots;    // from this list (a scene frame)
            public int Next;
            public int Node;              // snapshot index of the node the children hang under
            public int Depth;             // depth of that node
            public CanvasContext Canvas;
            public int Count;             // children it had when last looked at: fewer now means an earlier sibling went away and the indexes shifted
            public int Slice;             // the slice Count was read in: nothing changes the scene inside a slice, so it is read once per slice
            public bool Root;             // a root object's frame that waited for every root object to be listed (DeferRoot)
            public int Units;             // a root object's frame: the transforms below the root object (its hierarchyCount less itself)
        }

        // Node count of the previous capture: the next snapshot and seen-set start at that size (ManagedViewSnapshotSizing).
        static int _lastNodeCount;

        readonly ManagedViewSnapshot _snapshot;
        readonly ManagedViewBudget _budget;
        int _width, _height; // refreshed each slice (a rotation or a resolution change between slices)
        readonly Camera _camera;
        readonly MainThreadDispatcher _host;
        readonly List<Scene> _scenes = new List<Scene>();
        readonly ManagedViewIdSet _seen; // objects move between slices: one that was read is not read again
        readonly Dictionary<Camera, ManagedViewProjection> _projections = new Dictionary<Camera, ManagedViewProjection>();
        Camera _projectionCamera;                // the camera last projected with in this slice, and its matrices: most nodes in a row share one
        ManagedViewProjection _projection;
        bool _cameraAlive;                       // _camera != null, asked once per slice
        readonly bool _withNames;                // false (the default level): no object or scene name is read from the engine at all
        bool _cut;                               // the budget stopped the walk (node count or deadline): it is unwinding
        bool _stepRead;                          // the tree step in hand called into Unity before it found nothing left to read
        int _slice;                              // counts Step calls: what a frame read of its transform in this slice still holds
        Frame[] _stack;
        int _sp;
        // The subtrees of the root objects, waiting until every root object of every scene has its node; then pushed, the smallest on top.
        Frame[] _deferred;
        readonly ManagedViewRootOrder _rootOrder;
        int _deferredNext;   // the next waiting subtree, by its place in the sorted order
        bool _rootsSorted;
        // The three above, emptied, kept for the next walk (main thread; a walk takes them when it starts and gives them back when it ends, so a
        // walk that outlives another never shares them). Kept only up to KeptFrames each, and dropped on Application.lowMemory.
        static Frame[] _spareStack, _spareDeferred;
        static ManagedViewRootOrder _spareOrder;
        const int KeptFrames = 1024;
        // The walk's progress, for the share of the frame its slices get (IManagedViewProgress, ManagedViewSliceShare): kept per root subtree,
        // and per object the walk skips with its subtree (inactive, below the depth limit), never per node read. The units are the transforms
        // of the root objects' subtrees (Transform.hierarchyCount, read once per root object anyway, and once per skipped object).
        readonly ManagedViewWalkProgress _progress = new ManagedViewWalkProgress();
        int _sceneIndex;
        int _root;
        bool _finished;
        bool _treeDone;

        public ManagedViewSnapshot Snapshot => _snapshot;

        public long UnitsDone => _progress.Done(_snapshot.Count);

        // What is left: the waiting subtrees, the rest of the one being read, and (while a scene's root objects are listed) one unit for each of
        // its root objects not listed yet (a lower bound: their subtrees are not known until they are listed, and the scenes after it count
        // nothing until their turn). No more nodes than the ceiling allows.
        public long UnitsLeft
        {
            get
            {
                var listing = _sp > 0 && _stack[_sp - 1].Roots != null ? _stack[_sp - 1].Roots.Length - _stack[_sp - 1].Next : 0;
                return _progress.Left(_snapshot.Count, listing, _budget.MaxNodes, _finished || _treeDone || _cut, _sp == 0);
            }
        }

        public ManagedViewWalker(ManagedViewBudget budget)
        {
            _budget = budget;
            _stack = _spareStack ?? new Frame[32];
            _deferred = _spareDeferred ?? new Frame[16];
            _rootOrder = _spareOrder ?? new ManagedViewRootOrder();
            _spareStack = _spareDeferred = null;
            _spareOrder = null;
            var capacity = ManagedViewSnapshotSizing.Capacity(_lastNodeCount, budget.MaxNodes);
            _snapshot = ManagedViewHierarchy.Buffers.RentSnapshot(capacity); // (empty: a kept one was cleared when its reply was written)
            // (a small scene starts at the set's minimum, 1 KB)
            _seen = new ManagedViewIdSet(ManagedViewSnapshotSizing.PresizeSeenSet(capacity) ? capacity : 0);
            _withNames = SceneGraphCaptureOption.SendsNames(budget.Level);
            _snapshot.EmitNames = _withNames;
            _snapshot.EmitBounds = SceneGraphCaptureOption.SendsPositions(budget.Level);
            if (_snapshot.EmitBounds) _snapshot.Scene = ManagedViewHierarchy.Buffers.RentScene();

            if (!_lowMemoryHooked)
            {
                _lowMemoryHooked = true;
                Application.lowMemory += OnLowMemory;
            }

            _width = Screen.width;
            _height = Screen.height;
            _camera = Camera.main;
            _root = _snapshot.Add(ManagedViewSnapshot.NoParent, 0, null, "UnityPlayer", null);
            _snapshot.SetBounds(_root, 0, 0, _width, _height);
            _budget.TryTake(1);

            // Scenes first, then the DontDestroyOnLoad scene (SceneManager never lists it; Bugsee's own dispatcher object lives
            // there, so its scene is found through that object, and the object itself is left out).
            _host = MainThreadDispatcher.Ensure();
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (scene.isLoaded) _scenes.Add(scene);
            }

            if (_host != null && _host.gameObject.scene.IsValid()) _scenes.Add(_host.gameObject.scene);

            ManagedViewHierarchy.ClearSceneChange();
            SceneManager.sceneLoaded += OnSceneLoaded;
            SceneManager.sceneUnloaded += OnSceneUnloaded;
        }

        // What the walk keeps per type is dropped, and read again by the next capture that meets the types. Unity raises lowMemory on the
        // main thread; the caches are plain collections a slice may be reading, so a call from anywhere else is handed to the main thread.
        static void OnLowMemory()
        {
            ManagedViewHierarchy.Buffers.Drop(); // (thread-safe: the arrays kept between captures)
            if (MainThreadDispatcher.IsMainThread) DropTypeCaches();
            else MainThreadDispatcher.PostIfAlive(DropTypeCaches);
        }

        static void DropTypeCaches()
        {
            Types.Clear();
            RendererKinds.Clear();
            _spareStack = _spareDeferred = null;
            _spareOrder = null;
        }

        static void OnSceneLoaded(Scene scene, LoadSceneMode mode) => ManagedViewHierarchy.NoteSceneChange();
        static void OnSceneUnloaded(Scene scene) => ManagedViewHierarchy.NoteSceneChange();

        // The capture ended before the walk did (the deadline, a pause, an error): a scene not read to the end says it is incomplete.
        public void Abandon()
        {
            var scene = _snapshot.Scene;
            if (scene != null && !_sceneDone)
            {
                scene.Incomplete = true;
                if (scene.ObjectCount == 0 && scene.Skipped == null) scene.Skipped = ManagedViewSceneSnapshot.SkippedTimeBudget;
                scene.ReadUnits = _snapshot.Count;
            }

            Finish();
        }

        void Finish()
        {
            if (_finished) return;
            _finished = true;
            _lastNodeCount = _snapshot.Count;
            _progress.Finish(_snapshot.Count, _treeDone && !_cut);
            SceneManager.sceneLoaded -= OnSceneLoaded;
            SceneManager.sceneUnloaded -= OnSceneUnloaded;
            Array.Clear(_stack, 0, _stack.Length);
            _sp = 0;
            Array.Clear(_deferred, 0, _deferred.Length); // (the walk is over: the transforms it listed are not held until the next capture)
            _rootOrder.Clear();
            if (_stack.Length <= KeptFrames) _spareStack = _stack;
            if (_deferred.Length <= KeptFrames) _spareDeferred = _deferred;
            if (_rootOrder.Capacity <= KeptFrames) _spareOrder = _rootOrder;
        }

        public bool Step(Func<bool> sliceExpired)
        {
            if (_finished) return true;
            ManagedViewHierarchy.CollectSecureRects(_snapshot);
            _width = Screen.width;
            _height = Screen.height;
            _projections.Clear(); // a camera that moved since the last slice is read again, not projected with old matrices
            _projectionCamera = null;
            _projection = null;
            _cameraAlive = _camera != null;
            _slice++;
            // The 3D scene's cameras and project data, once, before the walk's first node: the walk adds the scene's objects as it meets them.
            if (_snapshot.Scene != null && !_sceneBegun) BeginScene(_snapshot.Scene);
            else if (_snapshot.Scene != null && !_sceneObjects && !_sceneDone) LookForCamera(_snapshot.Scene); // one native call a slice while there is none
            if (!_treeDone)
            {
                while (true)
                {
                    if (_sp == 0)
                    {
                        // Every scene's root objects first; then their subtrees, the smallest first. TreeComplete: every cut is flagged where it
                        // happened (a node, a frame, the root).
                        if (!StartNextScene() && !PushDeferredRoots()) { _treeDone = true; _snapshot.TreeComplete = true; break; }
                    }
                    else
                    {
                        bool more;
                        _stepRead = false;
                        try
                        {
                            more = StepFrame();
                        }
                        catch (Exception)
                        {
                            // Destroyed under the walk, a missing script: this object's remaining children are lost, not the tree, and its node says so.
                            more = false;
                            _stepRead = true;
                            _snapshot.SetTruncated(_stack[_sp - 1].Node);
                        }

                        if (!more)
                        {
                            // A transform with no child left to read, whose count was read earlier in this slice, is dropped without a call
                            // into Unity: the clock is asked after the next step that makes one. It is asked as before where the step did
                            // something: it looked at the transform again (the first look in a slice) or threw, it ended a scene's roots
                            // (every root is checked, and the next scene lists its own), or the budget has cut the tree (the cut lists
                            // everything that is left, and the roots above it are checked on the way out).
                            var roots = _stack[_sp - 1].Roots != null;
                            _sp--;
                            if (!roots && !_cut && !_stepRead) continue;
                        }
                    }

                    if (sliceExpired()) break;
                }

                if (!_treeDone) return false;
            }

            // The walk is over (read to its end, or cut and unwound): the 3D scene ends with it.
            if (_snapshot.Scene != null) EndScene(_snapshot.Scene);
            Finish();
            return true;
        }

        // False: the scene list is done (or the budget is spent).
        bool StartNextScene()
        {
            while (_sceneIndex < _scenes.Count)
            {
                if (_budget.IsExhausted || !_budget.TryTake(2))
                {
                    _snapshot.SetTruncated(_root);
                    Cut();
                    return false;
                }

                var scene = _scenes[_sceneIndex++];
                try
                {
                    var node = _snapshot.Add(_root, scene.handle, "scene-" + scene.handle, "Scene", _withNames ? scene.name : null);
                    if (!scene.isLoaded) continue; // unloaded since the walk began: an empty scene node, and the tree is flagged
                    var roots = scene.GetRootGameObjects();
                    Push(new Frame { Roots = roots, Node = node, Depth = 2 });
                    return true;
                }
                catch (Exception)
                {
                    // The scene went away: nothing below it.
                }
            }

            return false;
        }

        void Push(Frame frame)
        {
            if (_sp == _stack.Length) Array.Resize(ref _stack, _stack.Length * 2);
            _stack[_sp++] = frame;
        }

        // The frame a root object's visit has just pushed for its children waits: the walk lists every root object of every scene before it
        // goes into any subtree. The size of the root object's hierarchy (all its transforms) decides when its turn comes; it was alive a
        // moment ago in this slice (its visit read its child count).
        void DeferRoot()
        {
            var frame = _stack[--_sp];
            _stack[_sp] = default;
            frame.Root = true;
            int size;
            try { size = frame.Transform.hierarchyCount; }
            catch (Exception) { size = int.MaxValue; } // (unknown: after the others)
            frame.Units = _progress.RootDeferred(size);
            var index = _rootOrder.Add(size);
            if (index == _deferred.Length) Array.Resize(ref _deferred, _deferred.Length * 2);
            _deferred[index] = frame;
        }

        // Every root object has its node: the next waiting subtree goes on the stack, the smallest first, one at a time (the stack stays as deep
        // as the hierarchy). False when none is left. After a cut the waiting subtrees are left out and each node says so, without a call into
        // Unity (a pause's read must not go on asking thousands of root objects whether they still exist after its share is spent).
        bool PushDeferredRoots()
        {
            var count = _rootOrder.Count;
            if (_deferredNext >= count) return false;
            if (_deferredNext == 0 && !_rootsSorted) { _rootOrder.Sort(); _rootsSorted = true; }
            if (_cut)
            {
                for (; _deferredNext < count; _deferredNext++)
                {
                    var cut = _rootOrder.At(_deferredNext);
                    _snapshot.SetTruncated(_deferred[cut].Node);
                    _deferred[cut] = default;
                }

                return false;
            }

            var k = _rootOrder.At(_deferredNext++);
            _progress.SubtreeStarted(_deferred[k].Units, _snapshot.Count); // (the subtree read until now is over)
            Push(_deferred[k]);
            _deferred[k] = default;
            return true;
        }

        // One unit of work on the top frame; false when the frame has no more children.
        bool StepFrame()
        {
            // By reference: the frame is advanced in place. Visit may push (and so move the stack), so nothing of `f` is used after it.
            ref var f = ref _stack[_sp - 1];
            int node;
            if (f.Roots != null)
            {
                if (f.Next >= f.Roots.Length) return false; // (roots created since the scene was listed are not in the snapshot, in the tree nor in the scene)

                var root = f.Roots[f.Next];
                if (root != null && _host != null && root == _host.gameObject) { f.Next++; return true; }
                node = f.Node;
                if (_budget.IsExhausted) { _snapshot.SetTruncated(node); Cut(); return false; }
                f.Next++;
                var open = _sp;
                if (Visit(root, null, 3, default, node)) _snapshot.SetTruncated(node);
                if (_sp > open) DeferRoot(); // its subtree waits until every root object has its node
                return true;
            }

            node = f.Node;
            if (f.Slice != _slice)
            {
                // The first look at this transform in this slice: frames went by since the last one, so it may be gone or have lost children.
                // Inside a slice the walk only reads and no other code runs, so what is read here holds until the slice ends: the child count
                // is not asked again for every child.
                // Destroyed between slices: its other children are lost, and the node says so. A root object destroyed while it waited for its turn
                // (games spawn and destroy root objects all the time, and the biggest wait longest) is dropped without the flag: its subtree went
                // with it, unless a child was moved out first and under a node the walk had already passed, which is missed without a flag.
                if (f.Transform == null) { if (!f.Root || f.Next > 0) _snapshot.SetTruncated(node); _stepRead = true; return false; }
                var childCount = f.Transform.childCount;
                // A child went away: when the walk had already read some children, the next one is not at the index it holds and one is skipped.
                // (A frame not started yet, a root object's that waited for its turn, reads all that are left.)
                if (childCount < f.Count && f.Next > 0) _snapshot.SetTruncated(node);
                f.Count = childCount;
                f.Slice = _slice;
                _stepRead = true;
            }

            if (f.Next >= f.Count) return false;
            if (_budget.IsExhausted) { _snapshot.SetTruncated(node); Cut(); return false; }
            var childTransform = f.Transform.GetChild(f.Next++);
            var depth = f.Depth + 1;
            var canvas = f.Canvas;
            if (Visit(childTransform.gameObject, childTransform, depth, canvas, node)) _snapshot.SetTruncated(node);
            return true;
        }

        // Reads one object; true when the budget cut it off (the caller marks itself truncated). A node whose own read throws is left out.
        // `transform` is the object's transform when the caller has it (a child, read from its parent a moment ago in this slice, so it is
        // alive); null for a scene root, which was listed in an earlier slice and may have been destroyed since.
        // The caller has asked _budget.IsExhausted for this object (and got false), so the clock is not read again here.
        bool Visit(GameObject go, Transform transform, int depth, CanvasContext canvas, int parent)
        {
            if ((object)transform == null && go == null) return false;
            if (!go.activeInHierarchy) { if ((object)transform != null) PassOver(transform); return false; }
            int id;
            try { id = go.GetInstanceID(); }
            catch (Exception) { return false; }
            if (!_seen.Add(id)) return false; // read already (moved between slices): neither a node nor budget
            if (!_budget.TryTakeAfterCheck(depth))
            {
                // Out of nodes (permanent: the walk unwinds), or below the depth limit (the walk goes on with the siblings). Either way neither
                // this object nor anything below it is in the tree or in the scene.
                if (_budget.IsExhausted) Cut();
                else if ((object)transform != null) PassOver(transform);
                return true;
            }

            // The components were returned by GetComponents in this call, so they are alive: they are compared as references below, not
            // with Unity's `==` (which asks each object whether its native half still exists).
            int node;
            Canvas own;
            Renderer renderer;
            Type rendererType;
            try
            {
                // Object.name allocates a string per read (and is the costliest single read of a node), so it is read only when the
                // level asks for names. Without it the node is still labelled: by its class (below) and its component list.
                var name = _withNames ? go.name : null;
                var className = ReadComponents(go, ref transform, out own, out renderer, out rendererType);
                if (className == null) className = transform is RectTransform ? "RectTransform" : "GameObject";
                node = _snapshot.Add(parent, id, null, className, name);
                for (var i = 0; i < _nameCount; i++) _snapshot.AddComponent(node, NameBuffer[i]);
            }
            catch (Exception)
            {
                return true; // left out (neither in the tree nor in the scene): the caller marks itself truncated
            }

            // The 3D scene: this node's object, in this visit (so its box is under the node's id; a node the walk does not reach has neither).
            if (_sceneObjects && ((object)renderer != null || (object)own != null)) ReadSceneObject(go, node, own, renderer, rendererType);

            try
            {
                if ((object)own != null) canvas = CanvasOf(own, _camera);
                var rect = transform as RectTransform;
                if ((object)rect != null && canvas.Valid)
                {
                    ReadWorldCorners(rect);
                    SetBounds(node, CornerValues, canvas.Camera, canvas.Projected);
                }
                else if (_cameraAlive && (object)renderer != null && renderer.enabled)
                {
                    var b = renderer.bounds;
                    var c = b.center;
                    var e = b.extents;
                    var projection = ProjectionOf(_camera);
                    if (projection != null && projection.TryProjectBox(c.x, c.y, c.z, e.x, e.y, e.z, out var minX, out var minY, out var maxX, out var maxY)
                        && ManagedViewGeometry.TryBox(minX, minY, maxX, maxY, _width, _height, out var x, out var y, out var w, out var h))
                        _snapshot.SetBounds(node, x, y, w, h);
                }

                var kids = transform.childCount;
                if (kids > 0) Push(new Frame { Transform = transform, Node = node, Depth = depth, Canvas = canvas, Count = kids, Slice = _slice });
            }
            catch (Exception)
            {
                // Keep what this object has (its children may not be read: the node says so); its siblings are read by the caller.
                _snapshot.SetTruncated(node);
            }

            return false;
        }

        // An object the walk skips with everything below it (inactive, below the depth limit): its hierarchy is done, not work still to do
        // (an object pool of thousands of inactive objects costs the walk one read each, and must not raise the share of the frame). One
        // native call per skipped object; none for a node that is read. A root object (no transform here) was never counted.
        void PassOver(Transform transform)
        {
            try { _progress.PassedOver(transform.hierarchyCount); }
            catch (Exception) { /* not credited: the subtree's end settles it */ }
        }

        // The budget stopped the walk: nothing is visited after it (each open frame is looked at once more on the way out, to mark its node).
        void Cut() => _cut = true;

        // Screen Space - Overlay lays out in screen pixels. Screen Space - Camera with no camera assigned renders as overlay too, so it
        // is read as one. World Space is projected by its event camera, or the main camera when it has none.
        static CanvasContext CanvasOf(Canvas canvas, Camera mainCamera)
        {
            var root = canvas.rootCanvas != null ? canvas.rootCanvas : canvas;
            switch (root.renderMode)
            {
                case RenderMode.ScreenSpaceOverlay:
                    return new CanvasContext { Valid = true };
                case RenderMode.ScreenSpaceCamera:
                    return new CanvasContext { Valid = true, Camera = root.worldCamera, Projected = root.worldCamera != null };
                default:
                    var camera = root.worldCamera != null ? root.worldCamera : mainCamera;
                    return new CanvasContext { Valid = camera != null, Camera = camera, Projected = camera != null };
            }
        }

        // Projects the four corners (x, y, z each) to Unity screen pixels (origin bottom left) and stores their box with the origin at the top
        // left. A corner behind the camera, or one that is not a number, leaves the node without geometry rather than with a wrong box.
        void SetBounds(int node, float[] corners, Camera camera, bool projected)
        {
            ManagedViewProjection projection = null;
            if (projected)
            {
                projection = ProjectionOf(camera);
                if (projection == null) return; // destroyed between slices
            }

            float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
            for (var i = 0; i < 12; i += 3)
            {
                float px, py;
                if (projection != null)
                {
                    if (!projection.TryProject(corners[i], corners[i + 1], corners[i + 2], out px, out py)) return;
                }
                else
                {
                    px = corners[i];
                    py = corners[i + 1];
                }

                if (float.IsNaN(px) || float.IsNaN(py)) return;
                if (px < minX) minX = px;
                if (px > maxX) maxX = px;
                if (py < minY) minY = py;
                if (py > maxY) maxY = py;
            }

            if (!ManagedViewGeometry.TryBox(minX, minY, maxX, maxY, _width, _height, out var x, out var y, out var w, out var h)) return;
            _snapshot.SetBounds(node, x, y, w, h);
        }

        // The camera's matrices, copied once per slice; null for a camera that was destroyed between slices (a Unity null: its nodes get no
        // geometry). Nodes in a row are projected by the same camera, so the last one is answered by a reference comparison, without the
        // dictionary (whose lookup hashes and compares Unity objects) and without asking the camera again whether it is alive.
        ManagedViewProjection ProjectionOf(Camera camera)
        {
            if ((object)camera == (object)_projectionCamera && _projection != null) return _projection;
            if (camera == null) return null;
            if (!_projections.TryGetValue(camera, out var cached))
            {
                var view = camera.worldToCameraMatrix;
                var proj = camera.projectionMatrix;
                var pixels = camera.pixelRect;
                var v = ViewScratch;
                var q = ProjectionScratch;
                for (var r = 0; r < 4; r++)
                for (var c = 0; c < 4; c++)
                {
                    v[r * 4 + c] = view[r, c];
                    q[r * 4 + c] = proj[r, c];
                }

                cached = new ManagedViewProjection(v, q, pixels.x, pixels.y, pixels.width, pixels.height); // (it keeps the product, not the two arrays)
                _projections[camera] = cached;
            }

            _projectionCamera = camera;
            _projection = cached;
            return cached;
        }

        // ------------------------------------------------------------------------------------------------------------------
        // The 3D scene (the Scene levels of SceneGraphCapture): the cameras, then every renderer drawn last frame and every world-space canvas,
        // read as plain values (ManagedViewSceneSnapshot) by the tree's own walk, in the visit of the node the object is on; the conversion to the
        // wire's convention, the selection by view volume and the JSON are the worker's.
        // ------------------------------------------------------------------------------------------------------------------

        // Objects read at most (twice what a reply carries): the rest cannot be sent, and the document says it is incomplete. (Above the node
        // ceiling: a walk meets it only with a ceiling raised for a measurement.)
        const int MaxSceneObjectsRead = ManagedViewSceneJson.DefaultMaxObjects * 2;

        static readonly Dictionary<Type, SceneObjectKind> RendererKinds = new Dictionary<Type, SceneObjectKind>();
        static readonly float[] Matrix16 = new float[16];
        static readonly float[] CameraPose = new float[7];
        static readonly float[] CameraView = new float[16];
        static readonly float[] CameraProjection = new float[16];
        static readonly float[] CameraRect = new float[4];
        static readonly float[] IdentityMatrix = { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 };

        bool _sceneBegun;
        bool _sceneObjects; // the walk adds scene objects: the scene has a camera (with none nothing qualifies) and the read has not failed
        bool _sceneDone;
        int _sceneSeen;

        // Before the walk's first node: the cameras, the simulation's speed and frame, the project's layer names.
        void BeginScene(ManagedViewSceneSnapshot scene)
        {
            _sceneBegun = true;
            var started = Stopwatch.GetTimestamp();
            try
            {
                ReadCameras(scene);
                scene.TimeScale = Time.timeScale;
                scene.Frame = Time.frameCount;
                var names = new string[32];
                for (var i = 0; i < names.Length; i++) names[i] = LayerMask.LayerToName(i);
                scene.LayerNames = names;
                // The selection is "drawn by a camera": with none, nothing qualifies, and that is a complete, empty scene.
                if (scene.CameraCount == 0) scene.Skipped = ManagedViewSceneSnapshot.SkippedNoCamera;
                else _sceneObjects = true;
            }
            catch (Exception)
            {
                // The scene is best effort: the tree is walked without it, and the document says why it is empty.
                scene.Incomplete = true;
                if (scene.Skipped == null) scene.Skipped = ManagedViewSceneSnapshot.SkippedError;
            }

            scene.MainMs += (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
        }

        // There was no camera when the walk began (nothing qualifies without one): one enabled since makes the scene read from here on. The
        // objects of the nodes read before it are missing, so the scene is incomplete, not "no_camera".
        void LookForCamera(ManagedViewSceneSnapshot scene)
        {
            if (scene.Skipped != ManagedViewSceneSnapshot.SkippedNoCamera) return; // (a scene that failed to begin stays as it is)
            try
            {
                if (Camera.allCamerasCount <= 0) return;
                scene.ClearCameras();
                ReadCameras(scene);
                if (scene.CameraCount == 0) return;
                scene.Skipped = null;
                scene.Incomplete = true;
                _sceneObjects = true;
            }
            catch (Exception) { }
        }

        // The walk is over. The objects were read over several frames: the cameras are read again, so the selection uses where they ended up.
        // Whatever the walk left out (a cut) the worker marks in the scene from the tree's own flags (ManagedViewSnapshot.MarkSceneIncompleteWhereTreeIs).
        void EndScene(ManagedViewSceneSnapshot scene)
        {
            if (_sceneDone) return;
            _sceneDone = true;
            scene.ReadUnits = _snapshot.Count;
            if (!_sceneObjects) { LookForCamera(scene); return; } // (a camera enabled in the last slice: the scene is incomplete, not "no_camera")
            var started = Stopwatch.GetTimestamp();
            try { scene.ClearCameras(); ReadCameras(scene); }
            catch (Exception) { scene.Incomplete = true; }
            scene.Seen = _sceneSeen;
            scene.MainMs += (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
        }

        // The scene object of the node just added: its renderer's, or its canvas's when it is a root canvas the world or a camera draws.
        void ReadSceneObject(GameObject go, int node, Canvas canvas, Renderer renderer, Type rendererType)
        {
            var scene = _snapshot.Scene;
            var started = Stopwatch.GetTimestamp();
            try
            {
                if ((object)renderer != null) ReadRenderer(scene, renderer, rendererType, go, node);
                if ((object)canvas != null) ReadCanvas(scene, canvas, go, node);
            }
            catch (Exception)
            {
                // Destroyed under the read: this object is in the tree, not in the scene, and its node says something was left out.
                _snapshot.SetTruncated(node);
            }

            scene.MainMs += (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
        }

        void ReadCameras(ManagedViewSceneSnapshot scene)
        {
            var count = Camera.allCamerasCount;
            if (count <= 0) return;
            var cameras = new Camera[count];
            count = Camera.GetAllCameras(cameras);
            for (var i = 0; i < count; i++)
            {
                var camera = cameras[i];
                if (camera == null) continue;
                try
                {
                    var t = camera.transform;
                    var p = t.position;
                    var q = t.rotation;
                    CameraPose[0] = p.x; CameraPose[1] = p.y; CameraPose[2] = p.z;
                    CameraPose[3] = q.x; CameraPose[4] = q.y; CameraPose[5] = q.z; CameraPose[6] = q.w;
                    CopyMatrix(camera.worldToCameraMatrix, CameraView);
                    CopyMatrix(camera.projectionMatrix, CameraProjection);
                    var rect = camera.rect;
                    CameraRect[0] = rect.x; CameraRect[1] = rect.y; CameraRect[2] = rect.width; CameraRect[3] = rect.height;
                    scene.AddCamera(
                        camera.gameObject.GetInstanceID(), CameraPose, CameraView, CameraProjection, camera.nearClipPlane, camera.farClipPlane,
                        camera.depth, CameraRect, camera.cullingMask, camera == _camera, camera.targetTexture != null, camera.orthographic);
                }
                catch (Exception)
                {
                    // A camera destroyed under the read: it is not in the scene.
                }
            }
        }

        // The same four corners RectTransform.GetWorldCorners gives, without its extra native call (see ManagedViewCorners).
        static void ReadWorldCorners(RectTransform rect)
        {
            var r = rect.rect;
            var m = rect.localToWorldMatrix;
            ManagedViewCorners.World(
                m.m00, m.m01, m.m02, m.m03, m.m10, m.m11, m.m12, m.m13, m.m20, m.m21, m.m22, m.m23, m.m30, m.m31, m.m32, m.m33,
                r.x, r.y, r.xMax, r.yMax, CornerValues);
        }

        static void CopyMatrix(Matrix4x4 m, float[] into)
        {
            for (var r = 0; r < 4; r++)
            for (var c = 0; c < 4; c++)
                into[r * 4 + c] = m[r, c];
        }

        // `r` is alive (GetComponents returned it in this visit) and `go` is its object, whose node is `node`. `type` is the renderer's type when
        // ReadComponents asked for it; null for a MeshRenderer, which it recognised by a type test. The layer is read here, of a renderer that is drawn.
        void ReadRenderer(ManagedViewSceneSnapshot scene, Renderer r, Type type, GameObject go, int node)
        {
            _sceneSeen++;
            scene.ReadRenderers++;
            if (!r.isVisible) return; // not drawn last frame (a disabled renderer, a culled one): not in a "visible" scene
            if (scene.ObjectCount >= MaxSceneObjectsRead) { scene.Incomplete = true; return; }
            var layer = go.layer;

            var worldBox = false;
            var kind = (object)type == null ? SceneObjectKind.Mesh : KindOf(type, out worldBox);
            float cx, cy, cz, sx, sy, sz;
            float[] matrix;
            if (worldBox)
            {
                // Skinned meshes (bounds relative to their root bone), particles, lines and trails (often simulated in world space): the
                // world-space box the engine keeps, not rotated.
                var b = r.bounds;
                var c = b.center;
                var size = b.size;
                cx = c.x; cy = c.y; cz = c.z; sx = size.x; sy = size.y; sz = size.z;
                matrix = IdentityMatrix;
            }
            else
            {
                var lb = r.localBounds;
                var c = lb.center;
                var size = lb.size;
                cx = c.x; cy = c.y; cz = c.z; sx = size.x; sy = size.y; sz = size.z;
                // A sprite is a flat quad: Unity gives its local bounds a thickness of 0.2 that is not part of the picture, the spec's flat object has none.
                if (kind == SceneObjectKind.Sprite) { cz = 0f; sz = 0f; }
                CopyMatrix(r.localToWorldMatrix, Matrix16);
                matrix = Matrix16;
            }

            _snapshot.AddSceneObject(node, kind, layer, 0, matrix, cx, cy, cz, sx, sy, sz);
        }

        // The kind from the renderer's type or the first base type that is known; a type name is matched, so a module that is not part of the
        // project (tilemaps, particles) is never referenced. Cached per type.
        static SceneObjectKind KindOf(Type type, out bool worldBox)
        {
            if (!RendererKinds.TryGetValue(type, out var kind))
            {
                kind = SceneObjectKind.Other;
                for (var t = type; t != null && t != typeof(Renderer) && t != typeof(object); t = t.BaseType)
                {
                    var known = true;
                    switch (t.Name)
                    {
                        case "MeshRenderer": kind = SceneObjectKind.Mesh; break;
                        case "SkinnedMeshRenderer": kind = SceneObjectKind.Skinned; break;
                        case "SpriteRenderer": kind = SceneObjectKind.Sprite; break;
                        case "ParticleSystemRenderer": kind = SceneObjectKind.Particles; break;
                        case "LineRenderer":
                        case "TrailRenderer": kind = SceneObjectKind.Line; break;
                        case "TilemapRenderer": kind = SceneObjectKind.Tilemap; break;
                        default: known = false; break;
                    }

                    if (known) break;
                }

                RendererKinds[type] = kind;
            }

            worldBox = kind == SceneObjectKind.Skinned || kind == SceneObjectKind.Particles || kind == SceneObjectKind.Line;
            return kind;
        }

        // World-space and screen-space-camera canvases are planes in the scene; an overlay canvas (and a camera canvas without a camera) is
        // drawn straight onto the screen and has no position in the world: its elements stay in the tree with their bounds. `canvas` is alive
        // (GetComponents returned it in this visit) and `go` is its object, whose node is `node`.
        void ReadCanvas(ManagedViewSceneSnapshot scene, Canvas canvas, GameObject go, int node)
        {
            if (!canvas.isRootCanvas || !canvas.enabled) return;
            _sceneSeen++;
            var mode = canvas.renderMode;
            var drawnBy = 0;
            if (mode == RenderMode.ScreenSpaceOverlay) return;
            if (mode == RenderMode.ScreenSpaceCamera)
            {
                var worldCamera = canvas.worldCamera;
                if (worldCamera == null || !worldCamera.isActiveAndEnabled) return; // Unity draws such a canvas as an overlay
                drawnBy = worldCamera.gameObject.GetInstanceID();
            }

            var rt = canvas.transform as RectTransform;
            if (rt == null) return;
            if (scene.ObjectCount >= MaxSceneObjectsRead) { scene.Incomplete = true; return; }
            var rect = rt.rect;
            CopyMatrix(rt.localToWorldMatrix, Matrix16);
            _snapshot.AddSceneObject(node, SceneObjectKind.Ui, go.layer, drawnBy, Matrix16, rect.center.x, rect.center.y, 0f, rect.width, rect.height, 0f);
        }

        // Fills NameBuffer with the component type names (up to the shown limit; _nameCount of them) and returns the type name of the
        // component that says best what the object is (null when it has none): the one of the highest label rank, the first of them when
        // several share it (ManagedViewLabel: the app's own script, then a uGUI control, then any other component, then a MeshFilter).
        // The rank comes with the type from the per-type cache, so the choice is one integer comparison per component. Type names only: no component is asked for a value, so a Text, an input
        // field or a TextMeshPro label contributes its class and never what it shows. The one GetComponents call also finds the Transform
        // (when the caller does not have it), the first Canvas and the first Renderer with its type (null for a MeshRenderer, known by its
        // type test), so no further native lookup is made for them (each costs about as much as the list itself), and the 3D scene asks no
        // second GetType of the renderer.
        //
        // Object.GetType is the expensive part of a component (a locked lookup of the Type object in IL2CPP: about 0.4 us on a HONOR
        // WOD-LX1, where a type test is about 0.02), so it is asked only of what three type tests do not settle: the object's own
        // Transform (a reference comparison), a CanvasRenderer (left out, as always), and a MeshFilter or MeshRenderer, the two components
        // most objects of a 3D scene consist of. MeshFilter and CanvasRenderer are sealed; a MeshRenderer cannot be subclassed into
        // something an object carries (Unity adds only MonoBehaviour-derived user types), so the test names exactly what GetType would.
        // Every other type goes through GetType and the per-type cache (Types: its name, since Type.Name allocates, and its kind).
        static string ReadComponents(GameObject go, ref Transform transform, out Canvas canvas, out Renderer renderer, out Type rendererType)
        {
            var components = ComponentBuffer;
            go.GetComponents(typeof(Component), components);
            var count = components.Count;
            var shown = 0;
            string best = null;
            var bestRank = 0;
            canvas = null;
            renderer = null;
            rendererType = null;
            for (var i = 0; i < count; i++)
            {
                var component = components[i];
                // A missing script is a null entry. Anything else GetComponents returned just now is alive: no Unity null check (but see
                // KindBareScript below).
                if ((object)component == null) continue;
                if ((object)component == (object)transform) continue;
                string name;
                int rank;
                if (component is MeshFilter)
                {
                    name = MeshFilterName;
                    rank = ManagedViewLabel.Plumbing;
                }
                else if (component is CanvasRenderer)
                {
                    continue;
                }
                else if (component is MeshRenderer meshRenderer)
                {
                    name = MeshRendererName;
                    rank = ManagedViewLabel.Component;
                    if ((object)renderer == null) renderer = meshRenderer;
                }
                else
                {
                    var type = component.GetType();
                    var info = Types.Of(type);
                    switch (info.Kind)
                    {
                        case KindTransform:
                            if ((object)transform == null) transform = (Transform)component;
                            continue;
                        case KindCanvasRenderer:
                            continue;
                        case KindCanvas:
                            if ((object)canvas == null) canvas = (Canvas)component;
                            break;
                        case KindRenderer:
                            if ((object)renderer == null) { renderer = (Renderer)component; rendererType = type; }
                            break;
                        case KindBareScript:
                            // A component that is exactly a MonoBehaviour has no script class: a missing script. GetComponents gives null for
                            // one; should a Unity version hand out a dead wrapper instead, it is left out as it always was (Unity's ==).
                            if (component == null) continue;
                            break;
                    }

                    name = info.Name;
                    rank = info.Rank;
                }

                if (rank > bestRank) { bestRank = rank; best = name; }
                if (shown < ManagedViewSnapshot.MaxShownComponents) NameBuffer[shown++] = name;
            }

            _nameCount = shown;
            components.Clear();
            if ((object)transform == null) transform = go.transform;
            return best;
        }

        // Once per component type (ManagedViewTypeCache): what the walk's old `is` tests answered for every component, in their order.
        static int KindOfComponent(Type type)
        {
            if (typeof(Transform).IsAssignableFrom(type)) return KindTransform;
            if (typeof(CanvasRenderer).IsAssignableFrom(type)) return KindCanvasRenderer;
            if (typeof(Canvas).IsAssignableFrom(type)) return KindCanvas;
            if (typeof(Renderer).IsAssignableFrom(type)) return KindRenderer;
            if (type == typeof(MonoBehaviour)) return KindBareScript;
            return KindOther;
        }
    }
}
