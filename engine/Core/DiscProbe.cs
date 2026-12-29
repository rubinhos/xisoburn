using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using xISOBurn.Scsi;
using xISOBurn.Util;

namespace xISOBurn.Core
{
    /// <summary>
    /// Detects the disc and decides how many sectors to copy.
    ///
    /// Size decision (found on the console, docs/how-it-works.md): on an OTP dual-layer DVD, the Xbox drive's READ
    /// CAPACITY returned "physical end sector - start + 1" (15,939,015 instead of 3,317,799).
    /// So for DVDs the primary source is READ DVD STRUCTURE (OTP calculation), cross-checked against
    /// the ISO9660 volume size. READ CAPACITY is only used for CD/BD or if the structure fails.
    /// </summary>
    internal sealed class DiscProbe
    {
        private const int SectorSize = OpticalDrive.SectorSize;

        public bool Ready;
        public string NotReadyReason = "";
        public int Profile = -1;
        public long ReadCapacitySectors = -1;
        public DvdPhysicalFormat Pfi;
        public int Cpst = -1;
        public string VolumeLabel = "";
        public long Iso9660Sectors = -1;
        public bool Udf;
        /// <summary>Blu-ray: AACS directory present / BD+ program present (from the UDF listing).</summary>
        public bool Aacs, Bdplus;
        /// <summary>Blu-ray: what BDMV/index.bdmv starts (BD-J menus need a player with Java); null if not read.</summary>
        public Bluray.BdIndex BdIndex;
        /// <summary>Blu-ray: the disc library metadata (the disc's name); null if the disc has none.</summary>
        public Bluray.Nav.BdMeta BdMeta;
        /// <summary>Blu-ray: the relevant titles (distinct playlists of 1 minute or more) and the main one (-1 if none).</summary>
        public List<Bluray.Nav.BdTitle> BdTitles;
        public int BdMainTitle = -1;
        public int BdPlaylists;
        /// <summary>DVD-Video: the titles and the VOB sectors no title or menu plays (Dvd/DvdNav); null if not a DVD-Video.</summary>
        public Dvd.DvdNav DvdInfo;
        public long TotalSectors = -1;
        public string TotalSource = "";
        public List<DiscFile> Files = new List<DiscFile>();
        public readonly List<string> Warnings = new List<string>();
        /// <summary>CD: the table of contents; null on other media.</summary>
        public CdToc Toc;
        /// <summary>
        /// A CD with audio tracks: copied raw, 2352 bytes per sector with READ CD, into NAME.bin + NAME.cue.
        /// Data-only CDs stay plain ISO images like DVDs.
        /// </summary>
        public bool RawCd;
        /// <summary>Audio CD: album, artist and track names (CD-TEXT, MusicBrainz); null if unknown.</summary>
        public CdInfo CdInfo;
        /// <summary>Bytes per sector of the image: 2352 for a raw CD, 2048 otherwise.</summary>
        public int SectorBytes { get { return RawCd ? ScsiCommands.CdRawSectorSize : SectorSize; } }
        /// <summary>The image file extension: ".bin" for a raw CD, ".iso" otherwise.</summary>
        public string ImageExtension { get { return RawCd ? ".bin" : ".iso"; } }

        public static async Task<DiscProbe> RunAsync(OpticalDrive drive, uint timeout, Logger log, CdLookup cdLookup = null)
        {
            var p = new DiscProbe();
            log.Section("Detecting the disc");

            // TEST UNIT READY, waiting for the disc to spin up if needed (up to ~20 s).
            for (int attempt = 1; attempt <= 20; attempt++)
            {
                var r = await drive.SendAsync(ScsiCommands.TestUnitReady(), 0, null, 0, timeout);
                if (r.Success) { p.Ready = true; break; }
                p.NotReadyReason = r.Describe();
                bool transient = r.Sense != null && ((r.Sense.Key == 0x02 && r.Sense.Asc == 0x04) || r.Sense.Key == 0x06);
                if (!transient) break;
                await Task.Delay(1000);
            }
            if (!p.Ready)
            {
                log.Info("Drive not ready: " + p.NotReadyReason);
                return p;
            }

            var buf = new byte[36];
            var rc = await drive.SendAsync(ScsiCommands.GetConfiguration(8), 8, buf, 0, timeout);
            if (rc.Success && rc.DataLength >= 8) p.Profile = Bytes.BE16(buf, 6);
            log.Info("Profile: " + (p.Profile >= 0 ? "0x" + p.Profile.ToString("X4") + " " + MmcProfiles.Name(p.Profile) : rc.Describe()));

            rc = await drive.SendAsync(ScsiCommands.ReadCapacity10(), 8, buf, 0, timeout);
            if (rc.Success && rc.DataLength >= 8) p.ReadCapacitySectors = (long)Bytes.BE32(buf, 0) + 1;
            log.Info("READ CAPACITY: " + (p.ReadCapacitySectors >= 0 ? p.ReadCapacitySectors + " sectors" : rc.Describe()));

            if (MmcProfiles.IsCd(p.Profile))
            {
                await ReadTocAsync(p, drive, timeout, log);
                // Audio CD: album, artist and track names, for the image name and the cue sheet.
                if (p.RawCd && p.Toc != null && cdLookup != null)
                    p.CdInfo = await CdInfo.LookupAsync(drive, p.Toc, timeout, cdLookup, log);
            }

            bool dvd = MmcProfiles.IsDvd(p.Profile);
            if (dvd || p.Profile < 0)
            {
                rc = await drive.SendAsync(ScsiCommands.ReadDvdStructure(0, 0x00, 36), 36, buf, 0, timeout);
                if (rc.Success) p.Pfi = DvdPhysicalFormat.Parse(buf, rc.DataLength);
                if (p.Pfi != null)
                    log.Info("DVD structure: " + p.Pfi.BookTypeName + ", " + p.Pfi.NumberOfLayers + " layer(s)" +
                             (p.Pfi.NumberOfLayers > 1 ? (p.Pfi.OppositeTrackPath ? " OTP" : " PTP") : "") +
                             ", " + p.Pfi.TotalSectors + " sectors, layer 0 = " + p.Pfi.Layer0Sectors);
                else
                    log.Info("DVD structure: " + rc.Describe());

                var cb = new byte[8];
                rc = await drive.SendAsync(ScsiCommands.ReadDvdStructure(0, 0x01, 8), 8, cb, 0, timeout);
                if (rc.Success && rc.DataLength >= 6) p.Cpst = cb[4];
                log.Info("Protection (CPST): " + (p.Cpst >= 0 ? CpstName(p.Cpst) : rc.Describe()));
            }

            // File system: ISO9660 PVD at sector 16 and UDF anchor at sector 256.
            var sec = new byte[SectorSize];
            rc = await drive.SendAsync(ScsiCommands.Read10(16, 1), SectorSize, sec, 0, timeout);
            if (rc.Success && sec[0] == 1 && Bytes.Ascii(sec, 1, 5) == "CD001")
            {
                p.VolumeLabel = Bytes.Ascii(sec, 40, 32);
                p.Iso9660Sectors = Bytes.LE32(sec, 80);
                log.Info("ISO9660: \"" + p.VolumeLabel + "\", " + p.Iso9660Sectors + " blocks");
                try
                {
                    p.Files = await IsoFiles.ReadAsync(drive, (byte[])sec.Clone(), timeout);
                    log.Info("Files (" + p.Files.Count + "):");
                    foreach (var f in p.Files)
                        log.Info("  " + f.Path.PadRight(24) + " LBA " + f.Lba.ToString().PadLeft(8) + "-" + (f.End - 1).ToString().PadRight(8) +
                                 " " + (f.Size / 1048576.0).ToString("0.0").PadLeft(7) + " MiB");
                }
                catch (Exception ex)
                {
                    log.Info("Could not list the files: " + ex.Message);
                }
            }
            if (!MmcProfiles.IsBluray(p.Profile) && p.Files.Exists(f => f.Path.StartsWith("VIDEO_TS/", StringComparison.OrdinalIgnoreCase)))
                await ReadDvdNavigationAsync(p, drive, timeout, log);
            rc = await drive.SendAsync(ScsiCommands.Read10(256, 1), SectorSize, sec, 0, timeout);
            if (rc.Success && Bytes.LE16(sec, 0) == 2)
            {
                p.Udf = true;
                log.Info("UDF: anchor (AVDP) at sector 256");
            }

            // Blu-ray: the files come from UDF (there is usually no ISO9660), and tell AACS / BD+ apart.
            if (p.Udf && MmcProfiles.IsBluray(p.Profile))
            {
                try
                {
                    var udf = await Bluray.BluRaySession.ReadFileSystemAsync(drive, timeout, log);
                    if (udf != null)
                    {
                        if (p.VolumeLabel.Length == 0 && !string.IsNullOrEmpty(udf.VolumeId)) p.VolumeLabel = udf.VolumeId;
                        if (p.Files.Count == 0)
                            foreach (var f in udf.Files)
                                if (f.Extents.Count > 0)
                                    p.Files.Add(new DiscFile { Path = f.Path, Lba = f.Extents[0].Lba, Size = f.Extents[0].Length });
                        p.Files.Sort((a, b) => a.Lba.CompareTo(b.Lba));
                        p.Aacs = udf.Find("AACS/Unit_Key_RO.inf") != null;
                        p.Bdplus = udf.Find("BDSVM/00000.svm") != null;
                        log.Info("UDF: \"" + udf.VolumeId + "\", " + udf.Files.Count + " files" +
                                 (p.Aacs ? ", AACS" : ", no AACS") + (p.Bdplus ? ", BD+" : "") + ".");
                        await ReadIndexAsync(p, udf, log);
                        await ReadNavigationAsync(p, udf, log);
                    }
                }
                catch (Exception ex)
                {
                    log.Info("UDF: could not list the files: " + ex.Message);
                }
            }

            p.DecideSize();
            log.Info("Size to copy: " + p.TotalSectors + " sectors (" + FormatSize(p.TotalSectors, p.SectorBytes) + "), source: " + p.TotalSource);
            foreach (var w in p.Warnings) log.Info("WARNING: " + w);
            return p;
        }

        /// <summary>CD: reads the TOC; a disc with audio tracks is copied raw (bin/cue).</summary>
        private static async Task ReadTocAsync(DiscProbe p, OpticalDrive drive, uint timeout, Logger log)
        {
            var toc = new byte[4 + 100 * 8];
            var rc = await drive.SendAsync(ScsiCommands.ReadToc(0, 0, toc.Length), toc.Length, toc, 0, timeout);
            var ses = new byte[12];
            var rs = await drive.SendAsync(ScsiCommands.ReadToc(1, 0, ses.Length), ses.Length, ses, 0, timeout);
            if (!rc.Success)
            {
                log.Info("CD TOC: " + rc.Describe());
                return;
            }
            p.Toc = CdToc.Parse(toc, rc.DataLength, rs.Success ? ses : null, rs.Success ? rs.DataLength : 0);
            if (p.Toc == null)
            {
                log.Info("CD TOC: no usable track list.");
                return;
            }
            p.RawCd = p.Toc.HasAudio;

            // Data tracks of a raw copy: Mode 1 or Mode 2, from the header of their first sector.
            if (p.RawCd)
            {
                var raw = new byte[ScsiCommands.CdRawSectorSize];
                foreach (var t in p.Toc.Tracks)
                {
                    if (t.Audio) continue;
                    var r = await drive.SendAsync(ScsiCommands.ReadCd((uint)t.Lba, 1), raw.Length, raw, 0, timeout);
                    if (r.Success && r.DataLength == raw.Length && (raw[15] == 1 || raw[15] == 2)) t.Mode = raw[15];
                }
            }
            log.Info("CD TOC: " + p.Toc.Describe() + ", lead-out at LBA " + p.Toc.LeadOut +
                     (p.RawCd ? "; copied raw (2352-byte sectors) to .bin + .cue" : "; data only, copied as an ISO"));
            foreach (var t in p.Toc.Tracks)
                log.Info("  Track " + t.Number.ToString("00") + " " + t.CueType.PadRight(10) + " LBA " + t.Lba.ToString().PadLeft(7) +
                         "-" + (t.End - 1).ToString().PadRight(7) + " (" + FormatDuration(t.End - t.Lba) + ")");
            foreach (var t in p.Toc.OtherSessions)
                log.Info("  Track " + t.Number.ToString("00") + " in a later session (LBA " + t.Lba + "): not copied.");
        }

        private static string FormatDuration(long sectors)
        {
            long seconds = sectors / 75;
            return (seconds / 60) + ":" + (seconds % 60).ToString("00");
        }

        private void DecideSize()
        {
            if (RawCd && Toc != null)
            {
                // The TOC is the only reliable size of an audio CD (READ CAPACITY can stop at the last data track).
                TotalSectors = Toc.FirstSessionEnd;
                TotalSource = "CD TOC (first session)";
                return;
            }
            long structure = -1;
            if (Pfi != null)
            {
                if (Pfi.NumberOfLayers == 1 || Pfi.OppositeTrackPath) structure = Pfi.TotalSectors;
                else Warnings.Add("PTP dual-layer DVD: the structure size does not cover layer 1; using READ CAPACITY.");
            }

            if (structure > 0)
            {
                TotalSectors = structure;
                TotalSource = "DVD structure";
                if (ReadCapacitySectors > 0 && ReadCapacitySectors != structure)
                    Warnings.Add("READ CAPACITY (" + ReadCapacitySectors + ") differs from the structure (" + structure +
                                 "). Expected for an OTP DVD-9 on this drive; the structure wins.");
            }
            else if (ReadCapacitySectors > 0)
            {
                TotalSectors = ReadCapacitySectors;
                TotalSource = "READ CAPACITY";
            }
            else if (Iso9660Sectors > 0)
            {
                TotalSectors = Iso9660Sectors;
                TotalSource = "ISO9660 volume";
            }

            if (Iso9660Sectors > 0 && TotalSectors > 0 && Iso9660Sectors != TotalSectors)
            {
                Warnings.Add("The ISO9660 volume says " + Iso9660Sectors + " sectors and the disc " + TotalSectors + ".");
                if (Iso9660Sectors > TotalSectors)
                {
                    // Better to copy too much (the drive refuses past the end and that goes into the map) than to cut data.
                    TotalSectors = Iso9660Sectors;
                    TotalSource += " (extended to the ISO9660 size)";
                }
            }
        }

        public IEnumerable<string> Describe()
        {
            if (!Ready)
            {
                yield return "No disc ready: " + NotReadyReason;
                yield break;
            }
            string media = Profile >= 0 ? MmcProfiles.Name(Profile) : "unknown media";
            if (Pfi != null && Pfi.NumberOfLayers > 1)
                media += ", 2 layers (" + (Pfi.OppositeTrackPath ? "OTP" : "PTP") + ")";
            else if (Pfi != null)
                media += ", 1 layer";
            yield return media;
            yield return "Volume: " + (VolumeLabel.Length > 0 ? VolumeLabel : "(no ISO9660)") + (Udf ? " | UDF" : "");
            if (Toc != null)
                yield return "CD: " + Toc.Describe() + (RawCd ? " | copied raw to .bin + .cue" : "");
            if (CdInfo != null)
                yield return "Album: " + CdInfo.DisplayName + " (" + CdInfo.Source + ")";
            if (MmcProfiles.IsBluray(Profile) && Udf)
                yield return "Protection: " + (Aacs ? "AACS" + (Bdplus ? " + BD+" : "") + " (decrypted while copying with the Blu-ray key files)" : "none") +
                             (Files.Count > 0 ? " | " + Files.Count + " files" : "");
            if (BdMeta != null && BdMeta.Name.Length > 0)
                yield return "Title: " + BdMeta.Name + (BdMeta.NumSets > 1 ? " (disc " + BdMeta.SetNumber + " of " + BdMeta.NumSets + ")" : "");
            if (BdTitles != null && BdMainTitle >= 0)
                yield return "Main title: " + Bluray.Nav.BdTitles.Describe(BdTitles[BdMainTitle]);
            if (BdTitles != null)
            {
                int longOnes = 0;
                foreach (var t in BdTitles) if (t.Length.TotalMinutes >= 10) longOnes++;
                yield return "Titles: " + BdPlaylists + " playlists, " + BdTitles.Count + " distinct of 1 minute or more, " +
                             longOnes + " of 10 minutes or more (list in the log)";
            }
            if (DvdInfo != null && DvdInfo.Titles.Count > 0)
                yield return "Titles: " + DvdInfo.Titles.Count + (DvdInfo.MainTitle >= 0 ? " | main: " + DvdInfo.Titles[DvdInfo.MainTitle].Describe() : "") +
                             (DvdInfo.Unused != null && DvdInfo.Unused.Sectors > 0 ? " | " + DvdInfo.Unused.Sectors.ToString("N0") + " VOB sectors outside every title" : "");
            if (BdIndex != null && BdIndex.BdjMenus)
                yield return "Menus: BD-J (Java). They need a player with Java: PowerDVD, or VLC / Kodi with a 64-bit Java installed; without it the titles play with no menu";
            yield return "Size: " + TotalSectors.ToString("N0") + " sectors (" + FormatSize(TotalSectors, SectorBytes) + ")" +
                         (Pfi != null && Pfi.NumberOfLayers > 1 ? " | layer change at LBA " + Pfi.Layer0Sectors.ToString("N0") : "");
            if (Cpst >= 0)
                yield return "Protection: " + CpstName(Cpst) + (Cpst == 1 ? " (the image may come out scrambled)" : "") +
                             (Files.Count > 0 ? " | " + Files.Count + " files" : "") +
                             (Warnings.Count > 0 ? " | " + Warnings.Count + " warning(s) in the log" : "");
        }

        /// <summary>BDMV/index.bdmv (a few KiB): are the menus BD-J? Best effort; a failure only costs the hint.</summary>
        private static async Task ReadIndexAsync(DiscProbe p, Bluray.UdfReader udf, Logger log)
        {
            var f = udf.Find("BDMV/index.bdmv");
            if (f == null) return;
            try
            {
                string error;
                var index = Bluray.BdIndex.Parse(await udf.ReadAllAsync(f, 1 << 20), out error);
                if (index == null)
                {
                    log.Info("BDMV/index.bdmv: " + error + ".");
                    return;
                }
                p.BdIndex = index;
                log.Info("Navigation (index.bdmv): " + index.Describe() + "." +
                         (index.BdjMenus ? " The menus are BD-J programs: they need a player with Java (PowerDVD, or VLC / Kodi with a 64-bit Java); " +
                                           "without Java the titles play but no menu appears. The copy keeps them as they are." : ""));
            }
            catch (Exception ex)
            {
                log.Info("BDMV/index.bdmv could not be read: " + ex.Message);
            }
        }

        /// <summary>Discs with obfuscated playlists can carry thousands; past this many only the count is given.</summary>
        private const int MaxPlaylists = 2000;
        private const uint MinTitleSeconds = 60;

        /// <summary>
        /// The disc's name (META/DL) and titles (PLAYLIST), with the libbluray navigation ports in
        /// Bluray/Nav. Small files read through UDF; best effort: a failure only costs the information.
        /// </summary>
        private static async Task ReadNavigationAsync(DiscProbe p, Bluray.UdfReader udf, Logger log)
        {
            try
            {
                var metaNames = new List<string>();
                var playlists = new List<Bluray.UdfFile>();
                foreach (var f in udf.Files)
                {
                    string path = f.Path.Replace('\\', '/');
                    if (path.StartsWith("BDMV/META/DL/", StringComparison.OrdinalIgnoreCase) && path.IndexOf('/', 13) < 0)
                        metaNames.Add(path.Substring(13));
                    else if (path.StartsWith("BDMV/PLAYLIST/", StringComparison.OrdinalIgnoreCase) && path.IndexOf('/', 14) < 0 &&
                             path.EndsWith(".mpls", StringComparison.OrdinalIgnoreCase))
                        playlists.Add(f);
                }

                string metaFile = Bluray.Nav.BdMeta.Choose(metaNames);
                if (metaFile != null)
                {
                    var mf = udf.Find("BDMV/META/DL/" + metaFile);
                    string error;
                    var meta = mf != null ? Bluray.Nav.BdMeta.Parse(await udf.ReadAllAsync(mf, 1 << 20), metaFile.Substring(5, 3), out error) : null;
                    if (meta != null && meta.Name.Length > 0)
                    {
                        p.BdMeta = meta;
                        log.Info("Disc title (" + metaFile + "): " + meta.Describe() + ".");
                    }
                }

                p.BdPlaylists = playlists.Count;
                if (playlists.Count == 0) return;
                if (playlists.Count > MaxPlaylists)
                {
                    log.Info("Titles: " + playlists.Count + " playlists (obfuscated?); not listed.");
                    return;
                }
                playlists.Sort((a, b) => string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase));
                var parsed = new List<KeyValuePair<string, Bluray.Nav.Mpls>>();
                int bad = 0;
                foreach (var f in playlists)
                {
                    string error;
                    var pl = Bluray.Nav.Mpls.Parse(await udf.ReadAllAsync(f, 1 << 20), out error);
                    if (pl != null) parsed.Add(new KeyValuePair<string, Bluray.Nav.Mpls>(f.Path.Substring(14), pl));
                    else bad++;
                }
                int main;
                p.BdTitles = Bluray.Nav.BdTitles.Relevant(parsed, MinTitleSeconds, out main);
                p.BdMainTitle = main;
                log.Info("Titles: " + playlists.Count + " playlists" + (bad > 0 ? " (" + bad + " unreadable)" : "") + ", " + p.BdTitles.Count +
                         " distinct of " + MinTitleSeconds + " s or more" +
                         (main >= 0 ? "; main title " + Bluray.Nav.BdTitles.Describe(p.BdTitles[main]) : "") + ".");
                var byLength = new List<Bluray.Nav.BdTitle>(p.BdTitles);
                byLength.Sort((a, b) => b.Playlist.Duration.CompareTo(a.Playlist.Duration));
                foreach (var t in byLength)
                    log.Info("  " + Bluray.Nav.BdTitles.Describe(t) + " | clips " + string.Join(", ", t.Clips));
            }
            catch (Exception ex)
            {
                log.Info("Titles could not be read: " + ex.Message);
            }
        }

        /// <summary>
        /// DVD-Video: titles, chapters and lengths from the IFO files, and the VOB sectors outside every
        /// cell (the libdvdread/libdvdnav ports in Dvd/). IFO files are never scrambled, so this works
        /// before CSS is set up. Best effort: a failure only costs the information.
        /// </summary>
        private static async Task ReadDvdNavigationAsync(DiscProbe p, OpticalDrive drive, uint timeout, Logger log)
        {
            try
            {
                Dvd.DvdNav.SectorRead read = async (lba, count) =>
                {
                    var b = new byte[count * SectorSize];
                    var r = await drive.SendAsync(ScsiCommands.Read10((uint)lba, count), b.Length, b, 0, timeout);
                    return r.Success && r.DataLength >= b.Length ? b : null;
                };
                var nav = await Dvd.DvdNav.ReadAsync(read, p.Files);
                if (nav == null) return;
                p.DvdInfo = nav;
                foreach (var n in nav.Notes) log.Info("DVD navigation: " + n + ".");
                log.Info("DVD titles: " + nav.Titles.Count + (nav.Provider.Length > 0 ? " (provider \"" + nav.Provider + "\")" : "") +
                         (nav.MainTitle >= 0 ? "; main " + nav.Titles[nav.MainTitle].Describe() : "") + ".");
                foreach (var t in nav.Titles)
                    if (t.Duration.TotalSeconds >= MinTitleSeconds) log.Info("  " + t.Describe());
                if (nav.Unused != null)
                {
                    log.Info("DVD VOB sectors: " + nav.VobSectors + ", of which " + nav.Unused.Sectors + " in " + nav.Unused.Count +
                             " range(s) are played by no title or menu" +
                             (nav.Unused.Sectors > 0 ? "; if they cannot be read (protections such as ARccOS put bad sectors there) " +
                                                       "the copy leaves them as zeros instead of insisting" : "") + ".");
                    int shown = 0;
                    foreach (var r in nav.Unused.Ranges())
                    {
                        if (++shown > 20) { log.Info("  ..."); break; }
                        var f = IsoFiles.FileAt(p.Files, r[0]);
                        log.Info("  LBA " + r[0] + "-" + (r[1] - 1) + " (" + (r[1] - r[0]) + ")" + (f != null ? " in " + f.Path : ""));
                    }
                }
            }
            catch (Exception ex)
            {
                log.Info("DVD navigation could not be read: " + ex.Message);
            }
        }

        private static string CpstName(int cpst)
        {
            switch (cpst)
            {
                case 0: return "none";
                case 1: return "CSS/CPPM";
                case 2: return "CPRM";
                default: return "code 0x" + cpst.ToString("X2");
            }
        }

        public static string FormatSize(long sectors)
        {
            return FormatSize(sectors, SectorSize);
        }

        public static string FormatSize(long sectors, int bytesPerSector)
        {
            if (sectors < 0) return "?";
            double bytes = sectors * (double)bytesPerSector;
            return bytes < 1073741824.0 ? (bytes / 1048576.0).ToString("0.0") + " MiB"
                                        : (bytes / 1073741824.0).ToString("0.00") + " GiB";
        }
    }
}
