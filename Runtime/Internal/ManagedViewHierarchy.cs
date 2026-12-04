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
    /// slices of 5% of a frame (<see cref="ManagedViewWalker"/>, driven from <see cref="Pump"/>), and never waits. The tree and the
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

        // 5% of a frame: of the display's (or Application.targetFrameRate's) frame, or of the game's real frame when that is longer
        // (smoothed, since a game that renders at 30 fps on a 60 Hz display has 33 ms frames, and the hitch this capture
        // must not cause is a share of those).
        static double SliceMs()
        {
            if (ManagedViewDiagnostics.SliceMsOverride > 0) return ManagedViewDiagnostics.SliceMsOverride;
            var frameMs = Time.unscaledDeltaTime * 1000.0;
            if (!(frameMs > 0)) return _sliceMs;
            _frameMs = _frameMs <= 0 ? frameMs : _frameMs * 0.7 + frameMs * 0.3;
            return Math.Max(MinSliceMs, Math.Min(_frameMs, MaxFrameMsForSlice) * ManagedViewRequests.FrameShare);
        }

        const double MinSliceMs = 0.1;
        const double MaxFrameMsForSlice = 100; // a 10 fps game gets at most a 5 ms slice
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
    /// </summary>
    sealed class ManagedViewWalker : IManagedViewSource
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
            public Scene SceneHandle;     // a scene frame: the scene whose roots are listed
        }

        // Node count of the previous capture: the next snapshot and seen-set start at that size (ManagedViewSnapshotSizing).
        static int _lastNodeCount;
        static int _lastFedCount; // and the renderers its tree fed to the scene read: the feed's list starts at that size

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
        bool _cut;                               // the budget stopped the tree (node count or deadline): the walk is unwinding
        bool _stepRead;                          // the tree step in hand called into Unity before it found nothing left to read
        int _slice;                              // counts Step calls: what a frame read of its transform in this slice still holds
        // What the tree walk hands to the 3D scene read (null when the capture carries no scene): the scene read walks only what the tree did not.
        readonly ManagedViewSceneFeed<Renderer, GameObject, Transform> _feed;
        Frame[] _stack = new Frame[32];
        int _sp;
        int _sceneIndex;
        int _root;
        bool _finished;
        bool _treeDone;

        public ManagedViewSnapshot Snapshot => _snapshot;

        public ManagedViewWalker(ManagedViewBudget budget)
        {
            _budget = budget;
            var capacity = ManagedViewSnapshotSizing.Capacity(_lastNodeCount, budget.MaxNodes);
            _snapshot = ManagedViewHierarchy.Buffers.RentSnapshot(capacity); // (empty: a kept one was cleared when its reply was written)
            // (a small scene starts at the set's minimum, 1 KB)
            _seen = new ManagedViewIdSet(ManagedViewSnapshotSizing.PresizeSeenSet(capacity) ? capacity : 0);
            _withNames = SceneGraphCaptureOption.SendsNames(budget.Level);
            _snapshot.EmitNames = _withNames;
            _snapshot.EmitBounds = SceneGraphCaptureOption.SendsPositions(budget.Level);
            if (_snapshot.EmitBounds)
            {
                _snapshot.Scene = ManagedViewHierarchy.Buffers.RentScene();
                _feed = new ManagedViewSceneFeed<Renderer, GameObject, Transform>(
                    ManagedViewSnapshotSizing.FeedCapacity(_lastFedCount, budget.MaxNodes));
            }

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
            // No enabled camera: the scene read ends at once (no_camera), so the tree keeps its whole window instead of giving up 100 ms to it.
            if (SceneGraphCaptureOption.SendsPositions(budget.Level) && Camera.allCamerasCount <= 0) _budget.KeepWholeTreeWindow();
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
            }

            Finish();
        }

        void Finish()
        {
            if (_finished) return;
            _finished = true;
            _lastNodeCount = _snapshot.Count;
            if (_feed != null)
            {
                _lastFedCount = _feed.Renderers.Count;
                _feed.Release(); // (the scene read is over: the renderers and objects it lists are not held until the next capture)
            }
            SceneManager.sceneLoaded -= OnSceneLoaded;
            SceneManager.sceneUnloaded -= OnSceneUnloaded;
            Array.Clear(_stack, 0, _stack.Length);
            _sp = 0;
            Array.Clear(_unitStack, 0, _unitStack.Length);
            _unitSp = 0;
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
            if (!_treeDone)
            {
                while (true)
                {
                    if (_sp == 0)
                    {
                        if (!StartNextScene()) { _treeDone = true; _snapshot.TreeComplete = true; break; } // TreeComplete: every cut is flagged where it happened (a node, a frame, the root)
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
                            // Destroyed under the walk, a missing script: this object's remaining children are lost, not the tree.
                            more = false;
                            _stepRead = true;
                            if (_feed != null) _feed.MarkBroken(); // the scene read walks them itself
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

            // The tree is read; the 3D scene follows, best effort, in the same slices (the main thread's share per frame is the same).
            if (_snapshot.Scene != null && !_sceneDone)
            {
                if (sliceExpired()) return false;
                var started = Stopwatch.GetTimestamp();
                try { _sceneDone = SceneStep(sliceExpired); }
                catch (Exception)
                {
                    // The scene is best effort: whatever was read stands, and the document says it is incomplete.
                    _snapshot.Scene.Incomplete = true;
                    if (_snapshot.Scene.ObjectCount == 0) _snapshot.Scene.Skipped = ManagedViewSceneSnapshot.SkippedError;
                    _sceneDone = true;
                }

                _snapshot.Scene.MainMs += (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
                if (!_sceneDone) return false;
            }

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
                    FeedCut(null);
                    return false;
                }

                var scene = _scenes[_sceneIndex++];
                try
                {
                    var node = _snapshot.Add(_root, scene.handle, "scene-" + scene.handle, "Scene", _withNames ? scene.name : null);
                    if (!scene.isLoaded) { if (_feed != null) _feed.MarkBroken(); continue; } // unloaded since the walk began: an empty scene node, and the tree is flagged
                    var roots = scene.GetRootGameObjects();
                    _sceneRoots.Add(roots);
                    Push(new Frame { Roots = roots, Node = node, Depth = 2, SceneHandle = scene });
                    return true;
                }
                catch (Exception)
                {
                    // The scene went away: nothing below it.
                    if (_feed != null) _feed.MarkBroken();
                }
            }

            return false;
        }

        void Push(Frame frame)
        {
            if (_sp == _stack.Length) Array.Resize(ref _stack, _stack.Length * 2);
            _stack[_sp++] = frame;
        }

        static bool SceneRootsUnchanged(Frame f) => SceneRootsUnchanged(f.SceneHandle, f.Roots);

        static bool SceneRootsUnchanged(Scene scene, GameObject[] roots)
        {
            try
            {
                if (!scene.isLoaded) return true;
                if (scene.rootCount != roots.Length) return false;
                for (var i = 0; i < roots.Length; i++) if (roots[i] == null) return false; // one went away and another may have come: the count says nothing
                return true;
            }
            catch (Exception) { return false; }
        }

        // One unit of work on the top frame; false when the frame has no more children.
        bool StepFrame()
        {
            // By reference: the frame is advanced in place. Visit may push (and so move the stack), so nothing of `f` is used after it.
            ref var f = ref _stack[_sp - 1];
            int node;
            if (f.Roots != null)
            {
                if (f.Next >= f.Roots.Length)
                {
                    // Roots created since the scene was listed are not in this frame: the scene read would find them.
                    if (_feed != null && !SceneRootsUnchanged(f)) _feed.MarkBroken();
                    return false;
                }

                var root = f.Roots[f.Next];
                if (root != null && _host != null && root == _host.gameObject) { f.Next++; return true; }
                node = f.Node;
                if (_budget.IsExhausted) { _snapshot.SetTruncated(node); FeedCut(null); return false; }
                f.Next++;
                if (Visit(root, null, 3, default, node)) _snapshot.SetTruncated(node);
                return true;
            }

            node = f.Node;
            if (f.Slice != _slice)
            {
                // The first look at this transform in this slice: frames went by since the last one, so it may be gone or have lost children.
                // Inside a slice the walk only reads and no other code runs, so what is read here holds until the slice ends: the child count
                // is not asked again for every child.
                if (f.Transform == null) { _snapshot.SetTruncated(node); if (_feed != null) _feed.MarkBroken(); return false; } // destroyed between slices: its other children are lost
                var childCount = f.Transform.childCount;
                if (_feed != null && childCount < f.Count) _feed.MarkBroken(); // a child went away: the next one is not at the index the walk holds
                f.Count = childCount;
                f.Slice = _slice;
                _stepRead = true;
            }

            if (f.Next >= f.Count) return false;
            if (_budget.IsExhausted) { _snapshot.SetTruncated(node); FeedCut(null); return false; }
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
            if (!go.activeInHierarchy) return false;
            int id;
            try { id = go.GetInstanceID(); }
            catch (Exception) { if (_feed != null) _feed.MarkBroken(); return false; }
            if (!_seen.Add(id))
            {
                // read already (moved between slices): neither a node nor budget. It moved under the walk, so the feed (what was seen where)
                // is no longer the tree the scene read would find: the scene read walks it itself.
                if (_feed != null) _feed.MarkBroken();
                return false;
            }
            if (!_budget.TryTakeAfterCheck(depth))
            {
                // Out of nodes or time (permanent: the rest of the scene is the scene read's), or below the depth limit (the walk goes on, so
                // the tree is not a prefix of the scene: the scene read walks it all).
                if (_feed != null)
                {
                    if (_budget.IsExhausted) FeedCut(go); else _feed.MarkBroken();
                }

                return true;
            }

            // The components were returned by GetComponents in this call, so they are alive: they are compared as references below, not
            // with Unity's `==` (which asks each object whether its native half still exists).
            int node;
            Canvas own;
            Renderer renderer;
            try
            {
                // Object.name allocates a string per read (and is the costliest single read of a node), so it is read only when the
                // level asks for names. Without it the node is still labelled: by its class (below) and its component list.
                var name = _withNames ? go.name : null;
                var className = ReadComponents(go, ref transform, out own, out renderer);
                if (className == null) className = transform is RectTransform ? "RectTransform" : "GameObject";
                node = _snapshot.Add(parent, id, null, className, name);
                for (var i = 0; i < _nameCount; i++) _snapshot.AddComponent(node, NameBuffer[i]);
                // The layer is the scene read's to ask, and only of a renderer it finds drawn: the tree does not pay for it.
                if (_feed != null) _feed.Visited((object)renderer != null, renderer, go, id);
            }
            catch (Exception)
            {
                if (_feed != null) _feed.MarkBroken();
                return false;
            }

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
                // Keep what this object has; its siblings are read by the caller.
                if (_feed != null) _feed.MarkBroken(); // (its children may not have been walked)
            }

            return false;
        }

        // The budget stopped the tree: records, for the scene read, everything the tree has not visited, in the order the scene read walks it
        // (the node that was refused, the rest of each open frame from the innermost out, the scenes not started). Nothing is visited after the cut.
        void FeedCut(GameObject refused)
        {
            _cut = true;
            if (_feed == null || !_feed.BeginCut(_sceneIndex)) return;
            if (refused != null) _feed.AddRemaining(refused.transform, -1);
            for (var i = _sp - 1; i >= 0; i--)
            {
                var f = _stack[i];
                if (f.Roots != null)
                {
                    if (!SceneRootsUnchanged(f)) { _feed.MarkBroken(); return; } // a root was created since the scene was listed: the scene read lists them again
                    for (var k = f.Next; k < f.Roots.Length; k++)
                    {
                        var root = f.Roots[k];
                        if (root == null || (_host != null && root == _host.gameObject)) continue;
                        _feed.AddRemaining(root.transform, -1);
                    }
                }
                else if (f.Transform != null)
                {
                    _feed.AddRemaining(f.Transform, f.Next);
                }
            }
        }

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
        // The 3D scene (the Scene levels of SceneGraphCapture): the cameras, then every renderer drawn last frame and every world-space canvas, read as
        // plain values (ManagedViewSceneSnapshot); the conversion to the wire's convention, the selection by view volume and the JSON are the
        // worker's. The enumeration is the sliced part: a unit is one subtree read with a single GetComponentsInChildren call, and a
        // transform with many children is split into its children, so no single call is larger than a small subtree.
        // ------------------------------------------------------------------------------------------------------------------

        // Objects read at most (twice what a reply carries): the rest cannot be sent, and the document says it is incomplete.
        const int MaxSceneObjectsRead = ManagedViewSceneJson.DefaultMaxObjects * 2;

        static readonly Dictionary<Type, SceneObjectKind> RendererKinds = new Dictionary<Type, SceneObjectKind>();
        static readonly float[] Matrix16 = new float[16];
        static readonly float[] CameraPose = new float[7];
        static readonly float[] CameraView = new float[16];
        static readonly float[] CameraProjection = new float[16];
        static readonly float[] CameraRect = new float[4];
        static readonly float[] IdentityMatrix = { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 };

        // A transform the scene read is walking: the index of its next child (-1: not read yet), and its child count as read in `Slice`
        // (nothing changes the scene inside a slice, so the count and the transform's being alive are asked once per slice, not per child).
        struct Unit
        {
            public Transform Transform;
            public int Next;
            public int Count;
            public int Slice;
        }

        Unit[] _unitStack = new Unit[64];
        int _unitSp;
        int _sceneChecks;
        // The scene read's deadline is asked at the first step of a slice and then every this many steps (a step is a few microseconds, the
        // deadline 290 ms); the slice is asked after every step that read something.
        const int SceneDeadlineStride = 8;
        readonly List<Transform> _resumeNodes = new List<Transform>(); // seeding only: what the feed hands over, moved onto _unitStack
        readonly List<int> _resumeNext = new List<int>();
        Canvas[] _canvases;
        int _canvasIndex;
        bool _sceneDone;
        readonly List<GameObject[]> _sceneRoots = new List<GameObject[]>(); // the roots of each scene the tree started, by start order (the same index as _scenes while the feed is not broken)
        bool _useFeed;
        bool _feedTailChecked;
        bool _unitTailPending; // transforms were walked and the limits have not been checked since the last of them
        int _feedIndex;
        int _scenePhase; // 0 cameras and seeding, 1 enumerating the units, 2 the canvases
        int _sceneSeen;

        // True when the scene is complete (or has been given up). Main thread; one unit of work per check of the slice.
        bool SceneStep(Func<bool> sliceExpired)
        {
            var scene = _snapshot.Scene;
            _sceneChecks = SceneDeadlineStride - 1; // the first check of every slice reads the clock
            if (_scenePhase == 0)
            {
                ManagedViewDiagnostics.LastSceneFeedUsed = false;
                ReadCameras(scene);
                scene.TimeScale = Time.timeScale;
                scene.Frame = Time.frameCount;
                var names = new string[32];
                for (var i = 0; i < names.Length; i++) names[i] = LayerMask.LayerToName(i);
                scene.LayerNames = names;
                if (scene.CameraCount == 0)
                {
                    // The selection is "drawn by a camera": with none, nothing qualifies, and that is a complete, empty scene.
                    scene.Skipped = ManagedViewSceneSnapshot.SkippedNoCamera;
                    return true;
                }

                SeedUnits(scene);
                _scenePhase = 1;
                if (sliceExpired()) return false;
            }

            if (_scenePhase == 1)
            {
                // First the renderers the tree walk already found (no second read of those objects), then the part of the scene the tree
                // did not reach, walked as before.
                var fed = _useFeed ? _feed.Renderers : null;
                while (fed != null && _feedIndex < fed.Count)
                {
                    if (SceneLimitDue(scene)) return true;
                    var entry = fed[_feedIndex++];
                    try { ReadFed(scene, entry); }
                    catch (Exception)
                    {
                        // A renderer destroyed under the read: it is not in the scene.
                    }

                    if (sliceExpired()) return false;
                }

                // (the old walk checked the limits before every step and its own stack was still open after the last object, so a limit reached
                // by the very last object, or an expired scene time with nothing read, counted too)
                if (fed != null && !_feedTailChecked)
                {
                    _feedTailChecked = true;
                    if (_unitSp == 0 && SceneLimitReached(scene)) return true;
                }

                while (_unitSp > 0)
                {
                    if (SceneLimitDue(scene)) return true;

                    _unitTailPending = true;
                    bool read;
                    try { read = ReadUnit(scene); }
                    catch (Exception)
                    {
                        // An object destroyed under the read, a missing script: this transform's remaining children are lost.
                        if (_unitSp > 0) DropUnit();
                        read = true;
                    }

                    // (a step that only dropped a transform whose children are all read made no call into Unity: the clock is asked after
                    // the next step that does)
                    if (read && sliceExpired()) return false;
                }

                // The limits once more when the last transform is done (in this slice or an earlier one): the old walk always had a step
                // after its last read, which checked them, so a limit reached by the very last object, or a deadline that passed during the
                // last steps (the clock is read only every SceneDeadlineStride-th step), ends the read as it always did.
                if (_unitTailPending)
                {
                    _unitTailPending = false;
                    if (SceneLimitReached(scene)) return true;
                }

                _scenePhase = 2;
                if (sliceExpired()) return false;
            }

            // Phase 2: the world-space and camera canvases, one per step.
            if (_canvases == null)
            {
                // The objects were read over several frames: the cameras are read again, so the selection uses where they ended up.
                try { scene.ClearCameras(); ReadCameras(scene); }
                catch (Exception) { scene.Incomplete = true; }

                if (_budget.SceneExpired)
                {
                    // No time left for the canvases: the scene is a part of what there is.
                    scene.Incomplete = true;
                    return true;
                }

#if UNITY_2022_2_OR_NEWER
                _canvases = UnityEngine.Object.FindObjectsByType<Canvas>(FindObjectsSortMode.None);
#else
                _canvases = UnityEngine.Object.FindObjectsOfType<Canvas>();
#endif
                _canvasIndex = 0;
                if (sliceExpired()) return false;
            }

            while (_canvasIndex < _canvases.Length)
            {
                if (_budget.SceneExpired || scene.ObjectCount >= MaxSceneObjectsRead) { scene.Incomplete = true; return true; }
                try { ReadCanvas(scene, _canvases[_canvasIndex++]); }
                catch (Exception) { scene.Incomplete = true; /* the canvases that were not read are missing: the counts are not exact */ }
                if (sliceExpired()) return false;
            }

            scene.Seen = _sceneSeen;
            return true;
        }

        // Out of time (or of room) with objects unread: what was read is a part of the scene.
        bool SceneLimitReached(ManagedViewSceneSnapshot scene)
        {
            if (!_budget.SceneExpired && scene.ObjectCount < MaxSceneObjectsRead) return false;
            scene.Incomplete = true;
            if (scene.ObjectCount == 0) scene.Skipped = ManagedViewSceneSnapshot.SkippedTimeBudget;
            Array.Clear(_unitStack, 0, _unitSp);
            _unitSp = 0;
            return true;
        }

        // SceneLimitReached before a step of the enumeration: the object limit every time, the clock on every SceneDeadlineStride-th call.
        bool SceneLimitDue(ManagedViewSceneSnapshot scene)
        {
            if (scene.ObjectCount < MaxSceneObjectsRead && (++_sceneChecks % SceneDeadlineStride) != 0) return false;
            return SceneLimitReached(scene);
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

        void SeedUnits(ManagedViewSceneSnapshot scene)
        {
            _unitSp = 0;
            var feed = _feed;
            // A tree that is a clean prefix of the scene's walk (complete, or cut by the node count or the deadline) answers for what it
            // visited; anything else (a level below the depth limit, a read that threw) and the scene is walked in full, as it always was.
            if (feed != null && !feed.Broken && !ManagedViewDiagnostics.DisableSceneFeed && (feed.Cut || !_budget.Truncated) && StartedScenesUnchanged())
            {
                _useFeed = true;
                ManagedViewDiagnostics.LastSceneFeedUsed = true;
                scene.ReadUnits += feed.Units;
                if (feed.Cut)
                {
                    SeedScenes(feed.ResumeSceneIndex);
                    // what the tree left open (the transforms on its stack and the rest of the open scene's roots), on top of the scenes it did not start
                    _resumeNodes.Clear();
                    _resumeNext.Clear();
                    feed.FillResumeStack(_resumeNodes, _resumeNext);
                    for (var i = 0; i < _resumeNodes.Count; i++) PushUnit(_resumeNodes[i], _resumeNext[i]);
                    _resumeNodes.Clear();
                    _resumeNext.Clear();
                }

                return;
            }

            SeedScenes(0);
        }

        // A root created or destroyed in a scene the tree already listed (the open frame is checked as it finishes or at the cut): the feed does not have it.
        bool StartedScenesUnchanged()
        {
            try
            {
                for (var i = 0; i < _sceneRoots.Count && i < _scenes.Count; i++)
                {
                    var scene = _scenes[i];
                    if (!scene.isLoaded) return false;
                    if (!SceneRootsUnchanged(scene, _sceneRoots[i])) return false;
                }

                return true;
            }
            catch (Exception) { return false; }
        }

        // The roots of the loaded scenes from index `from` on, pushed so the first scene's first root is read first.
        void SeedScenes(int from)
        {
            for (var i = _scenes.Count - 1; i >= from; i--)
            {
                var scene = _scenes[i];
                if (!scene.isLoaded) continue;
                GameObject[] roots;
                try { roots = scene.GetRootGameObjects(); }
                catch (Exception) { continue; }
                for (var k = roots.Length - 1; k >= 0; k--)
                {
                    var root = roots[k];
                    if (root == null || (_host != null && root == _host.gameObject)) continue;
                    PushUnit(root.transform, -1);
                }
            }
        }

        // One transform per step: its own renderer and its child count, then its next child pushed. A step is a few native calls whatever
        // the size of the sub-tree, so a slice always ends within a handful of microseconds of its limit. False when the step made no call
        // into Unity (it dropped a transform whose children are all read, and whose count was read earlier in this slice).
        bool ReadUnit(ManagedViewSceneSnapshot scene)
        {
            // By reference: advanced in place. Nothing of `u` is used after a push (the stack may move).
            ref var u = ref _unitStack[_unitSp - 1];
            var t = u.Transform;
            if (u.Next < 0)
            {
                // First visit: this transform's own renderer, and how many children it has.
                scene.ReadUnits++;
                if (t == null) { DropUnit(); return true; }
                var go = t.gameObject;
                if (!go.activeInHierarchy) { DropUnit(); return true; }
                var count = t.childCount;
                u.Next = 0;
                u.Count = count;
                u.Slice = _slice;
                if (t.TryGetComponent<Renderer>(out var own)) ReadRenderer(scene, own, go, 0, false);
                // No children: done with it now, not in a step of its own. (After the renderer: a read that throws drops this transform, as
                // it always did, and not its parent. ReadRenderer does not touch the stack.)
                if (count == 0) DropUnit();
                return true;
            }

            var looked = false;
            if (u.Slice != _slice)
            {
                // The first look in this slice (a transform left over from an earlier slice, or handed over by the tree walk).
                if (t == null) { DropUnit(); return true; }
                u.Count = t.childCount;
                u.Slice = _slice;
                looked = true;
            }

            if (u.Next >= u.Count) { DropUnit(); return looked; }
            var child = t.GetChild(u.Next++);
            PushUnit(child, -1);
            return true;
        }

        void PushUnit(Transform transform, int next)
        {
            if (_unitSp == _unitStack.Length) Array.Resize(ref _unitStack, _unitStack.Length * 2);
            _unitStack[_unitSp++] = new Unit { Transform = transform, Next = next };
        }

        // (the slot is emptied, as the list this stack replaces emptied it: a finished transform is not held for the rest of the read)
        void DropUnit() => _unitStack[--_unitSp] = default;

        // A renderer the tree walk found: its object and the object's id were read there, the layer is read here (when it is drawn).
        void ReadFed(ManagedViewSceneSnapshot scene, ManagedViewSceneFeed<Renderer, GameObject, Transform>.Entry entry)
        {
            if (entry.Renderer == null) return; // destroyed since the tree read it: the walk would not have found it
            ReadRenderer(scene, entry.Renderer, entry.Owner, entry.Id, true);
        }

        // `r` is alive (the caller found it in this step, or checked). `go` is its object (the caller has it); the object's id is read here
        // unless the caller has that too. The layer is read here, of a renderer that is drawn.
        void ReadRenderer(ManagedViewSceneSnapshot scene, Renderer r, GameObject go, int id, bool idKnown)
        {
            _sceneSeen++;
            scene.ReadRenderers++;
            if (!r.isVisible) return; // not drawn last frame (a disabled renderer, a culled one): not in a "visible" scene
            if (!idKnown) id = go.GetInstanceID();
            var layer = go.layer;

            var kind = KindOf(r.GetType(), out var worldBox);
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

            scene.AddObject(id, kind, layer, 0, matrix, cx, cy, cz, sx, sy, sz);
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
        // drawn straight onto the screen and has no position in the world: its elements stay in the tree with their bounds.
        void ReadCanvas(ManagedViewSceneSnapshot scene, Canvas canvas)
        {
            if (canvas == null || !canvas.isRootCanvas || !canvas.enabled) return;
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
            var rect = rt.rect;
            CopyMatrix(rt.localToWorldMatrix, Matrix16);
            var go = canvas.gameObject;
            scene.AddObject(
                go.GetInstanceID(), SceneObjectKind.Ui, go.layer, drawnBy, Matrix16, rect.center.x, rect.center.y, 0f, rect.width, rect.height, 0f);
        }

        // Fills NameBuffer with the component type names (up to the shown limit; _nameCount of them) and returns the type name of the
        // component that says best what the object is (null when it has none): the one of the highest label rank, the first of them when
        // several share it (ManagedViewLabel: the app's own script, then a uGUI control, then any other component, then a MeshFilter).
        // The rank comes with the type from the per-type cache, so the choice is one integer comparison per component. Type names only: no component is asked for a value, so a Text, an input
        // field or a TextMeshPro label contributes its class and never what it shows. The one GetComponents call also finds the Transform
        // (when the caller does not have it), the first Canvas and the first Renderer, so no further native lookup is made for them (each
        // costs about as much as the list itself).
        //
        // Object.GetType is the expensive part of a component (a locked lookup of the Type object in IL2CPP: about 0.4 us on a HONOR
        // WOD-LX1, where a type test is about 0.02), so it is asked only of what three type tests do not settle: the object's own
        // Transform (a reference comparison), a CanvasRenderer (left out, as always), and a MeshFilter or MeshRenderer, the two components
        // most objects of a 3D scene consist of. MeshFilter and CanvasRenderer are sealed; a MeshRenderer cannot be subclassed into
        // something an object carries (Unity adds only MonoBehaviour-derived user types), so the test names exactly what GetType would.
        // Every other type goes through GetType and the per-type cache (Types: its name, since Type.Name allocates, and its kind).
        static string ReadComponents(GameObject go, ref Transform transform, out Canvas canvas, out Renderer renderer)
        {
            var components = ComponentBuffer;
            go.GetComponents(typeof(Component), components);
            var count = components.Count;
            var shown = 0;
            string best = null;
            var bestRank = 0;
            canvas = null;
            renderer = null;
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
                    var info = Types.Of(component.GetType());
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
                            if ((object)renderer == null) renderer = (Renderer)component;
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
