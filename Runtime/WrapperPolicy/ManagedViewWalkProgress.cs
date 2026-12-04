using System;

namespace Bugsee.WrapperPolicy
{
    /// <summary>
    /// The managed view walk's progress in units, for the share of the frame its slices get (<see cref="IManagedViewProgress"/>,
    /// <see cref="ManagedViewSliceShare"/>). A unit is a transform of a root object's subtree (<c>Transform.hierarchyCount</c> less the
    /// root object, read once per root object for the walk's order). A transform is done when the walk read it as a node, or passed over
    /// it: an inactive object or one below the depth limit is credited with its whole hierarchy where the walk skips it (it costs the
    /// walk next to nothing, and counting it as work still to do would ask for a bigger share than the walk needs: an object pool of
    /// thousands of inactive objects), and whatever else a subtree did not give as nodes (read already, destroyed, a read that threw) is
    /// credited when the subtree ends. An inactive object met twice (a sibling inserted ahead of it between slices) is credited twice, which
    /// can only make the walk look further along and lower the share, never raise it. Pure, main thread, nothing allocated; the walker calls it per root object and per skipped object.
    /// </summary>
    public sealed class ManagedViewWalkProgress
    {
        long _waiting;       // units of the subtrees that wait for their turn
        long _passed;        // units of finished subtrees that gave no node
        int _subtreeUnits;   // the subtree being read: its units, the node count when it started, and what was passed over in it
        int _subtreeStart;
        long _subtreePassed;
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
        /// The walk skipped an object of the subtree being read and everything below it (inactive, below the depth limit):
        /// <paramref name="hierarchyCount"/> transforms are done. Not for a root object (its subtree was never counted).
        /// </summary>
        public void PassedOver(int hierarchyCount)
        {
            if (hierarchyCount > 0) _subtreePassed += hierarchyCount;
        }

        /// <summary>
        /// The walk is over. Read to its end (<paramref name="readToEnd"/>), what the subtree being read did not give is credited as at the end
        /// of any subtree; cut (time, the node ceiling, a pause), only what was passed over is: the rest was not gone through, and counting it
        /// as done would make the last slice's cost per unit look near zero.
        /// </summary>
        public void Finish(int nodeCount, bool readToEnd)
        {
            if (readToEnd) SettleSubtree(nodeCount);
            else
            {
                _passed += _subtreePassed;
                _subtreePassed = 0;
            }

            _subtreeUnits = 0;
            _subtreeStart = nodeCount;
        }

        void SettleSubtree(int nodeCount)
        {
            var nodes = nodeCount - _subtreeStart;
            _passed += _subtreePassed + Math.Max(0, _subtreeUnits - nodes - _subtreePassed);
            _subtreePassed = 0;
        }

        /// <summary>Units done: the nodes read (<paramref name="nodeCount"/>) and the transforms passed over. Only grows while the node count does.</summary>
        public long Done(int nodeCount) => nodeCount + _passed + _subtreePassed;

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
            var rest = subtreeOver ? 0 : Math.Max(0, _subtreeUnits - (nodeCount - _subtreeStart) - _subtreePassed);
            var left = _waiting + rest + Math.Max(0, rootsNotListed);
            return Math.Min(left, Math.Max(0, maxNodes - nodeCount));
        }
    }
}
