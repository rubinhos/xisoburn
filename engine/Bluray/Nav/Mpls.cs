// SPDX-License-Identifier: LGPL-2.1-or-later
// BDMV/PLAYLIST/*.mpls: port of the parts of libbluray src/libbluray/bdnav/mpls_parse.c that the title
// list needs (header, play items with their clips, angles and stream number table, and the marks).
// Sub paths are counted, not parsed, and the extension data is not read: _pl_cmp's ext_sub_count is
// therefore always 0 here.
// Copyright (C) 2009-2010 John Stebbins, (C) 2012-2017 Petri Hintukainen, LGPL-2.1-or-later.

using System;
using System.Collections.Generic;
using System.IO;

namespace xISOBurn.Bluray.Nav
{
    /// <summary>An entry of the stream number table (MPLS_STREAM).</summary>
    internal sealed class MplsStream
    {
        public int StreamType, Pid, SubpathId, SubclipId;
        public int CodingType, Format, Rate, CharCode, ColorSpace;
        public string Lang = "";

        /// <summary>_stream_cmp == 0.</summary>
        public bool SameAs(MplsStream o)
        {
            return StreamType == o.StreamType && CodingType == o.CodingType && Pid == o.Pid && SubpathId == o.SubpathId &&
                   SubclipId == o.SubclipId && Format == o.Format && Rate == o.Rate && CharCode == o.CharCode &&
                   ColorSpace == o.ColorSpace && Lang == o.Lang;
        }
    }

    /// <summary>Stream number table of a play item (MPLS_STN).</summary>
    internal sealed class MplsStn
    {
        public int NumVideo, NumAudio, NumPg, NumIg, NumSecondaryAudio, NumSecondaryVideo, NumPipPg, NumDv;
        public readonly List<MplsStream> Video = new List<MplsStream>(), Audio = new List<MplsStream>(),
            Pg = new List<MplsStream>(), Ig = new List<MplsStream>(), SecondaryAudio = new List<MplsStream>(),
            SecondaryVideo = new List<MplsStream>(), Dv = new List<MplsStream>();
    }

    internal sealed class MplsPlayItem
    {
        /// <summary>Clip of each angle ("00802"); [0] is the main one.</summary>
        public readonly List<string> Clips = new List<string>();
        public uint InTime, OutTime;   // 45 kHz ticks
        public int AngleCount = 1;
        public MplsStn Stn = new MplsStn();
        public string ClipId { get { return Clips.Count > 0 ? Clips[0] : ""; } }
    }

    internal sealed class MplsMark
    {
        public int MarkType, PlayItemRef, EntryEsPid;
        public uint Time, Duration;
    }

    internal sealed class Mpls
    {
        public const int MarkEntry = 0x01, MarkLink = 0x02;

        public readonly List<MplsPlayItem> PlayItems = new List<MplsPlayItem>();
        public readonly List<MplsMark> Marks = new List<MplsMark>();
        public int SubCount;

        /// <summary>_pl_duration: sum of out - in of the play items, in 45 kHz ticks (uint32 arithmetic, as in C).</summary>
        public uint Duration
        {
            get
            {
                uint d = 0;
                foreach (var pi in PlayItems) d = unchecked(d + (pi.OutTime - pi.InTime));
                return d;
            }
        }

        /// <summary>_pl_chapter_count: the entry marks.</summary>
        public int Chapters
        {
            get
            {
                int n = 0;
                foreach (var m in Marks) if (m.MarkType == MarkEntry) n++;
                return n;
            }
        }

        public int Angles
        {
            get
            {
                int n = 1;
                foreach (var pi in PlayItems) n = Math.Max(n, pi.AngleCount);
                return n;
            }
        }

        private static readonly string[] Versions = { "0100", "0200", "0240", "0300" };

        /// <summary>Parses an .mpls file; null with the reason if it is not one or is damaged.</summary>
        public static Mpls Parse(byte[] data, out string error)
        {
            error = null;
            try
            {
                var bs = new BitReader(data);
                // bdmv_parse_header: "MPLS" and a known version
                if (data.Length < 8 || bs.ReadString(4) != "MPLS") { error = "not an MPLS file"; return null; }
                string ver = bs.ReadString(4);
                if (Array.IndexOf(Versions, ver) < 0) { error = "unsupported version " + ver; return null; }
                if (bs.BitsLeft < 5 * 32 + 160) { error = "unexpected end of file"; return null; }
                long listPos = bs.Read(32), markPos = bs.Read(32);

                var pl = new Mpls();
                ParsePlaylist(bs, listPos, pl);
                ParseMarks(bs, markPos, pl);
                return pl;
            }
            catch (EndOfStreamException ex)
            {
                error = ex.Message;
                return null;
            }
        }

        private static void ParsePlaylist(BitReader bs, long listPos, Mpls pl)
        {
            bs.SeekByte(listPos);
            long len = bs.Read(32);
            if (bs.BitsLeft < len * 8) throw new EndOfStreamException("playlist past the end of the file");
            bs.Skip(16);
            int listCount = (int)bs.Read(16);
            pl.SubCount = (int)bs.Read(16);
            for (int i = 0; i < listCount; i++) pl.PlayItems.Add(ParsePlayItem(bs));
        }

        private static MplsPlayItem ParsePlayItem(BitReader bs)
        {
            int len = (int)bs.Read(16);
            long pos = bs.BytePos;
            if (len < 18) throw new EndOfStreamException("invalid play item length " + len);
            if (bs.BitsLeft / 8 < len) throw new EndOfStreamException("play item past the end of the file");

            var pi = new MplsPlayItem();
            string clip = bs.ReadString(5);
            bs.ReadString(4);                 // codec identifier, "M2TS" (or "FMTS")
            bs.Skip(11);
            bool multiAngle = bs.Read(1) != 0;
            bs.Read(4);                       // connection condition
            bs.Read(8);                       // STC id
            pi.InTime = bs.Read(32);
            pi.OutTime = bs.Read(32);
            bs.Skip(64);                      // user operation mask
            bs.Skip(8);                       // random access flag, reserved
            bs.Skip(8 + 16);                  // still mode, still time
            pi.Clips.Add(clip);
            if (multiAngle)
            {
                pi.AngleCount = Math.Max(1, (int)bs.Read(8));
                bs.Skip(8);                   // reserved, different audio, seamless angle
                for (int a = 1; a < pi.AngleCount; a++)
                {
                    pi.Clips.Add(bs.ReadString(5));
                    bs.ReadString(4);
                    bs.Read(8);
                }
            }
            ParseStn(bs, pi.Stn);
            bs.SeekByte(pos + len);
            return pi;
        }

        private static void ParseStn(BitReader bs, MplsStn stn)
        {
            int len = (int)bs.Read(16);
            long pos = bs.BytePos;
            bs.Skip(16);
            stn.NumVideo = (int)bs.Read(8);
            stn.NumAudio = (int)bs.Read(8);
            stn.NumPg = (int)bs.Read(8);
            stn.NumIg = (int)bs.Read(8);
            stn.NumSecondaryAudio = (int)bs.Read(8);
            stn.NumSecondaryVideo = (int)bs.Read(8);
            stn.NumPipPg = (int)bs.Read(8);
            stn.NumDv = (int)bs.Read(8);
            bs.Skip(32);

            for (int i = 0; i < stn.NumVideo; i++) stn.Video.Add(ParseStream(bs));
            for (int i = 0; i < stn.NumAudio; i++) stn.Audio.Add(ParseStream(bs));
            for (int i = 0; i < stn.NumPg + stn.NumPipPg; i++) stn.Pg.Add(ParseStream(bs));
            for (int i = 0; i < stn.NumIg; i++) stn.Ig.Add(ParseStream(bs));
            for (int i = 0; i < stn.NumSecondaryAudio; i++)
            {
                stn.SecondaryAudio.Add(ParseStream(bs));
                SkipRefs(bs);                 // primary audio references
            }
            for (int i = 0; i < stn.NumSecondaryVideo; i++)
            {
                stn.SecondaryVideo.Add(ParseStream(bs));
                SkipRefs(bs);                 // secondary audio references
                SkipRefs(bs);                 // PiP PG references
            }
            for (int i = 0; i < stn.NumDv; i++) stn.Dv.Add(ParseStream(bs));
            bs.SeekByte(pos + len);
        }

        /// <summary>A count byte, a reserved byte, the 1-byte references, padded to an even count.</summary>
        private static void SkipRefs(BitReader bs)
        {
            int n = (int)bs.Read(8);
            bs.Skip(8);
            bs.Skip(8L * (n + (n % 2)));
        }

        private static MplsStream ParseStream(BitReader bs)
        {
            var s = new MplsStream();
            int len = (int)bs.Read(8);
            long pos = bs.BytePos;
            s.StreamType = (int)bs.Read(8);
            switch (s.StreamType)
            {
                case 1:
                    s.Pid = (int)bs.Read(16);
                    break;
                case 2:
                    s.SubpathId = (int)bs.Read(8);
                    s.SubclipId = (int)bs.Read(8);
                    s.Pid = (int)bs.Read(16);
                    break;
                case 3:
                case 4:
                    s.SubpathId = (int)bs.Read(8);
                    s.Pid = (int)bs.Read(16);
                    break;
            }
            bs.SeekByte(pos + len);

            len = (int)bs.Read(8);
            pos = bs.BytePos;
            s.CodingType = (int)bs.Read(8);
            switch (s.CodingType)
            {
                case 0x01: case 0x02: case 0xea: case 0x1b: case 0x24:
                    s.Format = (int)bs.Read(4);
                    s.Rate = (int)bs.Read(4);
                    if (s.CodingType == 0x24)
                    {
                        bs.Read(4);                       // dynamic range type
                        s.ColorSpace = (int)bs.Read(4);
                    }
                    break;
                case 0x03: case 0x04: case 0x80: case 0x81: case 0x82: case 0x83: case 0x84: case 0x85: case 0x86:
                case 0xa1: case 0xa2:
                    s.Format = (int)bs.Read(4);
                    s.Rate = (int)bs.Read(4);
                    s.Lang = bs.ReadString(3);
                    break;
                case 0x90: case 0x91:
                    s.Lang = bs.ReadString(3);
                    break;
                case 0x92:
                    s.CharCode = (int)bs.Read(8);
                    s.Lang = bs.ReadString(3);
                    break;
            }
            bs.SeekByte(pos + len);
            return s;
        }

        private static void ParseMarks(BitReader bs, long markPos, Mpls pl)
        {
            bs.SeekByte(markPos);
            long len = bs.Read(32);
            if (bs.BitsLeft / 8 < len) throw new EndOfStreamException("marks past the end of the file");
            int count = (int)bs.Read(16);
            if (bs.BitsLeft / (8 * 14) < count) throw new EndOfStreamException("marks past the end of the file");
            for (int i = 0; i < count; i++)
            {
                bs.Skip(8);
                pl.Marks.Add(new MplsMark
                {
                    MarkType = (int)bs.Read(8),
                    PlayItemRef = (int)bs.Read(16),
                    Time = bs.Read(32),
                    EntryEsPid = (int)bs.Read(16),
                    Duration = bs.Read(32),
                });
            }
        }
    }
}
