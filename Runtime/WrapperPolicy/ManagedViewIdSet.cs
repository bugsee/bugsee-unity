using System;

namespace Bugsee.WrapperPolicy
{
    /// <summary>
    /// The set of object ids the managed view walk has read (an object that moves between two slices is not read twice). The walk adds one id
    /// per node and never removes or enumerates, so this is an open-addressing table of ints with linear probing: one array, no comparer, no
    /// per-entry slot. It replaces a <c>HashSet&lt;int&gt;</c>, which costs about twice as much per add on the IL2CPP players measured (the
    /// <c>seen.*</c> rows the sample's <c>vhscale</c> scenario logs) and more memory (about 27 KB against 16 KB for a full tree).
    /// </summary>
    public sealed class ManagedViewIdSet
    {
        /// <summary>The table never starts below this many slots (1 KB).</summary>
        public const int MinSlots = 256;
        const int MaxSlots = 1 << 30;

        int[] _slots; // 0 = empty; the id 0 is kept in _hasZero
        int _mask;
        int _shift;   // 32 - log2(slots): the hash is the upper bits of the product
        int _count;   // ids in _slots (0 not counted)
        bool _hasZero;

        /// <param name="expected">How many ids the walk is expected to add; the table starts at twice that (a power of two), so it does not grow when the guess holds.</param>
        public ManagedViewIdSet(int expected = 0)
        {
            var slots = MinSlots;
            while (slots < expected * 2L && slots < MaxSlots) slots <<= 1;
            _slots = new int[slots];
            _mask = slots - 1;
            _shift = ShiftFor(slots);
        }

        public int Count => _count + (_hasZero ? 1 : 0);

        /// <summary>Slots allocated (four bytes each).</summary>
        public int Capacity => _slots.Length;

        /// <summary>True when <paramref name="id"/> was not in the set (it is now).</summary>
        public bool Add(int id)
        {
            if (id == 0)
            {
                if (_hasZero) return false;
                _hasZero = true;
                return true;
            }

            var slots = _slots;
            var mask = _mask;
            var i = Slot(id, _shift);
            while (true)
            {
                var have = slots[i];
                if (have == id) return false;
                if (have == 0) break;
                i = (i + 1) & mask;
            }

            slots[i] = id;
            if (++_count * 2L > slots.Length) Grow();
            return true;
        }

        public bool Contains(int id)
        {
            if (id == 0) return _hasZero;
            var i = Slot(id, _shift);
            while (true)
            {
                var have = _slots[i];
                if (have == id) return true;
                if (have == 0) return false;
                i = (i + 1) & _mask;
            }
        }

        // Knuth's multiplicative hash: instance ids are close together, the upper bits of the product spread them.
        static int Slot(int id, int shift) => (int)(((uint)id * 2654435761u) >> shift);

        static int ShiftFor(int slots)
        {
            var bits = 0;
            while ((1 << bits) < slots) bits++;
            return 32 - bits;
        }

        // The table is at most half full, so a probe ends within a few slots.
        void Grow()
        {
            var old = _slots;
            if (old.Length >= MaxSlots) throw new InvalidOperationException("the id set is full");
            var slots = new int[old.Length * 2];
            var mask = slots.Length - 1;
            var shift = ShiftFor(slots.Length);
            for (var k = 0; k < old.Length; k++)
            {
                var id = old[k];
                if (id == 0) continue;
                var i = Slot(id, shift);
                while (slots[i] != 0) i = (i + 1) & mask;
                slots[i] = id;
            }

            _slots = slots;
            _mask = mask;
            _shift = shift;
        }
    }
}
