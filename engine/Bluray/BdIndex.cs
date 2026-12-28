// SPDX-License-Identifier: GPL-2.0-or-later
// BDMV/index.bdmv: which kind of program starts the disc, opens the top menu and plays each title.
// Layout as read by libbluray src/libbluray/bdnav/index_parse.c (LGPL-2.1-or-later): only the
// object types and BD-J object names are read, which is all the copy needs to tell the user whether
// the menus are BD-J (Java) and so need a player with Java.

using System.Text;

namespace xISOBurn.Bluray
{
    internal sealed class BdIndex
    {
        public const int None = 0, Hdmv = 1, Bdj = 2;

        public int FirstPlaybackType, TopMenuType;
        /// <summary>The BD-J object (BDMV/BDJO/NAME.bdjo) of the first playback / top menu, when BD-J.</summary>
        public string FirstPlaybackBdjo = "", TopMenuBdjo = "";
        public int Titles, BdjTitles;

        /// <summary>The disc's navigation runs BD-J programs: without Java a player shows no menu.</summary>
        public bool BdjMenus { get { return TopMenuType == Bdj || FirstPlaybackType == Bdj; } }

        private static uint Be32(byte[] b, int o) { return (uint)(b[o] << 24 | b[o + 1] << 16 | b[o + 2] << 8 | b[o + 3]); }

        /// <summary>Parses index.bdmv; null (with the reason) if it is not one.</summary>
        public static BdIndex Parse(byte[] b, out string error)
        {
            error = null;
            if (b == null || b.Length < 16 || Encoding.ASCII.GetString(b, 0, 4) != "INDX")
            {
                error = "not an index.bdmv";
                return null;
            }
            long start = Be32(b, 8);
            // index length (4), first playback (12), top menu (12), title count (2)
            if (start + 30 > b.Length)
            {
                error = "index section out of the file";
                return null;
            }
            int o = (int)start + 4;
            var x = new BdIndex();
            x.FirstPlaybackType = b[o] >> 6;
            x.FirstPlaybackBdjo = x.FirstPlaybackType == Bdj ? Name(b, o) : "";
            o += 12;
            x.TopMenuType = b[o] >> 6;
            x.TopMenuBdjo = x.TopMenuType == Bdj ? Name(b, o) : "";
            o += 12;
            int count = b[o] << 8 | b[o + 1];
            o += 2;
            for (int i = 0; i < count && o + 12 <= b.Length; i++, o += 12)
            {
                x.Titles++;
                if (b[o] >> 6 == Bdj) x.BdjTitles++;
            }
            return x;
        }

        /// <summary>An object entry: 4 bytes of type and flags, then (BD-J) 2 bytes of playback type and the 5-character name.</summary>
        private static string Name(byte[] b, int entry)
        {
            return entry + 11 <= b.Length ? Encoding.ASCII.GetString(b, entry + 6, 5) : "";
        }

        private static string Kind(int type, string bdjo)
        {
            if (type == Bdj) return "BD-J (" + bdjo + ".bdjo)";
            if (type == Hdmv) return "HDMV";
            return "none";
        }

        public string Describe()
        {
            return "first playback " + Kind(FirstPlaybackType, FirstPlaybackBdjo) + ", top menu " + Kind(TopMenuType, TopMenuBdjo) +
                   ", " + BdjTitles + " of " + Titles + " title(s) BD-J";
        }
    }
}
