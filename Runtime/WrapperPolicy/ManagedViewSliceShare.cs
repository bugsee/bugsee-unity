using System;

namespace Bugsee.WrapperPolicy
{
    /// <summary>
    /// What a sliced walk reports of its progress, so the engine can give a slice the share of the frame the rest of the walk needs
    /// (<see cref="ManagedViewSliceShare"/>). Main thread, read once before and once after each slice. A source that does not implement
    /// it is sliced at <see cref="ManagedViewSliceShare.Base"/>, as every walk was before.
    /// </summary>
    public interface IManagedViewProgress
    {
        /// <summary>
        /// Units of the walk done so far: nodes read, plus transforms that gave no node: an inactive or too deep object's whole hierarchy where
        /// the walk skips it, and what a root subtree did not give otherwise (read already, destroyed, a read that threw) when it ends. Only ever grows.
        /// </summary>
        long UnitsDone { get; }

        /// <summary>
        /// Units the walk still has to go through, from what it knows (in Unity the transforms of the root subtrees, from
        /// <c>Transform.hierarchyCount</c>); 0 when it is over, negative when it cannot tell (a size it could not read).
        /// </summary>
        long UnitsLeft { get; }
    }

    /// <summary>
    /// The share of a frame one slice of the managed view walk may take: <see cref="Base"/> (5%) unless the rest of the walk needs more to
    /// finish before the walk's deadline, and never more than <see cref="Cap"/> (10%). Each frame the need is worked out again from the
    /// units left (<see cref="IManagedViewProgress.UnitsLeft"/>), the cost of a unit measured so far and the frames left: a scene that fits
    /// at 5% stays at 5%, one that needs 7% gets 7%, one that does not fit at 10% is read at 10% and cut by the deadline as before.
    ///
    /// The cost of a unit is the main-thread time of the walk's slices divided by the units they did, over every slice but the first (the
    /// first carries the start of the walk: the cameras, the scene list, cold caches); no share above the base is given before
    /// <see cref="MinSamples"/> slices were measured, so one noisy slice never raises it. The time of a slice includes what every slice does
    /// once (the secure rectangles, the cameras' matrices), so with short slices the cost of a unit is a little high and the share leans
    /// up, within the cap. One cost covers two kinds of unit: a node read and a transform the walk passed over with an inactive (or too deep)
    /// object, which costs next to nothing; a slice that skipped a big pool makes the units after it look cheaper than they are, and the
    /// root objects' listing, read first, makes them look dearer. Neither can take a slice past the cap; the first can leave a walk at a
    /// share that cuts it. The engine counts a slice's time only up to half a slice past its limit (a hitch is not the walk's cost).
    /// Pure: one per capture, nothing allocated per slice.
    /// </summary>
    public sealed class ManagedViewSliceShare
    {
        /// <summary>The share a slice gets when nothing more is needed, and what every slice got before (<see cref="ManagedViewRequests.FrameShare"/>).</summary>
        public const double Base = ManagedViewRequests.FrameShare;

        /// <summary>The most a slice may take, whatever the walk needs. A constant, not an option.</summary>
        public const double Cap = 0.10;

        /// <summary>
        /// The shortest base slice the Unity side gives (frames under 2 ms are treated as 2 ms long). At this floor the real frame is not
        /// known, so the engine does not raise the share: 10% of a 2 ms frame could be 20% of a 1 ms one.
        /// </summary>
        public const double MinBaseSliceMs = 0.1;

        /// <summary>Measured slices (not counting the first) needed before the share may rise above <see cref="Base"/>.</summary>
        public const int MinSamples = 2;

        double _ms;
        long _units;
        int _samples;
        bool _sawFirst;

        /// <summary>Slices counted in the estimate (the first slice and slices that did no unit are not).</summary>
        public int Samples => _samples;

        /// <summary>The measured main-thread cost of one unit in ms; NaN before any slice counted.</summary>
        public double MsPerUnit => _units > 0 ? _ms / _units : double.NaN;

        /// <summary>
        /// Notes one slice: <paramref name="ms"/> of main thread for <paramref name="units"/> units. The first slice of a walk is left out.
        /// A slice that did no unit adds its time (it was spent) but does not count as a sample.
        /// </summary>
        public void Note(double ms, long units)
        {
            if (!_sawFirst)
            {
                _sawFirst = true;
                return;
            }

            if (!(ms >= 0) || double.IsInfinity(ms) || units < 0) return;
            _ms += ms;
            _units += units;
            if (units > 0) _samples++;
        }

        /// <summary>
        /// The share of the frame the next slice may take, in [<see cref="Base"/>, <see cref="Cap"/>]: the time the rest of the walk is
        /// estimated to need (<paramref name="unitsLeft"/> times the measured cost of a unit), spread over the whole frames left before the
        /// walk's deadline (<paramref name="msLeft"/> over <paramref name="frameMs"/>, rounded down and at least one). The engine
        /// asks before the slice of this frame runs and lets a slice run on the frame that reaches the deadline, so about two of the slices
        /// still to come are not counted: a margin against slow frames and a cost that grows, which gives a walk just above the base a
        /// little more than it strictly needs (never more than the cap). <see cref="Base"/> while too few slices were measured, when the units left are
        /// unknown (negative) or none, or the frame time is unknown.
        /// </summary>
        public double Share(long unitsLeft, double msLeft, double frameMs)
        {
            if (_samples < MinSamples || _units <= 0 || unitsLeft <= 0) return Base;
            if (!(frameMs > 0) || double.IsInfinity(frameMs) || double.IsNaN(msLeft)) return Base;
            var frames = Math.Floor(msLeft / frameMs);
            if (!(frames >= 1)) frames = 1;
            var share = unitsLeft * (_ms / _units) / (frames * frameMs);
            if (!(share > Base)) return Base; // (NaN too)
            return share < Cap ? share : Cap;
        }

        /// <summary>The slice in ms for <paramref name="share"/>, given the slice the base share gives (<paramref name="baseSliceMs"/>, 5% of the frame).</summary>
        public static double SliceMs(double baseSliceMs, double share) => share == Base ? baseSliceMs : baseSliceMs * (share / Base);
    }
}
