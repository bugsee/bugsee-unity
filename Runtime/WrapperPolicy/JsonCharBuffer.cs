using System;

namespace Bugsee.WrapperPolicy
{
    /// <summary>
    /// The characters of one JSON document while it is written: one array that grows, and the pieces a writer of many small values
    /// needs (a quoted literal, a whole number, a rounded decimal) appended in place. It is what the managed view reply is written into
    /// instead of a <c>StringBuilder</c>: the builder keeps its text in chunks that only <c>ToString</c> can read, so a second reader
    /// (the reply timer, which answers with the finished tree while the 3D scene is still being written) needed a copy of the whole
    /// text, and a builder cannot be kept for the next capture without it reallocating. Here the text so far is the array itself, an
    /// array that is big enough is used again (<see cref="ManagedViewBuffers"/>), and nothing is allocated per value.
    /// Not thread-safe: one writer. Another thread may read the characters below a length the writer has published and no longer
    /// changes (see <see cref="ManagedViewJsonPrefix"/>).
    /// </summary>
    public sealed class JsonCharBuffer
    {
        /// <summary>The <see cref="ManagedViewBuffers"/> generation this was taken in (kept only when it comes back in the same one).</summary>
        internal int PoolGeneration;

        /// <summary>The smallest array a buffer holds.</summary>
        public const int MinCapacity = 256;

        char[] _chars;
        int _length;

        public JsonCharBuffer(int capacity = MinCapacity)
        {
            _chars = new char[capacity < MinCapacity ? MinCapacity : capacity];
        }

        /// <summary>Characters written. Setting it to less drops the tail (a row that did not fit); it cannot be set beyond what was written.</summary>
        public int Length
        {
            get => _length;
            set
            {
                if (value < 0 || value > _length) throw new ArgumentOutOfRangeException(nameof(value));
                _length = value;
            }
        }

        /// <summary>Characters the array holds without growing.</summary>
        public int Capacity => _chars.Length;

        /// <summary>
        /// The array the text is in now. It is replaced when the text outgrows it; the one it replaces keeps what it held, so a reader
        /// that took the array and a length keeps a stable text while the writer goes on.
        /// </summary>
        public char[] Chars => _chars;

        public char this[int index] => index < _length ? _chars[index] : throw new ArgumentOutOfRangeException(nameof(index));

        public void Clear() => _length = 0;

        /// <summary>Empties the buffer and zeroes its whole array: nothing of the text it held can be read out of it afterwards.</summary>
        public void Wipe()
        {
            Array.Clear(_chars, 0, _chars.Length);
            _length = 0;
        }

        /// <summary>Makes room for <paramref name="capacity"/> characters in total, so the writes up to there do not grow the array.</summary>
        public void EnsureCapacity(int capacity)
        {
            if (capacity > _chars.Length) Grow(capacity, exact: true);
        }

        public JsonCharBuffer Append(char c)
        {
            if (_length == _chars.Length) Grow(_length + 1, exact: false);
            _chars[_length++] = c;
            return this;
        }

        public JsonCharBuffer Append(string s)
        {
            if (string.IsNullOrEmpty(s)) return this;
            var end = _length + s.Length;
            if (end > _chars.Length) Grow(end, exact: false);
            s.CopyTo(0, _chars, _length, s.Length);
            _length = end;
            return this;
        }

        /// <summary>Appends <paramref name="count"/> characters of <paramref name="source"/> from <paramref name="start"/>.</summary>
        public JsonCharBuffer Append(char[] source, int start, int count)
        {
            if (count <= 0) return this;
            var end = _length + count;
            if (end > _chars.Length) Grow(end, exact: false);
            Array.Copy(source, start, _chars, _length, count);
            _length = end;
            return this;
        }

        /// <summary>
        /// Appends the JSON string literal of <paramref name="s"/>, quotes included, or <c>null</c>: the characters
        /// <see cref="JsonWire.String"/> returns (the tests compare the two for every character and for the surrogate cases).
        /// </summary>
        public JsonCharBuffer AppendQuoted(string s)
        {
            if (s == null) return Append("null");
            Append('"');
            AppendEscaped(s);
            return Append('"');
        }

        /// <summary>
        /// Appends <paramref name="s"/> as the inside of a JSON string literal (no quotes; nothing for null). A list written as one literal
        /// is its parts and the separators appended one after another: the escape of a character depends on its neighbour only inside a
        /// surrogate pair, and a separator between two parts keeps them from forming one.
        /// </summary>
        public JsonCharBuffer AppendEscaped(string s)
        {
            if (string.IsNullOrEmpty(s)) return this;
            var n = s.Length;
            var i = 0;
            for (; i < n; i++)
            {
                var c = s[i];
                if (c < 0x20 || c == '"' || c == '\\' || char.IsSurrogate(c)) break;
            }

            if (i == n) return Append(s); // nothing to escape (a type name, an id): one copy

            if (_length + n > _chars.Length) Grow(_length + n, exact: false);
            s.CopyTo(0, _chars, _length, i);
            _length += i;
            for (; i < n; i++)
            {
                var c = s[i];
                switch (c)
                {
                    case '\\': Append('\\').Append('\\'); break;
                    case '"': Append('\\').Append('"'); break;
                    case '\n': Append('\\').Append('n'); break;
                    case '\r': Append('\\').Append('r'); break;
                    case '\t': Append('\\').Append('t'); break;
                    case '\b': Append('\\').Append('b'); break;
                    case '\f': Append('\\').Append('f'); break;
                    default:
                        if (c < 0x20) AppendUnicodeEscape(c);
                        else if (char.IsHighSurrogate(c) && i + 1 < n && char.IsLowSurrogate(s[i + 1])) Append(c).Append(s[++i]); // a valid pair is passed through
                        else if (char.IsSurrogate(c)) AppendUnicodeEscape(c); // unpaired: UTF-8 conversion at the native boundary would corrupt it
                        else Append(c);
                        break;
                }
            }

            return this;
        }

        // \u and four lowercase hex digits, as ((int)c).ToString("x4") writes them.
        void AppendUnicodeEscape(char c)
        {
            Append('\\').Append('u');
            for (var shift = 12; shift >= 0; shift -= 4)
            {
                var digit = (c >> shift) & 0xf;
                Append((char)(digit < 10 ? '0' + digit : 'a' + digit - 10));
            }
        }

        /// <summary>Appends the decimal digits of a whole number, as <c>ToString(CultureInfo.InvariantCulture)</c> writes them.</summary>
        public JsonCharBuffer AppendWhole(long value)
        {
            // (the magnitude as unsigned: long.MinValue has no positive counterpart)
            var magnitude = value < 0 ? (ulong)(-(value + 1)) + 1UL : (ulong)value;
            var digits = 1;
            for (var rest = magnitude; rest >= 10; rest /= 10) digits++;
            var end = _length + digits + (value < 0 ? 1 : 0);
            if (end > _chars.Length) Grow(end, exact: false);
            if (value < 0) _chars[_length] = '-';
            for (var at = end - 1; digits > 0; digits--, at--)
            {
                _chars[at] = (char)('0' + (int)(magnitude % 10));
                magnitude /= 10;
            }

            _length = end;
            return this;
        }

        static readonly double[] PowersOfTen = { 1, 10, 100, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9 };

        /// <summary>The largest count of units of the last decimal place <see cref="TryAppendDecimal"/> writes by hand.</summary>
        public const double MaxHandWrittenUnits = 1e14;

        /// <summary>
        /// Appends <paramref name="rounded"/>, a value already rounded to <paramref name="places"/> decimal places (0 to 9) with
        /// <c>Math.Round</c>, as the format <c>"0.###"</c> (that many <c>#</c>) writes it under the invariant culture, with <c>-0</c>
        /// written as <c>0</c>: the whole part, then the decimals without trailing zeros. The digits are taken from the value times ten
        /// to the places, which is a whole number but for the last bit. False, and nothing appended, when that number is
        /// <see cref="MaxHandWrittenUnits"/> or more (or not a number): the caller formats those few (a double carries 15 to 17
        /// digits; below the limit the two agree in every digit, which the tests check against the format).
        /// </summary>
        public bool TryAppendDecimal(double rounded, int places)
        {
            if (places < 0 || places >= PowersOfTen.Length) return false;
            var scale = PowersOfTen[places];
            var scaled = Math.Abs(rounded) * scale;
            if (!(scaled < MaxHandWrittenUnits)) return false;
            var units = (long)Math.Round(scaled);
            if (units == 0) { Append('0'); return true; }
            if (rounded < 0) Append('-');
            var unit = (long)scale;
            AppendWhole(units / unit);
            var fraction = units % unit;
            if (fraction == 0) return true;
            Append('.');
            // The decimals with their leading zeros and without the trailing ones.
            for (var place = unit / 10; fraction != 0; place /= 10)
            {
                Append((char)('0' + (int)(fraction / place)));
                fraction %= place;
            }

            return true;
        }

        public override string ToString() => new string(_chars, 0, _length);

        void Grow(int needed, bool exact)
        {
            var capacity = needed;
            if (!exact)
            {
                // Half as much again: a reply that outgrows the size it was given (see ManagedViewSnapshotJson.EstimateChars) is copied a few times, not once per row.
                var more = (long)_chars.Length + _chars.Length / 2;
                if (more > int.MaxValue) more = int.MaxValue;
                if (more > capacity) capacity = (int)more;
            }

            var grown = new char[capacity];
            Array.Copy(_chars, 0, grown, 0, _length);
            _chars = grown;
        }
    }

    /// <summary>
    /// The start of a JSON object that its writer has finished and no longer changes, while it goes on appending after it: the array
    /// the text was in when it was published and how much of it belongs to the prefix. <see cref="Close"/> may be called from another thread.
    /// </summary>
    public sealed class ManagedViewJsonPrefix
    {
        readonly char[] _chars;
        readonly int _length;

        public ManagedViewJsonPrefix(char[] chars, int length)
        {
            _chars = chars;
            _length = length;
        }

        public int Length => _length;

        /// <summary>
        /// The prefix closed with <c>}</c>: the object as it stood when it was published. Two copies (an array of the right length, then
        /// the string: there is no way to build a string from two pieces in one under both API profiles); it runs only when the reply
        /// timer has to answer before the scene is written.
        /// </summary>
        public string Close()
        {
            var closed = new char[_length + 1];
            Array.Copy(_chars, 0, closed, 0, _length);
            closed[_length] = '}';
            return new string(closed);
        }
    }
}
