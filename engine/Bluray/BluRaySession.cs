// SPDX-License-Identifier: GPL-2.0-or-later
// Blu-ray decryption while copying: AACS (libaacs port) on every 6144-byte aligned unit of the
// BDMV/STREAM/*.m2ts files, then the BD+ fixups (libbdplus port), so the ISO plays without keys.

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using xISOBurn.Bluray.Aacs;
using xISOBurn.Bluray.Bdplus;
using xISOBurn.Core;
using xISOBurn.Scsi;
using xISOBurn.Util;

namespace xISOBurn.Bluray
{
    internal sealed class BluRaySession
    {
        private const int SectorSize = OpticalDrive.SectorSize;
        private const int UnitSectors = 3;
        private const int UnitBytes = AacsSession.AlignedUnit;

        private readonly OpticalDrive _drive;
        private readonly Logger _log;
        private readonly uint _timeout;
        private readonly string _keys;
        private UdfReader _udf;
        private AacsSession _aacs;

        private sealed class StreamFile
        {
            public UdfFile File;
            public uint Clip;
            public long Units;
            public int CpsUnit = -1;
            public List<BdplusPatch> Patches;
            /// <summary>The outside BD+ implementation has no fixups for this clip.</summary>
            public bool NoExternalFixups;
        }

        private struct Run
        {
            public long Lba, Sectors, FileSector;
            public StreamFile S;
        }

        private readonly List<StreamFile> _streams = new List<StreamFile>();
        private readonly List<Run> _runs = new List<Run>(); // sorted by Lba

        public bool AacsReady { get; private set; }
        public bool BdplusReady { get; private set; }
        /// <summary>The disc uses BD+ but no conversion table was obtained: the copy lacks the BD+ fixups.</summary>
        public bool BdplusMissing { get; private set; }
        public long UnitsDecrypted, UnitsFailed, PatchesApplied;

        /// <summary>
        /// An outside BD+ implementation the app offers (on the PC, MakeMKV's libmmbd when the user accepts
        /// it); tried first on a BD+ disc. The app owns it and disposes of it after the copy. Set before StartAsync.
        /// </summary>
        public IBdplusExternal ExternalBdplus;
        private IBdplusExternal _ext;

        /// <summary>Where the BD+ fixups come from, for the log ("" when BD+ is not applied).</summary>
        public string BdplusSource { get; private set; } = "";

        /// <summary>
        /// "Mark the image as decrypted": rename AACS to AACX (and BDSVM to MAKEMKV, or BDSVX, when BD+ was applied) in the
        /// image's directory, main and mirror metadata, so players that see those folders (libbluray: VLC,
        /// Kodi...) treat the disc as unprotected. Set before StartAsync.
        /// </summary>
        public bool MarkDecrypted;

        private sealed class Rename
        {
            public long Lba;
            public UdfDirEntry Entry;
            public string From, To;
            /// <summary>0: same-length name; 1: longer name in the root directory's data; 2: the root's file entry.</summary>
            public int Kind;
        }

        /// <summary>
        /// "BDSVM" (or the "BDSVX" of an older marked image) becomes "MAKEMKV": libbluray (VLC, Kodi) then sees
        /// a MakeMKV backup and its BD-J layer answers the disc's BD+ handshake itself, so the menus run
        /// (disc.c disc_get_data, org.videolan.mmbd). The longer name grows the root directory by a few bytes
        /// in its sector, and its file entry with it (main and mirror metadata). False if the layout does
        /// not allow it (the caller then falls back to BDSVX).
        /// </summary>
        private bool PlanMakemkv()
        {
            var root = _udf.Root;
            UdfDirEntry e = null;
            foreach (var x in _udf.Entries)
                if (x.IsDirectory && string.Equals(x.Path, "BDSVM", StringComparison.Ordinal)) e = x;
            if (root == null || root.Embedded || root.FeLba < 0 || root.DataLba < 0 || root.Size + 4 > SectorSize ||
                e == null || e.Lba != root.DataLba || e.Offset + e.Length > root.Size)
                return false;
            foreach (var lba in new[] { root.DataLba, _udf.MirrorLba(root.DataLba) })
                if (lba >= 0) _renames.Add(new Rename { Lba = lba, Entry = e, From = "BDSVM", To = "MAKEMKV", Kind = 1 });
            foreach (var lba in new[] { root.FeLba, _udf.MirrorLba(root.FeLba) })
                if (lba >= 0) _renames.Add(new Rename { Lba = lba, Entry = e, Kind = 2 });
            Log("Blu-ray: the image will have BDSVM renamed to MAKEMKV (root directory at sector " + root.DataLba + ", its entry at " +
                root.FeLba + ", and their mirrors), so libbluray players (VLC, Kodi) see a MakeMKV-style backup and run its BD-J menus.");
            return true;
        }

        private readonly List<Rename> _renames = new List<Rename>();
        public int RenamesApplied;

        private void PlanRename(string from, string to)
        {
            UdfDirEntry e = null;
            foreach (var x in _udf.Entries)
                if (x.IsDirectory && string.Equals(x.Path, from, StringComparison.Ordinal)) e = x;
            if (e == null || e.Lba < 0 || e.Offset + e.Length > SectorSize)
            {
                Log("Blu-ray: cannot mark " + from + " as decrypted (its directory entry is not in one sector of the image).");
                return;
            }
            _renames.Add(new Rename { Lba = e.Lba, Entry = e, From = from, To = to });
            long mirror = _udf.MirrorLba(e.Lba);
            if (mirror >= 0 && mirror != e.Lba) _renames.Add(new Rename { Lba = mirror, Entry = e, From = from, To = to });
            Log("Blu-ray: the image will have " + from + " renamed to " + to + " (sector " + e.Lba +
                (mirror >= 0 && mirror != e.Lba ? ", mirror " + mirror : "") + "), so players treat it as an unprotected disc.");
        }

        /// <summary>Bytes the root directory grows by when 'e' (BDSVM) is named MAKEMKV.</summary>
        private static int MakemkvGrowth(UdfDirEntry e)
        {
            int liu = e.NameOffset - 38;
            return ((38 + liu + "MAKEMKV".Length + 1 + 3) & ~3) - e.Length;
        }

        /// <summary>Applies the planned renames to the sectors in buf (count sectors starting at lba).</summary>
        private void ApplyRenames(long lba, byte[] buf, int count)
        {
            foreach (var r in _renames)
            {
                if (r.Lba < lba || r.Lba >= lba + count) continue;
                int at = (int)(r.Lba - lba) * SectorSize;
                bool done;
                if (r.Kind == 1)
                    done = UdfReader.GrowRenameEntry(buf, at, r.Entry.Offset, _udf.Root.Size, new[] { "BDSVM", "BDSVX" }, r.To) > 0;
                else if (r.Kind == 2)
                    done = UdfReader.GrowEntrySize(buf, at, _udf.Root.Size, MakemkvGrowth(r.Entry));
                else
                    done = UdfReader.RenameEntry(buf, at + r.Entry.Offset, r.Entry, r.From, r.To);
                if (done) RenamesApplied++;
            }
        }
        private bool _failureLogged;

        /// <summary>The keys folder: KEYDB.cfg etc. in it, BD+ player files in bdplus/vm0.</summary>
        public static string KeysFolder(string dataFolder) { return Path.Combine(dataFolder, "keys"); }

        public BluRaySession(OpticalDrive drive, Logger log, uint timeoutSeconds, string keysFolder)
        {
            _drive = drive;
            _log = log;
            _timeout = Math.Min(timeoutSeconds, 20u);
            _keys = keysFolder;
        }

        private void Log(string s) { _log.Info(s); }

        private async Task<bool> ReadSectorsAsync(long lba, int count, byte[] buf)
        {
            return await _drive.ReadSectorsAsync(lba, count, buf, _timeout);
        }

        /// <summary>Lists the UDF file system of a BD (for the file coverage report). Null if it cannot be read.</summary>
        public static async Task<UdfReader> ReadFileSystemAsync(OpticalDrive drive, uint timeout, Logger log)
        {
            var udf = new UdfReader(async (lba, count, buf) =>
            {
                return await drive.ReadSectorsAsync(lba, count, buf, timeout);
            });
            string err = await udf.OpenAsync();
            if (err != null)
            {
                log.Info("UDF: " + err + ".");
                return null;
            }
            return udf;
        }

        // ------------------------------------------------------------ setup

        public async Task<bool> StartAsync(CancellationToken ct)
        {
            _log.Section("Blu-ray (AACS / BD+)");
            Directory.CreateDirectory(_keys);
            _udf = new UdfReader(ReadSectorsAsync);
            string err = await _udf.OpenAsync();
            if (err != null)
            {
                Log("Blu-ray: the UDF file system could not be read: " + err + ". The copy goes on without decryption.");
                return false;
            }

            foreach (var f in _udf.Files)
            {
                string p = f.Path.ToUpperInvariant();
                if (!p.StartsWith("BDMV/STREAM/") || !p.EndsWith(".M2TS")) continue;
                string name = Path.GetFileNameWithoutExtension(f.Path);
                uint clip;
                if (!uint.TryParse(name, out clip)) continue;
                var s = new StreamFile { File = f, Clip = clip, Units = f.Size / UnitBytes };
                _streams.Add(s);
                foreach (var e in f.Extents)
                {
                    if (e.FileOffset % SectorSize != 0) continue;
                    _runs.Add(new Run { Lba = e.Lba, Sectors = (e.Length + SectorSize - 1) / SectorSize, FileSector = e.FileOffset / SectorSize, S = s });
                }
            }
            _runs.Sort((a, b) => a.Lba.CompareTo(b.Lba));
            long streamBytes = 0;
            foreach (var s in _streams) streamBytes += s.File.Size;
            Log("Blu-ray: " + _udf.Files.Count + " files, " + _streams.Count + " stream file(s) (" + (streamBytes / 1073741824.0).ToString("0.00") + " GiB).");
            if (_udf.Find("AACS/Unit_Key_RO.inf") == null)
            {
                Log("Blu-ray: no AACS directory: the disc is not encrypted.");
                return false;
            }

            AacsDrive drive = new AacsDrive(_drive, _timeout, Log);
            try
            {
                bool active = await drive.CheckAacsAsync();
                Log("AACS drive: " + drive.FeatureSummary + (active ? "" : " (not reported active; trying anyway)") + ".");
            }
            catch (Exception ex) { Log("AACS drive: " + ex.Message); }

            _aacs = new AacsSession(ReadDiscFileAsync, drive, _keys, Log);
            bool ok;
            try { ok = await _aacs.OpenAsync(); }
            catch (Exception ex)
            {
                Log("AACS: error: " + ex.GetType().Name + ": " + ex.Message);
                ok = false;
            }
            ct.ThrowIfCancellationRequested();
            if (!ok)
            {
                Log("AACS: not set up: " + (_aacs.Error ?? "see above") + ". The video is copied encrypted.");
                return false;
            }
            AacsReady = true;
            Log("AACS: ready; the stream files are decrypted while copying.");

            await StartBdplusAsync(ct);
            if (MarkDecrypted)
            {
                PlanRename("AACS", "AACX");
                if (BdplusReady && !PlanMakemkv()) PlanRename("BDSVM", "BDSVX");
            }
            return true;
        }

        private async Task<byte[]> ReadDiscFileAsync(string path)
        {
            var f = _udf.Find(path);
            if (f == null) return null;
            return await _udf.ReadAllAsync(f, 16 * 1024 * 1024);
        }

        private void LogMissingFixups(byte[] mk, int generation)
        {
            BdplusMissing = true;
            Log("BD+: no conversion table. The copy is decrypted (AACS) but the BD+ fixups are missing: " +
                "the video of this disc will show errors until a player with BD+ support (or a conversion table) fixes it.");
            Log("BD+: " + BdplusSession.InstallHint(mk, generation));
        }

        private async Task StartBdplusAsync(CancellationToken ct)
        {
            var svmFile = _udf.Find("BDSVM/00000.svm");
            if (svmFile == null)
            {
                Log("BD+: not used by this disc.");
                return;
            }
            Log("BD+: the disc uses BD+ (BDSVM/00000.svm, " + svmFile.Size.ToString("N0") + " bytes).");
            // The media key names a cached conversion table, also in the advice when BD+ cannot be applied.
            byte[] mk = await _aacs.GetMediaKeyAsync();
            if (ExternalBdplus != null && await StartExternalAsync(mk, ct)) return;
            // Like libbdplus (loader_load_svm), only the 0x18-byte header and the code section it
            // declares are read, at most the VM's memory: discs pad the file (20 MiB is common), so
            // its size says nothing. Reading the whole file and refusing it when larger than the
            // memory left BD+ unapplied on such discs.
            long want = Math.Min(svmFile.Size, (long)DlxVm.MemorySize + 0x18);
            var svm = new byte[want];
            int got = await _udf.ReadAsync(svmFile, 0, svm, 0, (int)want);
            if (got != want)
            {
                Log("BD+: BDSVM/00000.svm could not be read (" + got.ToString("N0") + " of " + want.ToString("N0") + " bytes).");
                LogMissingFixups(mk, -1);
                return;
            }
            byte[] vid = await _aacs.GetVolumeIdAsync();
            var clips = new List<uint>();
            foreach (var s in _streams) clips.Add(s.Clip);
            var session = new BdplusSession(Path.Combine(_keys, "bdplus"), Log);
            bool ok;
            try
            {
                ok = await Task.Run(() => session.Run(svm, vid, mk, clips, ReadDiscFileSync, ct));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log("BD+: error: " + ex.GetType().Name + ": " + ex.Message);
                ok = false;
            }
            if (!ok)
            {
                LogMissingFixups(mk, session.Generation);
                return;
            }
            foreach (var s in _streams)
            {
                List<BdplusPatch> p;
                if (session.Patches.TryGetValue(s.Clip, out p)) s.Patches = p;
            }
            _segk = session.StreamTable;
            BdplusReady = true;
            BdplusSource = session.Source;
        }

        /// <summary>The disc's files for the outside implementation, read through this session's UDF reader.</summary>
        private sealed class DiscFiles : IDiscFiles
        {
            private readonly BluRaySession _s;
            public DiscFiles(BluRaySession s) { _s = s; }

            private static string Clean(string path) { return (path ?? "").Replace('\\', '/').TrimStart('/'); }

            public long Size(string path)
            {
                var f = _s._udf.Find(Clean(path));
                return f != null ? f.Size : -1;
            }

            public int Read(string path, long offset, byte[] buf, int bufOffset, int count)
            {
                return _s.ReadDiscFileSync(Clean(path), offset, buf, bufOffset, count);
            }
        }

        /// <summary>
        /// The outside BD+ implementation (libbluray's no-menu sequence: start, then the conversion table event
        /// with the number of titles). True when it is in use; false, with the reason in the log, otherwise:
        /// the copy then goes on with the built-in libbdplus port.
        /// </summary>
        private async Task<bool> StartExternalAsync(byte[] mk, CancellationToken ct)
        {
            var ext = ExternalBdplus;
            byte[] vid = await _aacs.GetVolumeIdAsync();
            if (vid == null)
            {
                Log("BD+: " + ext.Name + " not used: no Volume ID.");
                return false;
            }
            int titles = 0;
            var index = await ReadDiscFileAsync("BDMV/index.bdmv");
            string err;
            var parsed = index != null ? BdIndex.Parse(index, out err) : null;
            if (parsed != null) titles = parsed.Titles;
            Log("BD+: starting " + ext.Name + " (" + titles + " title(s))...");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string why;
            try { why = await Task.Run(() => ext.Start(new DiscFiles(this), vid, mk, titles), ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { why = ex.GetType().Name + ": " + ex.Message; }
            if (!string.IsNullOrEmpty(ext.Details)) Log("BD+: " + ext.Name + ": " + ext.Details + ".");
            if (why != null)
            {
                Log("BD+: " + ext.Name + " could not be used: " + why + ". Trying the built-in BD+ instead.");
                return false;
            }
            _ext = ext;
            BdplusReady = true;
            BdplusSource = ext.Name;
            Log("BD+: " + ext.Name + " ready in " + sw.Elapsed.TotalSeconds.ToString("0.0") + " s" +
                (ext.Generation >= 0 ? " (content code generation " + ext.Generation + ")" : "") +
                "; the fixups are applied to each stream unit as it is copied.");
            return true;
        }

        // ------------------------------------------------------------ BD+ stream fixups (SEGK)

        private ConvTable _segk;
        public long StreamPatchesApplied;

        /// <summary>The BD+ table is a segment key table: the fixups need StreamPassAsync over the finished image.</summary>
        public bool NeedsStreamPass { get { return _segk != null; } }

        /// <summary>
        /// Segment key tables: reads each clip of the image in order, one aligned unit at a time (as a
        /// player does), takes the patch entries from its descriptor 0x89 packets (SegkStream) and writes
        /// the patched units back. Units not read yet are skipped (the stream state restarts after them).
        /// Running it again gives the same result: the descriptors are not patched, so the patches repeat.
        /// </summary>
        public async Task<long> StreamPassAsync(System.IO.Stream image, SectorStateMap map, Action<long> progress, CancellationToken ct)
        {
            long changedUnits = 0;
            if (_segk == null) return 0;
            var unit = new byte[UnitBytes];
            var before = new byte[UnitBytes];
            foreach (var s in _streams)
            {
                var st = SegkStream.ForClip(_segk, s.Clip);
                if (st == null)
                {
                    progress(s.Units * UnitSectors);
                    continue;
                }
                if (st.MissingKeys > 0)
                    Log("BD+: " + s.File.Path + ": " + st.MissingKeys + " of the segment keys are missing (often the first one; not fatal).");
                st.Seek(0);
                bool seekNeeded = false;
                long clipPatches = 0;
                for (long n = 0; n < s.Units; n++)
                {
                    if ((n & 255) == 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        progress(UnitSectors * 256);
                        await Task.Yield();
                    }
                    var lbas = new long[UnitSectors];
                    bool ok = true;
                    for (int k = 0; k < UnitSectors && ok; k++)
                    {
                        lbas[k] = LbaOfFileSector(s, n * UnitSectors + k);
                        ok = lbas[k] >= 0 && map.Get(lbas[k]) == SectorState.Ok;
                    }
                    if (!ok)
                    {
                        seekNeeded = true; // a gap: continue after it, as a player would after a seek
                        continue;
                    }
                    if (seekNeeded)
                    {
                        st.Seek((ulong)(n * UnitBytes));
                        seekNeeded = false;
                    }
                    for (int k = 0; k < UnitSectors; k++) ReadImage(image, lbas[k], unit, k * SectorSize);
                    if (AacsSession.IsEncrypted(unit, 0)) { seekNeeded = true; continue; } // AACS failed on it
                    Buffer.BlockCopy(unit, 0, before, 0, UnitBytes);
                    int applied = st.Patch(unit, 0, UnitBytes);
                    if (applied < 0) { seekNeeded = true; continue; }
                    clipPatches += applied;
                    if (Bytes.Equal(unit, 0, before, 0, UnitBytes)) continue;
                    for (int k = 0; k < UnitSectors; k++)
                    {
                        image.Seek(lbas[k] * SectorSize, SeekOrigin.Begin);
                        image.Write(unit, k * SectorSize, SectorSize);
                    }
                    changedUnits++;
                }
                StreamPatchesApplied += clipPatches;
                Log("BD+: " + s.File.Path + ": " + st.Injected.ToString("N0") + " patch entr(y/ies) found in the stream, " +
                    clipPatches.ToString("N0") + " patch(es) applied.");
            }
            return changedUnits;
        }

        /// <summary>BD+ file access (blocking; runs on the VM thread, with no copy in progress).</summary>
        private int ReadDiscFileSync(string path, long offset, byte[] buf, int bufOffset, int count)
        {
            var f = _udf.Find(path.TrimStart('/'));
            if (f == null) return -1;
            if (count == 0) return 0;
            return _udf.ReadAsync(f, offset, buf, bufOffset, count).GetAwaiter().GetResult();
        }

        // ------------------------------------------------------------ sector -> aligned unit

        private int FindRun(long lba)
        {
            int lo = 0, hi = _runs.Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                var r = _runs[mid];
                if (lba < r.Lba) hi = mid - 1;
                else if (lba >= r.Lba + r.Sectors) lo = mid + 1;
                else return mid;
            }
            return -1;
        }

        private static long LbaOfFileSector(StreamFile s, long fileSector)
        {
            long off = fileSector * SectorSize;
            foreach (var e in s.File.Extents)
                if (off >= e.FileOffset && off < e.FileOffset + e.Length)
                    return e.Lba + (off - e.FileOffset) / SectorSize;
            return -1;
        }

        private struct UnitRef
        {
            public StreamFile S;
            public long Unit;
            public long[] Lbas; // the 3 sectors
        }

        private bool UnitAt(long lba, out UnitRef u)
        {
            u = default(UnitRef);
            int i = FindRun(lba);
            if (i < 0) return false;
            var r = _runs[i];
            long fileSector = r.FileSector + (lba - r.Lba);
            long unit = fileSector / UnitSectors;
            if (unit >= r.S.Units) return false;
            u.S = r.S;
            u.Unit = unit;
            u.Lbas = new long[UnitSectors];
            for (int k = 0; k < UnitSectors; k++)
            {
                long fs = unit * UnitSectors + k;
                u.Lbas[k] = fs >= r.FileSector && fs < r.FileSector + r.Sectors ? r.Lba + (fs - r.FileSector) : LbaOfFileSector(r.S, fs);
                if (u.Lbas[k] < 0) return false;
            }
            return true;
        }

        public bool Active { get { return AacsReady || BdplusReady; } }

        // ------------------------------------------------------------ decryption

        /// <summary>AACS + BD+ on one unit in buf[off..off+6144). Returns true if the unit is now plain.</summary>
        private bool ProcessUnit(StreamFile s, long unit, byte[] buf, int off)
        {
            if (AacsReady && AacsSession.IsEncrypted(buf, off))
            {
                int cps = s.CpsUnit;
                if (_aacs.DecryptUnit(buf, off, ref cps))
                {
                    s.CpsUnit = cps;
                    UnitsDecrypted++;
                }
                else
                {
                    UnitsFailed++;
                    if (!_failureLogged)
                    {
                        _failureLogged = true;
                        Log("AACS: a unit of " + s.File.Path + " (unit " + unit + ") could not be decrypted with any unit key; " +
                            "such units are copied as read.");
                    }
                    return false;
                }
            }
            if (AacsSession.IsEncrypted(buf, off)) return false;
            if (_ext != null)
            {
                if (!s.NoExternalFixups)
                {
                    int n = _ext.Fixup(s.Clip, unit * UnitBytes, buf, off, UnitBytes);
                    if (n > 0) PatchesApplied += n;
                    else if (n < 0) s.NoExternalFixups = true;   // the clip has none: skip it from now on
                }
            }
            else if (s.Patches != null) ApplyPatches(s.Patches, unit * UnitBytes, buf, off);
            return true;
        }

        private void ApplyPatches(List<BdplusPatch> patches, long start, byte[] buf, int off)
        {
            long end = start + UnitBytes;
            int lo = 0, hi = patches.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (patches[mid].Offset + 5 <= start) lo = mid + 1; else hi = mid;
            }
            for (int i = lo; i < patches.Count && patches[i].Offset < end; i++)
            {
                var p = patches[i];
                for (int k = 0; k < 5; k++)
                {
                    long pos = p.Offset + k;
                    if (pos >= start && pos < end) buf[off + (int)(pos - start)] = p.Data[k];
                }
                PatchesApplied++;
            }
        }

        /// <summary>
        /// Called by the copy before 'count' sectors read at 'lba' (in buf[0..]) are written to the image.
        /// Units entirely in the buffer are processed in place. A unit cut by the start or end of the read
        /// is completed from the image when its other sectors are already there (map says Ok): the
        /// buffer part is fixed in place and the image part is written back here.
        /// </summary>
        public void ProcessRead(long lba, byte[] buf, int count, SectorStateMap map, System.IO.Stream image)
        {
            if (_renames.Count > 0) ApplyRenames(lba, buf, count);
            if (!Active || _runs.Count == 0) return;
            long end = lba + count;
            var done = new HashSet<long>();
            for (long s = lba; s < end; s++)
            {
                if (FindRun(s) < 0) continue;
                UnitRef u;
                if (!UnitAt(s, out u)) continue;
                if (done.Contains(u.Lbas[0])) continue;
                done.Add(u.Lbas[0]);

                bool inBuffer = true;
                for (int k = 0; k < UnitSectors; k++) if (u.Lbas[k] < lba || u.Lbas[k] >= end) inBuffer = false;
                if (inBuffer && u.Lbas[1] == u.Lbas[0] + 1 && u.Lbas[2] == u.Lbas[0] + 2)
                {
                    ProcessUnit(u.S, u.Unit, buf, (int)(u.Lbas[0] - lba) * SectorSize);
                    continue;
                }

                // Gather the unit from the buffer and the image.
                if (image == null) continue;
                bool complete = true;
                for (int k = 0; k < UnitSectors; k++)
                {
                    long l = u.Lbas[k];
                    if ((l < lba || l >= end) && map.Get(l) != SectorState.Ok) complete = false;
                }
                if (!complete) continue;
                var unit = new byte[UnitBytes];
                for (int k = 0; k < UnitSectors; k++)
                {
                    long l = u.Lbas[k];
                    if (l >= lba && l < end) Buffer.BlockCopy(buf, (int)(l - lba) * SectorSize, unit, k * SectorSize, SectorSize);
                    else ReadImage(image, l, unit, k * SectorSize);
                }
                if (!ProcessUnit(u.S, u.Unit, unit, 0)) continue;
                for (int k = 0; k < UnitSectors; k++)
                {
                    long l = u.Lbas[k];
                    if (l >= lba && l < end) Buffer.BlockCopy(unit, k * SectorSize, buf, (int)(l - lba) * SectorSize, SectorSize);
                    else
                    {
                        image.Seek(l * SectorSize, SeekOrigin.Begin);
                        image.Write(unit, k * SectorSize, SectorSize);
                    }
                }
            }
        }

        private static void ReadImage(System.IO.Stream image, long lba, byte[] dst, int off)
        {
            image.Seek(lba * SectorSize, SeekOrigin.Begin);
            int got = 0;
            while (got < SectorSize)
            {
                int r = image.Read(dst, off + got, SectorSize - got);
                if (r <= 0) break;
                got += r;
            }
        }

        /// <summary>
        /// For downloads that follow the copy: a sector of a stream unit whose other sectors have not been
        /// read yet is still encrypted in the image, and will change once the unit is complete.
        /// </summary>
        public bool IsHeld(long lba, SectorStateMap map)
        {
            if (!Active || FindRun(lba) < 0) return false;
            UnitRef u;
            if (!UnitAt(lba, out u)) return false;
            for (int k = 0; k < UnitSectors; k++)
                if (map.Get(u.Lbas[k]) == SectorState.Untried) return true;
            return false;
        }

        /// <summary>Total sectors of the stream files (for the progress of the image pass).</summary>
        public long StreamSectors
        {
            get
            {
                long n = 0;
                foreach (var s in _streams) n += s.Units * UnitSectors;
                return n;
            }
        }

        /// <summary>
        /// Resumed copy: decrypts and patches, in the image file, every complete unit that is still
        /// encrypted (or not patched yet: the BD+ patches can be applied again safely).
        /// </summary>
        public async Task<long> ImagePassAsync(System.IO.Stream image, SectorStateMap map, Action<long> progress, CancellationToken ct)
        {
            long changed = 0;
            // Directory sectors read in an earlier run, before the option was on.
            var sector = new byte[SectorSize];
            foreach (var r in _renames)
            {
                if (map.Get(r.Lba) != SectorState.Ok) continue;
                ReadImage(image, r.Lba, sector, 0);
                int applied = RenamesApplied;
                ApplyRenames(r.Lba, sector, 1);
                if (RenamesApplied == applied) continue;
                image.Seek(r.Lba * SectorSize, System.IO.SeekOrigin.Begin);
                image.Write(sector, 0, SectorSize);
            }
            var unit = new byte[UnitBytes];
            var before = new byte[UnitBytes];
            foreach (var s in _streams)
            {
                for (long n = 0; n < s.Units; n++)
                {
                    if ((n & 255) == 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        progress(UnitSectors * 256);
                        await Task.Yield();
                    }
                    var lbas = new long[UnitSectors];
                    bool ok = true;
                    for (int k = 0; k < UnitSectors && ok; k++)
                    {
                        lbas[k] = LbaOfFileSector(s, n * UnitSectors + k);
                        ok = lbas[k] >= 0 && map.Get(lbas[k]) == SectorState.Ok;
                    }
                    if (!ok) continue;
                    for (int k = 0; k < UnitSectors; k++) ReadImage(image, lbas[k], unit, k * SectorSize);
                    if (!AacsSession.IsEncrypted(unit, 0) && s.Patches == null && (_ext == null || s.NoExternalFixups)) continue;
                    Buffer.BlockCopy(unit, 0, before, 0, UnitBytes);
                    if (!ProcessUnit(s, n, unit, 0)) continue;
                    if (Bytes.Equal(unit, 0, before, 0, UnitBytes)) continue;
                    for (int k = 0; k < UnitSectors; k++)
                    {
                        image.Seek(lbas[k] * SectorSize, SeekOrigin.Begin);
                        image.Write(unit, k * SectorSize, SectorSize);
                    }
                    changed++;
                }
            }
            return changed;
        }
    }
}
