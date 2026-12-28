// SPDX-License-Identifier: LGPL-2.1-or-later
// The disc's titles (playlists) and its main title: port of nav_get_title_list and its helpers in
// libbluray src/libbluray/bdnav/navigation.c (duplicate and repeated-clip filters, minimum length,
// _pl_guess_main_title). Not ported: the per-disc "known playlists" properties a player stores.
// Copyright (C) 2009-2010 John Stebbins, (C) 2010-2017 Petri Hintukainen, LGPL-2.1-or-later.

using System;
using System.Collections.Generic;
using System.Text;

namespace xISOBurn.Bluray.Nav
{
    internal sealed class BdTitle
    {
        public string Name;   // "00800.mpls"
        public Mpls Playlist;

        public TimeSpan Length { get { return TimeSpan.FromSeconds(Playlist.Duration / 45000.0); } }

        /// <summary>The clips it plays, in order, without repeats ("00802, 00803").</summary>
        public List<string> Clips
        {
            get
            {
                var list = new List<string>();
                foreach (var pi in Playlist.PlayItems) if (!list.Contains(pi.ClipId)) list.Add(pi.ClipId);
                return list;
            }
        }
    }

    internal static class BdTitles
    {
        /// <summary>
        /// nav_get_title_list with TITLES_RELEVANT (TITLES_FILTER_DUP_TITLE | TITLES_FILTER_DUP_CLIP):
        /// 'playlists' in directory order (name, parsed file). Returns the kept titles; 'main' is the index
        /// of the main title in it (-1 if none).
        /// </summary>
        public static List<BdTitle> Relevant(IList<KeyValuePair<string, Mpls>> playlists, uint minSeconds, out int main)
        {
            var kept = new List<BdTitle>();
            main = -1;
            foreach (var kv in playlists)
            {
                var pl = kv.Value;
                if (!FilterDup(kept, pl)) continue;              // TITLES_FILTER_DUP_TITLE
                if (!FilterRepeats(pl, 2)) continue;              // TITLES_FILTER_DUP_CLIP
                if (minSeconds > 0 && pl.Duration < minSeconds * 45000u) continue;
                kept.Add(new BdTitle { Name = kv.Key, Playlist = pl });
                int ii = kept.Count - 1;
                if (main < 0) main = 0;
                // main title guessing (the filters above already hold for this playlist)
                if (GuessMainTitle(pl, kept[main].Playlist) <= 0) main = ii;
            }
            return kept;
        }

        // ------------------------------------------------------------ playlist comparison

        private static bool StreamsDiffer(List<MplsStream> a, List<MplsStream> b, int count)
        {
            for (int i = 0; i < count; i++)
                if (i >= a.Count || i >= b.Count || !a[i].SameAs(b[i])) return true;
            return false;
        }

        /// <summary>_pi_cmp != 0.</summary>
        private static bool PlayItemsDiffer(MplsPlayItem a, MplsPlayItem b)
        {
            if (a.ClipId != b.ClipId || a.InTime != b.InTime || a.OutTime != b.OutTime) return true;
            MplsStn s1 = a.Stn, s2 = b.Stn;
            if (s1.NumVideo != s2.NumVideo || s1.NumAudio != s2.NumAudio || s1.NumPg != s2.NumPg || s1.NumIg != s2.NumIg ||
                s1.NumSecondaryAudio != s2.NumSecondaryAudio || s1.NumSecondaryVideo != s2.NumSecondaryVideo) return true;
            return StreamsDiffer(s1.Video, s2.Video, s1.NumVideo) || StreamsDiffer(s1.Audio, s2.Audio, s1.NumAudio) ||
                   StreamsDiffer(s1.Pg, s2.Pg, s1.NumPg) || StreamsDiffer(s1.Ig, s2.Ig, s1.NumIg) ||
                   StreamsDiffer(s1.SecondaryAudio, s2.SecondaryAudio, s1.NumSecondaryAudio) ||
                   StreamsDiffer(s1.SecondaryVideo, s2.SecondaryVideo, s1.NumSecondaryVideo);
        }

        /// <summary>_pl_cmp == 0 (ext_sub_count is not parsed, so it is equal by construction).</summary>
        private static bool SamePlaylist(Mpls a, Mpls b)
        {
            if (a.PlayItems.Count != b.PlayItems.Count || a.Marks.Count != b.Marks.Count || a.SubCount != b.SubCount) return false;
            for (int i = 0; i < a.Marks.Count; i++)
            {
                MplsMark m1 = a.Marks[i], m2 = b.Marks[i];
                if (m1.MarkType != m2.MarkType || m1.PlayItemRef != m2.PlayItemRef || m1.Time != m2.Time ||
                    m1.EntryEsPid != m2.EntryEsPid || m1.Duration != m2.Duration) return false;
            }
            for (int i = 0; i < a.PlayItems.Count; i++)
                if (PlayItemsDiffer(a.PlayItems[i], b.PlayItems[i])) return false;
            return true;
        }

        /// <summary>_filter_dup: false if 'pl' is the same as a playlist already kept.</summary>
        private static bool FilterDup(List<BdTitle> kept, Mpls pl)
        {
            foreach (var t in kept) if (SamePlaylist(pl, t.Playlist)) return false;
            return true;
        }

        /// <summary>_filter_repeats: false if a segment (clip, in, out) is played more than 'repeats' times.</summary>
        private static bool FilterRepeats(Mpls pl, int repeats)
        {
            foreach (var pi in pl.PlayItems)
            {
                int count = 0;
                foreach (var other in pl.PlayItems)
                    if (other.ClipId == pi.ClipId && other.InTime == pi.InTime && other.OutTime == pi.OutTime) count++;
                if (count > repeats) return false;
            }
            return true;
        }

        // ------------------------------------------------------------ main title (_pl_guess_main_title)

        private static void VideoProps(MplsStn s, out int format, out int codec)
        {
            codec = 0;
            format = 0;
            foreach (var v in s.Video)
            {
                if (v.CodingType > 4 && codec < 1) codec = 1;   // H.264 / VC-1 / HEVC over MPEG-1/2
                if (v.CodingType == 0x24) codec = 2;            // HEVC
                if ((v.Format == 4 || v.Format == 6) && format < 1) format = 1;   // 1080i / 1080p
                if (v.Format == 8) format = 2;                  // 2160p
            }
        }

        /// <summary>
        /// _audio_props. libbluray tests the 4-bit 'format' field against stream coding types (0x80 LPCM,
        /// 0x83 TrueHD and up), which never matches; the coding type is what the comment means, so that is
        /// tested here: a deliberate difference from libbluray.
        /// </summary>
        private static int HdAudio(MplsStn s)
        {
            foreach (var a in s.Audio)
                if (a.CodingType == 0x80 || a.CodingType >= 0x83) return 1;
            return 0;
        }

        private static int StreamsScore(Mpls pl)
        {
            int audio = 0, pg = 0;
            foreach (var pi in pl.PlayItems)
            {
                audio = Math.Max(audio, pi.Stn.NumAudio);
                pg = Math.Max(pg, pi.Stn.NumPg);
            }
            return audio * 2 + pg;
        }

        /// <summary>Negative or 0: p1 is the better main title; positive: p2 is.</summary>
        private static int GuessMainTitle(Mpls p1, Mpls p2)
        {
            uint d1 = p1.Duration, d2 = p2.Duration;
            const uint HalfHour = 30u * 60 * 45000;
            if (d1 > HalfHour && d2 > HalfHour && p1.PlayItems.Count > 0 && p2.PlayItems.Count > 0)
            {
                // prefer many chapters over no chapters
                int chap1 = p1.Chapters, chap2 = p2.Chapters, chapDiff = chap2 - chap1;
                if ((chap1 < 2 || chap2 < 2) && (chapDiff < -5 || chapDiff > 5)) return chapDiff;

                // video: prefer UHD over FHD over HD/SD, then HEVC over H.264/VC-1 over MPEG-1/2
                int f1, c1, f2, c2;
                VideoProps(p1.PlayItems[0].Stn, out f1, out c1);
                VideoProps(p2.PlayItems[0].Stn, out f2, out c2);
                if (f1 != f2) return f2 - f1;
                if (c1 != c2) return c2 - c1;

                // audio: prefer HD audio
                int audDiff = HdAudio(p2.PlayItems[0].Stn) - HdAudio(p1.PlayItems[0].Stn);
                if (audDiff != 0) return audDiff;
            }
            if (d1 < d2) return 1;
            if (d1 > d2) return -1;
            return StreamsScore(p2) - StreamsScore(p1);
        }

        // ------------------------------------------------------------ description

        public static string VideoName(int coding)
        {
            switch (coding)
            {
                case 0x01: return "MPEG-1";
                case 0x02: return "MPEG-2";
                case 0xea: return "VC-1";
                case 0x1b: return "H.264";
                case 0x24: return "HEVC";
                default: return "video 0x" + coding.ToString("x2");
            }
        }

        public static string VideoFormat(int format)
        {
            switch (format)
            {
                case 1: return "480i";
                case 2: return "576i";
                case 3: return "480p";
                case 4: return "1080i";
                case 5: return "720p";
                case 6: return "1080p";
                case 7: return "576p";
                case 8: return "2160p";
                default: return "";
            }
        }

        public static string AudioName(int coding)
        {
            switch (coding)
            {
                case 0x03: return "MPEG-1";
                case 0x04: return "MPEG-2";
                case 0x80: return "LPCM";
                case 0x81: return "AC-3";
                case 0x82: return "DTS";
                case 0x83: return "TrueHD";
                case 0x84: case 0xa1: return "E-AC-3";
                case 0x85: case 0xa2: return "DTS-HD";
                case 0x86: return "DTS-HD MA";
                default: return "audio 0x" + coding.ToString("x2");
            }
        }

        private static string Channels(int format)
        {
            switch (format)
            {
                case 1: return " mono";
                case 3: return " stereo";
                case 6: return " multichannel";
                default: return "";
            }
        }

        public static string Duration(TimeSpan t)
        {
            return ((int)t.TotalHours) + ":" + t.Minutes.ToString("00") + ":" + t.Seconds.ToString("00");
        }

        /// <summary>"00800.mpls 2:52:31, 24 chapters, H.264 1080i | audio: eng DTS-HD MA multichannel, ... | subtitles: eng, spa".</summary>
        public static string Describe(BdTitle t)
        {
            var sb = new StringBuilder();
            sb.Append(t.Name).Append(' ').Append(Duration(t.Length));
            int chapters = t.Playlist.Chapters;
            if (chapters > 0) sb.Append(", ").Append(chapters).Append(chapters == 1 ? " chapter" : " chapters");
            if (t.Playlist.Angles > 1) sb.Append(", ").Append(t.Playlist.Angles).Append(" angles");
            if (t.Playlist.PlayItems.Count == 0) return sb.ToString();
            var stn = t.Playlist.PlayItems[0].Stn;
            if (stn.Video.Count > 0)
            {
                var v = stn.Video[0];
                sb.Append(", ").Append(VideoName(v.CodingType));
                string f = VideoFormat(v.Format);
                if (f.Length > 0) sb.Append(' ').Append(f);
            }
            if (stn.Audio.Count > 0)
            {
                sb.Append(" | audio: ");
                for (int i = 0; i < stn.Audio.Count; i++)
                {
                    var a = stn.Audio[i];
                    if (i > 0) sb.Append(", ");
                    if (a.Lang.Length > 0) sb.Append(a.Lang).Append(' ');
                    sb.Append(AudioName(a.CodingType)).Append(Channels(a.Format));
                }
            }
            if (stn.NumPg > 0)
            {
                var langs = new List<string>();
                for (int i = 0; i < stn.NumPg && i < stn.Pg.Count; i++)
                    if (stn.Pg[i].Lang.Length > 0 && !langs.Contains(stn.Pg[i].Lang)) langs.Add(stn.Pg[i].Lang);
                sb.Append(" | subtitles: ").Append(langs.Count > 0 ? string.Join(", ", langs) : stn.NumPg.ToString());
            }
            return sb.ToString();
        }
    }
}
