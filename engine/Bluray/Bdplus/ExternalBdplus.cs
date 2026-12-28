// SPDX-License-Identifier: GPL-2.0-or-later
// An outside BD+ implementation an app can offer to the copy (on the PC: a library with the libbdplus
// API, such as MakeMKV's libmmbd, found on the system and accepted by the user). The engine uses it
// the way libbluray uses libbdplus when a disc is played without menus: start, the "conversion table"
// event with the number of titles, then a fixup of every decrypted aligned unit of each clip.

using System;

namespace xISOBurn.Bluray.Bdplus
{
    /// <summary>The disc's files for an outside implementation: paths relative to the disc root ("BDSVM/00000.svm").</summary>
    internal interface IDiscFiles
    {
        /// <summary>Size in bytes; -1 if there is no such file.</summary>
        long Size(string path);

        /// <summary>Reads up to 'count' bytes at 'offset'; the bytes read, or -1 if there is no such file.</summary>
        int Read(string path, long offset, byte[] buf, int bufOffset, int count);
    }

    internal interface IBdplusExternal : IDisposable
    {
        /// <summary>For the log, e.g. "MakeMKV libmmbd 1.8.0 (C:\...\libmmbd64.dll)".</summary>
        string Name { get; }

        /// <summary>
        /// Opens the implementation for this disc: Volume ID and media key from AACS (mk may be null),
        /// the number of titles in index.bdmv. Returns null when the fixups are ready, otherwise why not.
        /// Synchronous: it may run the disc's BD+ program, so call it on a worker thread.
        /// </summary>
        string Start(IDiscFiles files, byte[] vid, byte[] mk, int titles);

        /// <summary>The disc's content code generation, or -1 if the implementation does not say.</summary>
        int Generation { get; }

        /// <summary>What the implementation reported while starting (return codes, files it read), for the log.</summary>
        string Details { get; }

        /// <summary>
        /// Applies the fixups of clip 'clip' (00800.m2ts = 800) to 'len' decrypted bytes found at byte
        /// 'offset' of that file, in buf[off..]. Returns the number of fixups applied (0 for none here),
        /// or -1 when the clip has no fixups at all. Applying them twice gives the same bytes.
        /// </summary>
        int Fixup(uint clip, long offset, byte[] buf, int off, int len);
    }
}
