using System.IO;

namespace LibrePlay.App.IosControl
{
    /// <summary>
    /// Pinned, verified download sources for the optional dependencies the hub can install on
    /// demand. Kept in one place so versions/checksums are auditable. Nothing here is committed
    /// to the repo — these are fetched at click-time (audio codec is license-encumbered;
    /// Sideloader is GPL).
    /// </summary>
    public static class DependencySources
    {
        // --- Sideloader CLI (free Apple ID signing) — GPL-3.0. VERIFIED (downloaded + hashed). ---
        public static InstallSpec Sideloader() => new InstallSpec
        {
            Name = "Sideloader (free Apple ID signer)",
            Url = "https://github.com/Dadoum/Sideloader/releases/download/1.0-pre4/sideloader-cli-x86_64-windows-msvc.zip",
            Sha256 = "c60b7d92c6a5dcc312cb6eb2fe1a855326722aa0b3aebf6827689241dbc0f5a9",
            Format = "zip",
            License = "GPL-3.0 (https://github.com/Dadoum/Sideloader)",
            Items = new[]
            {
                new InstallItem
                {
                    EntryContains = "sideloader-cli-x86_64-windows-msvc.exe",
                    DestPath = IosControlPaths.SideloaderExe,
                },
            },
        };

        // --- Audio codec (libfdk-aac-2.dll) from MSYS2. VERIFIED: SHA256 recomputed against the
        // package's published hash; the DLL imports only KERNEL32/msvcrt so it's self-contained
        // (no libgcc/libstdc++/pthread needed). MSYS2 ships .pkg.tar.zst, so this uses the
        // zstd+tar path (managed zstd + System.Formats.Tar). Fraunhofer FDK AAC license. ---
        public static InstallSpec AudioCodec(string destDllPath) => new InstallSpec
        {
            Name = "AAC-ELD codec (libfdk-aac)",
            Url = "https://mirror.msys2.org/mingw/mingw64/mingw-w64-x86_64-fdk-aac-2.0.3-1-any.pkg.tar.zst",
            Sha256 = "c537fa3ee0ea37d149b8a1031414f3bf42586b3fda91c694836c445743373279",
            Format = "zst-tar",
            License = "Fraunhofer FDK AAC Codec Library license (not OSI; carries an AAC patent notice)",
            Items = new[]
            {
                new InstallItem
                {
                    EntryContains = "bin/libfdk-aac-2.dll",   // path inside the package
                    DestPath = destDllPath,
                },
            },
        };

        // --- Sideloader native runtime deps: one MSVC bundle with libimobiledevice + libplist +
        // OpenSSL 1.1 + all transitive deps. VERIFIED plain zip (SHA256 self-computed; upstream
        // publishes none, repo archived so the tag is immutable). We extract ALL DLLs because
        // Sideloader's loader may ask for any of several names/versions — the checkpoint reveals
        // if a specific name/OpenSSL-3 is still missing. ---
        public static InstallSpec SideloaderNativeDeps(string destDir) => new InstallSpec
        {
            Name = "Sideloader runtime libraries",
            Url = "https://github.com/libimobiledevice-win32/imobiledevice-net/releases/download/v1.3.17/libimobiledevice.1.2.1-r1122-win-x64.zip",
            Sha256 = "d7cb57a71270848c35c3f01006701535aadf6dfb52325863ea368c94a34a2cab",
            Format = "zip-all",
            License = "LGPL-2.1 (libimobiledevice/libplist) + Apache-2.0/OpenSSL (OpenSSL 1.1)",
            Items = new[]
            {
                new InstallItem { EntryContains = ".dll", DestPath = Path.Combine(destDir, "x.dll") },
            },
        };
    }
}
