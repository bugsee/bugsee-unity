using System;
using System.Collections.Generic;

namespace Bugsee.WrapperPolicy
{
    /// <summary>
    /// What the main thread keeps of the Unity scene for one <c>vh</c> request: parallel arrays of plain values in walk
    /// order (a parent always before its children), with no <see cref="ManagedViewNode"/>, no per-node list and no
    /// concatenated strings. The main thread only appends to it, one node per call; once it is handed to the worker the
    /// main thread never touches it again. The JSON is written from the arrays on the worker (<see cref="ManagedViewSnapshotJson"/>);
    /// when that is done the snapshot may be emptied and filled by the next capture (<see cref="Reset"/>, <see cref="ManagedViewBuffers"/>).
    /// </summary>
    public sealed class ManagedViewSnapshot
    {
        /// <summary>The <see cref="ManagedViewBuffers"/> generation this was taken in (kept only when it comes back in the same one).</summary>
        internal int PoolGeneration;

        public const int NoParent = -1;
        /// <summary>The component list a node writes is cut to this many type names (the node is still named by the best of all its components).</summary>
        public const int MaxShownComponents = 8;

        int _count;
        long[] _id;
        string[] _idText;
        int[] _parent;
        string[] _className;
        string[] _name;
        int[] _componentStart;
        byte[] _componentCount;
        bool[] _hasBounds;
        bool[] _truncated;
        float[] _box; // x, y, width, height per node
        string[] _components; // the shown component names of every node, in node order
        int _componentTotal;

        public ManagedViewSnapshot(int capacity = 512)
        {
            if (capacity < 4) capacity = 4;
            // About two shown names per node: the list starts at what it always did, and at two per node for a snapshot sized for a big scene.
            _components = new string[capacity > ManagedViewSnapshotSizing.MinCapacity ? capacity * 2 : 256];
            _id = new long[capacity];
            _idText = new string[capacity];
            _parent = new int[capacity];
            _className = new string[capacity];
            _name = new string[capacity];
            _componentStart = new int[capacity];
            _componentCount = new byte[capacity];
            _hasBounds = new bool[capacity];
            _truncated = new bool[capacity];
            _box = new float[capacity * 4];
        }

        public int Count => _count;

        // What the writer reads (ManagedViewSnapshotJson): the arrays as they are, valid up to Count (the component names up to the last node's).
        internal long[] Ids => _id;
        internal string[] IdTexts => _idText;
        internal int[] Parents => _parent;
        internal string[] ClassNames => _className;
        internal string[] Names => _name;
        internal int[] ComponentStarts => _componentStart;
        internal byte[] ComponentCounts => _componentCount;
        internal bool[] HasBoundsFlags => _hasBounds;
        internal bool[] TruncatedFlags => _truncated;
        internal float[] Boxes => _box;
        internal string[] ComponentNames => _components;
        internal int ComponentTotal => _componentTotal;

        /// <summary>
        /// Empties the snapshot for another capture and keeps its arrays. Everything a node could have set is cleared for the nodes that
        /// were filled (<see cref="Add"/> relies on a new node's slots holding nothing), and no reference to a string of the old capture
        /// stays behind: an object's name must not outlive the reply it was read for. The 3D scene is detached, not emptied (it has its
        /// own <see cref="ManagedViewSceneSnapshot.Reset"/>).
        /// </summary>
        public void Reset()
        {
            var n = _count;
            Array.Clear(_idText, 0, n);
            Array.Clear(_className, 0, n);
            Array.Clear(_name, 0, n);
            Array.Clear(_componentCount, 0, n);
            Array.Clear(_hasBounds, 0, n);
            Array.Clear(_truncated, 0, n);
            Array.Clear(_box, 0, n * 4); // (the writer keeps the box it resolved for a node without one here)
            Array.Clear(_components, 0, _componentTotal);
            _count = 0;
            _componentTotal = 0;
            SecureCount = 0;
            _renderWidth = _renderHeight = 0;
            PixelsPerNativeUnit = 1f;
            EmitBounds = true;
            EmitNames = true;
            TreeComplete = false;
            Scene = null;
        }

        /// <summary>Node slots allocated (the arrays' length): what the walk's snapshot holds in memory, whatever it filled.</summary>
        public int Capacity => _id.Length;

        /// <summary>
        /// Managed bytes one node slot takes in the arrays on a 64-bit player: the id (8), three string references (id text, class, name: 24),
        /// the parent and the component offset (8), three one-byte flags (3) and the box (16). The shown component names are a separate
        /// array of references (8 bytes each, two per slot when the snapshot is sized for a big scene).
        /// </summary>
        public const int BytesPerSlot = 59;

        /// <summary>The arrays' managed size in bytes for the slots and component references allocated now (array headers left out).</summary>
        public long AllocatedBytes => (long)_id.Length * BytesPerSlot + (long)_components.Length * 8;

        /// <summary>True when any node is marked as cut short.</summary>
        public bool AnyTruncated
        {
            get
            {
                for (var i = 0; i < _count; i++) if (_truncated[i]) return true;
                return false;
            }
        }

        /// <summary>The secure rectangles ([l, t, r, b] each, Unity render pixels, top-left origin, the space of the node boxes: converted from the registry's native pixels before they get here), copied on the main thread when the walk ends.</summary>
        public int[] SecureRects;
        public int SecureCount;
        /// <summary>
        /// Adds the rectangles ([l, t, r, b] each) not already in <see cref="SecureRects"/>. The walk spans several frames, so it is
        /// called at its start, at every slice and when it ends: a node is protected if any rectangle that existed while the walk ran
        /// covers it, also one that was removed or moved before the walk finished.
        /// </summary>
        public void AddSecureRects(int[] rects, int count)
        {
            if (rects == null) return;
            if (count * 4 > rects.Length) count = rects.Length / 4;
            for (var i = 0; i < count; i++)
            {
                var known = false;
                for (var k = 0; k < SecureCount && !known; k++)
                    known = SecureRects[k * 4] == rects[i * 4] && SecureRects[k * 4 + 1] == rects[i * 4 + 1]
                        && SecureRects[k * 4 + 2] == rects[i * 4 + 2] && SecureRects[k * 4 + 3] == rects[i * 4 + 3];
                if (known) continue;
                if (SecureRects == null || SecureRects.Length < (SecureCount + 1) * 4)
                    Array.Resize(ref SecureRects, Math.Max(16, (SecureCount + 1) * 8));
                Array.Copy(rects, i * 4, SecureRects, SecureCount * 4, 4);
                SecureCount++;
            }
        }

        int _renderWidth, _renderHeight;

        /// <summary>
        /// Notes the render size the rectangles were converted for in this slice; true when an earlier slice of the walk used another one.
        /// The rectangles kept from that slice are in the old space, so the caller covers everything (<see cref="AddSecureRects"/> of a
        /// rectangle beyond any screen).
        /// </summary>
        public bool NoteRenderSize(int width, int height)
        {
            var changed = _renderWidth != 0 && (_renderWidth != width || _renderHeight != height);
            _renderWidth = width;
            _renderHeight = height;
            return changed;
        }

        /// <summary>1 on Android, the screen scale on iOS; read on the main thread when the walk starts.</summary>
        public float PixelsPerNativeUnit = 1f;

        /// <summary>
        /// False under the <c>Structure</c> levels of <c>SceneGraphCapture</c>: the boxes are still computed (a node's name and component list are withheld when its box overlaps a secure
        /// rectangle) but no node writes <c>bounds</c>.
        /// </summary>
        public bool EmitBounds = true;

        /// <summary>
        /// Set by the walk: false unless its level is one of the <c>WithNames</c> ones. It then reads no object or scene name (every node's
        /// name is null), and the writer writes none even if a node holds one. A snapshot built by hand (a test) starts with true; the engine
        /// also asks the level of the capture, so a name is written only when both say so.
        /// </summary>
        public bool EmitNames = true;

        /// <summary>Set by the walk when the whole tree was read: a capture cut off later does not mark the tree truncated.</summary>
        public bool TreeComplete;

        /// <summary>
        /// The 3D scene, read by the same walk as the tree (the <c>Scene</c> levels of <c>SceneGraphCapture</c> only); null when none is
        /// captured. Its objects are added with <see cref="AddSceneObject"/>, which takes the id of a node of this snapshot: every scene
        /// object has a tree node with its id (specs: sdk/viewtree-scene, rule 10, "Ids link the two views").
        /// </summary>
        public ManagedViewSceneSnapshot Scene;

        /// <summary>
        /// Adds the 3D scene object of <paramref name="node"/> (a node of this snapshot, not a scene node and not the root) to <see cref="Scene"/>,
        /// under the node's id: the box can only be one of a node that is in the tree. The arguments after the node are those of
        /// <see cref="ManagedViewSceneSnapshot.AddObject"/>.
        /// </summary>
        public void AddSceneObject(
            int node, SceneObjectKind kind, int layer, int drawnBy, float[] localToWorld,
            float centerX, float centerY, float centerZ, float sizeX, float sizeY, float sizeZ)
        {
            if (Scene == null) throw new InvalidOperationException("this snapshot has no 3D scene");
            if (node <= 0 || node >= _count) throw new ArgumentOutOfRangeException(nameof(node), "a scene object belongs to a node of the tree");
            var id = _id[node];
            if (_idText[node] != null || id < int.MinValue || id > int.MaxValue)
                throw new ArgumentException("a scene object's node is an object's (an instance id), not a scene's", nameof(node));
            Scene.AddObject((int)id, kind, layer, drawnBy, localToWorld, centerX, centerY, centerZ, sizeX, sizeY, sizeZ);
        }

        /// <summary>
        /// The tree and the 3D scene are read in one walk, so a node the walk marked as cut short (its deadline, its node ceiling, the depth
        /// limit, a pause's share, a scene that changed under it) left out the scene objects below it as well: the scene says it is incomplete.
        /// Called by the worker before the reply is written; nothing without a scene or without a cut changes, and neither does a scene with no
        /// camera (nothing qualifies without one, so it is complete and empty wherever the walk stopped).
        /// </summary>
        public void MarkSceneIncompleteWhereTreeIs()
        {
            if (Scene == null || Scene.Incomplete || Scene.Skipped == ManagedViewSceneSnapshot.SkippedNoCamera) return;
            if (AnyTruncated) Scene.Incomplete = true;
        }

        /// <summary>
        /// Appends a node and returns its index. <paramref name="parent"/> is an index already returned, or
        /// <see cref="NoParent"/> for the root (the first node).
        /// </summary>
        public int Add(int parent, long id, string idText, string className, string name)
        {
            if (parent >= _count || (parent == NoParent) != (_count == 0))
                throw new ArgumentOutOfRangeException(nameof(parent), "a node follows its parent; only the first node has none");
            if (_count == _id.Length) Grow();
            var i = _count++;
            // The arrays only grow, and a snapshot that is used again was cleared up to its last node (Reset), so a new node's slots hold
            // what an array is allocated with: no component, no bounds, not truncated, a zero box and a null id text are not stored again.
            _id[i] = id;
            if (idText != null) _idText[i] = idText;
            _parent[i] = parent;
            _className[i] = className;
            _name[i] = name;
            _componentStart[i] = _componentTotal;
            return i;
        }

        void GrowComponents(int needed)
        {
            var n = _components.Length * 2;
            if (n < needed) n = needed;
            Array.Resize(ref _components, n);
        }

        /// <summary>Appends a component type name to the node just added (up to <see cref="MaxShownComponents"/>; the rest are ignored).</summary>
        public void AddComponent(int node, string typeName)
        {
            if (node != _count - 1) throw new ArgumentException("components go to the node just added", nameof(node));
            if (_componentCount[node] >= MaxShownComponents) return;
            if (_componentTotal == _components.Length) GrowComponents(_componentTotal + 1);
            _components[_componentTotal++] = typeName;
            _componentCount[node]++;
        }

        public void SetBounds(int node, float x, float y, float width, float height)
        {
            _hasBounds[node] = true;
            var b = node * 4;
            _box[b] = x; _box[b + 1] = y; _box[b + 2] = width; _box[b + 3] = height;
        }

        public void SetTruncated(int node) => _truncated[node] = true;

        void Grow()
        {
            var n = _id.Length * 2;
            Array.Resize(ref _id, n);
            Array.Resize(ref _idText, n);
            Array.Resize(ref _parent, n);
            Array.Resize(ref _className, n);
            Array.Resize(ref _name, n);
            Array.Resize(ref _componentStart, n);
            Array.Resize(ref _componentCount, n);
            Array.Resize(ref _hasBounds, n);
            Array.Resize(ref _truncated, n);
            Array.Resize(ref _box, n * 4);
        }

        /// <summary>
        /// The snapshot as a tree of <see cref="ManagedViewNode"/>, for <see cref="ManagedViewTreeJson"/>. A capture no longer builds it
        /// (it cost a node object, a child list and a joined component string per node, about a third of the capture's heap):
        /// <see cref="ManagedViewSnapshotJson"/> writes the same JSON from the arrays. It stays as the reference that writer is
        /// compared with, in the tests and by the sample on a device (<c>ManagedViewCaptureEngine.CheckWriter</c>).
        /// </summary>
        public ManagedViewNode ToTree()
        {
            if (_count == 0) return null;
            var nodes = new ManagedViewNode[_count];
            for (var i = 0; i < _count; i++)
            {
                var node = new ManagedViewNode
                {
                    Id = _id[i], IdText = _idText[i], ClassName = _className[i], Name = _name[i], Truncated = _truncated[i],
                };
                var shown = _componentCount[i];
                if (shown == 1) node.Components = _components[_componentStart[i]];
                else if (shown > 1)
                {
                    var parts = new string[shown];
                    Array.Copy(_components, _componentStart[i], parts, 0, shown);
                    node.Components = string.Join(",", parts);
                }
                if (_hasBounds[i])
                {
                    var b = i * 4;
                    node.HasBounds = true;
                    node.X = _box[b]; node.Y = _box[b + 1]; node.Width = _box[b + 2]; node.Height = _box[b + 3];
                }

                nodes[i] = node;
                if (_parent[i] != NoParent) nodes[_parent[i]].Children.Add(node);
            }

            return nodes[0];
        }
    }
}
