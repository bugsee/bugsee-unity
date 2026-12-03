using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Bugsee.Contracts.Options;

namespace Bugsee.WrapperPolicy
{
    /// <summary>One node of the managed (Unity) view hierarchy, geometry in Unity screen pixels with the origin at the top left.</summary>
    public sealed class ManagedViewNode
    {
        public long Id;
        /// <summary>Overrides <see cref="Id"/> on the wire, for nodes whose id comes from another counter (a scene handle can equal an instance id).</summary>
        public string IdText;
        public string ClassName;
        /// <summary>The GameObject's name, or null when the level sends no names (it is then never read). A free-text label, so it is withheld for protected nodes.</summary>
        public string Name;
        /// <summary>The component type names on the object, comma separated. Code identifiers, never content.</summary>
        public string Components;
        public bool HasBounds;
        public float X, Y, Width, Height;
        /// <summary>The walk stopped at this node: some of its children (or deeper levels) were left out. Written as the viewer's node-level <c>truncated</c>.</summary>
        public bool Truncated;
        public readonly List<ManagedViewNode> Children = new List<ManagedViewNode>();

        // Filled once by the writer, bottom-up: the node's own box or the union of its children's.
        internal bool ResolvedHas;
        internal float RX, RY, RW, RH;
    }

    /// <summary>
    /// What one hierarchy walk may cost: a deadline, a depth and a node count. The walk stops taking nodes once any of
    /// them is spent, and the result says it was cut short. Time is the limit a capture normally meets (the walk gets 5% of
    /// each frame until its deadline); the node count is a safety ceiling above what that time reads. Pure so it can be unit-tested.
    /// </summary>
    public sealed class ManagedViewBudget
    {
        /// <summary>
        /// The node ceiling: the most nodes one tree holds, the root and the scene nodes included. It is not what stops a tree on today's
        /// phones (the deadline is: in its 150 ms an iPhone XS reads about 1650 to 8000 nodes of a big scene, a HONOR WOD-LX1 about 650 to
        /// 900), it bounds what a capture can cost where time does not: a faster phone, a scene of very cheap objects, the level without
        /// the 3D scene (250 ms). Each node was about 1 KB of managed memory while the reply was built (about half of it now: DESIGN.md, "The capture's write path") and 100 to 115 characters of JSON
        /// (more with names), so the ceiling kept one tree near 8 MB of transient heap and 0.8 to 0.9 MB of reply, the size the 3D scene block's
        /// own limits already allow (<see cref="ManagedViewSceneJson.DefaultMaxObjects"/>). Until the walk became time-sliced and the
        /// JSON moved to a worker the cap was 1500 and it was what kept the main thread's one block short; it then cut trees that had
        /// time left. Measurements: DESIGN.md, "The tree's node ceiling".
        /// </summary>
        public const int DefaultMaxNodes = 8000;
        public const int DefaultMaxDepth = 24;

        readonly int _maxNodes;
        readonly int _maxDepth;
        readonly Func<bool> _expired;
        readonly Func<bool> _sceneExpired;
        readonly Func<bool> _wholeWindowExpired;
        bool _wholeWindow;
        int _taken;

        /// <param name="expired">When the tree's share of the time is spent (the walk stops taking nodes).</param>
        /// <param name="sceneExpired">When the whole snapshot's time is spent: the 3D scene is read between the two. Null: the same as <paramref name="expired"/>.</param>
        public ManagedViewBudget(
            int maxNodes = DefaultMaxNodes, int maxDepth = DefaultMaxDepth, Func<bool> expired = null, Func<bool> sceneExpired = null,
            SceneGraphCapture level = SceneGraphCaptureOption.Default, Func<bool> wholeWindowExpired = null)
        {
            _wholeWindowExpired = wholeWindowExpired;
            _maxNodes = maxNodes;
            _maxDepth = maxDepth;
            _expired = expired;
            _sceneExpired = sceneExpired ?? expired;
            Level = level;
        }

        /// <summary>What the capture sends: the walk reads the 3D scene only for the <c>Scene</c> levels, reads names only for the <c>WithNames</c> levels, and computes boxes for the secure-rectangle test for any level above <c>None</c>.</summary>
        public SceneGraphCapture Level { get; }

        /// <summary>
        /// The 3D scene has nothing to read (no enabled camera), so the tree keeps the window it has without a scene (the
        /// <c>wholeWindowExpired</c> deadline). Call before the first node is taken.
        /// </summary>
        public void KeepWholeTreeWindow() { if (_wholeWindowExpired != null) _wholeWindow = true; }

        /// <summary>True once the time for the 3D scene read is spent.</summary>
        public bool SceneExpired => _sceneExpired != null && _sceneExpired();

        /// <summary>True once something was left out because of the budget.</summary>
        public bool Truncated { get; private set; }

        public int Taken => _taken;

        /// <summary>The node count this walk stops at (the ceiling, see <see cref="DefaultMaxNodes"/>): the walker sizes its snapshot by it.</summary>
        public int MaxNodes => _maxNodes;

        /// <summary>
        /// True when no further node can be taken; the walk should stop looking at siblings. Asked while a node is waiting to
        /// be visited, so a true answer means that node is left out, and it is recorded as <see cref="Truncated"/>.
        /// </summary>
        public bool IsExhausted
        {
            get
            {
                if (_taken < _maxNodes && !TimeSpent()) return false;
                Truncated = true;
                return true;
            }
        }

        // The tree's deadline: the shorter one that leaves the scene its share, or the whole window when the scene has nothing to read.
        bool TimeSpent()
        {
            var expired = _wholeWindow ? _wholeWindowExpired : _expired;
            return expired != null && expired();
        }

        /// <summary>Takes one node at <paramref name="depth"/> (the root is 1), or records that the budget cut it off.</summary>
        public bool TryTake(int depth)
        {
            if (depth > _maxDepth || _taken >= _maxNodes || TimeSpent())
            {
                Truncated = true;
                return false;
            }

            _taken++;
            return true;
        }

        /// <summary>
        /// <see cref="TryTake"/> for the node <see cref="IsExhausted"/> was just asked about and answered false for: the clock was read
        /// for this node a moment ago and is not read a second time (the walk asks both for every node; the deadline is 150 to 250 ms and the two
        /// reads are microseconds apart). The node count and the depth are checked as in <see cref="TryTake"/>.
        /// </summary>
        public bool TryTakeAfterCheck(int depth)
        {
            if (depth > _maxDepth || _taken >= _maxNodes)
            {
                Truncated = true;
                return false;
            }

            _taken++;
            return true;
        }
    }

    /// <summary>What a <c>vh</c> reply adds to or leaves out of the plain tree, and what the write reports back.</summary>
    public sealed class ManagedViewWriteOptions
    {
        /// <summary>False: no node writes <c>bounds</c> (the <c>Structure</c> levels of <c>SceneGraphCapture</c>); the boxes still decide which names and component lists are withheld.</summary>
        public bool EmitBounds = true;
        /// <summary>
        /// False: no node writes <c>options.name</c> (the levels of <c>SceneGraphCapture</c> without names), and the root says so with
        /// <c>"names_omitted":true</c> (<see cref="ManagedViewTreeJson.NamesOmittedKey"/>). The walk does not read names then; this is the writer's own guarantee.
        /// </summary>
        public bool EmitNames = true;
        /// <summary>The scene to write as the root's <c>scene</c> key, or null for none.</summary>
        public ManagedViewSceneDocument Scene;
        /// <summary>Builds the scene when the tree has been written in full, so the conversion only spends the time the tree left; used when <see cref="Scene"/> is null.</summary>
        public Func<ManagedViewSceneDocument> SceneFactory;
        public int MaxSceneObjects = ManagedViewSceneJson.DefaultMaxObjects;
        public int MaxSceneChars = ManagedViewSceneJson.DefaultMaxChars;
        /// <summary>True once the scene's share of the write time is spent: the remaining objects are left out.</summary>
        public Func<bool> SceneExpired;
        /// <summary>
        /// <see cref="ManagedViewTreeJson"/> only: called with the complete tree-only JSON just before the scene is built and written, so a
        /// reply that cannot wait for the scene can still give the tree. It costs a copy of the whole tree; the writer a capture uses
        /// (<see cref="ManagedViewSnapshotJson"/>) publishes the text it has instead (<see cref="OnTreeComplete"/>).
        /// </summary>
        public Action<string> OnTreeWritten;
        /// <summary>
        /// <see cref="ManagedViewSnapshotJson"/> only: called when the tree is written in full, just before the scene is built and appended,
        /// with the reply so far (everything but the root's closing brace). Whoever cannot wait for the scene closes that prefix into the
        /// tree-only JSON (<see cref="ManagedViewJsonPrefix.Close"/>, from any thread); nothing is copied unless it does.
        /// </summary>
        public Action<ManagedViewJsonPrefix> OnTreeComplete;
        /// <summary>
        /// <see cref="ManagedViewTreeJson"/> only, the reference a new writer is compared with: every literal and number is built as a
        /// string of its own with the calls the reply was first written with (<see cref="JsonWire.String"/>, <c>ToString("0.##")</c>,
        /// <see cref="ManagedViewSceneJson.Num"/>) instead of being appended in place. Same characters, by a path that shares no
        /// formatting code with the in-place writers.
        /// </summary>
        public bool Formatted;
        /// <summary>Out: whether the scene was written, and how many objects (of how many qualified) it carries.</summary>
        public bool SceneWritten;
        public int SceneSent;
        public bool SceneTruncated;
        public int SceneChars;
    }

    /// <summary>
    /// Writes the <c>vh</c> reply: the root node of the managed hierarchy as one JSON object (class_name, bounds
    /// [x, y, w, h], optional id, options, subitems), the shape the viewer reads (specs: sdk/wrapper-data-requests).
    /// The SDK stores the reply byte for byte and never looks inside it, so the privacy rules are applied here: no
    /// text content ever reaches a node, and a node whose box overlaps a secure rectangle loses its name and component
    /// list (it still writes class_name, which is the type of the component that names the node (ManagedViewLabel), and its bounds). Each node is judged by its own box (a full-screen container overlaps, its far-away children do not). The
    /// bugsee_protected_view flag is deliberately not written: the viewer draws it as a secured region, and a container
    /// that merely overlaps a rectangle is not one.
    /// </summary>
    public static class ManagedViewTreeJson
    {
        /// <summary>The wire name of the flow this reply belongs to.</summary>
        public const string DataType = "vh";

        /// <summary>
        /// The root node's marker for a reply made without object names (specs: sdk/wrapper-data-requests, "Object names"): <c>"names_omitted":true</c>,
        /// written only when true, like the tree's other flags. It tells a consumer that no node carries a name because the producer was
        /// set not to send any, which a missing <c>options.name</c> alone cannot say (a node under a secure rectangle has none either).
        /// A reply without the key makes no statement (every reply before the marker existed, and every reply with names).
        /// </summary>
        public const string NamesOmittedKey = "names_omitted";

        // A walk never nests deeper than the budget allows; the writer holds its own bound so a hand-built tree cannot overflow it.
        const int MaxWriteDepth = 64;

        /// <param name="root">The tree; geometry in Unity screen pixels, top-left origin.</param>
        /// <param name="secureRects">[left, top, right, bottom, ...] in the same pixels as the node boxes (Unity render pixels): SecureRectRegistry.CopyRects holds native pixels, run them through SecureRectSpace.NativeToRender first.</param>
        /// <param name="secureCount">How many rectangles of <paramref name="secureRects"/> are in use.</param>
        /// <param name="pixelsPerNativeUnit">1 on Android (the native tree is in pixels), the screen scale on iOS (points).</param>
        public static string Write(
            ManagedViewNode root, int[] secureRects, int secureCount, float pixelsPerNativeUnit) =>
            Write(root, secureRects, secureCount, pixelsPerNativeUnit, out _);

        /// <param name="protectedNodes">How many nodes had a name or component list that a secure rectangle removed.</param>
        public static string Write(
            ManagedViewNode root, int[] secureRects, int secureCount, float pixelsPerNativeUnit, out int protectedNodes) =>
            Write(root, secureRects, secureCount, pixelsPerNativeUnit, null, out protectedNodes, out _);

        /// <summary>
        /// The same JSON as the overload without a deadline while <paramref name="expired"/> stays false. Once it answers
        /// true (it is asked every 16th node) the writer leaves out every node not yet written, closes what is open and
        /// marks the cut nodes <c>truncated</c>, so the reply is whole JSON that says it is incomplete.
        /// </summary>
        /// <param name="cut">True when the deadline stopped the write.</param>
        public static string Write(
            ManagedViewNode root, int[] secureRects, int secureCount, float pixelsPerNativeUnit,
            Func<bool> expired, out int protectedNodes, out bool cut) =>
            Write(root, secureRects, secureCount, pixelsPerNativeUnit, expired, out protectedNodes, out cut, null);

        /// <param name="options">What to leave out of the tree and what to add to it; null writes the plain tree.</param>
        public static string Write(
            ManagedViewNode root, int[] secureRects, int secureCount, float pixelsPerNativeUnit,
            Func<bool> expired, out int protectedNodes, out bool cut, ManagedViewWriteOptions options)
        {
            protectedNodes = 0;
            cut = false;
            if (root == null) return null;
            if (!(pixelsPerNativeUnit > 0f) || float.IsInfinity(pixelsPerNativeUnit)) pixelsPerNativeUnit = 1f;
            if (secureRects == null) secureCount = 0;
            else if (secureCount * 4 > secureRects.Length) secureCount = secureRects.Length / 4;

            Resolve(root, 1);
            var ctx = new WriteContext
            {
                Sb = new StringBuilder(4096), Rects = secureRects, RectCount = secureCount, Scale = pixelsPerNativeUnit, Expired = expired,
                Options = options, EmitBounds = options == null || options.EmitBounds, EmitNames = options == null || options.EmitNames,
                Formatted = options != null && options.Formatted,
            };
            WriteNode(ctx, root, 1);
            protectedNodes = ctx.Protected;
            cut = ctx.Cut;
            return ctx.Sb.ToString();
        }

        /// <summary>
        /// The bounds a node reports: its own, or the union of its children's when it has none (an empty container).
        /// False when nothing below it has geometry either.
        /// </summary>
        public static bool TryResolveBounds(ManagedViewNode node, out float x, out float y, out float w, out float h)
        {
            Resolve(node, 1);
            x = node.RX; y = node.RY; w = node.RW; h = node.RH;
            return node.ResolvedHas;
        }

        // Post-order, once per node: a walk of n nodes costs n, not n times the depth.
        static void Resolve(ManagedViewNode node, int depth)
        {
            if (node.HasBounds)
            {
                node.ResolvedHas = true;
                node.RX = node.X; node.RY = node.Y; node.RW = node.Width; node.RH = node.Height;
            }

            var found = false;
            float minX = 0, minY = 0, maxX = 0, maxY = 0;
            if (depth < MaxWriteDepth)
            {
                for (var i = 0; i < node.Children.Count; i++)
                {
                    var child = node.Children[i];
                    if (child == null) continue;
                    Resolve(child, depth + 1);
                    if (node.HasBounds || !child.ResolvedHas) continue;
                    var cx = child.RX; var cy = child.RY; var cr = cx + child.RW; var cb = cy + child.RH;
                    if (!found) { minX = cx; minY = cy; maxX = cr; maxY = cb; found = true; continue; }
                    if (cx < minX) minX = cx;
                    if (cy < minY) minY = cy;
                    if (cr > maxX) maxX = cr;
                    if (cb > maxY) maxY = cb;
                }
            }

            if (node.HasBounds) return;
            node.ResolvedHas = found;
            node.RX = minX; node.RY = minY; node.RW = maxX - minX; node.RH = maxY - minY;
        }

        sealed class WriteContext
        {
            public StringBuilder Sb;
            public int[] Rects;
            public int RectCount;
            public float Scale;
            public Func<bool> Expired;
            public int Visited;
            public int Protected;
            public bool Cut;
            public ManagedViewWriteOptions Options;
            public bool EmitBounds;
            public bool EmitNames;
            public bool Formatted;
        }

        // A literal and a coordinate, in place or (the reference mode, ManagedViewWriteOptions.Formatted) as the strings they were first built as.
        static void Literal(WriteContext ctx, string s)
        {
            if (ctx.Formatted) ctx.Sb.Append(JsonWire.String(s));
            else JsonWire.AppendString(ctx.Sb, s);
        }

        static void Coordinate(WriteContext ctx, float value)
        {
            if (ctx.Formatted) ctx.Sb.Append(FormattedNumber(value));
            else Number(ctx.Sb, value);
        }

        /// <summary>A coordinate as the reply first wrote it: rounded to two places and formatted with <c>"0.##"</c> under the invariant culture, <c>-0</c> as <c>0</c>.</summary>
        internal static string FormattedNumber(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value)) value = 0f;
            var text = Math.Round(value, 2).ToString("0.##", CultureInfo.InvariantCulture);
            return text == "-0" ? "0" : text;
        }

        static void WriteNode(WriteContext ctx, ManagedViewNode node, int depth)
        {
            var sb = ctx.Sb;
            var rects = ctx.Rects;
            var rectCount = ctx.RectCount;
            var scale = ctx.Scale;
            if (!ctx.Cut && ctx.Expired != null && (++ctx.Visited & 15) == 0 && ctx.Expired()) ctx.Cut = true;
            var hasBounds = node.ResolvedHas;
            float x = node.RX, y = node.RY, w = node.RW, h = node.RH;
            // Geometry that cannot be placed cannot be proven clear of a secure rectangle, so with any registered it counts as covered.
            var isProtected = rectCount > 0 && (!hasBounds || Overlaps(rects, rectCount, x, y, w, h));
            var hasName = ctx.EmitNames && !string.IsNullOrEmpty(node.Name);
            if (isProtected && (hasName || !string.IsNullOrEmpty(node.Components))) ctx.Protected++;

            sb.Append('{');
            // The literals go straight into the reply (JsonWire.AppendString, and the id's digits): no string is built per value on the way.
            sb.Append("\"id\":");
            if (node.IdText != null) Literal(ctx, node.IdText);
            else if (ctx.Formatted) sb.Append(JsonWire.String(node.Id.ToString(CultureInfo.InvariantCulture)));
            else { sb.Append('"'); Whole(sb, node.Id); sb.Append('"'); }
            sb.Append(",\"class_name\":");
            Literal(ctx, string.IsNullOrEmpty(node.ClassName) ? "GameObject" : node.ClassName);
            // The key is absent when positions are not sent (the Structure levels: the box above only decided which labels are withheld) and for a node whose
            // position is unknown, never [0, 0, 0, 0]: the spec makes `bounds` optional for exactly these two cases.
            if (ctx.EmitBounds && hasBounds)
            {
                sb.Append(",\"bounds\":[");
                Coordinate(ctx, x / scale); sb.Append(',');
                Coordinate(ctx, y / scale); sb.Append(',');
                Coordinate(ctx, w / scale); sb.Append(',');
                Coordinate(ctx, h / scale);
                sb.Append(']');
            }

            if (depth == 1 && !ctx.EmitNames) sb.Append(",\"").Append(NamesOmittedKey).Append("\":true");

            var withName = !isProtected && hasName;
            var withComponents = !isProtected && !string.IsNullOrEmpty(node.Components);
            if (withName || withComponents)
            {
                sb.Append(",\"options\":{");
                if (withName) { sb.Append("\"name\":"); Literal(ctx, node.Name); }
                if (withComponents)
                {
                    if (withName) sb.Append(',');
                    sb.Append("\"components\":");
                    Literal(ctx, node.Components);
                }

                sb.Append('}');
            }

            var hasChildren = depth < MaxWriteDepth && node.Children.Count > 0;
            // The deadline passed before this node's children: none of them is written.
            var truncatedWritten = node.Truncated || (ctx.Cut && hasChildren);
            if (truncatedWritten) sb.Append(",\"truncated\":true");

            if (hasChildren && !ctx.Cut)
            {
                var first = true;
                var count = node.Children.Count;
                for (var i = 0; i < count; i++)
                {
                    var child = node.Children[i];
                    if (child == null) continue;
                    if (ctx.Cut)
                    {
                        // The deadline passed while an earlier sibling was written: this one and the rest are left out.
                        if (!first) sb.Append(']');
                        if (!truncatedWritten) sb.Append(",\"truncated\":true");
                        sb.Append('}');
                        return;
                    }

                    sb.Append(first ? ",\"subitems\":[" : ",");
                    first = false;
                    WriteNode(ctx, child, depth + 1);
                }

                if (!first) sb.Append(']');
            }

            // The scene sits on the root (the spec's key placement), after its tree and only when the tree itself was written in full: a scene
            // is best effort and never costs the tree its reply. Its viewport fractions are fractions of the root's bounds, so it needs them.
            if (depth == 1 && !ctx.Cut && ctx.EmitBounds && ctx.Options != null && (ctx.Options.Scene != null || ctx.Options.SceneFactory != null) && hasBounds && w > 0f && h > 0f)
            {
                var before = sb.Length;
                if (ctx.Options.OnTreeWritten != null)
                {
                    // The tree is complete here: a copy closed as it stands is the fallback if the scene overruns the reply deadline.
                    sb.Append('}');
                    ctx.Options.OnTreeWritten(sb.ToString());
                    sb.Length--;
                }

                if (ctx.Options.Scene == null) ctx.Options.Scene = ctx.Options.SceneFactory();
                var sent = 0;
                var sceneTruncated = false;
                var written = false;
                if (ctx.Options.Scene != null)
                {
                    // (the scene writer appends to a JsonCharBuffer; this writer keeps its StringBuilder, so the block is written apart and added)
                    var scene = new JsonCharBuffer();
                    written = ManagedViewSceneJson.Write(
                        scene, ctx.Options.Scene, ctx.Options.MaxSceneObjects, ctx.Options.MaxSceneChars, ctx.Options.SceneExpired,
                        out sent, out sceneTruncated, ctx.Formatted);
                    sb.Append(scene.Chars, 0, scene.Length);
                }

                ctx.Options.SceneWritten = written;
                ctx.Options.SceneSent = sent;
                ctx.Options.SceneTruncated = sceneTruncated;
                ctx.Options.SceneChars = sb.Length - before;
            }

            sb.Append('}');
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

        // A coordinate with at most two decimals, the invariant point and no trailing zeros ("12", "0.5", "-3.14"; never "-0"). The value
        // is rounded as it always was (Math.Round to two places) and its digits are then written by hand: formatting it with "0.##" builds
        // a string per number and was, with the string literals, most of the write's time (four numbers a node). The hand-written digits
        // are the ones the format gives for every value below ten million. The walk clamps a box to one display's width or height beyond the
        // screen on each side, so only a tree built by hand holds anything larger, and the format still writes that.
        internal static void Number(StringBuilder sb, float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value)) value = 0f;
            var rounded = Math.Round(value, 2);
            var magnitude = Math.Abs(rounded);
            if (magnitude < 1e7)
            {
                // `rounded` is the double nearest to a whole number of hundredths, so times 100 it is that whole number but for the last bit.
                var hundredths = (long)Math.Round(magnitude * 100.0);
                if (hundredths == 0) { sb.Append('0'); return; }
                if (rounded < 0) sb.Append('-');
                Whole(sb, hundredths / 100);
                var fraction = (int)(hundredths % 100);
                if (fraction == 0) return;
                sb.Append('.').Append((char)('0' + fraction / 10));
                if (fraction % 10 != 0) sb.Append((char)('0' + fraction % 10));
                return;
            }

            var text = rounded.ToString("0.##", CultureInfo.InvariantCulture);
            sb.Append(text == "-0" ? "0" : text);
        }

        // The decimal digits of a whole number, as ToString(InvariantCulture) writes them, without the string.
        internal static void Whole(StringBuilder sb, long value)
        {
            if (value < 0) sb.Append('-');
            // (the magnitude as unsigned: long.MinValue has no positive counterpart)
            var magnitude = value < 0 ? (ulong)(-(value + 1)) + 1UL : (ulong)value;
            var place = 1UL;
            while (magnitude / place >= 10) place *= 10;
            for (; place != 0; place /= 10) sb.Append((char)('0' + (int)(magnitude / place % 10)));
        }
    }

    /// <summary>Turns a projected screen box (Unity pixels, origin bottom left) into the node box (origin top left).</summary>
    public static class ManagedViewGeometry
    {
        /// <summary>
        /// False when the box is not a number (a projection through a degenerate matrix gives NaN, and NaN compares false with
        /// everything). Otherwise the box is clamped to one display of margin on every side, so a sky dome or ground plane keeps
        /// its place in the tree without reporting a box thousands of screens wide, and the Y axis is flipped.
        /// </summary>
        public static bool TryBox(
            float minX, float minY, float maxX, float maxY, float screenWidth, float screenHeight,
            out float x, out float y, out float width, out float height)
        {
            x = y = width = height = 0f;
            if (float.IsNaN(minX) || float.IsNaN(minY) || float.IsNaN(maxX) || float.IsNaN(maxY)) return false;
            if (!(screenWidth > 0f) || !(screenHeight > 0f)) return false;
            minX = Clamp(minX, -screenWidth, 2f * screenWidth);
            maxX = Clamp(maxX, -screenWidth, 2f * screenWidth);
            minY = Clamp(minY, -screenHeight, 2f * screenHeight);
            maxY = Clamp(maxY, -screenHeight, 2f * screenHeight);
            if (maxX < minX || maxY < minY) return false;
            x = minX;
            y = screenHeight - maxY;
            width = maxX - minX;
            height = maxY - minY;
            return true;
        }

        static float Clamp(float v, float lo, float hi) => v < lo ? lo : (v > hi ? hi : v);
    }

    /// <summary>
    /// When the wrapper may answer a <c>vh</c> request, and the one-reply rule. The SDK holds a report for the reply, so a
    /// request must never wait on a thread the SDK itself is blocking, and a reply must never be given twice.
    /// </summary>
    public static class ManagedViewRequests
    {
        /// <summary>The SDK gives up 500 ms after the request; a walk that starts later than this cannot be used.</summary>
        public const long MaxQueueDelayMs = 250;
        /// <summary>From the request: the main thread stops reading the tree (or, without a 3D scene, the whole snapshot; a read cut short says so).</summary>
        public const long SnapshotDeadlineMs = 250;
        /// <summary>
        /// From the request, when the capture also reads the 3D scene: the main thread stops reading the tree and starts the scene (what the tree
        /// did not reach is the scene read's to walk). Without it a slow state (a debug build, a cold start, 25 to 150 ms frames, 5% of each
        /// frame for the walk) spends the whole <see cref="SnapshotDeadlineMs"/> on a few dozen nodes and the scene gets nothing: AU-377 and
        /// AU-379..381 showed 46..134 nodes and 0 or 1 scene objects. A tree that is done sooner is not affected.
        /// </summary>
        public const long TreeWithSceneDeadlineMs = 150;
        /// <summary>
        /// Main-thread time the tree gets when the walk is finished in one go because the app pauses (<see cref="ManagedViewCaptureEngine.Flush"/>):
        /// the one read no frame slices, so the only one the node count used to keep short (1500 nodes: about 22 ms on a HONOR WOD-LX1, 7 ms
        /// on an iPhone XS). With the ceiling raised it would hold the main thread until the ceiling or the tree's deadline on a big scene (97 ms
        /// for 8000 nodes on the HONOR, measured with the sample's unsliced captures, not at a pause); this keeps the tree's part of a pause
        /// about as long as it was on a slow phone and lets a fast one read several thousand nodes. The 3D scene read that follows the tree
        /// in the same call is not limited by this (it has its own deadline, as before).
        /// </summary>
        public const double FlushTreeMs = 25;
        /// <summary>The tree gets at least this long from its first read, unless the request waited so long that <see cref="SnapshotDeadlineMs"/> comes first (see <see cref="TreeEndWithSceneMs"/>).</summary>
        public const long TreeMinWithSceneMs = 100;

        /// <summary>
        /// From the request: when the tree stops if the scene is read too, given how long the request waited before the walk's first read (a slow
        /// frame queues it up to <see cref="MaxQueueDelayMs"/>). <see cref="TreeWithSceneDeadlineMs"/>, but never less than
        /// <see cref="TreeMinWithSceneMs"/> after the first read and never more than <see cref="SnapshotDeadlineMs"/>.
        /// </summary>
        public static long TreeEndWithSceneMs(double waitedMs) =>
            Math.Min(SnapshotDeadlineMs, Math.Max(TreeWithSceneDeadlineMs, (long)Math.Ceiling(Math.Max(0, waitedMs)) + TreeMinWithSceneMs));
        /// <summary>
        /// From the request, when the capture also reads the 3D scene: the main thread stops reading it. The scene starts when the tree is
        /// done or at <see cref="TreeWithSceneDeadlineMs"/>, and has until this deadline.
        /// </summary>
        public const long SceneReadDeadlineMs = 290;
        /// <summary>From the request: the worker stops converting the scene, which leaves the rest of the write window to the tree.</summary>
        public const long SceneBuildDeadlineMs = 340;
        /// <summary>From the request: the worker stops writing nodes (the JSON says it is truncated).</summary>
        public const long WriteDeadlineMs = 370;
        /// <summary>From the request: a capture that has not replied is answered null, still inside the SDK's 500 ms (a late reply is ignored by it).</summary>
        public const long ReplyDeadlineMs = 400;
        /// <summary>The main thread spends at most this share of one frame per frame on the snapshot (the product limit for plugin work is 5%).</summary>
        public const double FrameShare = 0.05;

        /// <summary>A snapshot this small is written and answered inside the request when the caller may (see <see cref="ManagedViewCaptureEngine.Submit"/>).</summary>
        public const int InlineMaxNodes = 48;

        /// <summary>The longest one frame's snapshot slice, in ms, at <paramref name="refreshHz"/> (60 Hz: 0.83 ms; unknown: as 60).</summary>
        public static double SliceMs(double refreshHz)
        {
            if (!(refreshHz >= 1.0) || double.IsInfinity(refreshHz)) refreshHz = 60.0;
            return 1000.0 / refreshHz * FrameShare;
        }

        static int _blockingNativeCalls;

        /// <summary>
        /// True while Unity's main thread is inside a native call that the SDK completes synchronously (a logged exception):
        /// the SDK then waits for the reply on that very thread, which would be waiting for the main thread. It is answered null
        /// at once instead, and the report carries the native tree only.
        /// </summary>
        public static bool IsMainThreadInBlockingNativeCall => System.Threading.Volatile.Read(ref _blockingNativeCalls) > 0;

        /// <summary>Call on Unity's main thread before such a native call; pair with <see cref="ExitBlockingNativeCall"/> in a finally.</summary>
        public static void EnterBlockingNativeCall() => System.Threading.Interlocked.Increment(ref _blockingNativeCalls);

        public static void ExitBlockingNativeCall() => System.Threading.Interlocked.Decrement(ref _blockingNativeCalls);

        /// <summary>True when the request waited too long for the main thread for its answer to still count.</summary>
        public static bool IsStale(long askedAtMs, long nowMs) => nowMs - askedAtMs > MaxQueueDelayMs;

        /// <summary>The first call of <see cref="Reply"/> reaches <paramref name="reply"/>; later ones are ignored.</summary>
        public sealed class Once
        {
            readonly Action<string> _reply;
            int _done;

            public Once(Action<string> reply) { _reply = reply; }

            public bool Reply(string json)
            {
                if (_reply == null || System.Threading.Interlocked.Exchange(ref _done, 1) != 0) return false;
                _reply(json);
                return true;
            }
        }
    }
}
