using System;
using System.Collections.Generic;
using Bugsee.Contracts.Options;

namespace Bugsee.WrapperPolicy
{
    /// <summary>The walk of the Unity scene on the main thread, in slices. Implemented over Unity; tests use a fake.</summary>
    public interface IManagedViewSource
    {
        /// <summary>What the walk fills; the main thread owns it until the walk completes, the worker after.</summary>
        ManagedViewSnapshot Snapshot { get; }

        /// <summary>
        /// Main thread, once per frame. Gathers nodes until <paramref name="sliceExpired"/> answers true (at least one step
        /// is always taken). True when the snapshot is complete, whether the whole scene was read or the budget stopped it.
        /// </summary>
        bool Step(Func<bool> sliceExpired);

        /// <summary>Main thread: the capture ended before the walk did (pause, deadline, error); release what the walk holds.</summary>
        void Abandon();
    }

    /// <summary>What one capture cost and how it ended; passed to the engine's report callback from whichever thread settled it.</summary>
    public sealed class ManagedViewCaptureStats
    {
        public int Nodes;
        public int Chars;
        public int Secured;
        /// <summary>Frames the walk spent on the main thread, the time it took there in total, and the longest single slice.</summary>
        public int Slices;
        public double MainMs;
        public double MaxSliceMs;
        /// <summary>
        /// The largest share of a frame a slice was given (<see cref="ManagedViewSliceShare"/>: 0.05 unless the walk needed more, 0.10 at
        /// most), and how many slices got more than 0.05. A pause's unsliced read is not a slice of a frame and is not counted here.
        /// </summary>
        public double MaxShare = ManagedViewSliceShare.Base;
        public int RaisedSlices;
        /// <summary>
        /// The walk's own estimate of its size in units (units done plus units left: nodes and the transforms that gave none), as of the last
        /// slice that did not end the walk; -1 when the walk does not report its progress or could not tell.
        /// </summary>
        public long EstimatedUnits = -1;
        /// <summary>The measured main-thread cost of a unit in ms that the share was worked out from; NaN when none was measured.</summary>
        public double MsPerUnit = double.NaN;
        /// <summary>Building the tree and the JSON on the worker.</summary>
        public double WorkerMs;
        /// <summary>From the request to the reply.</summary>
        public double TotalMs;
        /// <summary>From the request: when the worker started on the snapshot, and when the tree's JSON was finished: complete, before the scene is built and written, or cut by the write deadline (see <see cref="Cut"/>); 0 when no JSON was written.</summary>
        public double WorkerStartMs, TreeWrittenMs;
        /// <summary>From the request: when the main thread handed the snapshot to the worker (<see cref="WorkerStartMs"/> minus this is how long the thread pool took to start it).</summary>
        public double HandOffMs;
        /// <summary>Node slots the snapshot's arrays held when the walk ended, and their managed size in bytes (<see cref="ManagedViewSnapshot.AllocatedBytes"/>).</summary>
        public int SnapshotCapacity;
        public long SnapshotBytes;
        /// <summary>Characters the reply was estimated at before the write (<see cref="ManagedViewSnapshotJson.EstimateChars"/>), and the buffer's size after it (more than the estimate: a kept buffer that was bigger, or the reply outgrew it).</summary>
        public int BufferEstimate, BufferCapacity;
        /// <summary>True when the reply was written into a buffer kept from an earlier capture (<see cref="ManagedViewBuffers"/>).</summary>
        public bool BufferReused;
        /// <summary>How long the reply callbacks took (on Android the JNI call that hands the string to the SDK, which attaches the thread first), in ms; part of <see cref="TotalMs"/>.</summary>
        public double ReplyCallMs;
        /// <summary>The node budget, the walk's deadline or the write's deadline left something out.</summary>
        public bool Truncated;
        /// <summary>The write deadline stopped the JSON.</summary>
        public bool Cut;
        /// <summary>The 3D scene: objects written, whether the reply carries a <c>scene</c> at all, whether it is incomplete, its characters, and the worker time its conversion took.</summary>
        public bool Scene;
        public int SceneObjects;
        public int SceneCameras;
        public bool SceneTruncated;
        public int SceneChars;
        public double SceneWorkerMs;
        /// <summary>
        /// Main-thread time the walk spent reading the 3D scene: the cameras at its start and end and the scene objects in the visits of the
        /// nodes that have one (part of <see cref="MainMs"/>; the scene is read in the same walk as the tree).
        /// </summary>
        public double SceneMainMs;
        /// <summary>Nodes the walk visited for the scene (the tree's nodes), and renderers it looked at.</summary>
        public int SceneUnits, SceneRenderers;
        /// <summary>Main-thread time of the one unsliced read a pause makes (<see cref="ManagedViewCaptureEngine.Flush"/>), part of <see cref="MainMs"/>; 0 when no pause finished the walk.</summary>
        public double FlushMs;
        /// <summary>How many requests this reply answered (a request made while a capture ran joins it).</summary>
        public int Requests = 1;
        /// <summary>True when a JSON was given; false when the reply was null.</summary>
        public bool Replied;
        /// <summary>"reply", or why the reply is null: "stale", "deadline", "aborted", "error: ...".</summary>
        public string Outcome;
    }

    /// <summary>
    /// One <c>vh</c> capture at a time, in three stages: the main thread reads the scene into a <see cref="ManagedViewSnapshot"/> in
    /// short per-frame slices (<see cref="Pump"/>; 5% of the frame, up to 10% when the rest of the walk needs it: <see cref="ManagedViewSliceShare"/>), a worker thread turns it into JSON and applies the secure rectangles, and the
    /// reply is given from that worker. The main thread never waits for the worker or for anything else. Every stage is bounded by a
    /// deadline counted from the request, and a timer on its own thread answers null when the capture has not replied by
    /// <see cref="ManagedViewRequests.ReplyDeadlineMs"/> (so it fires also when the main thread is stalled or paused), so a request
    /// is always settled and never late. All members except the ones documented otherwise run on the main thread.
    ///
    /// The worker writes the JSON from the snapshot's arrays into one character buffer (<see cref="ManagedViewSnapshotJson"/>): no tree
    /// of node objects, no string per value, and no copy of the tree for the timer (it closes the buffer's text itself if it has to
    /// answer before the scene is written). With <see cref="ManagedViewBuffers"/> the arrays are used again by the next capture.
    /// </summary>
    public sealed class ManagedViewCaptureEngine
    {
        readonly ManagedViewBuffers _buffers;
        IDisposable _idleDrop;
        int _writerChecks, _writerMismatches;
        string _writerMismatch;

        /// <summary>
        /// Any thread, read by the worker: after each reply the same snapshot is written once more by the reference writer
        /// (<see cref="ManagedViewSnapshot.ToTree"/> and <see cref="ManagedViewTreeJson"/> with <see cref="ManagedViewWriteOptions.Formatted"/>:
        /// the tree of node objects, a string per literal and per number) and the two texts are compared. For the sample's measurement
        /// runs on a device, where it shows the reply is character for character what it was; it doubles the capture's cost, so never on by default.
        /// </summary>
        public volatile bool CheckWriter;

        /// <summary>Replies compared with the reference writer since the start (<see cref="CheckWriter"/>), and how many differed.</summary>
        public int WriterChecks => System.Threading.Volatile.Read(ref _writerChecks);
        public int WriterMismatches => System.Threading.Volatile.Read(ref _writerMismatches);
        /// <summary>Where the first reply that differed did: the index and a few characters of both texts; null when none did.</summary>
        public string WriterMismatch => System.Threading.Volatile.Read(ref _writerMismatch);

        readonly Func<double> _nowMs;
        readonly Action<Action> _runWorker;
        readonly Func<double, Action, IDisposable> _schedule;
        readonly Func<ManagedViewBudget, IManagedViewSource> _begin;
        readonly Action<ManagedViewSnapshot> _seal;
        readonly Func<double> _sliceMs;
        readonly Action<ManagedViewCaptureStats> _report;
        Job _active;

        /// <summary>
        /// Main thread: the node ceiling of the captures started from now on (<see cref="ManagedViewBudget.DefaultMaxNodes"/> unless a
        /// measurement sets another; a value below 1 means the default).
        /// </summary>
        public int MaxNodes = ManagedViewBudget.DefaultMaxNodes;

        /// <summary>
        /// Main thread: the main-thread time a pause gives the walk (<see cref="Flush"/>; <see cref="ManagedViewRequests.FlushTreeMs"/>, which
        /// is what the player uses; a test may set another, and a value that is not above 0 means the default).
        /// </summary>
        public double FlushTreeMs = ManagedViewRequests.FlushTreeMs;

        /// <param name="nowMs">A monotonic clock in fractional ms, readable from any thread.</param>
        /// <param name="runWorker">Runs the action on a worker thread (the thread pool).</param>
        /// <param name="schedule">Runs the action on some thread after the given delay in ms; disposing the result cancels it.</param>
        /// <param name="begin">Main thread: starts the walk of the scene within the budget.</param>
        /// <param name="seal">Main thread: adds what only the main thread can read (the secure rectangles) once the walk is complete.</param>
        /// <param name="sliceMs">
        /// The main-thread time one frame gives the walk at the base share (<see cref="ManagedViewSliceShare.Base"/>, 5% of the measured
        /// frame). A walk that reports its progress (<see cref="IManagedViewProgress"/>) gets up to twice that when the rest of it needs it
        /// (<see cref="ManagedViewSliceShare.Cap"/>, 10%); any other gets exactly this.
        /// </param>
        /// <param name="report">Called once per capture, on the thread that settled it.</param>
        /// <param name="buffers">
        /// Where the worker takes the reply's buffer and scratch from and gives them back, with the snapshot once its reply is written
        /// (so <paramref name="begin"/> should take its snapshot from the same place). Null: every capture allocates its own and leaves
        /// the snapshot alone.
        /// </param>
        public ManagedViewCaptureEngine(
            Func<double> nowMs, Action<Action> runWorker, Func<double, Action, IDisposable> schedule,
            Func<ManagedViewBudget, IManagedViewSource> begin, Action<ManagedViewSnapshot> seal, Func<double> sliceMs,
            Action<ManagedViewCaptureStats> report, ManagedViewBuffers buffers = null)
        {
            _buffers = buffers;
            _nowMs = nowMs;
            _runWorker = runWorker;
            _schedule = schedule;
            _begin = begin;
            _seal = seal;
            _sliceMs = sliceMs;
            _report = report;
        }

        /// <summary>True while a capture is running (not yet replied).</summary>
        public bool IsBusy => _active != null && !_active.IsSettled;

        /// <summary>
        /// Main thread. <paramref name="askedAtMs"/> is when the request arrived, on the engine's clock. A request that waited too
        /// long for the main thread is answered null; one made while a capture runs joins it (both get the same JSON).
        /// </summary>
        /// <param name="replyInlineIfSmall">
        /// The caller is inside the SDK's request and its reply cannot time out while the request has not returned (iOS: the timer
        /// starts when the request returns). The first slice is then taken at once, and when it completes a snapshot of at most
        /// <see cref="ManagedViewRequests.InlineMaxNodes"/> nodes the JSON is written and the reply given before returning, as the
        /// capture always did before: no timer, no hop, no silent mode. Anything bigger goes the asynchronous way.
        /// </param>
        /// <param name="level">What the reply carries (<c>None</c> is answered by the caller, never submitted): at the <c>Scene</c> levels the walk reads the 3D scene with the tree, in the same visits, until <see cref="ManagedViewRequests.SnapshotWithSceneDeadlineMs"/>.</param>
        public void Submit(
            ManagedViewRequests.Once once, double askedAtMs, Func<float> pixelsPerNativeUnit, bool replyInlineIfSmall = false,
            SceneGraphCapture level = SceneGraphCaptureOption.Default)
        {
            if (once == null) return;
            if (ManagedViewRequests.IsStale((long)askedAtMs, (long)_nowMs()))
            {
                once.Reply(null);
                Notify(new ManagedViewCaptureStats { Outcome = "stale", TotalMs = _nowMs() - askedAtMs });
                return;
            }

            var running = _active;
            // A capture started at another level (a relaunch changed the option) is not joined: it may carry more than this request may send.
            if (running != null && running.Level == level && running.TryJoin(once)) return;
            if (running != null && running.Level != level) running.Settle(null, "level changed");
            if (running != null) Release(running);
            _active = null;

            Job job = null;
            try
            {
                // One walk reads the tree and, at the levels with the 3D scene, the scene (a node's box in the visit that adds the node), so one
                // deadline limits both: a cut leaves out the same objects from the two.
                var walkDeadline = ManagedViewRequests.SnapshotDeadline(level);
                // On the engine's clock: when a pause's unsliced read of the walk ends (Flush sets it; never, while frames slice the walk).
                var flushEnd = double.MaxValue;
                var budget = new ManagedViewBudget(
                    maxNodes: MaxNodes > 0 ? MaxNodes : ManagedViewBudget.DefaultMaxNodes,
                    expired: () =>
                    {
                        var now = _nowMs();
                        return now - askedAtMs > walkDeadline || now > flushEnd;
                    },
                    level: level);
                var source = _begin(budget);
                float scale;
                try { scale = pixelsPerNativeUnit != null ? pixelsPerNativeUnit() : 1f; }
                catch (Exception) { scale = 1f; }
                source.Snapshot.PixelsPerNativeUnit = scale;
                job = new Job(this, once, askedAtMs, source, level) { LimitWalk = end => flushEnd = end };
                _active = job;
            }
            catch (Exception ex)
            {
                once.Reply(null);
                Notify(new ManagedViewCaptureStats { Outcome = "error: " + ex.Message, TotalMs = _nowMs() - askedAtMs });
                return;
            }

            if (replyInlineIfSmall && job.Source != null)
            {
                Pump(true);
                if (job.IsSettled) return;
            }

            var delay = ManagedViewRequests.ReplyDeadlineMs - (_nowMs() - askedAtMs);
            IDisposable timer = null;
            try { timer = _schedule(delay > 0 ? delay : 0, () => job.SettleAtDeadline()); }
            catch (Exception) { /* no timer: the stages are still bounded by their own deadlines */ }
            job.SetTimer(timer);
        }

        /// <summary>Main thread, once per frame: advances the walk of the running capture by one slice, and hands it to the worker when it is complete.</summary>
        public void Pump() => Pump(false);

        void Pump(bool inlineSmall)
        {
            var job = _active;
            if (job == null) return;
            if (job.IsSettled)
            {
                _active = null;
                Release(job);
                return;
            }

            if (job.Handed) return;
            var started = _nowMs();
            var sincePump = started - job.LastPumpAt;
            job.LastPumpAt = started;
            var walkEnd = ManagedViewRequests.SnapshotDeadline(job.Level);
            // The share of the frame this slice takes: 5% unless the rest of the walk needs more to end by its deadline, 10% at most
            // (ManagedViewSliceShare). The base slice is 5% of the measured frame, so the frame is the base slice over 5% (exactly, except where
            // the Unity side clamps it: frames under 2 ms or over 100 ms, or a measurement's override).
            var baseSlice = _sliceMs();
            var progress = job.Progress;
            var share = ManagedViewSliceShare.Base;
            if (progress != null && !inlineSmall && baseSlice > ManagedViewSliceShare.MinBaseSliceMs)
                share = job.Share.Share(progress.UnitsLeft, job.AskedAt + walkEnd - started, baseSlice / ManagedViewSliceShare.Base);
            job.SliceLimit = started + ManagedViewSliceShare.SliceMs(baseSlice, share);
            if (share > job.MaxShare) job.MaxShare = share;
            if (share > ManagedViewSliceShare.Base) job.RaisedSlices++;
            var unitsBefore = progress != null ? progress.UnitsDone : 0;
            bool done;
            try
            {
                done = job.Source.Step(job.SliceExpired);
            }
            catch (Exception ex)
            {
                _active = null;
                Release(job);
                job.Settle(null, "error: " + ex.Message);
                return;
            }

            var took = _nowMs() - started;
            job.MainMs += took;
            job.Slices++;
            if (took > job.MaxSliceMs) job.MaxSliceMs = took;
            if (progress != null)
            {
                // Time well past the slice's limit is not the walk's (a collection, the OS taking the thread): counted up to half a slice over,
                // so one hitch in a measured slice does not ask for the cap for the rest of the walk.
                var granted = job.SliceLimit - started;
                job.Share.Note(Math.Min(took, granted * 1.5), progress.UnitsDone - unitsBefore);
                job.MsPerUnit = job.Share.MsPerUnit;
                // (a walk that ended has nothing left: done plus left would be what it read, not its size)
                if (!done)
                {
                    var left = progress.UnitsLeft;
                    job.EstimatedUnits = left < 0 ? -1 : progress.UnitsDone + left;
                }
            }

            if (!done)
            {
                // Slow frames: when the next pump would come after the walk's deadline, this is the last slice. The walk stops here and
                // the worker gets the time that is left, instead of the hand-off happening past the write deadline (the reply would be cut
                // to nothing, or answered null by the timer).
                // sincePump is a frame only once a slice has run: before that it is the time the request waited for the main thread.
                if (inlineSmall || job.Slices < 2 || started + sincePump - job.AskedAt <= walkEnd) return;
                var snapshot = job.Source.Snapshot;
                if (snapshot.Count > 0 && !snapshot.TreeComplete) snapshot.SetTruncated(0);
                try { job.Source.Abandon(); } catch (Exception) { }
            }

            HandOff(job, inlineSmall);
        }

        void HandOff(Job job, bool inlineSmall)
        {
            try
            {
                _seal(job.Source.Snapshot);
                job.Handed = true;
                job.HandOffMs = _nowMs() - job.AskedAt;
                var snapshot = job.Source.Snapshot;
                var small = snapshot.Count <= ManagedViewRequests.InlineMaxNodes
                    && (snapshot.Scene == null || snapshot.Scene.ObjectCount <= ManagedViewRequests.InlineMaxNodes);
                if (inlineSmall && small) Work(job);
                else _runWorker(() => Work(job));
            }
            catch (Exception ex)
            {
                _active = null;
                job.Settle(null, "error: " + ex.Message);
            }
        }

        /// <summary>
        /// Main thread: the app is pausing (a manual report opens a native screen, which pauses the player), so no further frame comes
        /// to pump the walk. The rest of it is read now, in one go and still bounded by the walk's budget and deadline, and handed to
        /// the worker, whose thread pool keeps running while the player is paused: the tree reaches the report that caused the pause.
        /// This is the one read that is not sliced, so the walk gets at most <see cref="ManagedViewRequests.FlushTreeMs"/> of it: the node
        /// ceiling no longer keeps it short, and a big tree must not hold the main thread at a pause for the rest of the walk's window.
        /// A walk stopped there is cut like one stopped by its deadline (the nodes say so, and so does the 3D scene, which the same walk reads:
        /// the scene objects of the nodes it did not reach are left out with them).
        /// </summary>
        public void Flush()
        {
            var job = _active;
            if (job == null || job.IsSettled || job.Handed) return;
            var started = _nowMs();
            job.LimitWalk?.Invoke(started + (FlushTreeMs > 0 ? FlushTreeMs : ManagedViewRequests.FlushTreeMs));
            bool done;
            try
            {
                done = job.Source.Step(NeverExpired);
            }
            catch (Exception ex)
            {
                _active = null;
                Release(job);
                job.Settle(null, "error: " + ex.Message);
                return;
            }

            var took = _nowMs() - started;
            job.MainMs += took;
            job.FlushMs += took;
            job.Slices++;
            if (took > job.MaxSliceMs) job.MaxSliceMs = took;
            if (done) HandOff(job, false);
        }

        static bool NeverExpired() => false;

        /// <summary>Main thread: the player is quitting; the running capture cannot finish, so it is answered null now.</summary>
        public void Abort()
        {
            var job = _active;
            if (job == null) return;
            _active = null;
            Release(job);
            job.Settle(null, "aborted");
        }

        // Worker thread (the main thread for a small snapshot answered inside the request). The snapshot is the worker's from the
        // hand-off on: when the reply is written it goes back to the buffers with everything else the write used.
        void Work(Job job)
        {
            var buffers = _buffers;
            var snapshot = job.Source.Snapshot;
            JsonCharBuffer chars = null;
            ManagedViewWriteScratch scratch = null;
            ManagedViewSceneDocument document = null;
            try
            {
                if (job.IsSettled) return;
                var started = _nowMs();
                job.WorkerStartMs = started - job.AskedAt;
                // The tree and the 3D scene were read in one walk: where it left the tree out it left the scene out too.
                snapshot.MarkSceneIncompleteWhereTreeIs();
                job.SnapshotCapacity = snapshot.Capacity;
                job.SnapshotBytes = snapshot.AllocatedBytes;
                // Names and positions each need both: the walk says it read them and the level this capture was started for sends them
                // (the writer adds the scene block only where it writes bounds).
                var options = new ManagedViewWriteOptions
                {
                    EmitBounds = snapshot.EmitBounds && SceneGraphCaptureOption.SendsPositions(job.Level),
                    EmitNames = snapshot.EmitNames && SceneGraphCaptureOption.SendsNames(job.Level),
                    SceneExpired = job.WriteExpired,
                    // (the time first: the deadline timer may settle with the tree the moment it is published)
                    OnTreeComplete = prefix => { job.TreeWrittenMs = _nowMs() - job.AskedAt; job.TreePrefix = prefix; },
                };
                if (snapshot.Scene != null)
                {
                    // Built after the tree has been written in full (inside the write), so it only spends the time the tree left.
                    options.SceneFactory = () =>
                    {
                        if (job.SceneBuildExpired()) return null; // no time left for the scene: the finished tree is answered as it is
                        var sceneStarted = _nowMs();
                        try
                        {
                            document = buffers?.RentDocument();
                            return ManagedViewSceneBuilder.Build(snapshot.Scene, job.SceneBuildExpired, document);
                        }
                        catch (Exception) { return null; } // the scene is best effort: the tree is still answered
                        finally { job.SceneWorkerMs = _nowMs() - sceneStarted; }
                    };
                }

                var estimate = ManagedViewSnapshotJson.EstimateChars(snapshot, options);
                chars = buffers != null ? buffers.RentChars(estimate, out job.BufferReused) : new JsonCharBuffer(estimate);
                job.BufferEstimate = estimate;
                scratch = buffers != null ? buffers.RentScratch() : new ManagedViewWriteScratch();
                var json = ManagedViewSnapshotJson.Write(snapshot, chars, scratch, job.WriteExpired, out var secured, out var cut, options);
                job.BufferCapacity = chars.Capacity;
                job.Scene = options.SceneWritten;
                job.SceneObjects = options.SceneSent;
                job.SceneCameras = options.Scene == null ? 0 : options.Scene.Cameras.Count;
                job.SceneTruncated = options.SceneTruncated;
                job.SceneChars = options.SceneChars;
                job.SceneMainMs = snapshot.Scene == null ? 0 : snapshot.Scene.MainMs;
                job.SceneUnits = snapshot.Scene == null ? 0 : snapshot.Scene.ReadUnits;
                job.SceneRenderers = snapshot.Scene == null ? 0 : snapshot.Scene.ReadRenderers;
                job.WorkerMs = _nowMs() - started;
                // (the scene hook did not run: the tree was the whole write)
                if (json != null && job.TreeWrittenMs <= 0) job.TreeWrittenMs = _nowMs() - job.AskedAt;
                job.Nodes = snapshot.Count;
                job.Chars = json == null ? 0 : json.Length;
                job.Secured = secured;
                job.Cut = cut;
                job.Truncated = cut || snapshot.AnyTruncated;
                job.Settle(json, json == null ? "error: no tree" : null);
                if (CheckWriter && json != null) Check(snapshot, json, options, cut || job.WriteExpired());
            }
            catch (Exception ex)
            {
                job.Settle(null, "error: " + ex.Message);
            }
            finally
            {
                // The capture is settled (by this worker or by the timer): nothing answers with the tree's text any more, and the job,
                // which stays the engine's until the next frame (longer while the app is paused), must not hold the buffer's array.
                job.TreePrefix = null;
                if (buffers != null)
                {
                    // The timer may still be closing the tree's text out of the buffer for a reply it is about to lose (this capture is
                    // settled by now, here or by the timer itself): whatever it reads then is dropped by the one-reply rule.
                    buffers.Return(chars);
                    buffers.Return(scratch);
                    buffers.Return(document);
                    buffers.Return(snapshot);
                    DropBuffersWhenIdle(buffers);
                }
            }
        }

        // The arrays just given back are let go when no capture uses them for a while (a timer; the one of the capture before is cancelled).
        // A timer that finds them used since it was started (a capture that took a snapshot and never reached its worker, or a late
        // worker that replaced a newer timer with its own) starts another one, so what is kept is always dropped in the end.
        void DropBuffersWhenIdle(ManagedViewBuffers buffers)
        {
            IDisposable timer = null;
            try
            {
                var uses = buffers.Uses;
                timer = _schedule(ManagedViewBuffers.IdleDropMs, () =>
                {
                    if (!buffers.DropIfIdle(uses) && buffers.KeptBytes > 0) DropBuffersWhenIdle(buffers);
                });
            }
            catch (Exception) { /* no timer: the arrays stay until the next capture or Application.lowMemory */ }

            var previous = System.Threading.Interlocked.Exchange(ref _idleDrop, timer);
            try { previous?.Dispose(); } catch (Exception) { }
        }

        // Worker thread, after the reply: the reference writer on the same snapshot (see CheckWriter). A write that met a deadline is not
        // compared (the reference is not timed); the scene is the document the reply was written from.
        void Check(ManagedViewSnapshot snapshot, string json, ManagedViewWriteOptions used, bool timed)
        {
            if (timed) return;
            try
            {
                var reference = new ManagedViewWriteOptions
                {
                    EmitBounds = used.EmitBounds, EmitNames = used.EmitNames, Scene = used.Scene, MaxSceneObjects = used.MaxSceneObjects,
                    MaxSceneChars = used.MaxSceneChars, Formatted = true,
                };
                var expected = ManagedViewTreeJson.Write(
                    snapshot.ToTree(), snapshot.SecureRects, snapshot.SecureCount, snapshot.PixelsPerNativeUnit, null, out _, out _, reference);
                System.Threading.Interlocked.Increment(ref _writerChecks);
                if (string.Equals(expected, json, StringComparison.Ordinal)) return;
                System.Threading.Interlocked.Increment(ref _writerMismatches);
                var at = 0;
                var shorter = Math.Min(expected == null ? 0 : expected.Length, json.Length);
                while (at < shorter && expected[at] == json[at]) at++;
                var from = Math.Max(0, at - 40);
                var note = "at " + at + " of " + json.Length + "/" + (expected == null ? -1 : expected.Length) + ": reply ..."
                    + json.Substring(from, Math.Min(80, json.Length - from)) + "... reference ..."
                    + (expected == null ? "null" : expected.Substring(from, Math.Min(80, expected.Length - from))) + "...";
                System.Threading.Interlocked.CompareExchange(ref _writerMismatch, note, null);
            }
            catch (Exception ex)
            {
                System.Threading.Interlocked.Increment(ref _writerMismatches);
                System.Threading.Interlocked.CompareExchange(ref _writerMismatch, "the reference writer failed: " + ex.Message, null);
            }
        }

        static void Release(Job job)
        {
            if (job.Handed) return;
            try { job.Source.Abandon(); } catch (Exception) { }
        }

        void Notify(ManagedViewCaptureStats stats)
        {
            try { _report?.Invoke(stats); } catch (Exception) { }
        }

        sealed class Job
        {
            readonly ManagedViewCaptureEngine _engine;
            readonly object _sync = new object();
            readonly List<ManagedViewRequests.Once> _waiters = new List<ManagedViewRequests.Once>(2);
            bool _settled;
            IDisposable _timer;

            public readonly double AskedAt;
            public readonly IManagedViewSource Source;
            public readonly Func<bool> SliceExpired;
            public readonly Func<bool> WriteExpired;
            public readonly Func<bool> SceneBuildExpired;
            /// <summary>Main thread: sets the time (the engine's clock) after which the walk's budget takes no more nodes.</summary>
            public Action<double> LimitWalk;
            public double SliceLimit;
            /// <summary>The walk's progress (null: a source that does not report it is sliced at the base share), and the share of the frame its slices get.</summary>
            public readonly IManagedViewProgress Progress;
            public readonly ManagedViewSliceShare Share = new ManagedViewSliceShare();
            public double MaxShare = ManagedViewSliceShare.Base;
            public int RaisedSlices;
            public long EstimatedUnits = -1;
            public double MsPerUnit = double.NaN; // written by the main thread after each slice (the estimator itself is the main thread's)
            public double LastPumpAt;
            public bool Handed;
            public int Slices;
            public double MainMs, MaxSliceMs, WorkerMs, FlushMs;
            public double WorkerStartMs, TreeWrittenMs; // written by the worker before it settles
            public double HandOffMs;
            public int SnapshotCapacity;
            public long SnapshotBytes;
            public int BufferEstimate, BufferCapacity;
            public bool BufferReused;
            public int Nodes, Chars, Secured;
            public bool Truncated, Cut;
            public bool Scene, SceneTruncated;
            public int SceneObjects, SceneCameras, SceneChars;
            public double SceneWorkerMs, SceneMainMs;
            public int SceneUnits, SceneRenderers;

            public readonly SceneGraphCapture Level;
            ManagedViewJsonPrefix _treePrefix;
            /// <summary>
            /// The finished tree without its scene, once the worker has written it: the text in the reply's buffer up to where the scene
            /// goes. The deadline timer closes it into the reply if the scene is still being built; the worker only appends after it.
            /// </summary>
            public ManagedViewJsonPrefix TreePrefix { get => System.Threading.Volatile.Read(ref _treePrefix); set => System.Threading.Volatile.Write(ref _treePrefix, value); }

            public void SettleAtDeadline()
            {
                var tree = TreePrefix;
                // (not when the worker has already answered: its buffer may be the next capture's by now)
                if (tree != null && !IsSettled) Settle(tree.Close(), null, treeOnly: true); else Settle(null, "deadline");
            }

            public Job(ManagedViewCaptureEngine engine, ManagedViewRequests.Once first, double askedAt, IManagedViewSource source, SceneGraphCapture level)
            {
                Level = level;
                _engine = engine;
                _waiters.Add(first);
                AskedAt = askedAt;
                LastPumpAt = askedAt;
                Source = source;
                Progress = source as IManagedViewProgress;
                SliceExpired = () => engine._nowMs() >= SliceLimit;
                WriteExpired = () => engine._nowMs() - askedAt > ManagedViewRequests.WriteDeadlineMs;
                SceneBuildExpired = () => engine._nowMs() - askedAt > ManagedViewRequests.SceneBuildDeadlineMs;
            }

            public bool IsSettled { get { lock (_sync) return _settled; } }

            /// <summary>False when the capture already settled (the caller starts its own).</summary>
            public bool TryJoin(ManagedViewRequests.Once once)
            {
                lock (_sync)
                {
                    if (_settled) return false;
                    _waiters.Add(once);
                    return true;
                }
            }

            public void SetTimer(IDisposable timer)
            {
                if (timer == null) return;
                var dispose = false;
                lock (_sync)
                {
                    if (_settled) dispose = true;
                    else _timer = timer;
                }

                if (dispose) timer.Dispose();
            }

            /// <summary>Answers every request with <paramref name="json"/> (null when <paramref name="failure"/> says why) the first time only.</summary>
            /// <param name="treeOnly">The reply is the tree as the timer closed it: it carries no scene, whatever the worker has written since.</param>
            public void Settle(string json, string failure, bool treeOnly = false)
            {
                ManagedViewRequests.Once[] waiters;
                IDisposable timer;
                lock (_sync)
                {
                    if (_settled) return;
                    _settled = true;
                    waiters = _waiters.ToArray();
                    timer = _timer;
                    _timer = null;
                }

                try { timer?.Dispose(); } catch (Exception) { }
                var replyStarted = _engine._nowMs();
                for (var i = 0; i < waiters.Length; i++)
                {
                    try { waiters[i].Reply(json); } catch (Exception) { }
                }

                var replyCallMs = _engine._nowMs() - replyStarted;
                var withScene = json != null && !treeOnly;

                _engine.Notify(new ManagedViewCaptureStats
                {
                    Nodes = Nodes, Chars = Chars, Secured = Secured, Slices = Slices, MainMs = MainMs, MaxSliceMs = MaxSliceMs, FlushMs = FlushMs,
                    WorkerMs = WorkerMs, TotalMs = _engine._nowMs() - AskedAt, Truncated = Truncated, Cut = Cut,
                    WorkerStartMs = WorkerStartMs, TreeWrittenMs = TreeWrittenMs, SnapshotCapacity = SnapshotCapacity, SnapshotBytes = SnapshotBytes,
                    BufferEstimate = BufferEstimate, BufferCapacity = BufferCapacity, BufferReused = BufferReused, ReplyCallMs = replyCallMs,
                    HandOffMs = HandOffMs,
                    MaxShare = MaxShare, RaisedSlices = RaisedSlices, EstimatedUnits = EstimatedUnits, MsPerUnit = MsPerUnit,
                    Requests = waiters.Length, Replied = json != null, Outcome = json != null ? "reply" : failure ?? "error",
                    // The scene numbers belong to the reply that won: a null answer (the deadline beat the worker) reports none, and neither
                    // does the tree the timer answered with while the worker was still on the scene.
                    Scene = withScene && Scene, SceneObjects = withScene ? SceneObjects : 0, SceneCameras = withScene ? SceneCameras : 0,
                    SceneTruncated = withScene && SceneTruncated, SceneChars = withScene ? SceneChars : 0, SceneWorkerMs = SceneWorkerMs,
                    SceneMainMs = SceneMainMs, SceneUnits = SceneUnits, SceneRenderers = SceneRenderers,
                });
            }
        }
    }
}
