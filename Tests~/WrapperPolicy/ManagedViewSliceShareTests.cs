using System;
using NUnit.Framework;

namespace Bugsee.WrapperPolicy.Tests
{
    /// <summary>
    /// The share of a frame a slice of the managed view walk takes (<see cref="ManagedViewSliceShare"/>): 5% unless the rest of the walk
    /// needs more to end by its deadline, 10% at most, from a cost per unit measured over the walk's slices (not the first).
    /// </summary>
    public class ManagedViewSliceShareTests
    {
        const double Frame60 = 1000.0 / 60;
        const double Frame30 = 1000.0 / 30;

        // An estimator that measured `slices` slices (after a first one, which is not counted) of `msPerUnit` each.
        static ManagedViewSliceShare Measured(double msPerUnit, int slices = 3, long unitsPerSlice = 100)
        {
            var s = new ManagedViewSliceShare();
            s.Note(50, 1); // the first slice: the start of the walk and a cold cache, left out
            for (var i = 0; i < slices; i++) s.Note(msPerUnit * unitsPerSlice, unitsPerSlice);
            return s;
        }

        [Test]
        public void TheBaseIsFivePercentAndTheCapIsTen_AndTheCapIsAConstant()
        {
            Assert.That(ManagedViewSliceShare.Base, Is.EqualTo(0.05));
            Assert.That(ManagedViewSliceShare.Base, Is.EqualTo(ManagedViewRequests.FrameShare));
            Assert.That(ManagedViewSliceShare.Cap, Is.EqualTo(0.10));
            var cap = typeof(ManagedViewSliceShare).GetField(nameof(ManagedViewSliceShare.Cap));
            Assert.That(cap.IsLiteral, Is.True, "a constant, not a launch option or a setting");
        }

        [Test]
        public void AWalkThatFitsAtFivePercentStaysAtFivePercent()
        {
            // 10 us a unit, 1000 units left: 10 ms of walk in 250 ms of 60 Hz frames (14 or 15 whole frames): 4.0-4.3%, under the base.
            var s = Measured(0.010);
            Assert.That(s.Share(1000, 250, Frame60), Is.EqualTo(ManagedViewSliceShare.Base));
            Assert.That(s.Share(1, 250, Frame60), Is.EqualTo(ManagedViewSliceShare.Base));
        }

        [Test]
        public void AWalkThatNeedsSevenPercentGetsSevenPercent()
        {
            // 20 us a unit, 800 units left, 245 ms left: 16 ms over 14 whole frames of 16.67 ms (233 ms): 6.86%.
            var s = Measured(0.020);
            var share = s.Share(800, 245, Frame60);
            Assert.That(share, Is.EqualTo(800 * 0.020 / (14 * Frame60)).Within(1e-12));
            Assert.That(share, Is.GreaterThan(0.065).And.LessThan(0.07));
            // and 8-9% when it needs that
            Assert.That(s.Share(1000, 245, Frame60), Is.EqualTo(1000 * 0.020 / (14 * Frame60)).Within(1e-12).And.InRange(0.08, 0.09));
        }

        [Test]
        public void NeverMoreThanTenPercent_WhateverTheWalkNeeds()
        {
            var s = Measured(0.020);
            Assert.That(s.Share(100000, 250, Frame60), Is.EqualTo(ManagedViewSliceShare.Cap));
            Assert.That(s.Share(long.MaxValue, 250, Frame60), Is.EqualTo(ManagedViewSliceShare.Cap));
            Assert.That(Measured(1e6).Share(10, 250, Frame60), Is.EqualTo(ManagedViewSliceShare.Cap));
        }

        [Test]
        public void TheFirstSliceIsNotCounted_AndOneMeasuredSliceDoesNotRaiseTheShare()
        {
            var s = new ManagedViewSliceShare();
            s.Note(40, 10); // the first slice: 4 ms a unit (cold start, waiting for the main thread), would ask for the cap
            Assert.That(s.Samples, Is.EqualTo(0));
            Assert.That(double.IsNaN(s.MsPerUnit), Is.True);
            Assert.That(s.Share(5000, 250, Frame60), Is.EqualTo(ManagedViewSliceShare.Base), "nothing measured yet");
            s.Note(2, 100); // one measured slice: 20 us a unit
            Assert.That(s.Samples, Is.EqualTo(1));
            Assert.That(s.Share(5000, 250, Frame60), Is.EqualTo(ManagedViewSliceShare.Base), "one slice is not enough to raise the share");
            s.Note(2, 100);
            Assert.That(s.Samples, Is.EqualTo(ManagedViewSliceShare.MinSamples));
            Assert.That(s.MsPerUnit, Is.EqualTo(0.020).Within(1e-12), "the first slice's 4 ms a unit is not in the estimate");
            Assert.That(s.Share(5000, 250, Frame60), Is.EqualTo(ManagedViewSliceShare.Cap));
        }

        [Test]
        public void TheCostIsSmoothedOverTheSlices_OneSlowSliceMovesItOnlyByItsShareOfTheUnits()
        {
            var s = Measured(0.010, slices: 9); // 900 units in 9 ms
            s.Note(10, 100);                     // one slice ten times slower (a GC, a hitch): 100 units in 10 ms
            Assert.That(s.MsPerUnit, Is.EqualTo(19.0 / 1000).Within(1e-12), "the time over the units, not the last slice's 100 us");
            // the share follows the smoothed cost: 1000 units left x 19 us = 19 ms over 233 ms = 8.1%, not the cap a single slice would ask for
            Assert.That(s.Share(1000, 245, Frame60), Is.EqualTo(19.0 / (14 * Frame60)).Within(1e-12));
            Assert.That(s.Share(1000, 245, Frame60), Is.LessThan(ManagedViewSliceShare.Cap));
        }

        [Test]
        public void ASliceThatDidNoUnitAddsItsTimeButIsNotASample()
        {
            var s = Measured(0.010, slices: 2);
            s.Note(1, 0); // a slice that only looked at the cameras
            Assert.That(s.Samples, Is.EqualTo(2));
            Assert.That(s.MsPerUnit, Is.EqualTo(3.0 / 200).Within(1e-12));
            s.Note(double.NaN, 5);
            s.Note(-1, 5);
            s.Note(double.PositiveInfinity, 5);
            s.Note(1, -5);
            Assert.That(s.MsPerUnit, Is.EqualTo(3.0 / 200).Within(1e-12), "nonsense is ignored");
            Assert.That(s.Samples, Is.EqualTo(2));
        }

        [Test]
        public void ThirtyAndSixtyFps_TheSameShareOfTheFrame_SoTheSliceIsAShareOfTheFrameTheGameHas()
        {
            // The same walk and the same time left: the share is about the same at 30 and at 60 fps (the work over the time left, in whole
            // frames), and the slice in ms is that share of the frame each has: no game gets a bigger share of its frame than another.
            var s = Measured(0.020);
            var at60 = s.Share(900, 240, Frame60);  // 14 frames: 18 ms over 233 ms
            var at30 = s.Share(900, 240, Frame30);  // 7 frames: 18 ms over 233 ms
            Assert.That(at60, Is.EqualTo(at30).Within(1e-12));
            Assert.That(at60, Is.GreaterThan(ManagedViewSliceShare.Base).And.LessThan(ManagedViewSliceShare.Cap));
            var base60 = Frame60 * ManagedViewSliceShare.Base;
            var base30 = Frame30 * ManagedViewSliceShare.Base;
            Assert.That(ManagedViewSliceShare.SliceMs(base60, at60) / Frame60, Is.EqualTo(at60).Within(1e-12));
            Assert.That(ManagedViewSliceShare.SliceMs(base30, at30) / Frame30, Is.EqualTo(at30).Within(1e-12));
            // At the cap a 30 fps game gets 10% of its 33 ms frame, a 60 fps one 10% of its 16.7 ms frame.
            Assert.That(ManagedViewSliceShare.SliceMs(base30, ManagedViewSliceShare.Cap), Is.EqualTo(Frame30 * 0.10).Within(1e-9));
            Assert.That(ManagedViewSliceShare.SliceMs(base60, ManagedViewSliceShare.Cap), Is.EqualTo(Frame60 * 0.10).Within(1e-9));
            // Only whole frames count: 245 ms is 7 frames at 30 fps (the eighth would end past the deadline) but 14 at 60.
            Assert.That(s.Share(900, 245, Frame30), Is.EqualTo(18 / (7 * Frame30)).Within(1e-12));
        }

        [Test]
        public void WithTimeNearlyOverTheLastFrameGetsWhatTheRestNeeds_UpToTheCap()
        {
            var s = Measured(0.010);
            Assert.That(s.Share(50, 10, Frame60), Is.EqualTo(ManagedViewSliceShare.Base), "0.5 ms of work fits in one frame's 5%");
            Assert.That(s.Share(120, 10, Frame60), Is.EqualTo(1.2 / Frame60).Within(1e-12), "less than a frame left counts as one frame");
            Assert.That(s.Share(1000, 0.1, Frame60), Is.EqualTo(ManagedViewSliceShare.Cap));
            Assert.That(s.Share(1000, 0, Frame60), Is.EqualTo(ManagedViewSliceShare.Cap));
            Assert.That(s.Share(1000, -30, Frame60), Is.EqualTo(ManagedViewSliceShare.Cap), "past the deadline (the budget ends the walk anyway)");
        }

        [Test]
        public void NothingLeft_OrUnknown_OrNoFrameTime_IsTheBase()
        {
            var s = Measured(0.050);
            Assert.That(s.Share(0, 250, Frame60), Is.EqualTo(ManagedViewSliceShare.Base), "nothing left");
            Assert.That(s.Share(-1, 250, Frame60), Is.EqualTo(ManagedViewSliceShare.Base), "the walk cannot tell (a root object's hierarchyCount could not be read)");
            Assert.That(s.Share(5000, 250, 0), Is.EqualTo(ManagedViewSliceShare.Base));
            Assert.That(s.Share(5000, 250, double.NaN), Is.EqualTo(ManagedViewSliceShare.Base));
            Assert.That(s.Share(5000, 250, double.PositiveInfinity), Is.EqualTo(ManagedViewSliceShare.Base));
            Assert.That(s.Share(5000, double.NaN, Frame60), Is.EqualTo(ManagedViewSliceShare.Base));
            // a walk that measured slices that read nothing has no cost per unit
            var empty = new ManagedViewSliceShare();
            empty.Note(1, 0);
            empty.Note(1, 0);
            empty.Note(1, 0);
            Assert.That(empty.Share(5000, 250, Frame60), Is.EqualTo(ManagedViewSliceShare.Base));
        }

        // ---- the walk's progress (ManagedViewWalkProgress), as the walker feeds it ----

        [Test]
        public void TheUnitsLeftAreTheWaitingSubtreesAndTheRestOfTheOneBeingRead()
        {
            var p = new ManagedViewWalkProgress();
            var nodes = 1;                              // the root node
            nodes += 2;                                 // a scene node and its first root object
            Assert.That(p.Left(nodes, 3, 8000, false), Is.EqualTo(3), "while listing: one unit per root object not listed yet");
            var a = p.RootDeferred(101);                // 100 below the first root object
            nodes += 3;                                 // the other three root objects, one with children
            var b = p.RootDeferred(51);
            Assert.That(a, Is.EqualTo(100));
            Assert.That(b, Is.EqualTo(50));
            Assert.That(p.Left(nodes, 0, 8000, false), Is.EqualTo(150));
            Assert.That(p.Done(nodes), Is.EqualTo(nodes));
            p.SubtreeStarted(b, nodes);                 // the smaller first
            nodes += 20;
            Assert.That(p.Left(nodes, 0, 8000, false), Is.EqualTo(130));
            Assert.That(p.Done(nodes) + p.Left(nodes, 0, 8000, false), Is.EqualTo(6 + 150), "done and left add up to the walk's size");
            nodes += 30;                                // the subtree is read whole
            p.SubtreeStarted(a, nodes);
            Assert.That(p.Left(nodes, 0, 8000, false), Is.EqualTo(100));
            nodes += 100;
            p.Finish(nodes, true);
            Assert.That(p.Left(nodes, 0, 8000, true), Is.EqualTo(0), "over");
            Assert.That(p.Done(nodes), Is.EqualTo(156));
        }

        [Test]
        public void InactiveObjectsAreDoneWhereTheWalkSkipsThem_NotWorkStillToDo()
        {
            // An object pool: a root object with 5000 inactive children and 100 active ones. The walk reads the 100 and skips the pool,
            // one read each: none of the pool is left to do once it is skipped, so the share is not raised for it.
            var p = new ManagedViewWalkProgress();
            var nodes = 3;
            var pool = p.RootDeferred(5101);
            p.SubtreeStarted(pool, nodes);
            for (var i = 0; i < 2500; i++) p.PassedOver(1);
            nodes += 50;
            Assert.That(p.Left(nodes, 0, 8000, false), Is.EqualTo(5100 - 2500 - 50));
            for (var i = 0; i < 2500; i++) p.PassedOver(1);
            Assert.That(p.Left(nodes, 0, 8000, false), Is.EqualTo(50), "only the active objects not read yet");
            var before = p.Done(nodes);
            nodes += 50;
            Assert.That(p.Done(nodes) - before, Is.EqualTo(50));
            p.Finish(nodes, true);
            Assert.That(p.Done(nodes), Is.EqualTo(3 + 5100), "every transform once");
            // An inactive object with children, or a branch below the depth limit, is its whole hierarchy.
            var q = new ManagedViewWalkProgress();
            q.SubtreeStarted(q.RootDeferred(1001), 3);
            q.PassedOver(400);
            Assert.That(q.Left(3, 0, 8000, false), Is.EqualTo(600));
            q.PassedOver(0);
            q.PassedOver(-5);
            Assert.That(q.Left(3, 0, 8000, false), Is.EqualTo(600), "nonsense is ignored");
        }

        [Test]
        public void WhatASubtreeDidNotGiveIsCreditedWhenItEnds()
        {
            // Objects read already (moved between slices), destroyed, or whose read threw: the subtree gave fewer nodes than its units.
            var p = new ManagedViewWalkProgress();
            var a = p.RootDeferred(11);
            var b = p.RootDeferred(21);
            p.SubtreeStarted(a, 5);
            Assert.That(p.Done(11), Is.EqualTo(11), "6 of its 10 units read so far");
            p.SubtreeStarted(b, 11);
            Assert.That(p.Done(11), Is.EqualTo(15), "the 4 it never gave are credited when the next subtree starts");
            Assert.That(p.Left(11, 0, 8000, false), Is.EqualTo(20));
            // A subtree that grew while it waited gives more nodes than it was counted for: nothing goes negative.
            p.Finish(11 + 30, true);
            Assert.That(p.Done(41), Is.EqualTo(45));
            Assert.That(p.Left(41, 0, 8000, true), Is.EqualTo(0));
        }

        [Test]
        public void ASubtreeThatWasLeftIsNotWorkStillToDo()
        {
            // A root subtree ended with children it never gave as nodes (read already, destroyed): until the next one starts, what it did not
            // give is not left to do (a slice ending right there would otherwise work out the next share from too many units).
            var p = new ManagedViewWalkProgress();
            var a = p.RootDeferred(101);
            var b = p.RootDeferred(201);
            p.SubtreeStarted(a, 3);
            Assert.That(p.Left(3 + 90, 0, 8000, false), Is.EqualTo(10 + 200));
            Assert.That(p.Left(3 + 90, 0, 8000, false, subtreeOver: true), Is.EqualTo(200));
            p.SubtreeStarted(b, 93);
            Assert.That(p.Left(93, 0, 8000, false), Is.EqualTo(200));
        }

        [Test]
        public void AWalkThatWasCutIsNotCreditedWithWhatItDidNotRead()
        {
            var p = new ManagedViewWalkProgress();
            p.SubtreeStarted(p.RootDeferred(1001), 3);
            p.PassedOver(100);
            p.Finish(3 + 200, false); // the deadline cut it 200 nodes in
            Assert.That(p.Done(203), Is.EqualTo(203 + 100), "the nodes read and what was passed over; not the 700 it never went through");
            var whole = new ManagedViewWalkProgress();
            whole.SubtreeStarted(whole.RootDeferred(1001), 3);
            whole.Finish(3 + 900, true); // read to its end: 100 it never gave (read already, destroyed) are credited
            Assert.That(whole.Done(903), Is.EqualTo(1003));
        }

        [Test]
        public void NoMoreUnitsLeftThanTheNodeCeilingAllows_AndAnUnknownSizeMakesItUnknown()
        {
            var p = new ManagedViewWalkProgress();
            p.SubtreeStarted(p.RootDeferred(50001), 3);
            Assert.That(p.Left(3, 0, 8000, false), Is.EqualTo(7997), "the walk stops at the ceiling");
            Assert.That(p.Left(8000, 0, 8000, false), Is.EqualTo(0));
            Assert.That(p.Left(9000, 0, 8000, false), Is.EqualTo(0));

            var u = new ManagedViewWalkProgress();
            u.RootDeferred(11);
            Assert.That(u.RootDeferred(int.MaxValue), Is.EqualTo(0), "hierarchyCount could not be read");
            Assert.That(u.Unknown, Is.True);
            Assert.That(u.Left(3, 0, 8000, false), Is.LessThan(0));
            Assert.That(Measured(0.050).Share(u.Left(3, 0, 8000, false), 200, Frame60), Is.EqualTo(ManagedViewSliceShare.Base), "the old fixed 5%");
            Assert.That(u.Left(3, 0, 8000, true), Is.EqualTo(0));
        }

        [Test]
        public void SeveralScenesAndRootObjectsWithoutChildren()
        {
            // Root objects without children are nodes and nothing waits for them; each scene's roots are listed before any subtree is read.
            var p = new ManagedViewWalkProgress();
            var nodes = 1 + 1 + 4;                       // root, scene 1, its 4 root objects (none with children)
            Assert.That(p.Left(nodes, 0, 8000, false), Is.EqualTo(0));
            nodes += 1 + 2;                              // scene 2 and 2 of its 5 root objects
            var big = p.RootDeferred(301);
            Assert.That(p.Left(nodes, 3, 8000, false), Is.EqualTo(303));
            nodes += 3;
            var small = p.RootDeferred(2);
            Assert.That(p.Left(nodes, 0, 8000, false), Is.EqualTo(301));
            p.SubtreeStarted(small, nodes);
            nodes += 1;
            p.SubtreeStarted(big, nodes);
            nodes += 300;
            p.Finish(nodes, true);
            Assert.That(p.Done(nodes), Is.EqualTo(nodes));
        }

        [Test]
        public void AtTheBaseShareTheSliceIsExactlyTheBaseSlice()
        {
            foreach (var baseSlice in new[] { 0.1, 0.8333, 1.6667, 5.0, 1000.0 })
            {
                Assert.That(ManagedViewSliceShare.SliceMs(baseSlice, ManagedViewSliceShare.Base), Is.EqualTo(baseSlice), "bit for bit what a slice was before");
                Assert.That(ManagedViewSliceShare.SliceMs(baseSlice, ManagedViewSliceShare.Cap), Is.EqualTo(baseSlice * 2).Within(1e-12));
            }
        }
    }
}
