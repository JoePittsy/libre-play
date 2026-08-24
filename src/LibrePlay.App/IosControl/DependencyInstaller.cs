using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace LibrePlay.App.IosControl
{
    /// <summary>One file to pull out of a downloaded archive (or the download itself) and where
    /// it should end up.</summary>
    public sealed class InstallItem
    {
        /// <summary>Substring matched against archive entry names (case-insensitive). Null when
        /// the download is the file itself (no archive).</summary>
        public string EntryContains { get; set; }
        /// <summary>Absolute destination path for the extracted/downloaded file.</summary>
        public string DestPath { get; set; }
    }

    public sealed class InstallSpec
    {
        public string Name { get; set; }
        public string Url { get; set; }
        /// <summary>Expected SHA256 of the downloaded file (lowercase hex), or null to skip
        /// verification (only for sources that publish no checksum — logged when skipped).</summary>
        public string Sha256 { get; set; }
        /// <summary>
        /// "zip"      — extract the named entries (built-in ZipArchive).
        /// "raw"      — the download IS the target file (single Item.DestPath).
        /// "zst-tar"  — a .tar.zst / .pkg.tar.zst: zstd-decompress (managed) then read the tar
        ///              (System.Formats.Tar) and extract the named entries.
        /// "zip-all"  — extract every entry matching Item.EntryContains into Item.DestPath's
        ///              DIRECTORY, flattened (used for the native-lib bundle where we want all DLLs).
        /// </summary>
        public string Format { get; set; } = "zip";
        public InstallItem[] Items { get; set; } = Array.Empty<InstallItem>();
        public string License { get; set; }
    }

    /// <summary>
    /// Fetches an optional dependency from upstream on demand — download, SHA256-verify, extract,
    /// place — so the hub can turn a manual "drop this DLL next to the exe" chore into a button.
    /// Deliberately handles only plain .zip (built-in) and raw files; anything needing zstd/xz/tar
    /// is out of scope and the caller must pick a zip source instead. Nothing is bundled: these
    /// files are license-encumbered (audio codec) or GPL (signer), so they're fetched, not shipped.
    /// </summary>
    public sealed class DependencyInstaller
    {
        private static readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };

        public async Task<(bool Ok, string Detail)> InstallAsync(InstallSpec spec,
            Action<string> progress = null, CancellationToken ct = default)
        {
            try
            {
                progress?.Invoke($"Downloading {spec.Name}…");
                Log.Info($"[deps] downloading {spec.Name} from {spec.Url}");
                byte[] data;
                try
                {
                    using var resp = await _http.GetAsync(spec.Url, HttpCompletionOption.ResponseContentRead, ct)
                        .ConfigureAwait(false);
                    resp.EnsureSuccessStatusCode();
                    data = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    return (false, $"Couldn't download {spec.Name}: {ex.Message}");
                }

                if (!string.IsNullOrEmpty(spec.Sha256))
                {
                    string actual = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
                    if (!string.Equals(actual, spec.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        Log.Warn($"[deps] {spec.Name} SHA256 mismatch: expected {spec.Sha256} got {actual}");
                        return (false, $"{spec.Name} failed its integrity check — refusing to install. " +
                                       "The download source may have changed; try again later.");
                    }
                    Log.Info($"[deps] {spec.Name} SHA256 OK ({actual})");
                }
                else
                {
                    Log.Warn($"[deps] {spec.Name} installed WITHOUT checksum verification (none published).");
                }

                progress?.Invoke($"Installing {spec.Name}…");
                string extractError = spec.Format switch
                {
                    "raw" => WriteRaw(data, spec.Items),
                    "zst-tar" => ExtractZstTar(data, spec.Items),
                    "zip-all" => ExtractZipAll(data, spec.Items),
                    _ => ExtractZip(data, spec.Items),
                };
                if (extractError != null) return (false, extractError);

                if (!string.IsNullOrEmpty(spec.License))
                    Log.Info($"[deps] {spec.Name} license: {spec.License}");
                return (true, $"{spec.Name} installed.");
            }
            catch (OperationCanceledException) { return (false, "Cancelled."); }
            catch (Exception ex) { return (false, $"Install of {spec.Name} failed: {ex.Message}"); }
        }

        private static string WriteRaw(byte[] data, InstallItem[] items)
        {
            var item = items.FirstOrDefault();
            if (item == null) return "No destination configured.";
            Directory.CreateDirectory(Path.GetDirectoryName(item.DestPath));
            File.WriteAllBytes(item.DestPath, data);
            return null;
        }

        /// <summary>Extract each requested entry (matched by substring) to its destination.
        /// Returns null on success or an error string naming the missing entry.</summary>
        private static string ExtractZip(byte[] zipBytes, InstallItem[] items)
        {
            using var ms = new MemoryStream(zipBytes);
            using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
            foreach (var item in items)
            {
                var entry = zip.Entries.FirstOrDefault(e =>
                    e.FullName.IndexOf(item.EntryContains, StringComparison.OrdinalIgnoreCase) >= 0 &&
                    !e.FullName.EndsWith("/"));
                if (entry == null)
                    return $"Expected file matching \"{item.EntryContains}\" not found in the archive.";
                Directory.CreateDirectory(Path.GetDirectoryName(item.DestPath));
                entry.ExtractToFile(item.DestPath, overwrite: true);
                Log.Info($"[deps] extracted {entry.FullName} → {item.DestPath}");
            }
            return null;
        }

        /// <summary>Extract EVERY entry matching the (single) item's substring into that item's
        /// destination directory, flattened. For the native-lib bundle: we want all the DLLs, and
        /// we don't know exactly which names Sideloader's loader will ask for.</summary>
        private static string ExtractZipAll(byte[] zipBytes, InstallItem[] items)
        {
            var item = items.FirstOrDefault();
            if (item == null) return "No destination configured.";
            string destDir = Path.GetDirectoryName(item.DestPath);
            Directory.CreateDirectory(destDir);
            using var ms = new MemoryStream(zipBytes);
            using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
            int n = 0;
            foreach (var e in zip.Entries)
            {
                if (e.FullName.EndsWith("/")) continue;
                if (!string.IsNullOrEmpty(item.EntryContains) &&
                    e.FullName.IndexOf(item.EntryContains, StringComparison.OrdinalIgnoreCase) < 0) continue;
                var target = Path.Combine(destDir, Path.GetFileName(e.FullName));
                e.ExtractToFile(target, overwrite: true);
                n++;
            }
            if (n == 0) return $"No files matching \"{item.EntryContains}\" in the archive.";
            Log.Info($"[deps] extracted {n} file(s) → {destDir}");
            return null;
        }

        /// <summary>Extract from a zstd-compressed tar (MSYS2 .pkg.tar.zst). zstd via the managed
        /// ZstdSharp port, tar via System.Formats.Tar — no native decoder, no shell-out.</summary>
        private static string ExtractZstTar(byte[] zstBytes, InstallItem[] items)
        {
            byte[] tarBytes;
            using (var input = new MemoryStream(zstBytes))
            using (var zstd = new ZstdSharp.DecompressionStream(input))
            using (var outMs = new MemoryStream())
            {
                zstd.CopyTo(outMs);
                tarBytes = outMs.ToArray();
            }

            var remaining = items.ToList();
            using (var tarMs = new MemoryStream(tarBytes))
            using (var tar = new System.Formats.Tar.TarReader(tarMs))
            {
                System.Formats.Tar.TarEntry entry;
                while ((entry = tar.GetNextEntry()) != null && remaining.Count > 0)
                {
                    if (entry.EntryType != System.Formats.Tar.TarEntryType.RegularFile) continue;
                    var match = remaining.FirstOrDefault(it =>
                        entry.Name.IndexOf(it.EntryContains, StringComparison.OrdinalIgnoreCase) >= 0);
                    if (match == null) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(match.DestPath));
                    using (var fs = File.Create(match.DestPath))
                        entry.DataStream?.CopyTo(fs);
                    Log.Info($"[deps] extracted {entry.Name} → {match.DestPath}");
                    remaining.Remove(match);
                }
            }
            if (remaining.Count > 0)
                return $"Expected file matching \"{remaining[0].EntryContains}\" not found in the package.";
            return null;
        }
    }
}
