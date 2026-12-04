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
