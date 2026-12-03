using System;
using System.Globalization;

namespace Bugsee.WrapperPolicy
{
    /// <summary>
    /// What <see cref="ManagedViewSnapshotJson"/> needs beside the snapshot while it writes: for every node its first child, its next
    /// sibling and its depth, and whether a box was resolved for it (14 bytes a node, against the node object, the child list and
    /// the joined component string a tree of <see cref="ManagedViewNode"/> cost). Plain arrays that hold nothing of a capture once it
    /// is written, so one is used for capture after capture (<see cref="ManagedViewBuffers"/>).
    /// </summary>
    public sealed class ManagedViewWriteScratch
    {
        /// <summary>The <see cref="ManagedViewBuffers"/> generation this was taken in (kept only when it comes back in the same one).</summary>
        internal int PoolGeneration;

        internal int[] First = new int[0];
        internal int[] Next = new int[0];
        internal int[] Last = new int[0];
        internal byte[] Depth = new byte[0];
        internal bool[] Resolved = new bool[0];
        // The open nodes of the write, root first: a walk never nests deeper than the writer's own bound.
        internal readonly int[] OpenNode = new int[ManagedViewSnapshotJson.MaxWriteDepth + 1];
        internal readonly int[] OpenNext = new int[ManagedViewSnapshotJson.MaxWriteDepth + 1];
        internal readonly bool[] OpenHasItems = new bool[ManagedViewSnapshotJson.MaxWriteDepth + 1];
        internal readonly bool[] OpenTruncated = new bool[ManagedViewSnapshotJson.MaxWriteDepth + 1];

        /// <summary>Nodes the arrays hold.</summary>
        public int Capacity => First.Length;

        /// <summary>Managed bytes a node takes here (three ints and two bytes).</summary>
        public const int BytesPerNode = 14;

        public long AllocatedBytes => (long)First.Length * BytesPerNode;

        internal void EnsureCapacity(int nodes)
        {
            if (First.Length >= nodes) return;
            First = new int[nodes];
            Next = new int[nodes];
            Last = new int[nodes];
            Depth = new byte[nodes];
            Resolved = new bool[nodes];
        }
    }

    /// <summary>
    /// Writes the <c>vh</c> reply straight from a <see cref="ManagedViewSnapshot"/>'s arrays into a <see cref="JsonCharBuffer"/>: the JSON
    /// <see cref="ManagedViewTreeJson"/> writes for <see cref="ManagedViewSnapshot.ToTree"/>, character for character (the rules, the
    /// privacy test and the key order are documented there), without the tree. A capture used to build a node object and a child list
    /// per node and join each node's component names before it wrote anything, then copy the finished tree once more for the reply
    /// timer; at the node ceiling that was two thirds of the capture's heap. Here a node's children are found through two index arrays,
    /// its component names are appended one after another, and the timer is handed the text as it stands
    /// (<see cref="ManagedViewWriteOptions.OnTreeComplete"/>). The tests write random snapshots both ways and compare; the sample does it on a device
    /// (<c>ManagedViewCaptureEngine.CheckWriter</c>).
    /// </summary>
    public static class ManagedViewSnapshotJson
    {
        // The same bound as ManagedViewTreeJson: the node at this depth is written without its children.
        internal const int MaxWriteDepth = 64;

        /// <summary>The reply for <paramref name="snapshot"/> with a buffer and scratch of its own (tests, and a caller without a pool).</summary>
        public static string Write(ManagedViewSnapshot snapshot, ManagedViewWriteOptions options = null) =>
            Write(snapshot, new JsonCharBuffer(EstimateChars(snapshot, options)), new ManagedViewWriteScratch(), null, out _, out _, options);

        /// <summary>
        /// Writes <paramref name="snapshot"/> into <paramref name="sb"/> (emptied first) and returns the text; null for a snapshot
        /// without nodes. The secure rectangles and the scale are the snapshot's own. The snapshot is the writer's while it runs: the box
        /// resolved for a node that has none (the union of its children's) is kept in that node's unused slot.
        /// </summary>
        /// <param name="expired">Asked every 16th node, as in <see cref="ManagedViewTreeJson"/>: once true the nodes not yet written are left out and the cut ones say <c>truncated</c>.</param>
        /// <param name="protectedNodes">How many nodes had a name or component list that a secure rectangle removed.</param>
        /// <param name="cut">True when the deadline stopped the write.</param>
        /// <param name="options">What to leave out and what to add; <see cref="ManagedViewWriteOptions.OnTreeWritten"/> and <see cref="ManagedViewWriteOptions.Formatted"/> are the other writer's and are ignored.</param>
        public static string Write(
            ManagedViewSnapshot snapshot, JsonCharBuffer sb, ManagedViewWriteScratch scratch, Func<bool> expired,
            out int protectedNodes, out bool cut, ManagedViewWriteOptions options)
        {
            protectedNodes = 0;
            cut = false;
            var count = snapshot.Count;
            if (count == 0) return null;
            sb.Clear();

            var scale = snapshot.PixelsPerNativeUnit;
            if (!(scale > 0f) || float.IsInfinity(scale)) scale = 1f;
            var rects = snapshot.SecureRects;
            var rectCount = snapshot.SecureCount;
            if (rects == null) rectCount = 0;
            else if (rectCount * 4 > rects.Length) rectCount = rects.Length / 4;
            var emitBounds = options == null || options.EmitBounds;
            var emitNames = options == null || options.EmitNames;

            Link(snapshot, scratch);
            Resolve(snapshot, scratch);

            var first = scratch.First;
            var next = scratch.Next;
            var depths = scratch.Depth;
            var resolved = scratch.Resolved;
            var ids = snapshot.Ids;
            var idTexts = snapshot.IdTexts;
            var classNames = snapshot.ClassNames;
            var names = snapshot.Names;
            var componentStarts = snapshot.ComponentStarts;
            var componentCounts = snapshot.ComponentCounts;
            var components = snapshot.ComponentNames;
            var truncatedFlags = snapshot.TruncatedFlags;
            var boxes = snapshot.Boxes;
            var openNode = scratch.OpenNode;
            var openNext = scratch.OpenNext;
            var openHasItems = scratch.OpenHasItems;
            var openTruncated = scratch.OpenTruncated;

            var visited = 0;
            var open = 0;      // nodes whose children are being written (the stack's height)
            var node = 0;      // the node to write next, or -1 to go on with the open one's children
            while (true)
            {
                if (node >= 0)
                {
                    // ---- a node's own keys (ManagedViewTreeJson.WriteNode up to its children) ----
                    var depth = depths[node];
                    if (!cut && expired != null && (++visited & 15) == 0 && expired()) cut = true;
                    var hasBounds = resolved[node];
                    var b = node * 4;
                    float x = boxes[b], y = boxes[b + 1], w = boxes[b + 2], h = boxes[b + 3]; // (zeros when nothing was resolved)
                    // Geometry that cannot be placed cannot be proven clear of a secure rectangle, so with any registered it counts as covered.
                    var isProtected = rectCount > 0 && (!hasBounds || Overlaps(rects, rectCount, x, y, w, h));
                    var name = names[node];
                    var hasName = emitNames && !string.IsNullOrEmpty(name);
                    var shown = componentCounts[node];
                    var componentStart = componentStarts[node];
                    // (one name that is empty is no list; two or more always are one, they are joined with commas)
                    var hasComponents = shown > 1 || (shown == 1 && !string.IsNullOrEmpty(components[componentStart]));
                    if (isProtected && (hasName || hasComponents)) protectedNodes++;

                    sb.Append("{\"id\":");
                    var idText = idTexts[node];
                    if (idText != null) sb.AppendQuoted(idText);
                    else sb.Append('"').AppendWhole(ids[node]).Append('"');
                    sb.Append(",\"class_name\":");
                    var className = classNames[node];
                    sb.AppendQuoted(string.IsNullOrEmpty(className) ? "GameObject" : className);
                    if (emitBounds && hasBounds)
                    {
                        sb.Append(",\"bounds\":[");
                        Coordinate(sb, x / scale); sb.Append(',');
                        Coordinate(sb, y / scale); sb.Append(',');
                        Coordinate(sb, w / scale); sb.Append(',');
                        Coordinate(sb, h / scale);
                        sb.Append(']');
                    }

                    if (depth == 1 && !emitNames) sb.Append(",\"").Append(ManagedViewTreeJson.NamesOmittedKey).Append("\":true");

                    var withName = !isProtected && hasName;
                    var withComponents = !isProtected && hasComponents;
                    if (withName || withComponents)
                    {
                        sb.Append(",\"options\":{");
                        if (withName) sb.Append("\"name\":").AppendQuoted(name);
                        if (withComponents)
                        {
                            if (withName) sb.Append(',');
                            sb.Append("\"components\":\"");
                            for (var k = 0; k < shown; k++)
                            {
                                if (k > 0) sb.Append(',');
                                sb.AppendEscaped(components[componentStart + k]);
                            }

                            sb.Append('"');
                        }

                        sb.Append('}');
                    }

                    var hasChildren = depth < MaxWriteDepth && first[node] >= 0;
                    // The deadline passed before this node's children: none of them is written.
                    var truncatedWritten = truncatedFlags[node] || (cut && hasChildren);
                    if (truncatedWritten) sb.Append(",\"truncated\":true");

                    if (hasChildren && !cut)
                    {
                        openNode[open] = node;
                        openNext[open] = first[node];
                        openHasItems[open] = false;
                        openTruncated[open] = truncatedWritten;
                        open++;
                    }
                    else if (!Close(snapshot, sb, node, depth, cut, emitBounds, hasBounds, w, h, options))
                    {
                        break; // the root was closed: the reply is complete
                    }

                    node = -1;
                    continue;
                }

                // ---- the open node's next child, or its end ----
                var top = open - 1;
                var parent = openNode[top];
                var child = openNext[top];
                if (child >= 0 && !cut)
                {
                    sb.Append(openHasItems[top] ? "," : ",\"subitems\":[");
                    openHasItems[top] = true;
                    openNext[top] = next[child];
                    node = child;
                    continue;
                }

                open--;
                if (openHasItems[top]) sb.Append(']');
                if (child >= 0)
                {
                    // The deadline passed while an earlier child was written: this one and the rest are left out, and the node says so.
                    if (!openTruncated[top]) sb.Append(",\"truncated\":true");
                    sb.Append('}');
                    if (open == 0) break;
                    continue;
                }

                var parentBox = parent * 4;
                if (!Close(snapshot, sb, parent, depths[parent], cut, emitBounds, resolved[parent], boxes[parentBox + 2], boxes[parentBox + 3], options)) break;
            }

            return sb.ToString();
        }

        // The end of a node whose children (if any) were all written: the root adds the 3D scene here, then every node closes. False for the root.
        static bool Close(
            ManagedViewSnapshot snapshot, JsonCharBuffer sb, int node, int depth, bool cut, bool emitBounds, bool hasBounds, float w, float h,
            ManagedViewWriteOptions options)
        {
            if (depth != 1)
            {
                sb.Append('}');
                return true;
            }

            // The scene sits on the root (the spec's key placement), after its tree and only when the tree itself was written in full: a scene
            // is best effort and never costs the tree its reply. Its viewport fractions are fractions of the root's bounds, so it needs them.
            if (!cut && emitBounds && options != null && (options.Scene != null || options.SceneFactory != null) && hasBounds && w > 0f && h > 0f)
            {
                var before = sb.Length;
                // The tree is complete here: closed as it stands it is the fallback if the scene overruns the reply deadline. The writer
                // only appends after this point (a scene that does not fit is cut back to here, never further).
                options.OnTreeComplete?.Invoke(new ManagedViewJsonPrefix(sb.Chars, before));
                if (options.Scene == null) options.Scene = options.SceneFactory();
                var sent = 0;
                var sceneTruncated = false;
                var written = false;
                if (options.Scene != null)
                {
                    written = ManagedViewSceneJson.Write(
                        sb, options.Scene, options.MaxSceneObjects, options.MaxSceneChars, options.SceneExpired, out sent, out sceneTruncated);
                }

                options.SceneWritten = written;
                options.SceneSent = sent;
                options.SceneTruncated = sceneTruncated;
                options.SceneChars = sb.Length - before;
            }

            sb.Append('}');
            return false;
        }

        // First child, next sibling and depth of every node, in the order the nodes were added (a parent comes before its children; the
        // nodes of one parent need not be next to each other).
        static void Link(ManagedViewSnapshot snapshot, ManagedViewWriteScratch scratch)
        {
            var count = snapshot.Count;
            scratch.EnsureCapacity(count);
            var parents = snapshot.Parents;
            var first = scratch.First;
            var next = scratch.Next;
            var last = scratch.Last;
            var depths = scratch.Depth;
            for (var i = 0; i < count; i++)
            {
                first[i] = -1;
                next[i] = -1;
                var parent = parents[i];
                if (parent < 0)
                {
                    depths[i] = 1;
                    continue;
                }

                // (beyond the write's bound the exact depth does not matter: such a node is never written)
                var depth = depths[parent] + 1;
                depths[i] = (byte)(depth > byte.MaxValue ? byte.MaxValue : depth);
                if (first[parent] < 0) first[parent] = i;
                else next[last[parent]] = i;
                last[parent] = i;
            }
        }

        // The box a node reports: its own, or the union of its children's when it has none (an empty container). Children have higher
        // indexes than their parent, so one pass from the end resolves every child before its parent, and each node is looked at once
        // more as a child: n, not n times the depth. The union of a node without a box goes into that node's slot of the snapshot's boxes.
        static void Resolve(ManagedViewSnapshot snapshot, ManagedViewWriteScratch scratch)
        {
            var hasBounds = snapshot.HasBoundsFlags;
            var boxes = snapshot.Boxes;
            var first = scratch.First;
            var next = scratch.Next;
            var depths = scratch.Depth;
            var resolved = scratch.Resolved;
            for (var i = snapshot.Count - 1; i >= 0; i--)
            {
                if (hasBounds[i])
                {
                    resolved[i] = true;
                    continue;
                }

                var found = false;
                float minX = 0, minY = 0, maxX = 0, maxY = 0;
                if (depths[i] < MaxWriteDepth)
                {
                    for (var child = first[i]; child >= 0; child = next[child])
                    {
                        if (!resolved[child]) continue;
                        var c = child * 4;
                        var cx = boxes[c]; var cy = boxes[c + 1]; var cr = cx + boxes[c + 2]; var cb = cy + boxes[c + 3];
                        if (!found) { minX = cx; minY = cy; maxX = cr; maxY = cb; found = true; continue; }
                        if (cx < minX) minX = cx;
                        if (cy < minY) minY = cy;
                        if (cr > maxX) maxX = cr;
                        if (cb > maxY) maxY = cb;
                    }
                }

                resolved[i] = found;
                var b = i * 4;
                boxes[b] = minX; boxes[b + 1] = minY; boxes[b + 2] = maxX - minX; boxes[b + 3] = maxY - minY;
            }
        }

        static bool Overlaps(int[] rects, int count, float x, float y, float w, float h)
        {
            for (var i = 0; i < count; i++)
            {
                float left = rects[i * 4], top = rects[i * 4 + 1], right = rects[i * 4 + 2], bottom = rects[i * 4 + 3];
                if (x < right && x + w > left && y < bottom && y + h > top) return true;
            }

            return false;
        }

        // A coordinate with at most two decimals: the characters ManagedViewTreeJson.Number appends (rounded with Math.Round, written by hand
        // below ten million, formatted with "0.##" above; never "-0").
        internal static void Coordinate(JsonCharBuffer sb, float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value)) value = 0f;
            var rounded = Math.Round(value, 2);
            if (Math.Abs(rounded) < 1e7 && sb.TryAppendDecimal(rounded, 2)) return;
            var text = rounded.ToString("0.##", CultureInfo.InvariantCulture);
            sb.Append(text == "-0" ? "0" : text);
        }

        const int NodeChars = 44;        // {"id":"","class_name":""} with a comma, the id's digits and a share of the "subitems" brackets
        const int BoundsChars = 40;      // ,"bounds":[ four numbers ]
        const int OptionsChars = 28;     // ,"options":{"components":""}
        const int NameChars = 10;        // "name":"",
        const int SceneObjectChars = 192; // a scene row with a rotation
        const int SceneHeaderChars = 1024;
        const int SceneCameraChars = 640;

        /// <summary>
        /// About how many characters the reply for <paramref name="snapshot"/> takes: what the buffer is given before the write, so the
        /// text is not copied from array to array as it grows (a reply at the ceiling is 0.9 MB of tree and up to 1 MB of scene). A little
        /// above the real size for the sample's and the measurement's scenes; a reply that still outgrows it grows the buffer by half.
        /// </summary>
        public static int EstimateChars(ManagedViewSnapshot snapshot, ManagedViewWriteOptions options)
        {
            var emitBounds = options == null || options.EmitBounds;
            var emitNames = options == null || options.EmitNames;
            var count = snapshot.Count;
            long chars = 64 + (long)count * (NodeChars + (emitBounds ? BoundsChars : 0));
            var classNames = snapshot.ClassNames;
            var names = snapshot.Names;
            var componentCounts = snapshot.ComponentCounts;
            for (var i = 0; i < count; i++)
            {
                var className = classNames[i];
                chars += string.IsNullOrEmpty(className) ? 10 : className.Length;
                if (emitNames && names[i] != null) chars += NameChars + names[i].Length;
                if (componentCounts[i] > 0) chars += OptionsChars;
            }

            var components = snapshot.ComponentNames;
            var componentTotal = snapshot.ComponentTotal;
            for (var k = 0; k < componentTotal; k++) chars += components[k] == null ? 1 : components[k].Length + 1;

            var scene = snapshot.Scene;
            if (scene != null && emitBounds && options != null && (options.Scene != null || options.SceneFactory != null))
            {
                long sceneChars = SceneHeaderChars + (long)Math.Min(scene.CameraCount, ManagedViewSceneBuilder.MaxCameras) * SceneCameraChars
                    + (long)Math.Min(scene.ObjectCount, options.MaxSceneObjects) * SceneObjectChars;
                chars += Math.Min(sceneChars, options.MaxSceneChars);
            }

            return chars > MaxEstimate ? MaxEstimate : (int)chars;
        }

        // A reply near this size is far beyond what the ceilings allow (8000 nodes, 1 MB of scene); the buffer still grows if it must.
        const int MaxEstimate = 8 * 1024 * 1024;
    }
}
