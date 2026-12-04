using System.Threading;
using Bugsee.WrapperPolicy;

namespace Bugsee.Internal
{
    /// <summary>
    /// What the last managed view hierarchy captures cost, for the sample's measurement scenario and tests of the wrapper. Not part of
    /// the SDK's API: it may change without notice. Records in every build; the wrapper's log line for each capture is written only in
    /// development builds unless <see cref="LogEveryCapture"/> is set.
    /// </summary>
    public static class ManagedViewDiagnostics
    {
        static ManagedViewCaptureStats _last;
        static int _count;

        /// <summary>Write the per-capture log line in a release build too (the sample's measurement run).</summary>
        public static bool LogEveryCapture;

        /// <summary>When above 0, the main thread's per-frame slice of the walk in ms instead of 5% of the frame (the sample compares slicings).</summary>
        public static double SliceMsOverride;

        /// <summary>When above 0, the tree's node ceiling instead of <see cref="ManagedViewBudget.DefaultMaxNodes"/> (the sample measures what a ceiling costs; 1500 is the cap the tree had before).</summary>
        public static int MaxNodesOverride;

        /// <summary>When above 0, the main-thread ms a pause gives the walk instead of <see cref="ManagedViewRequests.FlushTreeMs"/> (a measurement that times a pause with another share; 0, the default, keeps the SDK's own).</summary>
        public static double FlushTreeMsOverride;

        /// <summary>Main thread: true while a capture is running (requested and not yet replied).</summary>
        public static bool IsCapturing => ManagedViewHierarchy.IsBusy;

        /// <summary>
        /// Main thread: does to the running capture what a pause of the player does (the rest of the walk is read at once and handed to the
        /// worker), without pausing anything, so the sample can time that read where it cannot pause the player itself.
        /// </summary>
        public static void FlushAsOnPause() => MainThreadDispatcher.FlushAsOnPause();

        /// <summary>
        /// True: after each reply the worker writes the same snapshot once more with the reference writer (the tree of node objects, a string
        /// per literal and number, as the reply was first written) and compares the two texts (the sample's proof on a device that the
        /// reply is character for character what it was). Doubles a capture's worker cost: for measurement runs only. A reply that was
        /// cut by a deadline, or written after the write deadline had passed, or null, is not compared (the reference writer is not timed), so a
        /// count of zero mismatches says nothing about those.
        /// </summary>
        public static volatile bool CheckWriter;

        /// <summary>Replies compared while <see cref="CheckWriter"/> was on, how many differed, and where the first one did (null: none).</summary>
        public static int WriterChecks => ManagedViewHierarchy.WriterChecks;
        public static int WriterMismatches => ManagedViewHierarchy.WriterMismatches;
        public static string WriterMismatch => ManagedViewHierarchy.WriterMismatch;

        /// <summary>Managed bytes of the arrays kept for the next capture right now (0 once they were dropped: 30 s without a capture, or <c>Application.lowMemory</c>).</summary>
        public static long KeptBufferBytes => ManagedViewHierarchy.Buffers.KeptBytes;

        /// <summary>Lets go of the arrays kept for the next capture, as <c>Application.lowMemory</c> does (the sample measures a capture that allocates its own).</summary>
        public static void DropBuffers() => ManagedViewHierarchy.Buffers.Drop();

        /// <summary>Set before the launch: the worker's code is not run once ahead of the first capture (the sample measures a cold first capture with and without it).</summary>
        public static volatile bool SkipWarmUp;

        static double _warmUpMs = -1;

        /// <summary>How long the warm-up run took on its pool thread, in ms; negative while it has not run (or was skipped).</summary>
        public static double WarmUpMs => Volatile.Read(ref _warmUpMs);

        internal static void NoteWarmUp(double ms) => Volatile.Write(ref _warmUpMs, ms);

        /// <summary>The captures settled so far (replied or answered null).</summary>
        public static int Count => Volatile.Read(ref _count);

        public static ManagedViewCaptureStats Last => Volatile.Read(ref _last);

        /// <summary>Keep the JSON of every reply in <see cref="LastReply"/> (the sample's scenarios read it back; off by default, a reply is hundreds of KB).</summary>
        public static bool KeepReplies;

        static string _lastReply;
        static int _replyCount;

        /// <summary>The last reply given while <see cref="KeepReplies"/> was on: its JSON, or null when the wrapper answered null (no managed tree).</summary>
        public static string LastReply => Volatile.Read(ref _lastReply);

        /// <summary>Replies given (null ones too) while <see cref="KeepReplies"/> was on.</summary>
        public static int ReplyCount => Volatile.Read(ref _replyCount);

        internal static void NoteReply(string json)
        {
            if (!KeepReplies) return;
            Volatile.Write(ref _lastReply, json);
            Interlocked.Increment(ref _replyCount);
        }

        internal static void Record(ManagedViewCaptureStats stats)
        {
            Volatile.Write(ref _last, stats);
            Interlocked.Increment(ref _count);
        }
    }
}
