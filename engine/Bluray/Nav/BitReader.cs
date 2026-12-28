// SPDX-License-Identifier: LGPL-2.1-or-later
// Big-endian bit reader for the BDMV navigation files, the subset of libbluray src/util/bits.h the
// parsers in this folder need (read, skip, seek to a byte, fixed-length strings).
// Copyright (C) 2009-2010 John Stebbins, (C) 2012-2017 Petri Hintukainen, LGPL-2.1-or-later.

using System.IO;
using System.Text;

namespace xISOBurn.Bluray.Nav
{
    internal sealed class BitReader
    {
        private readonly byte[] _b;
        private long _bit;

        public BitReader(byte[] b) { _b = b; }

        public long BitsLeft { get { return (long)_b.Length * 8 - _bit; } }
        public long BytePos { get { return _bit >> 3; } }
        public int Length { get { return _b.Length; } }

        /// <summary>Reads n bits (0..32), most significant first. Throws past the end.</summary>
        public uint Read(int n)
        {
            if (n > BitsLeft) throw new EndOfStreamException("unexpected end of file");
            uint v = 0;
            for (int i = 0; i < n; i++, _bit++)
                v = (v << 1) | (uint)((_b[_bit >> 3] >> (7 - (int)(_bit & 7))) & 1);
            return v;
        }

        public void Skip(long n)
        {
            if (n > BitsLeft) throw new EndOfStreamException("unexpected end of file");
            _bit += n;
        }

        public void SeekByte(long pos)
        {
            if (pos < 0 || pos > _b.Length) throw new EndOfStreamException("seek past the end of the file");
            _bit = pos * 8;
        }

        public string ReadString(int bytes)
        {
            var sb = new StringBuilder(bytes);
            for (int i = 0; i < bytes; i++)
            {
                char c = (char)Read(8);
                if (c != '\0') sb.Append(c);
            }
            return sb.ToString();
        }
    }
}
