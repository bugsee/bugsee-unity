using System;
using System.Globalization;

namespace Bugsee.WrapperPolicy
{
    /// <summary>
    /// Writes the <c>scene</c> value of the managed view hierarchy (specs: sdk/viewtree-scene, version 1). The tree is written first and
    /// the scene is best effort: the limits here (object count, characters, a deadline) stop the objects early and the document says
    /// so (<c>truncated</c>, or <c>skipped</c> when none was written), so a scene never costs the tree its reply.
    /// </summary>
    public static class ManagedViewSceneJson
    {
        /// <summary>Objects per reply. About 0.7 MB of JSON at the size of a typical row (the spec's open question on limits).</summary>
        public const int DefaultMaxObjects = 5000;
        /// <summary>Characters the scene may add to the reply; the whole <c>managed</c> document crosses the native bridge as one string.</summary>
        public const int DefaultMaxChars = 1000000;

        const int ReserveChars = 600; // a row (about 250) and the footer (about 200), checked before the row is written
        const int FooterChars = 300;  // the closing counts, checked on the row as written
        public const int Version = 1;
        public const string SelectionVisible = "visible";

        /// <summary>Appends <c>"scene":{...}</c> (with its leading comma) to <paramref name="sb"/>.</summary>
        /// <param name="expired">Asked every 64 objects; once true the remaining objects are left out.</param>
        /// <param name="formatted">
        /// The reference way of writing the values: every number through <see cref="Num"/> and every id through
        /// <see cref="JsonWire.String"/>, a string each, as the scene was first written. The default appends the same characters one by
        /// one (<see cref="AppendNum"/>): a scene of 5000 objects is about 60,000 numbers, and their strings were most of what the scene
        /// block allocated and most of the time it took to write on a slow phone.
        /// </param>
        /// <returns>False when the scene's own header and cameras do not fit <paramref name="maxChars"/>: nothing is written then.</returns>
        public static bool Write(
            JsonCharBuffer sb, ManagedViewSceneDocument doc, int maxObjects, int maxChars, Func<bool> expired,
            out int sent, out bool truncated, bool formatted = false)
        {
            sent = 0;
            truncated = false;
            var start = sb.Length;
            sb.Append(",\"scene\":{\"version\":");
            Int(sb, Version, formatted);
            sb.Append(",\"selection\":\"").Append(SelectionVisible).Append('"');
            if (doc.Frame >= 0) { sb.Append(",\"frame\":"); Int(sb, doc.Frame, formatted); }
            if (doc.TimeScale >= 0f && !float.IsInfinity(doc.TimeScale) && !float.IsNaN(doc.TimeScale))
            {
                sb.Append(",\"time_scale\":");
                Number(sb, doc.TimeScale, 4, false, formatted);
            }

            WriteLayerNames(sb, doc.LayerNames, formatted);

            sb.Append(",\"cameras\":[");
            for (var i = 0; i < doc.Cameras.Count; i++)
            {
                if (i > 0) sb.Append(',');
                WriteCamera(sb, doc.Cameras[i], formatted);
            }

            sb.Append("],\"objects\":[");
            if (sb.Length - start > maxChars - ReserveChars)
            {
                // The header and the cameras alone fill the cap: no scene rather than an oversized one.
                sb.Length = start;
                return false;
            }

            var limit = Math.Min(maxObjects, doc.Objects.Count);
            var budgetEnd = start + maxChars;
            var cutBySize = false;
            for (var i = 0; i < limit; i++)
            {
                if ((i & 63) == 63 && expired != null && expired()) break;
                // Room for this row and the closing counts: the cap holds for the whole scene, not only for what was written before the check.
                if (sb.Length > budgetEnd - ReserveChars) { cutBySize = true; break; }
                var rowStart = sb.Length;
                if (sent > 0) sb.Append(',');
                WriteObject(sb, doc.Objects[i], formatted);
                // The row as written, not as estimated: it must leave room for the closing counts.
                if (sb.Length - start > maxChars - FooterChars) { sb.Length = rowStart; cutBySize = true; break; }
                sent++;
            }

            sb.Append(']');
            if (doc.Seen >= 0) { sb.Append(",\"objects_seen\":"); Int(sb, doc.Seen, formatted); }
            var qualified = doc.Qualified;
            if (qualified >= 0 && qualified < sent) qualified = sent; // never fewer than were written
            if (qualified >= 0) { sb.Append(",\"objects_qualified\":"); Int(sb, qualified, formatted); }
            sb.Append(",\"objects_sent\":");
            Int(sb, sent, formatted);
            // Incomplete (the read stopped before it had looked at everything): fewer objects than there are, count unknown.
            truncated = (qualified >= 0 && sent < qualified) || (doc.Incomplete && sent > 0) || (qualified < 0 && cutBySize);
            if (truncated) sb.Append(",\"truncated\":true");

            string skipped = doc.Skipped;
            if (skipped == null && sent == 0 && (truncated || doc.Incomplete))
                skipped = cutBySize ? ManagedViewSceneSnapshot.SkippedSizeBudget : ManagedViewSceneSnapshot.SkippedTimeBudget;
            if (skipped != null && sent == 0) { sb.Append(",\"skipped\":"); Text(sb, skipped, formatted); }
            sb.Append('}');
            return true;
        }

        static void WriteLayerNames(JsonCharBuffer sb, string[] names, bool formatted)
        {
            if (names == null) return;
            var any = false;
            for (var i = 0; i < names.Length && i < 32; i++)
            {
                if (string.IsNullOrEmpty(names[i])) continue;
                sb.Append(any ? "," : ",\"layer_names\":{");
                any = true;
                sb.Append('"');
                Int(sb, i, formatted);
                sb.Append("\":");
                Text(sb, names[i], formatted);
            }

            if (any) sb.Append('}');
        }

        static void WriteCamera(JsonCharBuffer sb, SceneCameraDoc c, bool formatted)
        {
            sb.Append("{\"id\":");
            Id(sb, c.Id, formatted);
            sb.Append(",\"position\":[");
            Number(sb, c.PX, 3, true, formatted); sb.Append(',');
            Number(sb, c.PY, 3, true, formatted); sb.Append(',');
            Number(sb, c.PZ, 3, true, formatted); sb.Append(']');
            if (!ManagedViewSceneBuilder.IsIdentity(c.QX, c.QY, c.QZ, c.QW)) Quaternion(sb, c.QX, c.QY, c.QZ, c.QW, formatted);
            if (c.Orthographic)
            {
                sb.Append(",\"projection\":\"orthographic\",\"ortho_height\":");
                Number(sb, c.OrthoHeight, 3, true, formatted);
            }
            else
            {
                sb.Append(",\"projection\":\"perspective\",\"fov_y\":");
                Number(sb, c.FovY, 3, true, formatted);
            }

            sb.Append(",\"aspect\":");
            Number(sb, c.Aspect, 4, false, formatted);
            sb.Append(",\"near\":");
            Number(sb, c.Near, 3, true, formatted);
            sb.Append(",\"far\":");
            Number(sb, c.Far, 3, true, formatted);
            if (!(c.VX == 0 && c.VY == 0 && c.VW == 1 && c.VH == 1))
            {
                sb.Append(",\"viewport\":[");
                Number(sb, c.VX, 4, false, formatted); sb.Append(',');
                Number(sb, c.VY, 4, false, formatted); sb.Append(',');
                Number(sb, c.VW, 4, false, formatted); sb.Append(',');
                Number(sb, c.VH, 4, false, formatted); sb.Append(']');
            }

            sb.Append(",\"order\":");
            Int(sb, c.Order, formatted);
            if (c.Main) sb.Append(",\"main\":true");
            sb.Append(",\"target\":\"").Append(c.RendersToTexture ? "texture" : "screen").Append('"');
            if (c.ProjectionMatrix != null)
            {
                sb.Append(",\"projection_matrix\":[");
                for (var i = 0; i < 16; i++)
                {
                    if (i > 0) sb.Append(',');
                    Number(sb, c.ProjectionMatrix[i], 6, false, formatted);
                }

                sb.Append(']');
            }

            sb.Append('}');
        }

        static void WriteObject(JsonCharBuffer sb, SceneObjectDoc o, bool formatted)
        {
            sb.Append("{\"id\":");
            Id(sb, o.Id, formatted);
            if (o.Kind != SceneObjectKind.Other) sb.Append(",\"kind\":\"").Append(KindName(o.Kind)).Append('"');
            sb.Append(",\"center\":[");
            Number(sb, o.CX, 3, true, formatted); sb.Append(',');
            Number(sb, o.CY, 3, true, formatted); sb.Append(',');
            Number(sb, o.CZ, 3, true, formatted); sb.Append(']');
            if (!ManagedViewSceneBuilder.IsIdentity(o.QX, o.QY, o.QZ, o.QW)) Quaternion(sb, o.QX, o.QY, o.QZ, o.QW, formatted);
            sb.Append(",\"size\":[");
            Number(sb, o.SX, 3, true, formatted); sb.Append(',');
            Number(sb, o.SY, 3, true, formatted); sb.Append(',');
            Number(sb, o.SZ, 3, true, formatted); sb.Append(']');
            if (o.Camera != 0) { sb.Append(",\"camera\":"); Id(sb, o.Camera, formatted); }
            sb.Append(",\"visible\":true");
            if (o.Layer > 0) { sb.Append(",\"layer\":"); Int(sb, o.Layer, formatted); }
            sb.Append('}');
        }

        static void Quaternion(JsonCharBuffer sb, double x, double y, double z, double w, bool formatted)
        {
            sb.Append(",\"rotation\":[");
            Number(sb, x, 5, false, formatted); sb.Append(',');
            Number(sb, y, 5, false, formatted); sb.Append(',');
            Number(sb, z, 5, false, formatted); sb.Append(',');
            Number(sb, w, 5, false, formatted); sb.Append(']');
        }

        // The four kinds of value, each in the two ways (Write's `formatted`).
        static void Number(JsonCharBuffer sb, double v, int decimals, bool significant, bool formatted)
        {
            if (formatted) sb.Append(Num(v, decimals, significant));
            else AppendNum(sb, v, decimals, significant);
        }

        static void Int(JsonCharBuffer sb, int value, bool formatted)
        {
            if (formatted) sb.Append(value.ToString(CultureInfo.InvariantCulture));
            else sb.AppendWhole(value);
        }

        static void Id(JsonCharBuffer sb, int id, bool formatted)
        {
            if (formatted) sb.Append(JsonWire.String(id.ToString(CultureInfo.InvariantCulture)));
            else sb.Append('"').AppendWhole(id).Append('"');
        }

        static void Text(JsonCharBuffer sb, string text, bool formatted)
        {
            if (formatted) sb.Append(JsonWire.String(text));
            else sb.AppendQuoted(text);
        }

        static string KindName(SceneObjectKind kind)
        {
            switch (kind)
            {
                case SceneObjectKind.Mesh: return "mesh";
                case SceneObjectKind.Skinned: return "skinned";
                case SceneObjectKind.Sprite: return "sprite";
                case SceneObjectKind.Particles: return "particles";
                case SceneObjectKind.Line: return "line";
                case SceneObjectKind.Tilemap: return "tilemap";
                case SceneObjectKind.Ui: return "ui";
                default: return "other";
            }
        }

        static readonly string[] Formats = BuildFormats();

        static string[] BuildFormats()
        {
            var f = new string[10];
            for (var i = 0; i < f.Length; i++) f[i] = i == 0 ? "0" : "0." + new string('#', i);
            return f;
        }

        // Invariant decimal point (never the device's comma). `decimals` is the floor of places, and with `significant` a value below 1 keeps
        // five significant digits instead when that is finer (the spec's precision rule for positions and sizes), up to 9 places.
        internal static string Num(double v, int decimals, bool significant = true)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return "0";
            var places = Places(v, decimals, significant);
            var text = Math.Round(v, places).ToString(Formats[places], CultureInfo.InvariantCulture);
            return text == "-0" ? "0" : text;
        }

        static int Places(double v, int decimals, bool significant)
        {
            var places = decimals;
            var a = Math.Abs(v);
            if (significant && a > 0 && a < 1)
            {
                var needed = 4 - (int)Math.Floor(Math.Log10(a));
                if (needed > places) places = needed;
            }

            return places > 9 ? 9 : places;
        }

        /// <summary>
        /// Appends the characters <see cref="Num"/> returns, without the string: the value is rounded the same way and written by
        /// <see cref="JsonCharBuffer.TryAppendDecimal"/>; a value too large for that (a coordinate beyond ten million units) is
        /// formatted as before.
        /// </summary>
        internal static void AppendNum(JsonCharBuffer sb, double v, int decimals, bool significant = true)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) { sb.Append('0'); return; }
            var places = Places(v, decimals, significant);
            var rounded = Math.Round(v, places);
            if (sb.TryAppendDecimal(rounded, places)) return;
            var text = rounded.ToString(Formats[places], CultureInfo.InvariantCulture);
            sb.Append(text == "-0" ? "0" : text);
        }
    }
}
