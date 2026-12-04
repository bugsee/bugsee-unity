using System;

namespace Bugsee.WrapperPolicy
{
    /// <summary>
    /// The order the managed view walk goes down into the root objects' subtrees: the smallest first (by the number of transforms in the
    /// root object's hierarchy, <c>Transform.hierarchyCount</c> in Unity), the order they were added in among equals. The walk lists every
    /// root object of every scene first (each gets its node), then descends: root objects have priority over what is below them, and
    /// smaller subtrees over bigger ones. So a walk that its time or its node ceiling cuts normally holds the small subtrees whole and loses
    /// the end of the biggest, instead of the first subtrees whole and nothing of the later ones (nothing is guaranteed to fit: a budget spent
    /// while the roots are listed leaves later roots out, one spent early in the descent cuts the subtree being read) (the sample's 1274-node <c>FieldWorld</c> used to take a slow phone's whole window and leave out the player, the hills and the
    /// pickups listed after it). Only the order between root objects changes: the children of every node are still visited in hierarchy
    /// order, so a tree read whole is the same tree.
    ///
    /// Pure, and allocation-free once its array has the room: one <c>long</c> per root object (the size in the high half, the index in the
    /// low half), sorted in place. The caller keeps its own list of what each index stands for.
    /// </summary>
    public sealed class ManagedViewRootOrder
    {
        long[] _keys;
        int _count;
        bool _sorted;

        /// <param name="capacity">Root objects to make room for before the array grows (it doubles).</param>
        public ManagedViewRootOrder(int capacity = 16)
        {
            _keys = new long[capacity < 1 ? 1 : capacity];
        }

        /// <summary>Subtrees added since the last <see cref="Clear"/>.</summary>
        public int Count => _count;

        /// <summary>Subtrees it has room for before its array grows.</summary>
        public int Capacity => _keys.Length;

        /// <summary>
        /// Adds a subtree of <paramref name="size"/> transforms and returns its index (0, 1, 2, ... in the order of the calls), the position
        /// the caller keeps it at. A size below 1 counts as 1 (a root object is one transform at least); an unknown size is passed as
        /// <see cref="int.MaxValue"/> and goes after every known one.
        /// </summary>
        public int Add(int size)
        {
            if (_sorted) throw new InvalidOperationException("sorted: clear it before adding again");
            if (_count == _keys.Length) Array.Resize(ref _keys, _keys.Length * 2);
            if (size < 1) size = 1;
            var index = _count++;
            _keys[index] = ((long)size << 32) | (uint)index;
            return index;
        }

        /// <summary>Puts the subtrees in the order they are to be read: smallest first, then by index.</summary>
        public void Sort()
        {
            // (the index in the low half makes every key distinct, so an unstable sort gives the one order)
            Array.Sort(_keys, 0, _count);
            _sorted = true;
        }

        /// <summary>After <see cref="Sort"/>: the index (as <see cref="Add"/> returned it) of the subtree read <paramref name="position"/>-th.</summary>
        public int At(int position)
        {
            if (!_sorted) throw new InvalidOperationException("not sorted");
            if ((uint)position >= (uint)_count) throw new ArgumentOutOfRangeException(nameof(position));
            return (int)(uint)_keys[position];
        }

        /// <summary>Empties it for the next listing; the array is kept.</summary>
        public void Clear()
        {
            _count = 0;
            _sorted = false;
        }
    }
}
