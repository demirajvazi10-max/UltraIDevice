using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace UltraIDevice
{
    /// <summary>
    /// Pristup fajlovima na uređaju preko AFC servisa (alat `afcclient` iz
    /// libimobiledevice). Vidljiva je medijska particija (DCIM/fotografije,
    /// Downloads, Books...) i sandbox aplikacija koje to dozvoljavaju — bez
    /// jailbreak-a NE vidi se ceo sistem, samo ono što Apple izlaže.
    ///
    /// Sve ide preko DeviceEngine.RunAsync (isti obrazac pokretanja procesa kao
    /// ostatak aplikacije), pa izlaz završava i u logu.
    /// </summary>
    public static class AfcEngine
    {
        public sealed class AfcEntry
        {
            public string Name = "";
            public bool? IsDir;      // null = nepoznato (preskočili smo proveru tipa)
            public long Size = -1;
        }

        // Prvo naš alat ideviceafc (prave greške, provera da je fajl stigao, brz
        // spisak u jednom pozivu). afcclient je rezerva dok korisnik ne osveži alate.
        public static string NewToolPath => ToolManager.Find("ideviceafc");
        public static string OldToolPath => ToolManager.Find("afcclient");
        public static bool UsesNewTool => NewToolPath != null;
        public static string ToolPath => NewToolPath ?? OldToolPath;
        public static bool Available => ToolPath != null;

        // Iznad ovoliko stavki u fascikli preskačemo proveru tipa po stavci
        // (inače bi fascikla sa hiljadama fotografija bila spora).
        private const int TypeDetectCap = 200;

        private static async Task<(int code, string outp, string err)> RunAsync(
            string udid, CancellationToken ct, params string[] cmd)
        {
            string tool = ToolPath
                ?? throw new InvalidOperationException(LanguageManager.Current == "sr"
                    ? "Alat za fajlove nije pronađen. Instaliraj alate (Alati, Instaliraj alate)."
                    : "The file tool was not found. Install the tools (Tools, Install device tools).");
            var args = new List<string> { "-u", udid };
            args.AddRange(cmd);
            var so = new StringBuilder();
            var se = new StringBuilder();
            int code = await DeviceEngine.RunAsync(tool, args, null, ct, so, se);
            return (code, so.ToString(), se.ToString());
        }

        /// <summary>Spaja fasciklu i ime u AFC putanju (uvek sa "/" razdvojnikom).</summary>
        public static string JoinPath(string dir, string name)
        {
            if (string.IsNullOrEmpty(dir) || dir == "/") return "/" + name.TrimStart('/');
            return dir.TrimEnd('/') + "/" + name.TrimStart('/');
        }

        /// <summary>Roditeljska fascikla date putanje ("/" ako smo već u korenu).</summary>
        public static string Parent(string path)
        {
            if (string.IsNullOrEmpty(path) || path == "/") return "/";
            string p = path.TrimEnd('/');
            int i = p.LastIndexOf('/');
            return i <= 0 ? "/" : p.Substring(0, i);
        }

        /// <summary>
        /// afcclient (stari alat) greške piše na STANDARDNI izlaz kao "Error: ..." i
        /// vraća kod 0 — zato je ranije slanje fajla javljalo uspeh iako fajl nije
        /// stigao. Ovde takve redove pretvaramo u pravu grešku.
        /// </summary>
        private static string OldToolError(string outp, string err)
        {
            var line = (outp + "\n" + err).Split('\n')
                .Select(l => DeviceEngine.StripAnsi(l).Trim())
                .FirstOrDefault(l => l.StartsWith("Error", StringComparison.OrdinalIgnoreCase)
                                  || l.StartsWith("ERROR", StringComparison.Ordinal)
                                  || l.StartsWith("No device found", StringComparison.OrdinalIgnoreCase)
                                  || l.StartsWith("Unknown command", StringComparison.OrdinalIgnoreCase));
            return line == null ? null : Regex.Replace(line, @"^(ERROR|Error):\s*", "");
        }

        private static Exception Fail(string fallbackSr, string fallbackEn, string detail) =>
            new Exception(string.IsNullOrWhiteSpace(detail)
                ? (LanguageManager.Current == "sr" ? fallbackSr : fallbackEn)
                : Regex.Replace(detail.Trim(), @"^ERROR:\s*", ""));

        /// <summary>Lista sadržaj fascikle. Baca izuzetak ako putanja nije fascikla.</summary>
        public static async Task<List<AfcEntry>> ListAsync(string udid, string path, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(path)) path = "/";
            var list = UsesNewTool ? await ListNewAsync(udid, path, ct) : await ListOldAsync(udid, path, ct);

            // Fascikle prvo, pa po imenu.
            list.Sort((a, b) =>
            {
                int da = a.IsDir == true ? 0 : 1, db = b.IsDir == true ? 0 : 1;
                if (da != db) return da - db;
                return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });
            return list;
        }

        // ideviceafc: jedan poziv, red po stavci: "tip<TAB>veličina<TAB>ime".
        private static async Task<List<AfcEntry>> ListNewAsync(string udid, string path, CancellationToken ct)
        {
            var (code, outp, err) = await RunAsync(udid, ct, "ls", path);
            if (code != 0) throw Fail("Ne mogu da otvorim fasciklu.", "Can't open the folder.", DeviceEngine.LastError(err));
            var list = new List<AfcEntry>();
            foreach (var raw in outp.Split('\n'))
            {
                var parts = raw.TrimEnd('\r').Split('\t', 3);
                if (parts.Length < 3 || parts[2].Length == 0) continue;
                var e = new AfcEntry { Name = parts[2] };
                e.IsDir = parts[0] == "d" ? true : parts[0] == "f" ? false : (bool?)null;
                if (long.TryParse(parts[1], out long sz) && e.IsDir == false) e.Size = sz;
                list.Add(e);
            }
            return list;
        }

        private static async Task<List<AfcEntry>> ListOldAsync(string udid, string path, CancellationToken ct)
        {
            var (code, outp, err) = await RunAsync(udid, ct, "ls", path);
            string bad = OldToolError(outp, err);
            if (bad != null || (code != 0 && string.IsNullOrWhiteSpace(outp)))
                throw Fail("Ne mogu da otvorim fasciklu.", "Can't open the folder.", bad ?? err);

            var names = outp.Split('\n')
                            .Select(s => DeviceEngine.StripAnsi(s).Trim())
                            .Where(s => s.Length > 0 && s != "." && s != "..")
                            .ToList();

            // Prazan spisak u korenu telefona nije moguć (uvek postoje DCIM, Downloads...):
            // to znači da stari alat nije ništa ispisao. Reci to jasno umesto "0 stavki".
            if (names.Count == 0 && path == "/")
                throw new Exception(LanguageManager.Current == "sr"
                    ? "Stari alat za fajlove nije vratio spisak. Osveži alate: Alati, Instaliraj / ažuriraj alate — nova verzija ovo rešava."
                    : "The old file tool returned no listing. Update the tools: Tools, Install / update device tools — the new version fixes this.");

            var list = new List<AfcEntry>();
            bool detail = names.Count <= TypeDetectCap;
            foreach (var n in names)
            {
                var e = new AfcEntry { Name = n };
                if (detail)
                {
                    try
                    {
                        var (ic, io, _) = await RunAsync(udid, ct, "info", JoinPath(path, n));
                        if (ic == 0 && !string.IsNullOrEmpty(io))
                        {
                            if (io.IndexOf("S_IFDIR", StringComparison.OrdinalIgnoreCase) >= 0) e.IsDir = true;
                            else if (io.IndexOf("S_IFREG", StringComparison.OrdinalIgnoreCase) >= 0) e.IsDir = false;
                            var m = Regex.Match(io, @"st_size:\s*(\d+)");
                            if (m.Success && long.TryParse(m.Groups[1].Value, out long sz)) e.Size = sz;
                        }
                    }
                    catch { /* tip ostaje nepoznat — stavka se i dalje prikazuje */ }
                }
                list.Add(e);
            }
            return list;
        }

        public static async Task DownloadAsync(string udid, string remote, string local, CancellationToken ct = default)
        {
            var (code, outp, err) = await RunAsync(udid, ct, "get", remote, local);
            string bad = UsesNewTool ? (code != 0 ? DeviceEngine.LastError(err) ?? "" : null) : OldToolError(outp, err);
            if (code != 0 || bad != null || !System.IO.File.Exists(local))
                throw Fail("Preuzimanje nije uspelo.", "Download failed.", bad);
        }

        /// <summary>
        /// Šalje fajl na uređaj i PROVERAVA da je stigao (postoji i iste je veličine).
        /// Tek tada se smatra uspehom.
        /// </summary>
        public static async Task UploadAsync(string udid, string local, string remote, CancellationToken ct = default)
        {
            var (code, outp, err) = await RunAsync(udid, ct, "put", local, remote);
            if (UsesNewTool)
            {
                // ideviceafc sam proverava veličinu posle slanja (kod 6 = nije stiglo celo).
                if (code != 0) throw Fail("Slanje fajla nije uspelo.", "Sending the file failed.", DeviceEngine.LastError(err));
                return;
            }

            string bad = OldToolError(outp, err);
            if (code != 0 || bad != null) throw Fail("Slanje fajla nije uspelo.", "Sending the file failed.", bad ?? err);

            // Stari alat: sami proverimo da li fajl postoji na telefonu i da li je cele veličine.
            long want = new System.IO.FileInfo(local).Length;
            var (ic, io, _) = await RunAsync(udid, ct, "info", remote);
            var m = Regex.Match(io ?? "", @"st_size:\s*(\d+)");
            if (ic != 0 || !m.Success || !long.TryParse(m.Groups[1].Value, out long got) || got != want)
                throw new Exception(LanguageManager.Current == "sr"
                    ? "Fajl nije stigao na telefon. Osveži alate (Alati, Instaliraj / ažuriraj alate) pa pokušaj ponovo."
                    : "The file did not arrive on the phone. Update the tools (Tools, Install / update device tools) and try again.");
        }

        public static async Task DeleteAsync(string udid, string remote, CancellationToken ct = default)
        {
            var (code, outp, err) = UsesNewTool
                ? await RunAsync(udid, ct, "rm", remote)
                : await RunAsync(udid, ct, "rm", "-rf", remote);
            string bad = UsesNewTool ? null : OldToolError(outp, err);
            if (code != 0 || bad != null) throw Fail("Brisanje nije uspelo.", "Delete failed.", bad ?? DeviceEngine.LastError(err));
        }

        public static async Task MkdirAsync(string udid, string remote, CancellationToken ct = default)
        {
            var (code, outp, err) = await RunAsync(udid, ct, "mkdir", remote);
            string bad = UsesNewTool ? null : OldToolError(outp, err);
            if (code != 0 || bad != null) throw Fail("Pravljenje fascikle nije uspelo.", "Creating the folder failed.", bad ?? DeviceEngine.LastError(err));
        }

        /// <summary>
        /// Rekurzivno kopira celu fasciklu sa telefona na računar (npr. /DCIM — sve
        /// fotografije i video). Traži novi alat ideviceafc. onFile(i, ukupno, ime).
        /// </summary>
        public static async Task<int> PullFolderAsync(string udid, string remote, string localDir,
            Action<int, int, string> onFile, CancellationToken ct = default)
        {
            string tool = NewToolPath ?? throw new Exception(LanguageManager.Current == "sr"
                ? "Za ovo treba novija verzija alata. Idi na Alati, Instaliraj / ažuriraj alate."
                : "This needs a newer version of the tools. Go to Tools, Install / update device tools.");
            int total = 0, done = 0;
            var se = new StringBuilder();
            int code = await DeviceEngine.RunAsync(tool, new[] { "-u", udid, "pull", remote, localDir }, line =>
            {
                if (string.IsNullOrEmpty(line)) return;
                var p = line.TrimEnd('\r').Split('\t', 3);
                if (p[0] == "TOTAL" && p.Length > 1) int.TryParse(p[1], out total);
                else if (p[0] == "FILE" && p.Length > 2 && int.TryParse(p[1], out int i))
                {
                    done = i;
                    onFile?.Invoke(i, total, p[2]);
                }
            }, ct, null, se);
            if (code != 0) throw Fail("Kopiranje nije uspelo.", "Copying failed.", DeviceEngine.LastError(se.ToString()));
            return done;
        }

        /// <summary>Čitljiva veličina fajla za prikaz/čitač.</summary>
        public static string HumanSize(long bytes)
        {
            if (bytes < 0) return "";
            if (bytes < 1024) return bytes + " B";
            double kb = bytes / 1024.0;
            if (kb < 1024) return $"{kb:F0} KB";
            double mb = kb / 1024.0;
            if (mb < 1024) return $"{mb:F1} MB";
            return $"{mb / 1024.0:F2} GB";
        }
    }
}
