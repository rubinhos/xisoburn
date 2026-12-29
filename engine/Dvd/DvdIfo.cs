// SPDX-License-Identifier: GPL-2.0-or-later
// DVD-Video information files (VIDEO_TS.IFO, VTS_nn_0.IFO): the tables a copy needs, ported from
// libdvdread (src/ifo_read.c, src/dvdread/ifo_types.h; VideoLAN, GPL-2.0-or-later). Only what is used
// here is read: the title search pointers, the chapter (PTT) tables, the program chains with their
// cells, and where the menu and title VOBs lie. All offsets are big-endian, as on the disc.
using System;
using System.Collections.Generic;
using xISOBurn.Util;

namespace xISOBurn.Dvd
{
    /// <summary>A cell of a program chain: its sectors, relative to the start of its VOB set.</summary>
    internal sealed class DvdCell
    {
        public long First, Last;   // inclusive
    }

    /// <summary>A program chain (pgc_t): its length and cells.</summary>
    internal sealed class DvdPgc
    {
        public TimeSpan Duration;
        public int Programs;
        public readonly List<DvdCell> Cells = new List<DvdCell>();
    }

    /// <summary>An entry of the title search pointer table (title_info_t).</summary>
    internal sealed class DvdTitleEntry
    {
        public int Angles, Chapters, TitleSet, VtsTitle;
        public long TitleSetSector;
    }

    /// <summary>The parts of an IFO file (vmgi_mat_t / vtsi_mat_t and the tables they point to) used here.</summary>
    internal sealed class DvdIfo
    {
        public const int SectorSize = 2048;

        public bool IsVmg;
        /// <summary>Last sector of the whole VMG/VTS and of its information file, relative to the IFO start.</summary>
        public long LastSector, InfoLastSector;
        /// <summary>VMG: number of title sets; provider identifier.</summary>
        public int TitleSets;
        public string Provider = "";
        /// <summary>Start of the menu VOBs and (VTS) title VOBs, in sectors from the IFO start; 0 if absent.</summary>
        public long MenuVobs, TitleVobs;
        /// <summary>VMG: the titles (tt_srpt).</summary>
        public List<DvdTitleEntry> Titles = new List<DvdTitleEntry>();
        /// <summary>VTS: the chapters of each title of the set (vts_ptt_srpt): the program chain number of each chapter.</summary>
        public List<List<int>> TitlePgcns = new List<List<int>>();
        /// <summary>VTS: the title program chains (vts_pgcit), by number - 1.</summary>
        public List<DvdPgc> TitlePgcs = new List<DvdPgc>();
        /// <summary>The menu program chains (all languages) and the VMG's first-play chain.</summary>
        public List<DvdPgc> MenuPgcs = new List<DvdPgc>();

        /// <summary>
        /// Parses a whole IFO (or BUP) file. Returns null with a reason if the header is not a DVD-Video
        /// one; a damaged table is skipped (its list stays empty) and noted in 'warnings'.
        /// </summary>
        public static DvdIfo Parse(byte[] b, out string error, List<string> warnings = null)
        {
            error = null;
            if (b == null || b.Length < SectorSize) { error = "too short"; return null; }
            string id = Bytes.Ascii(b, 0, 12);
            var ifo = new DvdIfo();
            if (id == "DVDVIDEO-VMG") ifo.IsVmg = true;
            else if (id != "DVDVIDEO-VTS") { error = "not a DVD-Video information file (\"" + id.Trim('\0', ' ') + "\")"; return null; }

            ifo.LastSector = Bytes.BE32(b, 12);
            ifo.InfoLastSector = Bytes.BE32(b, 28);
            ifo.MenuVobs = Bytes.BE32(b, 192);
            if (ifo.IsVmg)
            {
                ifo.TitleSets = Bytes.BE16(b, 62);
                ifo.Provider = Bytes.Ascii(b, 64, 32).Trim('\0', ' ');
                Table(b, Bytes.BE32(b, 196), "title table", warnings, o => ifo.ParseTitles(b, o));
                Table(b, Bytes.BE32(b, 200), "menu table", warnings, o => ParsePgciUt(b, o, ifo.MenuPgcs));
                long fp = Bytes.BE32(b, 132);   // first_play_pgc, a byte offset
                if (fp > 0 && fp + 236 <= b.Length)
                {
                    var pgc = ParsePgc(b, (int)fp);
                    if (pgc != null) ifo.MenuPgcs.Add(pgc);
                }
            }
            else
            {
                ifo.TitleVobs = Bytes.BE32(b, 196);
                Table(b, Bytes.BE32(b, 200), "chapter table", warnings, o => ifo.ParsePttSrpt(b, o));
                Table(b, Bytes.BE32(b, 204), "title chain table", warnings, o => ParsePgcit(b, o, ifo.TitlePgcs));
                Table(b, Bytes.BE32(b, 208), "menu table", warnings, o => ParsePgciUt(b, o, ifo.MenuPgcs));
            }
            return ifo;
        }

        /// <summary>Runs a table parser at a sector of the file; 0 means the table is absent.</summary>
        private static void Table(byte[] b, long sector, string what, List<string> warnings, Func<int, bool> parse)
        {
            if (sector == 0) return;
            long o = sector * SectorSize;
            bool ok = o + 8 <= b.Length && parse((int)o);
            if (!ok && warnings != null) warnings.Add(what + " at sector " + sector + " is damaged or outside the file");
        }

        /// <summary>tt_srpt: count (2), reserved (2), last byte (4), then 12-byte title_info_t entries.</summary>
        private bool ParseTitles(byte[] b, int o)
        {
            int n = Bytes.BE16(b, o);
            if (n == 0 || n > 99 || o + 8 + 12 * n > b.Length) return false;
            for (int i = 0; i < n; i++)
            {
                int e = o + 8 + 12 * i;
                Titles.Add(new DvdTitleEntry
                {
                    Angles = b[e + 1],
                    Chapters = Bytes.BE16(b, e + 2),
                    TitleSet = b[e + 6],
                    VtsTitle = b[e + 7],
                    TitleSetSector = Bytes.BE32(b, e + 8),
                });
            }
            return true;
        }

        /// <summary>vts_ptt_srpt: count, reserved, last byte, then one offset per title; each title's
        /// entries (pgcn 2, pgn 2) run up to the next offset (the last up to last byte + 1).</summary>
        private bool ParsePttSrpt(byte[] b, int o)
        {
            int n = Bytes.BE16(b, o);
            long lastByte = Bytes.BE32(b, o + 4);
            if (n == 0 || n > 99 || o + 8 + 4 * n > b.Length || o + lastByte >= b.Length) return false;
            for (int i = 0; i < n; i++)
            {
                long start = Bytes.BE32(b, o + 8 + 4 * i);
                long end = i + 1 < n ? Bytes.BE32(b, o + 8 + 4 * (i + 1)) : lastByte + 1;
                var list = new List<int>();
                if (start >= 8 && end > start && end <= lastByte + 1)
                    for (long e = o + start; e + 4 <= o + end; e += 4) list.Add(Bytes.BE16(b, (int)e));
                TitlePgcns.Add(list);
            }
            return true;
        }

        /// <summary>pgcit_t: count, reserved, last byte, then 8-byte pgci_srp_t (pgc_start_byte at +4).</summary>
        private static bool ParsePgcit(byte[] b, int o, List<DvdPgc> into)
        {
            int n = Bytes.BE16(b, o);
            if (n == 0 || o + 8 + 8 * n > b.Length) return false;
            for (int i = 0; i < n; i++)
            {
                long start = o + (long)Bytes.BE32(b, o + 8 + 8 * i + 4);
                var pgc = start + 236 <= b.Length ? ParsePgc(b, (int)start) : null;
                into.Add(pgc ?? new DvdPgc());   // keep the numbering
            }
            return true;
        }

        /// <summary>pgci_ut_t: count of language units, reserved, last byte, then 8-byte pgci_lu_t
        /// (lang_start_byte at +4), each pointing to a pgcit_t. Every language's chains are kept.</summary>
        private static bool ParsePgciUt(byte[] b, int o, List<DvdPgc> into)
        {
            int n = Bytes.BE16(b, o);
            if (n == 0 || n > 100 || o + 8 + 8 * n > b.Length) return false;
            bool any = false;
            for (int i = 0; i < n; i++)
            {
                long start = o + (long)Bytes.BE32(b, o + 8 + 8 * i + 4);
                if (start + 8 <= b.Length && ParsePgcit(b, (int)start, into)) any = true;
            }
            return any;
        }

        /// <summary>pgc_t: programs at +2, cells at +3, playback time at +4, cell playback table offset
        /// at +232; cell_playback_t entries are 24 bytes (first sector at +8, last sector at +20).</summary>
        public static DvdPgc ParsePgc(byte[] b, int o)
        {
            if (o < 0 || o + 236 > b.Length) return null;
            var pgc = new DvdPgc { Programs = b[o + 2], Duration = Time(b, o + 4) };
            int cells = b[o + 3];
            int table = Bytes.BE16(b, o + 232);
            if (cells > 0 && table >= 236 && o + table + 24 * cells <= b.Length)
                for (int i = 0; i < cells; i++)
                {
                    int c = o + table + 24 * i;
                    long first = Bytes.BE32(b, c + 8), last = Bytes.BE32(b, c + 20);
                    if (last >= first) pgc.Cells.Add(new DvdCell { First = first, Last = last });
                }
            return pgc;
        }

        /// <summary>dvd_time_t: BCD hours, minutes, seconds, then frames (low 6 bits, BCD) and the frame
        /// rate in the top 2 bits (1 = 25 fps, 3 = 30 fps).</summary>
        public static TimeSpan Time(byte[] b, int o)
        {
            int h = Bcd(b[o]), m = Bcd(b[o + 1]), s = Bcd(b[o + 2]), f = Bcd((byte)(b[o + 3] & 0x3F));
            int rate = b[o + 3] >> 6;
            double fps = rate == 1 ? 25 : rate == 3 ? 29.97 : 0;
            if (h < 0 || m < 0 || s < 0) return TimeSpan.Zero;
            var t = new TimeSpan(h, m, s);
            if (fps > 0 && f > 0) t += TimeSpan.FromMilliseconds(f * 1000.0 / fps);
            return t;
        }

        private static int Bcd(byte v)
        {
            int hi = v >> 4, lo = v & 15;
            return hi > 9 || lo > 9 ? -1 : hi * 10 + lo;
        }
    }
}
