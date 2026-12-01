using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Bugsee.WrapperPolicy
{
    /// <summary>What the managed view walk needs to know about a component type: its name and what the walk does with such a component.</summary>
    public sealed class ManagedViewTypeInfo
    {
        public readonly string Name;
        /// <summary>The caller's classification (the walk: a transform, a canvas renderer, a canvas, a renderer, a bare MonoBehaviour, anything else).</summary>
        public readonly int Kind;

        public ManagedViewTypeInfo(string name, int kind)
        {
            Name = name;
            Kind = kind;
        }
    }

    /// <summary>
    /// The name and kind of each component type the walk meets, looked up once per component. <c>Type.Name</c> allocates a string per read
    /// and the kind is a chain of type tests, so both are kept per type. The lookup goes through a small direct-mapped table compared by
    /// reference (a <see cref="Type"/> object is unique per type), which answers without the virtual <c>GetHashCode</c>/<c>Equals</c> calls
    /// a <c>Dictionary&lt;Type, ...&gt;</c> with the default comparer makes; the dictionary behind it is only read on a miss.
    /// Bounded: at <see cref="MaxTypes"/> types the cache starts over (a game has a few hundred component types; the bound is for one that
    /// generates them), and <see cref="Clear"/> drops everything (the walk calls it on <c>Application.lowMemory</c>). Main thread only.
    /// </summary>
    public sealed class ManagedViewTypeCache
    {
        public const int MaxTypes = 512;
        const int SlotBits = 6;
        const int Slots = 1 << SlotBits;

        sealed class ReferenceComparer : IEqualityComparer<Type>
        {
            public bool Equals(Type a, Type b) => ReferenceEquals(a, b);
            public int GetHashCode(Type type) => RuntimeHelpers.GetHashCode(type);
        }

        readonly Func<Type, int> _kindOf;
        readonly Type[] _slotTypes = new Type[Slots];
        readonly ManagedViewTypeInfo[] _slotInfos = new ManagedViewTypeInfo[Slots];
        readonly Dictionary<Type, ManagedViewTypeInfo> _all = new Dictionary<Type, ManagedViewTypeInfo>(new ReferenceComparer());

        /// <param name="kindOf">Classifies a type the first time it is met (null: every kind is 0).</param>
        public ManagedViewTypeCache(Func<Type, int> kindOf = null)
        {
            _kindOf = kindOf;
        }

        /// <summary>Types held.</summary>
        public int Count => _all.Count;

        public ManagedViewTypeInfo Of(Type type)
        {
            // The identity hash follows the object's address in some runtimes (its low bits are then the allocator's alignment): the upper
            // bits of a multiplicative hash use the whole table whatever the hash looks like.
            var slot = (int)(((uint)RuntimeHelpers.GetHashCode(type) * 2654435761u) >> (32 - SlotBits));
            if (ReferenceEquals(_slotTypes[slot], type)) return _slotInfos[slot];
            return Miss(type, slot);
        }

        ManagedViewTypeInfo Miss(Type type, int slot)
        {
            if (!_all.TryGetValue(type, out var info))
            {
                if (_all.Count >= MaxTypes) Clear();
                info = new ManagedViewTypeInfo(type.Name, _kindOf != null ? _kindOf(type) : 0);
                _all[type] = info;
            }

            _slotTypes[slot] = type;
            _slotInfos[slot] = info;
            return info;
        }

        public void Clear()
        {
            _all.Clear();
            Array.Clear(_slotTypes, 0, Slots);
            Array.Clear(_slotInfos, 0, Slots);
        }
    }
}
