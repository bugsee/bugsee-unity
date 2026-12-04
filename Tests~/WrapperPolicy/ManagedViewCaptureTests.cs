using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using Bugsee.Contracts.Options;
using Bugsee.WrapperPolicy;
using NUnit.Framework;

namespace Bugsee.WrapperPolicy.Tests
{
    public class ManagedViewCaptureTests
    {
        // A scene of `n` objects under one scene node, as the walk reads it: preorder, some nested, some with components, bounds and flags.
        static ManagedViewSnapshot Snapshot(int n, bool truncatedLeaf = false)
        {
            var s = new ManagedViewSnapshot(4);
            var root = s.Add(ManagedViewSnapshot.NoParent, 0, null, "UnityPlayer", null);
            s.SetBounds(root, 0, 0, 1080, 2400);
            var scene = s.Add(root, 5, "scene-5", "Scene", "Main \"scene\"");
            var parent = scene;
            for (var i = 0; i < n; i++)
            {
                var node = s.Add(parent, 100 + i, null, i % 3 == 0 ? "Image" : "MeshRenderer", "Obj\\" + i + "é");
                for (var c = 0; c < i % 11; c++) s.AddComponent(node, "Comp" + c);
                if (i % 4 != 3) s.SetBounds(node, i * 3.14159f, i * 2.5f, 10 + i % 50, 20.123f);
                if (i % 7 == 0) parent = node; // nest
                else if (i % 5 == 0) parent = scene;
                if (i == n - 1 && truncatedLeaf) s.SetTruncated(node);
            }

            return s;
        }

        // The same scene built the way the walk did before: nodes with a child list and a joined component string.
        static ManagedViewNode OldPathTree(int n, bool truncatedLeaf = false)
        {
            var root = new ManagedViewNode { Id = 0, ClassName = "UnityPlayer", HasBounds = true, Width = 1080, Height = 2400 };
            root.X = 0; root.Y = 0;
            var scene = new ManagedViewNode { Id = 5, IdText = "scene-5", ClassName = "Scene", Name = "Main \"scene\"" };
            root.Children.Add(scene);
            var parent = scene;
            for (var i = 0; i < n; i++)
            {
                var node = new ManagedViewNode { Id = 100 + i, ClassName = i % 3 == 0 ? "Image" : "MeshRenderer", Name = "Obj\\" + i + "é" };
                string components = null;
                for (var c = 0; c < i % 11; c++)
                {
                    if (c >= 8) continue;
                    components = components == null ? "Comp" + c : components + ",Comp" + c;
                }

                node.Components = components;
                if (i % 4 != 3) { node.HasBounds = true; node.X = i * 3.14159f; node.Y = i * 2.5f; node.Width = 10 + i % 50; node.Height = 20.123f; }
                parent.Children.Add(node);
                if (i % 7 == 0) parent = node;
                else if (i % 5 == 0) parent = scene;
                if (i == n - 1 && truncatedLeaf) node.Truncated = true;
            }

            return root;
        }

        static readonly int[] Rects = { 100, 100, 400, 700, 0, 2000, 50, 2100 };

        [TestCase(0, false)]
        [TestCase(1, false)]
        [TestCase(40, true)]
        [TestCase(1500, false)]
        public void TheSnapshotPathWritesTheSameBytesAsTheOldPath(int n, bool truncated)
        {
            var oldJson = ManagedViewTreeJson.Write(OldPathTree(n, truncated), Rects, 2, 2f, out var oldSecured);
            var s = Snapshot(n, truncated);
            var newJson = ManagedViewTreeJson.Write(s.ToTree(), Rects, 2, 2f, out var newSecured);
            Assert.That(newJson, Is.EqualTo(oldJson));
            Assert.That(newSecured, Is.EqualTo(oldSecured));
            Assert.That(s.Count, Is.EqualTo(n + 2));
        }

        [Test]
        public void TheDeadlineOverloadIsByteIdenticalWhileTheDeadlineHoldsOff()
        {
            var tree = OldPathTree(300);
            var plain = ManagedViewTreeJson.Write(tree, Rects, 2, 1f);
            var timed = ManagedViewTreeJson.Write(OldPathTree(300), Rects, 2, 1f, () => false, out _, out var cut);
            Assert.That(timed, Is.EqualTo(plain));
            Assert.That(cut, Is.False);
        }

        [Test]
        public void ADeadlineThatPassesMidWriteGivesWholeJsonThatSaysItIsCut()
        {
            var calls = 0;
            var tree = OldPathTree(400);
            var json = ManagedViewTreeJson.Write(tree, null, 0, 1f, () => ++calls > 3, out _, out var cut);
            Assert.That(cut, Is.True);
            var doc = JsonDocument.Parse(json).RootElement; // still valid JSON
            Assert.That(CountNodes(doc), Is.LessThan(402).And.GreaterThan(10));
            Assert.That(json, Does.Contain("\"truncated\":true"));
            Assert.That(calls, Is.LessThan(10), "the clock is not read again once the deadline passed");
        }

        [Test]
        public void ADeadlineAlreadyPassedStillWritesTheRootAndSaysTruncated()
        {
            var json = ManagedViewTreeJson.Write(OldPathTree(40), null, 0, 1f, () => true, out _, out var cut);
            var doc = JsonDocument.Parse(json).RootElement;
            Assert.That(doc.GetProperty("class_name").GetString(), Is.EqualTo("UnityPlayer"));
            Assert.That(cut || json.Contains("truncated"), Is.True);
        }

        static int CountNodes(JsonElement e)
        {
            var n = 1;
            if (e.TryGetProperty("subitems", out var kids))
                foreach (var k in kids.EnumerateArray()) n += CountNodes(k);
            return n;
        }

        [Test]
        public void ComponentNamesPastTheLimitAreDroppedAndTheOrderIsKept()
        {
            var s = new ManagedViewSnapshot(4);
            var root = s.Add(ManagedViewSnapshot.NoParent, 0, null, "UnityPlayer", null);
            for (var i = 0; i < 12; i++) s.AddComponent(root, "C" + i);
            Assert.That(s.ToTree().Components, Is.EqualTo("C0,C1,C2,C3,C4,C5,C6,C7"));
        }

        [Test]
        public void ANodeNeedsItsParentFirst()
        {
            var s = new ManagedViewSnapshot(4);
            Assert.Throws<ArgumentOutOfRangeException>(() => s.Add(0, 1, null, "X", null));
            s.Add(ManagedViewSnapshot.NoParent, 0, null, "R", null);
            Assert.Throws<ArgumentOutOfRangeException>(() => s.Add(ManagedViewSnapshot.NoParent, 1, null, "X", null));
            Assert.Throws<ArgumentOutOfRangeException>(() => s.Add(5, 1, null, "X", null));
        }

        [Test]
        public void TheSliceIsFivePercentOfTheFrame()
        {
            Assert.That(ManagedViewRequests.SliceMs(60), Is.EqualTo(1000.0 / 60 * 0.05).Within(1e-9));
            Assert.That(ManagedViewRequests.SliceMs(240), Is.EqualTo(1000.0 / 240 * 0.05).Within(1e-9));
            Assert.That(ManagedViewRequests.SliceMs(0), Is.EqualTo(ManagedViewRequests.SliceMs(60)));
            Assert.That(ManagedViewRequests.SliceMs(double.NaN), Is.EqualTo(ManagedViewRequests.SliceMs(60)));
        }

        [Test]
        public void AChangedRenderSizeMidWalkIsReportedOnceSoTheCallerCanCoverEverything()
        {
            var s = new ManagedViewSnapshot();
            Assert.That(s.NoteRenderSize(540, 1200), Is.False, "the first slice");
            Assert.That(s.NoteRenderSize(540, 1200), Is.False, "the same size again");
            Assert.That(s.NoteRenderSize(1080, 2400), Is.True, "rectangles kept from the old size are in another space");
            Assert.That(s.NoteRenderSize(1080, 2400), Is.False);
        }

        [Test]
        public void SecureRectanglesSeenDuringTheWalkAllStayInForce()
        {
            var s = new ManagedViewSnapshot(4);
            s.AddSecureRects(new[] { 0, 0, 100, 100 }, 1);
            s.AddSecureRects(new[] { 0, 0, 100, 100, 50, 50, 60, 60 }, 2); // the first is known; one new
            s.AddSecureRects(null, 3);
            s.AddSecureRects(new[] { 1, 2, 3, 4 }, 9); // a count past the array is clamped
            Assert.That(s.SecureCount, Is.EqualTo(3));
            Assert.That(s.SecureRects.AsSpan(0, 12).ToArray(), Is.EqualTo(new[] { 0, 0, 100, 100, 50, 50, 60, 60, 1, 2, 3, 4 }));
        }

        [Test]
        public void ARectangleRemovedBeforeTheWalkEndedStillProtectsWhatItCovered()
        {
            var s = Snapshot(3);
            s.AddSecureRects(new[] { 0, 0, 5000, 5000 }, 1); // present at the start of the walk, gone at the end
            var json = ManagedViewTreeJson.Write(s.ToTree(), s.SecureRects, s.SecureCount, 1f);
            Assert.That(json, Does.Not.Contain("Obj"));
        }

        [Test]
        public void TheDeadlinesAreOrderedInsideTheSdksWindow()
        {
            Assert.That(ManagedViewRequests.SnapshotDeadlineMs, Is.LessThan(ManagedViewRequests.WriteDeadlineMs));
            Assert.That(ManagedViewRequests.WriteDeadlineMs, Is.LessThan(ManagedViewRequests.ReplyDeadlineMs));
            Assert.That(ManagedViewRequests.ReplyDeadlineMs, Is.LessThanOrEqualTo(400), "the SDK gives up at 500 ms; keep 100 ms of margin");
        }

        // ---- the engine over fakes ----

        sealed class FakeSource : IManagedViewSource
        {
            public readonly ManagedViewSnapshot Snap;
            public int Remaining;
            public int PerStep = 1;
            public int Steps;
            public bool Abandoned;
            public Exception Throw;
            public Action<int> OnStep;
            public FakeSource(int nodes)
            {
                Snap = new ManagedViewSnapshot(4);
                Snap.Add(ManagedViewSnapshot.NoParent, 0, null, "UnityPlayer", null);
                Snap.SetBounds(0, 0, 0, 100, 100);
                Remaining = nodes;
            }

            public ManagedViewSnapshot Snapshot => Snap;

            public bool Step(Func<bool> sliceExpired)
            {
                Steps++;
                if (Throw != null) throw Throw;
                do
                {
                    if (Remaining == 0) return true;
                    Remaining--;
                    var i = Snap.Add(0, 10 + Snap.Count, null, "Node", "n" + Snap.Count);
                    Snap.SetBounds(i, Snap.Count, 0, 5, 5);
                    OnStep?.Invoke(Snap.Count);
                }
                while (!sliceExpired());
                return Remaining == 0;
            }

            public void Abandon() => Abandoned = true;
        }

        sealed class Rig
        {
            public double Now = 1000;
            public readonly List<Action> Worker = new List<Action>();
            public readonly List<(double delay, Action action, Disposable d)> Timers = new List<(double, Action, Disposable)>();
            public readonly List<ManagedViewCaptureStats> Stats = new List<ManagedViewCaptureStats>();
            public FakeSource Source;
            public int Nodes = 3;
            public double SliceMs = 0.8;
            public double StepClockMs = 0; // advance the clock this much per clock read inside a slice
            public bool WorkerThrows;
            public ManagedViewCaptureEngine Engine;
            public int Sealed;

            public sealed class Disposable : IDisposable
            {
                public bool Disposed;
                public void Dispose() => Disposed = true;
            }

            public Rig()
            {
                Engine = new ManagedViewCaptureEngine(
                    () => { var n = Now; Now += StepClockMs; return n; },
                    a => { if (WorkerThrows) throw new InvalidOperationException("no pool"); Worker.Add(a); },
                    (d, a) => { var t = new Disposable(); Timers.Add((d, a, t)); return t; },
                    budget => Source = new FakeSource(Nodes),
                    s => { Sealed++; s.SecureRects = new[] { 0, 0, 0, 0 }; s.SecureCount = 0; },
                    () => SliceMs,
                    Stats.Add);
            }

            public (ManagedViewRequests.Once once, List<string> replies) Ask() => Ask(Now);

            public (ManagedViewRequests.Once once, List<string> replies) Ask(double at, bool inline = false)
            {
                var replies = new List<string>();
                var once = new ManagedViewRequests.Once(replies.Add);
                Engine.Submit(once, at, () => 1f, inline);
                return (once, replies);
            }

            public void RunWorker() { var w = Worker.ToArray(); Worker.Clear(); foreach (var a in w) a(); }
        }

        [Test]
        public void TheWalkIsSlicedPerFrameAndTheWorkerWritesAndReplies()
        {
            var rig = new Rig { Nodes = 5 };
            var (_, replies) = rig.Ask();
            Assert.That(replies, Is.Empty, "nothing is replied inside the request");
            Assert.That(rig.Source.Steps, Is.EqualTo(0), "the main thread does no walking inside the request (not on iOS inline either unless asked)");
            rig.StepClockMs = 1.0; // every clock read costs 1 ms: a slice of 0.8 ms ends after one node
            rig.Engine.Pump();
            Assert.That(rig.Source.Remaining, Is.EqualTo(4));
            Assert.That(rig.Worker, Is.Empty);
            for (var i = 0; i < 3; i++) rig.Engine.Pump();
            Assert.That(rig.Source.Remaining, Is.EqualTo(1));
            Assert.That(rig.Worker, Is.Empty, "not complete before the last node");
            rig.Engine.Pump();
            Assert.That(rig.Worker.Count, Is.EqualTo(1));
            Assert.That(rig.Sealed, Is.EqualTo(1));
            Assert.That(replies, Is.Empty, "the reply is the worker's, not the main thread's");
            rig.RunWorker();
            Assert.That(replies.Count, Is.EqualTo(1));
            Assert.That(JsonDocument.Parse(replies[0]).RootElement.GetProperty("subitems").GetArrayLength(), Is.EqualTo(5));
            var st = rig.Stats[0];
            Assert.That(st.Outcome, Is.EqualTo("reply"));
            Assert.That(st.Nodes, Is.EqualTo(6));
            Assert.That(st.Slices, Is.EqualTo(5));
            Assert.That(rig.Timers[0].d.Disposed, Is.True, "the deadline timer is released once settled");
        }

        [Test]
        public void ASliceTakesAtLeastOneStepEvenWhenItsBudgetIsZero()
        {
            var rig = new Rig { Nodes = 2, SliceMs = 0 };
            rig.Ask();
            rig.Engine.Pump();
            Assert.That(rig.Source.Remaining, Is.EqualTo(1));
        }

        [Test]
        public void TheWorkerPathGivesTheSameJsonAsTheOldPath()
        {
            using var done = new ManualResetEventSlim();
            var s = Snapshot(1500);
            var src = new PrebuiltSource(s);
            string reply = null;
            int replyThread = 0;
            var engine = new ManagedViewCaptureEngine(
                () => 0.0, // a clock that never reaches a deadline: the test is about the bytes, not about timing
                a => ThreadPool.QueueUserWorkItem(_ => a()),
                (d, a) => new Timer(_ => a(), null, (long)d, Timeout.Infinite),
                b => src,
                x => { x.SecureRects = (int[])Rects.Clone(); x.SecureCount = 2; },
                () => 0.8, _ => { });
            var main = Environment.CurrentManagedThreadId;
            var asked = 0.0;
            engine.Submit(new ManagedViewRequests.Once(j => { reply = j; replyThread = Environment.CurrentManagedThreadId; done.Set(); }), asked, () => 2f, false, SceneGraphCapture.SceneWithNames);
            while (!done.IsSet) { engine.Pump(); Thread.Sleep(1); }
            Assert.That(done.Wait(5000), Is.True);
            Assert.That(replyThread, Is.Not.EqualTo(main), "the JSON is written and given off the calling thread");
            var expected = ManagedViewTreeJson.Write(OldPathTree(1500), Rects, 2, 2f);
            Assert.That(reply, Is.EqualTo(expected));
        }

        sealed class PrebuiltSource : IManagedViewSource
        {
            public PrebuiltSource(ManagedViewSnapshot s) { Snapshot = s; }
            public ManagedViewSnapshot Snapshot { get; }
            public bool Step(Func<bool> sliceExpired) => true;
            public void Abandon() { }
        }

        [Test]
        public void ARequestMadeWhileACaptureRunsJoinsItAndBothGetTheSameReply()
        {
            var rig = new Rig { Nodes = 2 };
            var a = rig.Ask();
            rig.Engine.Pump();
            var b = rig.Ask();
            Assert.That(rig.Engine.IsBusy, Is.True);
            for (var i = 0; i < 6; i++) rig.Engine.Pump();
            rig.RunWorker();
            Assert.That(a.replies.Count, Is.EqualTo(1));
            Assert.That(b.replies, Is.EqualTo(a.replies));
            Assert.That(rig.Stats.Count, Is.EqualTo(1));
            Assert.That(rig.Stats[0].Requests, Is.EqualTo(2));
            Assert.That(rig.Timers.Count, Is.EqualTo(1), "one job, one timer");
        }

        [Test]
        public void ARequestAfterTheCaptureSettledStartsANewOne()
        {
            var rig = new Rig { Nodes = 1 };
            rig.Ask();
            for (var i = 0; i < 4; i++) rig.Engine.Pump();
            rig.RunWorker();
            var second = rig.Ask();
            Assert.That(rig.Engine.IsBusy, Is.True);
            for (var i = 0; i < 4; i++) rig.Engine.Pump();
            rig.RunWorker();
            Assert.That(second.replies.Count, Is.EqualTo(1));
            Assert.That(rig.Stats.Count, Is.EqualTo(2));
        }

        [Test]
        public void TheDeadlineTimerAnswersNullAndALaterWorkerResultIsIgnored()
        {
            var rig = new Rig { Nodes = 3 };
            var (_, replies) = rig.Ask();
            Assert.That(rig.Timers[0].delay, Is.EqualTo(ManagedViewRequests.ReplyDeadlineMs).Within(1));
            for (var i = 0; i < 5; i++) rig.Engine.Pump(); // the worker is queued but has not run
            rig.Timers[0].action();
            Assert.That(replies, Is.EqualTo(new string[] { null }));
            rig.RunWorker();
            Assert.That(replies.Count, Is.EqualTo(1), "a late result is never sent");
            Assert.That(rig.Stats.Count, Is.EqualTo(1));
            Assert.That(rig.Stats[0].Outcome, Is.EqualTo("deadline"));
        }

        [Test]
        public void AStalledMainThreadStillSettlesThroughTheTimer()
        {
            var rig = new Rig { Nodes = 3 };
            var (_, replies) = rig.Ask();
            rig.Timers[0].action(); // never pumped: the loop is paused or blocked
            Assert.That(replies, Is.EqualTo(new string[] { null }));
            rig.Engine.Pump();
            Assert.That(rig.Source.Abandoned, Is.True, "the walk's hooks are released when the loop runs again");
            Assert.That(rig.Source.Steps, Is.EqualTo(0));
        }

        [Test]
        public void ARequestThatWaitedTooLongForTheMainThreadIsAnsweredNullWithoutAWalk()
        {
            var rig = new Rig();
            var (_, replies) = rig.Ask(rig.Now - ManagedViewRequests.MaxQueueDelayMs - 5);
            Assert.That(replies, Is.EqualTo(new string[] { null }));
            Assert.That(rig.Source, Is.Null);
            Assert.That(rig.Stats[0].Outcome, Is.EqualTo("stale"));
        }

        [Test]
        public void AnExceptionInTheWalkSettlesNull()
        {
            var rig = new Rig();
            var (_, replies) = rig.Ask();
            rig.Source.Throw = new InvalidOperationException("destroyed");
            rig.Engine.Pump();
            Assert.That(replies, Is.EqualTo(new string[] { null }));
            Assert.That(rig.Source.Abandoned, Is.True);
            Assert.That(rig.Stats[0].Outcome, Does.StartWith("error"));
            Assert.That(rig.Engine.IsBusy, Is.False);
        }

        [Test]
        public void AnExceptionOnTheWorkerSettlesNullAndNeverHangs()
        {
            var rig = new Rig { Nodes = 1 };
            var (_, replies) = rig.Ask();
            rig.Source.Snap.SecureRects = null;
            for (var i = 0; i < 3; i++) rig.Engine.Pump();
            // The snapshot is corrupted after the hand-off: a throwing write must not escape the worker.
            rig.Source.Snap.SecureCount = 1;
            rig.Source.Snap.SecureRects = new int[1];
            rig.Source.Snap.PixelsPerNativeUnit = 1f;
            rig.RunWorker();
            Assert.That(replies.Count, Is.EqualTo(1));
            Assert.That(rig.Stats.Count, Is.EqualTo(1));
        }

        [Test]
        public void APoolThatRefusesTheWorkSettlesNull()
        {
            var rig = new Rig { Nodes = 1, WorkerThrows = true };
            var (_, replies) = rig.Ask();
            for (var i = 0; i < 4; i++) rig.Engine.Pump();
            Assert.That(replies, Is.EqualTo(new string[] { null }));
        }

        [Test]
        public void AbortAnswersTheRunningCaptureNullAtOnce()
        {
            var rig = new Rig { Nodes = 50, StepClockMs = 1.0 };
            var a = rig.Ask();
            var b = rig.Ask();
            rig.Engine.Pump();
            rig.Engine.Abort();
            Assert.That(a.replies, Is.EqualTo(new string[] { null }));
            Assert.That(b.replies, Is.EqualTo(new string[] { null }));
            Assert.That(rig.Source.Abandoned, Is.True);
            Assert.That(rig.Timers[0].d.Disposed, Is.True);
            rig.Engine.Pump(); // nothing running: harmless
            Assert.That(rig.Stats[0].Outcome, Is.EqualTo("aborted"));
        }

        [Test]
        public void SlowFramesEndTheWalkBeforeTheNextFrameWouldPassTheDeadline()
        {
            // 125 ms frames: the walk cannot take a slice at 250 ms and still leave the worker its time, so the slice before ends it.
            var rig = new Rig { Nodes = 100000, SliceMs = 0.8, StepClockMs = 0.0001 };
            var (_, replies) = rig.Ask();
            var asked = rig.Now;
            double handedAt = -1;
            for (var frame = 0; frame < 10 && rig.Worker.Count == 0; frame++)
            {
                rig.Now += 125;
                rig.Engine.Pump();
                if (rig.Worker.Count > 0) handedAt = rig.Now - asked;
            }

            Assert.That(rig.Worker.Count, Is.EqualTo(1));
            Assert.That(handedAt, Is.LessThanOrEqualTo(ManagedViewRequests.SnapshotDeadlineMs + 5), "handed over at the last frame before the deadline, not a frame after it");
            rig.RunWorker();
            Assert.That(replies[0], Is.Not.Null);
            Assert.That(replies[0].Contains("\"truncated\":true"), Is.True);
            Assert.That(rig.Source.Abandoned, Is.True);
        }

        [Test]
        public void ARequestThatWaitedLongForTheMainThreadStillGetsItsSlices()
        {
            var rig = new Rig { Nodes = 100000, SliceMs = 0.8, StepClockMs = 1.0 };
            rig.Ask();
            rig.Now += 200; // the main thread was stuck in a long frame; the request waited 200 ms
            rig.Engine.Pump();
            Assert.That(rig.Worker, Is.Empty, "one long wait is not a frame time");
            rig.Now += 16;
            rig.Engine.Pump();
            Assert.That(rig.Worker, Is.Empty);
        }

        [Test]
        public void FastFramesKeepSlicingUntilTheDeadlineIsReallyNear()
        {
            var rig = new Rig { Nodes = 100000, SliceMs = 0.0001, StepClockMs = 0.0001 };
            rig.Ask();
            var asked = rig.Now;
            while (rig.Worker.Count == 0 && rig.Now - asked < 400)
            {
                rig.Now += 16;
                rig.Engine.Pump();
            }

            Assert.That(rig.Now - asked, Is.GreaterThan(ManagedViewRequests.SnapshotDeadlineMs - 20));
        }

        [Test]
        public void APauseFinishesTheWalkInOneGoAndTheWorkerAnswersWhilePaused()
        {
            var rig = new Rig { Nodes = 50, StepClockMs = 1.0 };
            var (_, replies) = rig.Ask();
            rig.Engine.Pump(); // one node: the slice is over
            Assert.That(rig.Source.Remaining, Is.GreaterThan(40));
            rig.Engine.Flush();
            Assert.That(rig.Source.Remaining, Is.EqualTo(0), "no frame will come: the rest is read now, not sliced");
            Assert.That(rig.Worker.Count, Is.EqualTo(1));
            Assert.That(replies, Is.Empty);
            rig.RunWorker();
            Assert.That(JsonDocument.Parse(replies[0]).RootElement.GetProperty("subitems").GetArrayLength(), Is.EqualTo(50));
        }

        [Test]
        public void AFlushWithNothingToFlushOrAnExceptionIsHarmless()
        {
            var rig = new Rig { Nodes = 5 };
            Assert.DoesNotThrow(() => rig.Engine.Flush());
            var (_, replies) = rig.Ask();
            rig.Source.Throw = new InvalidOperationException("gone");
            rig.Engine.Flush();
            Assert.That(replies, Is.EqualTo(new string[] { null }));
            rig.Engine.Flush();
            rig.Engine.Pump();
        }

        [Test]
        public void AbortWithNothingRunningDoesNothing()
        {
            var rig = new Rig();
            Assert.DoesNotThrow(() => rig.Engine.Abort());
            Assert.DoesNotThrow(() => rig.Engine.Pump());
        }

        [Test]
        public void ASmallSceneIsAnsweredInsideTheRequestWhenTheCallerMayAndABigOneIsNot()
        {
            var small = new Rig { Nodes = 10 };
            var (_, r1) = small.Ask(small.Now, inline: true);
            Assert.That(r1.Count, Is.EqualTo(1), "answered before the request returned");
            Assert.That(small.Worker, Is.Empty);
            Assert.That(small.Timers, Is.Empty, "no timer: it cannot be late");

            var big = new Rig { Nodes = ManagedViewRequests.InlineMaxNodes + 20, SliceMs = 1e9 };
            var (_, r2) = big.Ask(big.Now, inline: true);
            Assert.That(r2, Is.Empty);
            Assert.That(big.Worker.Count, Is.EqualTo(1), "handed to the worker");
            big.RunWorker();
            Assert.That(r2.Count, Is.EqualTo(1));

            var notAllowed = new Rig { Nodes = 10 };
            var (_, r3) = notAllowed.Ask(notAllowed.Now, inline: false);
            Assert.That(r3, Is.Empty);
        }

        [Test]
        public void ASceneTooBigForTheSliceStaysAsyncAndRunsOutOfNodesNotOfTime()
        {
            var rig = new Rig { Nodes = 500, SliceMs = 0.8 };
            rig.StepClockMs = 0.3;
            var (_, replies) = rig.Ask(rig.Now, inline: true);
            Assert.That(replies, Is.Empty);
            Assert.That(rig.Engine.IsBusy, Is.True);
        }

        [Test]
        public void ADeadlineThatPassesDuringTheWalkEmitsWhatWasGathered()
        {
            // A real budget: its clock is the rig's, and the snapshot deadline passes after a few nodes.
            double now = 1000;
            FakeSource src = null;
            var jobs = new List<Action>();
            ManagedViewBudget captured = null;
            var replies = new List<string>();
            var engine = new ManagedViewCaptureEngine(
                () => now, jobs.Add, (d, a) => new Rig.Disposable(),
                b => { captured = b; return src = new FakeSource(100000) { OnStep = c => { now += 100; if (captured.IsExhausted) src.Remaining = 0; } }; },
                s => { }, () => 1e9, _ => { });
            engine.Submit(new ManagedViewRequests.Once(replies.Add), now, () => 1f);
            engine.Pump();
            Assert.That(jobs.Count, Is.EqualTo(1));
            Assert.That(src.Snap.Count, Is.LessThan(10));
            jobs[0]();
            Assert.That(replies.Count, Is.EqualTo(1));
            Assert.That(replies[0], Is.Not.Null);
        }

        // ---- the node ceiling and the pause ----

        // An engine over a walk that asks the real budget for every node, as the walker does: `MsPerNode` of the clock per node read. With
        // `SceneEvery` above 0 the walk also reads the 3D scene as the walker does, in the same visits: every SceneEvery-th node gets its
        // scene object (under its own id) when it is added, and nowhere else.
        sealed class BudgetRig
        {
            public double Now = 1000;
            public double MsPerNode = 0.01;
            public int SceneNodes = 100000;
            /// <summary>Above 0 (with a level that has the 3D scene): every this many nodes one has a scene object, read in its visit.</summary>
            public int SceneEvery;
            public int SceneObjectsRead;
            public double WalkEndedAt;
            /// <summary>What every read of the clock costs (0: the clock stands still unless a node is read).</summary>
            public double ClockStepMs;
            public ManagedViewBudget Budget;
            public ManagedViewSnapshot Snap;
            public bool TreeCut;
            public readonly List<Action> Worker = new List<Action>();
            public readonly List<ManagedViewCaptureStats> Stats = new List<ManagedViewCaptureStats>();
            public readonly List<string> Replies = new List<string>();
            public readonly ManagedViewCaptureEngine Engine;
            public double SliceMs = 0.8;
            /// <summary>The walk reports its progress (<see cref="IManagedViewProgress"/>) as the walker does, so its slices may get more than the base share.</summary>
            public bool Progress;
            /// <summary>With <see cref="Progress"/>: the walk cannot tell what is left (a root object's size could not be read).</summary>
            public bool SizeUnknown;
            /// <summary>The slice (1: the first) in which the walk is held up for <see cref="HitchMs"/> (a collection, the OS taking the thread).</summary>
            public int HitchSlice = -1;
            public double HitchMs;
            int _slicesSeen;

            sealed class ProgressSource : Source, IManagedViewProgress
            {
                public ProgressSource(BudgetRig rig, ManagedViewBudget budget) : base(rig, budget) { }
                public long UnitsDone => Rig.Snap.Count;
                public long UnitsLeft => Rig.SizeUnknown ? -1 : Left;
            }

            class Source : IManagedViewSource
            {
                readonly BudgetRig _rig;
                readonly bool _scene;
                int _left;
                bool _done;
                protected BudgetRig Rig => _rig;
                protected int Left => _left;
                public Source(BudgetRig rig, ManagedViewBudget budget)
                {
                    _rig = rig;
                    _left = rig.SceneNodes;
                    rig.Snap = new ManagedViewSnapshot(4);
                    _scene = rig.SceneEvery > 0 && SceneGraphCaptureOption.SendsPositions(budget.Level);
                    if (_scene)
                    {
                        rig.Snap.Scene = new ManagedViewSceneSnapshot();
                        // A camera at the origin looking along +Z (Unity's worldToCameraMatrix flips Z) with Matrix4x4.Perspective(60, 1, 0.3, 1000).
                        var view = new float[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, -1, 0, 0, 0, 0, 1 };
                        var t = Math.Tan(60 * Math.PI / 360);
                        var projection = new float[16];
                        projection[0] = (float)(1 / t); projection[5] = (float)(1 / t);
                        projection[10] = (float)(-1000.3 / 999.7); projection[11] = (float)(-2 * 1000 * 0.3 / 999.7); projection[14] = -1;
                        rig.Snap.Scene.AddCamera(1, new float[7] { 0, 0, 0, 0, 0, 0, 1 }, view, projection, 0.3f, 1000f, 0f, new float[] { 0, 0, 1, 1 }, -1, true, false, false);
                    }
                    rig.Snap.Add(ManagedViewSnapshot.NoParent, 0, null, "UnityPlayer", null);
                    rig.Snap.SetBounds(0, 0, 0, 100, 100);
                    rig.Budget.TryTake(1);
                }

                // A 1 m box five metres in front of the camera.
                static float[] Ahead() => new float[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 5, 0, 0, 0, 1 };

                public ManagedViewSnapshot Snapshot => _rig.Snap;

                public bool Step(Func<bool> sliceExpired)
                {
                    if (++_rig._slicesSeen == _rig.HitchSlice) _rig.Now += _rig.HitchMs;
                    while (_left > 0)
                    {
                        if (_rig.Budget.IsExhausted || !_rig.Budget.TryTakeAfterCheck(2))
                        {
                            _rig.Snap.SetTruncated(0);
                            _rig.TreeCut = true;
                            _left = 0;
                            break;
                        }

                        _left--;
                        var node = _rig.Snap.Add(0, 10 + _rig.Snap.Count, null, "Node", null);
                        if (_scene && node % _rig.SceneEvery == 0)
                        {
                            _rig.Snap.AddSceneObject(node, SceneObjectKind.Mesh, 0, 0, Ahead(), 0, 0, 0, 1, 1, 1);
                            _rig.SceneObjectsRead++;
                        }

                        _rig.Now += _rig.MsPerNode;
                        if (sliceExpired()) return false;
                    }

                    if (!_done) { _done = true; _rig.WalkEndedAt = _rig.Now; }
                    if (!_rig.TreeCut) _rig.Snap.TreeComplete = true;
                    return true;
                }

                public void Abandon() { }
            }

            public BudgetRig()
            {
                Engine = new ManagedViewCaptureEngine(
                    () => { var now = Now; Now += ClockStepMs; return now; }, Worker.Add, (d, a) => new Rig.Disposable(), b => { Budget = b; return Progress ? new ProgressSource(this, b) : new Source(this, b); }, s => { }, () => SliceMs, Stats.Add);
            }

            public void Ask(SceneGraphCapture level = SceneGraphCapture.Structure) =>
                Engine.Submit(new ManagedViewRequests.Once(Replies.Add), Now, () => 1f, false, level);

            public void RunWorker() { var w = Worker.ToArray(); Worker.Clear(); foreach (var a in w) a(); }
        }

        // Every id in the scene block of a reply is the id of a node of its tree (specs: sdk/viewtree-scene, rule 10).
        static void AssertEverySceneObjectHasANode(string json)
        {
            using (var doc = System.Text.Json.JsonDocument.Parse(json))
            {
                var ids = new HashSet<string>();
                var stack = new Stack<System.Text.Json.JsonElement>();
                stack.Push(doc.RootElement);
                while (stack.Count > 0)
                {
                    var n = stack.Pop();
                    ids.Add(n.GetProperty("id").GetString());
                    if (n.TryGetProperty("subitems", out var kids)) foreach (var k in kids.EnumerateArray()) stack.Push(k);
                }

                if (!doc.RootElement.TryGetProperty("scene", out var scene)) return;
                foreach (var o in scene.GetProperty("objects").EnumerateArray())
                    Assert.That(ids.Contains(o.GetProperty("id").GetString()), Is.True, "scene object " + o.GetProperty("id").GetString() + " has a node");
            }
        }

        [Test]
        public void TheEngineStartsAWalkWithTheCeilingAndAMeasurementCanSetAnother()
        {
            var rig = new BudgetRig();
            rig.Ask();
            Assert.That(rig.Budget.MaxNodes, Is.EqualTo(ManagedViewBudget.DefaultMaxNodes));
            rig.Engine.Abort();
            rig.Engine.MaxNodes = 1500;
            rig.Ask();
            Assert.That(rig.Budget.MaxNodes, Is.EqualTo(1500));
            rig.Engine.Abort();
            rig.Engine.MaxNodes = 0; // what the diagnostics override holds when no measurement runs
            rig.Ask();
            Assert.That(rig.Budget.MaxNodes, Is.EqualTo(ManagedViewBudget.DefaultMaxNodes));
        }

        [Test]
        public void SlicedFramesReadPastThePreviousCapUntilTimeOrTheCeilingStopsThem()
        {
            // 4 us a node, 0.8 ms a frame: 200 nodes a frame. In 250 ms (15 frames of 16.7 ms) that is about 3000 nodes: time stops the tree.
            var slow = new BudgetRig { MsPerNode = 0.004 };
            slow.Ask();
            for (var f = 0; f < 40 && slow.Worker.Count == 0; f++) { slow.Engine.Pump(); slow.Now += 16.7 - slow.SliceMs; }
            Assert.That(slow.Snap.AnyTruncated, Is.True);
            Assert.That(slow.Snap.Count, Is.GreaterThan(1500 + 2).And.LessThan(ManagedViewBudget.DefaultMaxNodes));
            Assert.That(slow.Now - 1000, Is.GreaterThan(ManagedViewRequests.SnapshotDeadlineMs - 20).And.LessThan(ManagedViewRequests.SnapshotDeadlineMs + 20), "the tree used its window");

            // 0.5 us a node: 1600 nodes a frame. The ceiling stops the tree after a few frames, long before its window ends.
            var fast = new BudgetRig { MsPerNode = 0.0005 };
            fast.Ask();
            for (var f = 0; f < 40 && fast.Worker.Count == 0; f++) { fast.Engine.Pump(); fast.Now += 16.7 - fast.SliceMs; }
            Assert.That(fast.TreeCut, Is.True);
            Assert.That(fast.Snap.Count, Is.EqualTo(ManagedViewBudget.DefaultMaxNodes), "the root is one of the ceiling's nodes");
            Assert.That(fast.Now - 1000, Is.LessThan(ManagedViewRequests.SnapshotDeadlineMs / 2.0));
            fast.RunWorker();
            Assert.That(fast.Stats[0].Truncated, Is.True);
            Assert.That(fast.Stats[0].Nodes, Is.EqualTo(ManagedViewBudget.DefaultMaxNodes));
            Assert.That(fast.Replies[0], Does.Contain("\"truncated\":true"));
        }

        [Test]
        public void APauseReadsTheTreeForItsShareOfTheMainThreadAndNoLonger()
        {
            // A slow phone: 15 us a node. Before the ceiling was raised the pause read 1500 nodes (about 22 ms); without a limit of its own it
            // would now read until the tree's deadline (about 16000 nodes' worth of time, or the ceiling: 120 ms of a frozen main thread).
            var rig = new BudgetRig { MsPerNode = 0.015 };
            rig.Ask();
            rig.Engine.Pump();
            var before = rig.Now;
            var readBefore = rig.Snap.Count;
            rig.Engine.Flush();
            var held = rig.Now - before;
            Assert.That(held, Is.GreaterThanOrEqualTo(ManagedViewRequests.FlushTreeMs).And.LessThan(ManagedViewRequests.FlushTreeMs + 1));
            Assert.That(rig.TreeCut, Is.True, "the tree says it was cut");
            Assert.That(rig.Snap.Count - readBefore, Is.GreaterThan(1500), "no fewer nodes than the pause read under the old cap");
            Assert.That(rig.Worker.Count, Is.EqualTo(1), "the worker answers while the player is paused");
            rig.RunWorker();
            Assert.That(rig.Replies[0], Does.Contain("\"truncated\":true"));
            Assert.That(rig.Stats[0].Truncated, Is.True);
            Assert.That(rig.Stats[0].FlushMs, Is.EqualTo(held).Within(1e-9), "the pause's read is reported apart");
            Assert.That(rig.Stats[0].MainMs, Is.GreaterThan(rig.Stats[0].FlushMs), "and is part of the walk's main-thread time");
        }

        [Test]
        public void APauseStillReadsAnOrdinaryTreeWhole()
        {
            var rig = new BudgetRig { MsPerNode = 0.015, SceneNodes = 1000 };
            rig.Ask();
            rig.Engine.Flush();
            Assert.That(rig.TreeCut, Is.False);
            Assert.That(rig.Snap.Count, Is.EqualTo(1001));
            rig.RunWorker();
            Assert.That(rig.Stats[0].Truncated, Is.False);
        }

        [Test]
        public void AMeasurementCanGiveAPauseAnotherShare()
        {
            var rig = new BudgetRig { MsPerNode = 0.015 };
            rig.Engine.FlushTreeMs = 60;
            rig.Ask();
            rig.Engine.Pump();
            var before = rig.Now;
            rig.Engine.Flush();
            Assert.That(rig.Now - before, Is.GreaterThanOrEqualTo(60).And.LessThan(61));
            rig.Engine.FlushTreeMs = 0; // not above 0: the pause's own share
            rig.RunWorker();
            rig.Ask();
            rig.Engine.Pump();
            before = rig.Now;
            rig.Engine.Flush();
            Assert.That(rig.Now - before, Is.GreaterThanOrEqualTo(ManagedViewRequests.FlushTreeMs).And.LessThan(ManagedViewRequests.FlushTreeMs + 1));
        }

        [Test]
        public void APauseAtASceneLevelLimitsTheWholeWalk_AndTheSceneIsCutWhereTheTreeIs()
        {
            // The tree and the 3D scene are one walk: the pause's 25 ms are all the main thread gives, and what the walk did not reach is
            // missing from both (before, the tree was cut at 25 ms and a second read of the scene went on to 290 ms from the request).
            var big = new BudgetRig { MsPerNode = 0.015, SceneEvery = 3 };
            big.Ask(SceneGraphCapture.Scene);
            big.Engine.Pump();
            var before = big.Now;
            big.Engine.Flush();
            Assert.That(big.TreeCut, Is.True);
            Assert.That(big.Now - before, Is.GreaterThanOrEqualTo(ManagedViewRequests.FlushTreeMs).And.LessThan(ManagedViewRequests.FlushTreeMs + 1));
            Assert.That(big.WalkEndedAt - before, Is.LessThan(ManagedViewRequests.FlushTreeMs + 1));
            Assert.That(big.SceneObjectsRead, Is.EqualTo((big.Snap.Count - 1) / 3), "a scene object for every third node read, and none beyond");
            Assert.That(big.Worker.Count, Is.EqualTo(1));
            big.RunWorker();
            Assert.That(big.Snap.Scene.Incomplete, Is.True, "the worker marks the scene cut where the tree is");
            var reply = big.Replies[0];
            Assert.That(reply, Does.Contain("\"truncated\":true"));
            using (var doc = System.Text.Json.JsonDocument.Parse(reply))
            {
                var scene = doc.RootElement.GetProperty("scene");
                Assert.That(scene.GetProperty("truncated").GetBoolean(), Is.True, "the scene says it is cut, as the tree does");
                Assert.That(scene.TryGetProperty("objects_qualified", out _), Is.False, "how many qualified is not known");
            }

            AssertEverySceneObjectHasANode(reply);

            // A scene read whole inside the pause's share: nothing is cut, in the tree or in the scene.
            var small = new BudgetRig { MsPerNode = 0.015, SceneEvery = 2, SceneNodes = 200 };
            small.Ask(SceneGraphCapture.Scene);
            small.Engine.Pump();
            before = small.Now;
            small.Engine.Flush();
            Assert.That(small.TreeCut, Is.False);
            Assert.That(small.SceneObjectsRead, Is.EqualTo(100));
            Assert.That(small.Now - before, Is.LessThan(ManagedViewRequests.FlushTreeMs));
            small.RunWorker();
            Assert.That(small.Replies[0], Does.Not.Contain("\"truncated\":true"));
            AssertEverySceneObjectHasANode(small.Replies[0]);
        }

        [Test]
        public void WithTheSceneTheOneWalkReadsPastTheOldSplitToItsDeadline()
        {
            // The tree used to stop at 150 ms so that a separate scene read had until 290 ms. Now the walk has the whole window for both.
            var sliced = new BudgetRig { MsPerNode = 0.05, SceneEvery = 4 };
            sliced.Ask(SceneGraphCapture.Scene);
            while (sliced.Now - 1000 < 180) { sliced.Engine.Pump(); sliced.Now += 16.7 - sliced.SliceMs; }
            Assert.That(sliced.TreeCut, Is.False, "the walk is still reading after the 150 ms the split cut the tree at");
            Assert.That(sliced.SceneObjectsRead, Is.GreaterThan(0), "and it has been reading the scene all along");

            var rig = new BudgetRig { MsPerNode = 0.015, SceneEvery = 4 };
            rig.Ask(SceneGraphCapture.Scene);
            rig.Engine.Pump();
            var before = rig.Now;
            rig.Engine.Flush();
            Assert.That(rig.TreeCut, Is.True);
            Assert.That(rig.Now - before, Is.GreaterThanOrEqualTo(ManagedViewRequests.FlushTreeMs).And.LessThan(ManagedViewRequests.FlushTreeMs + 1));
        }

        [Test]
        public void APauseNearTheWalksDeadlineStopsTheWalkAtTheDeadline()
        {
            // Some 280 ms into a capture with the scene the walk has less than 25 ms left of its 290: the pause does not extend it.
            var rig = new BudgetRig { MsPerNode = 0.05, SceneEvery = 5 };
            rig.Ask(SceneGraphCapture.Scene);
            while (rig.Now - 1000 < 270) { rig.Engine.Pump(); rig.Now += 16.7 - rig.SliceMs; }
            Assert.That(rig.Now - 1000, Is.GreaterThan(ManagedViewRequests.SnapshotWithSceneDeadlineMs - ManagedViewRequests.FlushTreeMs).And.LessThan(ManagedViewRequests.SnapshotWithSceneDeadlineMs));
            Assert.That(rig.TreeCut, Is.False);
            rig.Engine.Flush();
            Assert.That(rig.TreeCut, Is.True);
            Assert.That(rig.WalkEndedAt - 1000, Is.GreaterThan(ManagedViewRequests.SnapshotWithSceneDeadlineMs).And.LessThan(ManagedViewRequests.SnapshotWithSceneDeadlineMs + 0.2));
        }

        [Test]
        public void APauseAfterTheWalkIsDoneChangesNothing()
        {
            var rig = new BudgetRig { MsPerNode = 0.01, SceneNodes = 30, SceneEvery = 2 };
            rig.Ask(SceneGraphCapture.Scene);
            rig.Engine.Pump(); // the whole walk (30 nodes, 15 scene objects), handed to the worker
            Assert.That(rig.Worker.Count, Is.EqualTo(1));
            var before = rig.Now;
            rig.Engine.Flush();
            Assert.That(rig.Now, Is.EqualTo(before), "nothing is read at the pause");
            Assert.That(rig.TreeCut, Is.False, "a walk already read is not marked cut by a pause");
            Assert.That(rig.Snap.AnyTruncated, Is.False);
            Assert.That(rig.SceneObjectsRead, Is.EqualTo(15));
            rig.RunWorker();
            Assert.That(rig.Stats[0].FlushMs, Is.EqualTo(0));
            Assert.That(rig.Replies[0], Does.Not.Contain("\"truncated\":true"));
        }

        [Test]
        public void AWalkThatFramesSliceStopsAtItsDeadlineNotAtThePauseLimit()
        {
            // Frames go on for longer than the pause's share: the walk is stopped by its own deadline, 290 ms with the scene and 250 without (by
            // the budget, or by the engine one frame before it when the next frame would come after it: either way the tree says it is cut).
            foreach (var level in new[] { SceneGraphCapture.Scene, SceneGraphCapture.Structure })
            {
                var rig = new BudgetRig { MsPerNode = 0.05, SceneEvery = 3 };
                rig.Ask(level);
                var endedAt = 0.0;
                for (var frame = 0; frame < 100 && rig.Worker.Count == 0; frame++)
                {
                    rig.Engine.Pump();
                    endedAt = rig.Now - 1000;
                    rig.Now += 16.7 - rig.SliceMs;
                }

                var deadline = ManagedViewRequests.SnapshotDeadline(level);
                Assert.That(rig.Worker.Count, Is.EqualTo(1));
                Assert.That(rig.Snap.AnyTruncated, Is.True);
                Assert.That(endedAt, Is.GreaterThan(deadline - 17).And.LessThan(deadline + 20), level + " stops at its deadline");
                Assert.That(endedAt, Is.GreaterThan(200), level + ": not at the pause's 25 ms, nor at the old split's 150");
                rig.RunWorker();
                AssertEverySceneObjectHasANode(rig.Replies[0]);
            }

            Assert.That(ManagedViewRequests.SnapshotDeadline(SceneGraphCapture.Scene), Is.EqualTo(ManagedViewRequests.SnapshotWithSceneDeadlineMs));
            Assert.That(ManagedViewRequests.SnapshotDeadline(SceneGraphCapture.SceneWithNames), Is.EqualTo(ManagedViewRequests.SnapshotWithSceneDeadlineMs));
            Assert.That(ManagedViewRequests.SnapshotDeadline(SceneGraphCapture.Structure), Is.EqualTo(ManagedViewRequests.SnapshotDeadlineMs));
            Assert.That(ManagedViewRequests.SnapshotDeadline(SceneGraphCapture.StructureWithNames), Is.EqualTo(ManagedViewRequests.SnapshotDeadlineMs));
            Assert.That(ManagedViewRequests.FlushTreeMs, Is.LessThan(ManagedViewRequests.SnapshotDeadlineMs));
        }

        // ---- the share of the frame a slice takes (ManagedViewSliceShare) ----

        // Frames of `frameMs` with the base slice 5% of them; the slice ends where the walk's clock is (the clock only moves with the
        // nodes read), and the next frame starts `frameMs` after the last one, or when the slice ended if it ran over. Returns the longest
        // slice as a share of its frame.
        static double RunFrames(BudgetRig rig, double frameMs, int maxFrames = 100)
        {
            rig.SliceMs = frameMs * ManagedViewSliceShare.Base;
            var frameStart = rig.Now;
            var longest = 0.0;
            for (var f = 0; f < maxFrames && rig.Worker.Count == 0; f++)
            {
                var started = rig.Now;
                rig.Engine.Pump();
                longest = Math.Max(longest, (rig.Now - started) / frameMs);
                frameStart += frameMs;
                if (rig.Now < frameStart) rig.Now = frameStart;
            }

            return longest;
        }

        [Test]
        public void AWalkThatNeedsMoreThanFivePercentGetsWhatItNeeds_AndEndsWhole()
        {
            // 10 us a node, 1700 nodes: 17 ms of walk in 250 ms of 60 Hz frames, about 7% of each frame. At 5% the walk is cut.
            var fixedShare = new BudgetRig { MsPerNode = 0.010, SceneNodes = 1700 };
            fixedShare.Ask();
            RunFrames(fixedShare, 1000.0 / 60);
            Assert.That(fixedShare.TreeCut || fixedShare.Snap.AnyTruncated, Is.True, "a walk that does not report its progress is sliced at 5%, as before: it does not fit");
            fixedShare.RunWorker();
            Assert.That(fixedShare.Stats[0].MaxShare, Is.EqualTo(ManagedViewSliceShare.Base));
            Assert.That(fixedShare.Stats[0].RaisedSlices, Is.EqualTo(0));

            var rig = new BudgetRig { MsPerNode = 0.010, SceneNodes = 1700, Progress = true };
            rig.Ask();
            var longest = RunFrames(rig, 1000.0 / 60);
            Assert.That(rig.Worker.Count, Is.EqualTo(1));
            Assert.That(rig.TreeCut, Is.False, "read whole");
            Assert.That(rig.Snap.AnyTruncated, Is.False);
            rig.RunWorker();
            var st = rig.Stats[0];
            Assert.That(st.HandOffMs, Is.LessThanOrEqualTo(ManagedViewRequests.SnapshotDeadlineMs), "inside the walk's window");
            TestContext.WriteLine("handed off at " + st.HandOffMs + " ms, max share " + st.MaxShare + ", raised " + st.RaisedSlices + " of " + st.Slices);
            Assert.That(st.Nodes, Is.EqualTo(1701));
            Assert.That(st.MaxShare, Is.GreaterThan(ManagedViewSliceShare.Base).And.LessThan(0.09), "more than 5%, and only as much as it needed");
            Assert.That(st.RaisedSlices, Is.GreaterThan(0));
            Assert.That(longest, Is.LessThanOrEqualTo(st.MaxShare + 0.001), "no slice took more than it was given (one node over)");
            Assert.That(st.EstimatedUnits, Is.EqualTo(1701));
            Assert.That(st.MsPerUnit, Is.EqualTo(0.010).Within(0.002));
        }

        [Test]
        public void AWalkThatFitsAtFivePercentIsNeverGivenMore()
        {
            var rig = new BudgetRig { MsPerNode = 0.010, SceneNodes = 900, Progress = true };
            rig.Ask();
            var longest = RunFrames(rig, 1000.0 / 60);
            Assert.That(rig.TreeCut, Is.False);
            rig.RunWorker();
            Assert.That(rig.Stats[0].MaxShare, Is.EqualTo(ManagedViewSliceShare.Base));
            Assert.That(rig.Stats[0].RaisedSlices, Is.EqualTo(0));
            Assert.That(longest, Is.LessThanOrEqualTo(ManagedViewSliceShare.Base + 0.001));
        }

        [Test]
        public void AWalkTooBigForTenPercentIsReadAtTenPercentAndCutByItsDeadline()
        {
            foreach (var frameMs in new[] { 1000.0 / 60, 1000.0 / 30 })
            {
                var rig = new BudgetRig { MsPerNode = 0.010, SceneNodes = 50000, Progress = true };
                rig.Ask();
                var longest = RunFrames(rig, frameMs);
                Assert.That(rig.Worker.Count, Is.EqualTo(1));
                Assert.That(rig.Snap.AnyTruncated, Is.True, "cut, as before");
                rig.RunWorker();
                var st = rig.Stats[0];
                Assert.That(st.MaxShare, Is.EqualTo(ManagedViewSliceShare.Cap));
                Assert.That(longest, Is.LessThanOrEqualTo(ManagedViewSliceShare.Cap + 0.001), "never more than 10% of the frame, at " + frameMs.ToString("F1") + " ms frames");
                Assert.That(st.MaxSliceMs, Is.LessThanOrEqualTo(frameMs * ManagedViewSliceShare.Cap + 0.011), "a 30 fps game's slice is 10% of its own frame");
                Assert.That(st.TotalMs, Is.LessThan(ManagedViewRequests.ReplyDeadlineMs));
                Assert.That(st.Slices - st.RaisedSlices, Is.EqualTo(1 + ManagedViewSliceShare.MinSamples), "the first slice and the measured ones before the share may rise are at 5%");
            }
        }

        [Test]
        public void ThirtyFpsGetsTheSameShareOfItsFrameAsSixty()
        {
            // The same walk (7% of the frame at 60 fps): at 30 fps the frames are twice as long and half as many, so the share is about the
            // same and the slice in ms twice as long, a share of the frame the game has.
            var at60 = new BudgetRig { MsPerNode = 0.010, SceneNodes = 1700, Progress = true };
            at60.Ask();
            RunFrames(at60, 1000.0 / 60);
            at60.RunWorker();
            var at30 = new BudgetRig { MsPerNode = 0.010, SceneNodes = 1700, Progress = true };
            at30.Ask();
            RunFrames(at30, 1000.0 / 30);
            at30.RunWorker();
            Assert.That(at60.TreeCut, Is.False);
            Assert.That(at30.TreeCut, Is.False);
            Assert.That(at30.Stats[0].MaxShare, Is.GreaterThan(ManagedViewSliceShare.Base).And.LessThanOrEqualTo(ManagedViewSliceShare.Cap));
            Assert.That(at30.Stats[0].MaxShare, Is.EqualTo(at60.Stats[0].MaxShare).Within(0.02));
        }

        [Test]
        public void OneHitchInAMeasuredSliceDoesNotSendTheWalkToTheCap()
        {
            // The walk fits at 5% (900 nodes, 9 ms of walk); the second slice, the first one measured, is held up for 10 ms. Counted in full
            // it would make a node cost about 0.1 ms and ask for the cap for the rest of the walk.
            var rig = new BudgetRig { MsPerNode = 0.010, SceneNodes = 900, Progress = true, HitchSlice = 2, HitchMs = 10 };
            rig.Ask();
            RunFrames(rig, 1000.0 / 60);
            rig.RunWorker();
            var st = rig.Stats[0];
            Assert.That(st.MaxShare, Is.LessThan(ManagedViewSliceShare.Cap), "the hitch is counted only up to half a slice past the limit");
            Assert.That(rig.TreeCut, Is.False);
            Assert.That(st.MsPerUnit, Is.LessThan(0.025));
        }

        [Test]
        public void AWalkThatCannotTellWhatIsLeftIsSlicedAtFivePercent()
        {
            // Transform.hierarchyCount threw for a root object: the walk reports no size, and its slices are what they always were.
            var rig = new BudgetRig { MsPerNode = 0.010, SceneNodes = 50000, Progress = true, SizeUnknown = true };
            rig.Ask();
            var longest = RunFrames(rig, 1000.0 / 60);
            rig.RunWorker();
            Assert.That(rig.Stats[0].MaxShare, Is.EqualTo(ManagedViewSliceShare.Base));
            Assert.That(rig.Stats[0].EstimatedUnits, Is.EqualTo(-1));
            Assert.That(longest, Is.LessThanOrEqualTo(ManagedViewSliceShare.Base + 0.001));
        }

        [Test]
        public void APauseIsNotSlicedAndKeepsItsOwnShare()
        {
            // A walk that had its share raised: the pause still reads for FlushTreeMs and no longer.
            var rig = new BudgetRig { MsPerNode = 0.015, Progress = true };
            rig.Ask();
            for (var f = 0; f < 6; f++) { rig.Engine.Pump(); rig.Now += 16.7; }
            var before = rig.Now;
            rig.Engine.Flush();
            Assert.That(rig.Now - before, Is.GreaterThanOrEqualTo(ManagedViewRequests.FlushTreeMs).And.LessThan(ManagedViewRequests.FlushTreeMs + 1));
            rig.RunWorker();
            Assert.That(rig.Stats[0].MaxShare, Is.EqualTo(ManagedViewSliceShare.Cap), "the frames before the pause were raised");
        }

        [Test]
        public void TheTreesJsonIsTimedBeforeTheSceneIsBuiltAndWritten()
        {
            // The time that decides whether a scene block is written (the tree's JSON must be done before the scene-build deadline) is taken
            // when the tree is written, not when the whole reply is.
            var rig = new BudgetRig { SceneNodes = 40, SceneEvery = 8 };
            rig.Ask(SceneGraphCapture.Scene);
            rig.Engine.Pump();
            Assert.That(rig.Worker.Count, Is.EqualTo(1));
            rig.ClockStepMs = 1; // on the worker every look at the clock is a millisecond later
            rig.RunWorker();
            var st = rig.Stats[0];
            Assert.That(st.Outcome, Is.EqualTo("reply"));
            Assert.That(st.TreeWrittenMs, Is.GreaterThan(st.WorkerStartMs));
            Assert.That(st.TreeWrittenMs, Is.LessThan(st.WorkerStartMs + st.WorkerMs), "the scene's build and write come after it");
            Assert.That(st.TreeWrittenMs, Is.LessThan(st.TotalMs));
        }

        [Test]
        public void TheWorkersTimelineIsReported()
        {
            var rig = new BudgetRig { SceneNodes = 40 };
            rig.Ask();
            rig.Engine.Pump();
            rig.Now += 30; // the worker thread starts a little later
            rig.RunWorker();
            Assert.That(rig.Stats[0].TreeWrittenMs, Is.EqualTo(rig.Stats[0].WorkerStartMs), "without a scene the tree is the whole write (the rig's clock stands still on the worker)");
            var st = rig.Stats[0];
            Assert.That(st.Outcome, Is.EqualTo("reply"));
            Assert.That(st.WorkerStartMs, Is.EqualTo(30 + 40 * rig.MsPerNode).Within(0.001));
            Assert.That(st.TreeWrittenMs, Is.GreaterThanOrEqualTo(st.WorkerStartMs));
            Assert.That(st.TotalMs, Is.GreaterThanOrEqualTo(st.TreeWrittenMs));
            Assert.That(st.SnapshotCapacity, Is.EqualTo(64), "4 slots doubled until 41 nodes fit");
            Assert.That(st.SnapshotBytes, Is.EqualTo(64L * ManagedViewSnapshot.BytesPerSlot + 256 * 8));
        }
    }
}
