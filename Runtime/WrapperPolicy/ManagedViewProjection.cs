using System;

namespace Bugsee.WrapperPolicy
{
    /// <summary>
    /// <c>Camera.WorldToScreenPoint</c> as plain arithmetic over matrices copied once per capture. Each call of the Unity method is a
    /// native call, and a node read 8 of them (one per box corner), which was the larger part of the main-thread cost of a node; with the
    /// matrices copied the projection is a few dozen multiplications. The result is the same pixel position (Unity screen pixels, origin
    /// bottom left) and the same "in front of the camera" test (<c>z</c> = distance along the view direction, positive in front).
    /// </summary>
    public sealed class ManagedViewProjection
    {
        const float Half = 0.5f;
        readonly float[] _viewProjection = new float[16]; // row-major: clip = M * (x, y, z, 1)
        readonly float[] _viewZ = new float[4];            // row 2 of the view matrix: view z = dot(row, (x, y, z, 1)); the camera looks down -z
        readonly float _pixelX, _pixelY, _pixelWidth, _pixelHeight;

        /// <param name="view">The camera's world-to-camera matrix, row-major (m00, m01, m02, m03, m10, ...).</param>
        /// <param name="projection">The camera's projection matrix, row-major.</param>
        /// <param name="pixelX">The camera's pixelRect: origin and size in screen pixels.</param>
        public ManagedViewProjection(float[] view, float[] projection, float pixelX, float pixelY, float pixelWidth, float pixelHeight)
        {
            if (view == null || view.Length != 16) throw new ArgumentException("a 4x4 matrix", nameof(view));
            if (projection == null || projection.Length != 16) throw new ArgumentException("a 4x4 matrix", nameof(projection));
            for (var r = 0; r < 4; r++)
            for (var c = 0; c < 4; c++)
            {
                var sum = 0f;
                for (var k = 0; k < 4; k++) sum += projection[r * 4 + k] * view[k * 4 + c];
                _viewProjection[r * 4 + c] = sum;
            }

            for (var c = 0; c < 4; c++) _viewZ[c] = view[2 * 4 + c];
            _pixelX = pixelX; _pixelY = pixelY; _pixelWidth = pixelWidth; _pixelHeight = pixelHeight;
        }

        /// <summary>
        /// False when the point is not in front of the camera, or the result is not a number (a degenerate matrix): the caller leaves
        /// the node without geometry, as with <c>!(z &gt; 0)</c> and NaN before.
        /// </summary>
        public bool TryProject(float x, float y, float z, out float screenX, out float screenY)
        {
            screenX = screenY = 0f;
            var depth = -(_viewZ[0] * x + _viewZ[1] * y + _viewZ[2] * z + _viewZ[3]);
            if (!(depth > 0f)) return false;
            var m = _viewProjection;
            var cx = m[0] * x + m[1] * y + m[2] * z + m[3];
            var cy = m[4] * x + m[5] * y + m[6] * z + m[7];
            var cw = m[12] * x + m[13] * y + m[14] * z + m[15];
            if (!(cw != 0f)) return false;
            var nx = cx / cw;
            var ny = cy / cw;
            if (float.IsNaN(nx) || float.IsNaN(ny)) return false;
            screenX = _pixelX + Half * (nx + 1f) * _pixelWidth;
            screenY = _pixelY + Half * (ny + 1f) * _pixelHeight;
            return true;
        }

        /// <summary>
        /// The screen box of the eight corners of a world-space box (centre plus or minus the extents): the smallest and largest
        /// <see cref="TryProject"/> result of the corners, corner for corner the same arithmetic, without a corner array or a call per
        /// corner. False when any corner is not in front of the camera or does not project to a number (the node gets no geometry).
        /// </summary>
        public bool TryProjectBox(
            float centerX, float centerY, float centerZ, float extentX, float extentY, float extentZ,
            out float minX, out float minY, out float maxX, out float maxY)
        {
            minX = minY = float.MaxValue;
            maxX = maxY = float.MinValue;
            var m = _viewProjection;
            var vz = _viewZ;
            float m0 = m[0], m1 = m[1], m2 = m[2], m3 = m[3], m4 = m[4], m5 = m[5], m6 = m[6], m7 = m[7];
            float m12 = m[12], m13 = m[13], m14 = m[14], m15 = m[15];
            float z0 = vz[0], z1 = vz[1], z2 = vz[2], z3 = vz[3];
            for (var k = 0; k < 8; k++)
            {
                // (the casts round to float where the old corner array did: a runtime that computes in a wider format gives the same bits)
                var x = (float)(centerX + ((k & 4) == 0 ? -1 : 1) * extentX);
                var y = (float)(centerY + ((k & 2) == 0 ? -1 : 1) * extentY);
                var z = (float)(centerZ + ((k & 1) == 0 ? -1 : 1) * extentZ);
                var depth = -(z0 * x + z1 * y + z2 * z + z3);
                if (!(depth > 0f)) return false;
                var cx = m0 * x + m1 * y + m2 * z + m3;
                var cy = m4 * x + m5 * y + m6 * z + m7;
                var cw = m12 * x + m13 * y + m14 * z + m15;
                if (!(cw != 0f)) return false;
                var nx = cx / cw;
                var ny = cy / cw;
                if (float.IsNaN(nx) || float.IsNaN(ny)) return false;
                var px = (float)(_pixelX + Half * (nx + 1f) * _pixelWidth);
                var py = (float)(_pixelY + Half * (ny + 1f) * _pixelHeight);
                if (float.IsNaN(px) || float.IsNaN(py)) return false;
                if (px < minX) minX = px;
                if (px > maxX) maxX = px;
                if (py < minY) minY = py;
                if (py > maxY) maxY = py;
            }

            return true;
        }
    }
}
