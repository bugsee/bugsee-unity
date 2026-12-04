using System;

namespace Bugsee.WrapperPolicy
{
    /// <summary>
    /// The managed view walk's progress in units, for the share of the frame its slices get (<see cref="IManagedViewProgress"/>,
    /// <see cref="ManagedViewSliceShare"/>). A unit is a transform of a root object's subtree (<c>Transform.hierarchyCount</c> of the root
    /// object less the root object itself, read once per root object for the walk's order). A unit is done when the walk read it as a node,
    /// or, for what a subtree did not give as nodes (inactive objects and their children, objects below the depth limit, read already,
    /// destroyed, a read that threw), when the walk leaves the subtree.
    ///
    /// Skipped objects are not credited where they are skipped: <c>Transform.hierarchyCount</c> of a transform that is not a root is the
    /// count of its whole root hierarchy, not of its own subtree (checked in Unity 2021.3.45f1: every transform of a 106-transform hierarchy
    /// answers 106), and nothing cheaper gives the size of a subtree. So inactive transforms count as work still to do until their root
    /// subtree is left: a root object holding a pool of thousands of inactive objects makes the walk look bigger than it is and can raise
    /// the share up to the cap while that root waits or is read, never above it. Pure, main thread, nothing allocated; the walker calls it
    /// once per root object.
    /// </summary>
    public sealed class ManagedViewWalkProgress
    {
        long _waiting;       // units of the subtrees that wait for their turn
        long _passed;        // units of finished subtrees that gave no node
        int _subtreeUnits;   // the subtree being read: its units, and the node count when it started
        int _subtreeStart;
        bool _unknown;

        /// <summary>A root object's size could not be read: what is left cannot be told (<see cref="Left"/> is negative).</summary>
        public bool Unknown => _unknown;

        /// <summary>
        /// A root object's subtree waits for its turn. <paramref name="hierarchyCount"/> is its <c>Transform.hierarchyCount</c> (the root
        /// object included), <see cref="int.MaxValue"/> when it could not be read. Returns the units of the subtree (the count less the
        /// root object, whose node is read already; 0 when unknown), which the caller passes to <see cref="SubtreeStarted"/>.
        /// </summary>
        public int RootDeferred(int hierarchyCount)
        {
            if (hierarchyCount == int.MaxValue) { _unknown = true; return 0; }
            var units = hierarchyCount > 1 ? hierarchyCount - 1 : 0;
            _waiting += units;
            return units;
        }

        /// <summary>
        /// The walk goes down into a waiting subtree of <paramref name="units"/> (from <see cref="RootDeferred"/>) with
        /// <paramref name="nodeCount"/> nodes read so far. The subtree read until now is over: what of it gave no node is credited.
        /// </summary>
        public void SubtreeStarted(int units, int nodeCount)
        {
            SettleSubtree(nodeCount);
            _subtreeUnits = units;
            _subtreeStart = nodeCount;
            _waiting -= units;
        }

        /// <summary>
        /// The walk is over. Read to its end (<paramref name="readToEnd"/>), what the subtree being read did not give is credited as at the end
        /// of any subtree; cut (time, the node ceiling, a pause), nothing is: the rest was not gone through, and counting it as done would make
        /// the last slice's cost per unit look near zero.
        /// </summary>
        public void Finish(int nodeCount, bool readToEnd)
        {
            if (readToEnd) SettleSubtree(nodeCount);
            _subtreeUnits = 0;
            _subtreeStart = nodeCount;
        }

        void SettleSubtree(int nodeCount)
        {
            var nodes = nodeCount - _subtreeStart;
            _passed += Math.Max(0, _subtreeUnits - nodes);
        }

        /// <summary>Units done: the nodes read (<paramref name="nodeCount"/>) and what the subtrees left so far did not give. Only grows while the node count does.</summary>
        public long Done(int nodeCount) => nodeCount + _passed;

        /// <summary>
        /// Units still to go: the waiting subtrees, the rest of the one being read, and <paramref name="rootsNotListed"/> (the root objects
        /// of the scene being listed that the walk has not reached: one unit each, a lower bound until they are listed), but no more nodes
        /// than <paramref name="maxNodes"/> allows. 0 once the walk is over or cut; negative when a size could not be read.
        /// <paramref name="subtreeOver"/>: the subtree being read has been left (the walk's stack is empty, the next one not started yet), so
        /// what it did not give is not work still to do (it is credited when the next one starts).
        /// </summary>
        public long Left(int nodeCount, int rootsNotListed, int maxNodes, bool over, bool subtreeOver = false)
        {
            if (over) return 0;
            if (_unknown) return -1;
            var rest = subtreeOver ? 0 : Math.Max(0, _subtreeUnits - (nodeCount - _subtreeStart));
            var left = _waiting + rest + Math.Max(0, rootsNotListed);
            return Math.Min(left, Math.Max(0, maxNodes - nodeCount));
        }
    }
}
