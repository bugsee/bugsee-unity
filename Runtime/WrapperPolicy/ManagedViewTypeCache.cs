using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Bugsee.WrapperPolicy
{
    /// <summary>What the managed view walk needs to know about a component type: its name, what the walk does with such a component and how well it labels a node.</summary>
    public sealed class ManagedViewTypeInfo
    {
        public readonly string Name;
        /// <summary>The caller's classification (the walk: a transform, a canvas renderer, a canvas, a renderer, a bare MonoBehaviour, anything else).</summary>
        public readonly int Kind;
        /// <summary>How well the type says what its object is (<see cref="ManagedViewLabel.RankOf"/>): the node's <c>class_name</c> is its component of the highest rank.</summary>
        public readonly int Rank;

        public ManagedViewTypeInfo(string name, int kind, int rank = ManagedViewLabel.Component)
        {
            Name = name;
            Kind = kind;
            Rank = rank;
        }
    }

    /// <summary>
    /// Which component names a node (its <c>class_name</c>, the label the viewer shows): the one whose type has the highest rank, the first
    /// of them in component order when several share it. The rank is a property of the type, worked out once per type (it is kept in
    /// <see cref="ManagedViewTypeCache"/>), so choosing costs the walk one integer comparison per component and nothing else: no extra
    /// engine call, no allocation, no <c>GetType</c>. The types are recognised by name, so this needs no reference to the engine or to uGUI.
    /// </summary>
    public static class ManagedViewLabel
    {
        /// <summary>
        /// Says how the object is built rather than what it is: a <c>MeshFilter</c> (the mesh data beside the renderer). A type that is
        /// exactly <c>MonoBehaviour</c> (a missing script) has this rank too, as a defence: the walk leaves a missing script out before
        /// it could be ranked.
        /// </summary>
        public const int Plumbing = 1;
        /// <summary>
        /// Any other component: the engine's own (<c>MeshRenderer</c>, <c>Camera</c>, <c>Light</c>, <c>Canvas</c>) and the scripts of Unity's
        /// packages, recognised by their namespace (<c>UnityEngine</c>, <c>Unity</c>, <c>TMPro</c>, <c>Cinemachine</c>, and what is nested in
        /// them): <c>Image</c>, a render pipeline's camera data, a <c>CinemachineBrain</c>.
        /// </summary>
        public const int Component = 2;
        /// <summary>A uGUI control (a type derived from <c>UnityEngine.UI.Selectable</c>): a <c>Button</c> names its object better than the <c>Image</c> beside it.</summary>
        public const int Control = 3;
        /// <summary>
        /// A script from outside those namespaces: the app's own, or a third-party asset's. Usually what the developer calls the object in
        /// code. A project that puts its own code under <c>Unity.</c> (some of Unity's templates do) has it ranked as <see cref="Component"/>.
        /// </summary>
        public const int Script = 4;

        /// <summary>The rank of a component type; see the constants.</summary>
        public static int RankOf(Type type)
        {
            if (type == null) return Plumbing;
            var script = false;
            var control = false;
            for (var t = type; t != null; t = t.BaseType)
            {
                var full = t.FullName;
                if (full == "UnityEngine.UI.Selectable") control = true;
                else if (full == "UnityEngine.MonoBehaviour")
                {
                    script = !ReferenceEquals(t, type); // exactly MonoBehaviour is a missing script
                    break;
                }
            }

            if (script && !IsEngineNamespace(type.Namespace)) return Script;
            if (control) return Control;
            if (script) return Component;
            var name = type.FullName;
            return name == "UnityEngine.MeshFilter" || name == "UnityEngine.MonoBehaviour" ? Plumbing : Component;
        }

        static bool IsEngineNamespace(string ns) =>
            ns != null && (ns == "UnityEngine" || ns.StartsWith("UnityEngine.", StringComparison.Ordinal)
                || ns == "Unity" || ns.StartsWith("Unity.", StringComparison.Ordinal)
                || ns == "TMPro" || ns.StartsWith("TMPro.", StringComparison.Ordinal)
                // Cinemachine 2 (the version for the oldest editor this package supports) is not under Unity.*; version 3 is.
                || ns == "Cinemachine" || ns.StartsWith("Cinemachine.", StringComparison.Ordinal));
    }

    /// <summary>
    /// The name, kind and label rank of each component type the walk meets, looked up once per component. <c>Type.Name</c> allocates a string per read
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
                info = new ManagedViewTypeInfo(type.Name, _kindOf != null ? _kindOf(type) : 0, ManagedViewLabel.RankOf(type));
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
