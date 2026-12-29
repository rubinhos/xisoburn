// SPDX-License-Identifier: GPL-2.0-or-later
// DVD-Video titles and the sectors they use, from the information files (DvdIfo, a libdvdread port);
// the title/chapter/length model follows libdvdnav (src/searching.c, dvdnav_describe_title_chapters).
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using xISOBurn.Core;
using xISOBurn.Util;

namespace xISOBurn.Dvd
{
    /// <summary>A title of the disc, as a player lists it.</summary>
    internal sealed class DvdTitle
    {
        public int Number, TitleSet, Chapters, Angles;
        public TimeSpan Duration;

        public string Describe()
        {
            return "title " + Number + " (" + Format(Duration) + ", " + Chapters + " chapter" + (Chapters == 1 ? "" : "s") +
                   (Angles > 1 ? ", " + Angles + " angles" : "") + ", VTS " + TitleSet + ")";
        }

        public static string Format(TimeSpan t)
        {
            return (int)t.TotalHours + ":" + t.Minutes.ToString("00") + ":" + t.Seconds.ToString("00");
        }
    }

    /// <summary>Sorted, non-overlapping sector ranges [start, end).</summary>
    internal sealed class SectorRanges
    {
        private readonly List<long> _starts = new List<long>(), _ends = new List<long>();

        public int Count { get { return _starts.Count; } }
        public long Sectors { get; private set; }

        /// <summary>'area' minus 'used' (both lists of [start, end), any order, may overlap).</summary>
        public static SectorRanges Subtract(List<long[]> area, List<long[]> used)
        {
            var a = Merge(area);
            var u = Merge(used);
            var r = new SectorRanges();
            int j = 0;
            foreach (var x in a)
            {
                long pos = x[0];
                while (j < u.Count && u[j][1] <= pos) j++;
                for (int k = j; k < u.Count && u[k][0] < x[1]; k++)
                {
                    if (u[k][0] > pos) r.Add(pos, u[k][0]);
                    pos = Math.Max(pos, u[k][1]);
                }
                if (pos < x[1]) r.Add(pos, x[1]);
            }
            return r;
        }

        private static List<long[]> Merge(List<long[]> list)
        {
            var s = new List<long[]>();
            foreach (var x in list) if (x[1] > x[0]) s.Add(x);
            s.Sort((p, q) => p[0].CompareTo(q[0]));
            var m = new List<long[]>();
            foreach (var x in s)
            {
                if (m.Count > 0 && x[0] <= m[m.Count - 1][1]) m[m.Count - 1][1] = Math.Max(m[m.Count - 1][1], x[1]);
                else m.Add(new[] { x[0], x[1] });
            }
            return m;
        }

        private void Add(long start, long end)
        {
            _starts.Add(start);
            _ends.Add(end);
            Sectors += end - start;
        }

        /// <summary>End of the range holding 'lba', or -1 if no range holds it.</summary>
        public long RangeEnd(long lba)
        {
            int i = _starts.BinarySearch(lba);
            if (i < 0) i = ~i - 1;
            return i >= 0 && lba < _ends[i] ? _ends[i] : -1;
        }

        public bool Contains(long lba) { return RangeEnd(lba) >= 0; }

        public IEnumerable<long[]> Ranges()
        {
            for (int i = 0; i < _starts.Count; i++) yield return new[] { _starts[i], _ends[i] };
        }
    }

    /// <summary>
    /// The titles of a DVD-Video disc and the VOB sectors no title or menu plays. Copy protections
    /// such as ARccOS and Disney X-Project put unreadable sectors there on purpose: a player never
    /// goes there, so the copy does not need to insist on them.
    /// </summary>
    internal sealed class DvdNav
    {
        public string Provider = "";
        public List<DvdTitle> Titles = new List<DvdTitle>();
        public int MainTitle = -1;
        /// <summary>VOB sectors outside every cell of every program chain; null if a title set could not be read.</summary>
        public SectorRanges Unused;
        public long VobSectors;
        public readonly List<string> Notes = new List<string>();

        /// <summary>Reads 'count' sectors from 'lba'; null on failure.</summary>
        internal delegate Task<byte[]> SectorRead(long lba, int count);

        private const int MaxIfoSectors = 4096;   // 8 MiB; real ones are a few hundred KiB at most

        public static async Task<DvdNav> ReadAsync(SectorRead read, List<DiscFile> files)
        {
            var vmgFile = Find(files, "VIDEO_TS/VIDEO_TS.IFO");
            if (vmgFile == null) return null;
            var nav = new DvdNav();
            var vmg = await ReadIfoAsync(read, vmgFile.Lba, Find(files, "VIDEO_TS/VIDEO_TS.BUP"), nav, "VIDEO_TS.IFO", true);
            if (vmg == null) return nav;
            nav.Provider = vmg.Provider;

            var area = new List<long[]>();
            var used = new List<long[]>();
            bool complete = true;
            if (vmg.MenuVobs > 0)
                AddVobs(area, used, vmgFile.Lba, vmg.MenuVobs, vmg.LastSector - vmg.InfoLastSector, vmg.MenuPgcs);

            var sets = new Dictionary<int, DvdIfo>();
            for (int n = 1; n <= vmg.TitleSets; n++)
            {
                string name = "VTS_" + n.ToString("00") + "_0";
                var f = Find(files, "VIDEO_TS/" + name + ".IFO");
                long lba = f != null ? f.Lba : -1;
                if (lba < 0)
                    foreach (var t in vmg.Titles) if (t.TitleSet == n) { lba = t.TitleSetSector; break; }
                var vts = lba >= 0 ? await ReadIfoAsync(read, lba, Find(files, "VIDEO_TS/" + name + ".BUP"), nav, name + ".IFO", false) : null;
                if (vts == null) { complete = false; continue; }
                sets[n] = vts;
                long titleEnd = vts.LastSector - vts.InfoLastSector;
                if (vts.MenuVobs > 0)
                    AddVobs(area, used, lba, vts.MenuVobs, vts.TitleVobs > vts.MenuVobs ? vts.TitleVobs : titleEnd, vts.MenuPgcs);
                if (vts.TitleVobs > 0)
                    AddVobs(area, used, lba, vts.TitleVobs, titleEnd, vts.TitlePgcs);
                var vob = Find(files, "VIDEO_TS/VTS_" + n.ToString("00") + "_1.VOB");
                if (vob != null && vts.TitleVobs > 0 && vob.Lba != lba + vts.TitleVobs)
                    nav.Notes.Add(name + ": the title VOBs start at LBA " + (lba + vts.TitleVobs) + " by the IFO, " + vob.Lba +
                                  " by the file system (the IFO is used)");
            }

            // Titles (tt_srpt), with the length of their program chains (libdvdnav counts each chain once).
            for (int i = 0; i < vmg.Titles.Count; i++)
            {
                var e = vmg.Titles[i];
                var t = new DvdTitle { Number = i + 1, TitleSet = e.TitleSet, Chapters = e.Chapters, Angles = e.Angles };
                DvdIfo vts;
                if (sets.TryGetValue(e.TitleSet, out vts) && e.VtsTitle >= 1 && e.VtsTitle <= vts.TitlePgcns.Count)
                {
                    var seen = new HashSet<int>();
                    foreach (int pgcn in vts.TitlePgcns[e.VtsTitle - 1])
                        if (pgcn >= 1 && pgcn <= vts.TitlePgcs.Count && seen.Add(pgcn))
                            t.Duration += vts.TitlePgcs[pgcn - 1].Duration;
                }
                nav.Titles.Add(t);
                if (nav.MainTitle < 0 || t.Duration > nav.Titles[nav.MainTitle].Duration ||
                    (t.Duration == nav.Titles[nav.MainTitle].Duration && t.Chapters > nav.Titles[nav.MainTitle].Chapters))
                    nav.MainTitle = i;
            }
            if (nav.MainTitle >= 0 && nav.Titles[nav.MainTitle].Duration == TimeSpan.Zero) nav.MainTitle = -1;

            foreach (var a in area) nav.VobSectors += a[1] - a[0];
            if (complete && area.Count > 0) nav.Unused = SectorRanges.Subtract(area, used);
            else if (!complete) nav.Notes.Add("a title set could not be read: every VOB sector is treated as used");
            return nav;
        }

        /// <summary>A VOB set from 'start' to 'end' (sectors from the IFO at 'ifoLba'), and the cells its chains play.</summary>
        private static void AddVobs(List<long[]> area, List<long[]> used, long ifoLba, long start, long end, List<DvdPgc> pgcs)
        {
            if (end <= start) return;
            long b = ifoLba + start, e = ifoLba + end;
            area.Add(new[] { b, e });
            foreach (var p in pgcs)
                foreach (var c in p.Cells)
                    used.Add(new[] { Math.Max(b, b + c.First), Math.Min(e, b + c.Last + 1) });
        }

        /// <summary>The IFO, or its backup (BUP) if the IFO cannot be read or parsed.</summary>
        private static async Task<DvdIfo> ReadIfoAsync(SectorRead read, long lba, DiscFile backup, DvdNav nav, string name, bool vmg)
        {
            // Async methods take no out parameters: the error comes back in a one-element array.
            var error = new string[1];
            var ifo = await ReadOneAsync(read, lba, vmg, nav, error);
            if (ifo != null) return ifo;
            if (backup != null)
            {
                ifo = await ReadOneAsync(read, backup.Lba, vmg, nav, new string[1]);
                if (ifo != null)
                {
                    nav.Notes.Add(name + ": " + error[0] + "; its backup (BUP) was used");
                    return ifo;
                }
            }
            nav.Notes.Add(name + ": " + error[0]);
            return null;
        }

        private static async Task<DvdIfo> ReadOneAsync(SectorRead read, long lba, bool vmg, DvdNav nav, string[] error)
        {
            var head = await read(lba, 1);
            if (head == null) { error[0] = "unreadable at LBA " + lba; return null; }
            long sectors = Bytes.BE32(head, 28) + 1;   // vmgi/vtsi_last_sector + 1
            if (sectors < 1 || sectors > MaxIfoSectors) { error[0] = "implausible size (" + sectors + " sectors)"; return null; }
            var data = new byte[sectors * DvdIfo.SectorSize];
            Buffer.BlockCopy(head, 0, data, 0, DvdIfo.SectorSize);
            for (long s = 1; s < sectors; )
            {
                int n = (int)Math.Min(16, sectors - s);
                var part = await read(lba + s, n);
                if (part == null) { error[0] = "unreadable at LBA " + (lba + s); return null; }
                Buffer.BlockCopy(part, 0, data, (int)(s * DvdIfo.SectorSize), n * DvdIfo.SectorSize);
                s += n;
            }
            var warnings = new List<string>();
            string perror;
            var ifo = DvdIfo.Parse(data, out perror, warnings);
            if (ifo == null) { error[0] = perror; return null; }
            if (ifo.IsVmg != vmg) { error[0] = "wrong kind of information file"; return null; }
            foreach (var w in warnings) nav.Notes.Add("LBA " + lba + ": " + w);
            return ifo;
        }

        private static DiscFile Find(List<DiscFile> files, string path)
        {
            if (files == null) return null;
            foreach (var f in files) if (string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase)) return f;
            return null;
        }
    }
}
