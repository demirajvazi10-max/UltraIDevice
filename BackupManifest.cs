using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace UltraIDevice
{
    /// <summary>
    /// Čita Manifest.db iz (nešifrovanog) iPhone backup-a. U backup-u su fajlovi
    /// sačuvani pod heš imenima ("ab/ab12cd..."); Manifest.db kaže šta je koji fajl
    /// stvarno (domen + putanja na telefonu). Koristimo ga za:
    ///   • najavu ŠTA se vraća na telefon pri vraćanju iz backup-a,
    ///   • izvoz glasovnih beleški (Voice Memos) — one se ne vide preko USB fajl
    ///     servisa, ali jesu u backup-u.
    /// Šifrovan backup se ne može čitati bez lozinke — tada TryLoad vrati null.
    /// </summary>
    public sealed class BackupManifest
    {
        public sealed class Entry
        {
            public string FileId = "";
            public string Domain = "";
            public string RelativePath = "";
        }

        public string BackupDir { get; }
        private readonly Dictionary<string, Entry> _byId = new(StringComparer.OrdinalIgnoreCase);

        private BackupManifest(string dir) { BackupDir = dir; }

        public static string ManifestPath(string backupDir) => Path.Combine(backupDir, "Manifest.db");

        /// <summary>Učitava manifest; null ako ne postoji, šifrovan je ili ne može da se pročita.</summary>
        public static BackupManifest TryLoad(string backupDir)
        {
            try
            {
                string db = ManifestPath(backupDir);
                if (!File.Exists(db)) return null;
                var m = new BackupManifest(backupDir);
                using var con = Open(db);
                using var cmd = con.CreateCommand();
                cmd.CommandText = "SELECT fileID, domain, relativePath FROM Files WHERE flags = 1";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var e = new Entry
                    {
                        FileId = r.IsDBNull(0) ? "" : r.GetString(0),
                        Domain = r.IsDBNull(1) ? "" : r.GetString(1),
                        RelativePath = r.IsDBNull(2) ? "" : r.GetString(2),
                    };
                    if (e.FileId.Length > 0) m._byId[e.FileId] = e;
                }
                return m;
            }
            catch (Exception ex)
            {
                Logger.Write("Manifest.db not readable: " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Da li je backup šifrovan (tada ga ne možemo čitati). Kod šifrovanog backup-a
        /// je i sam Manifest.db šifrovan, pa ne počinje SQLite zaglavljem.
        /// </summary>
        public static bool IsEncrypted(string backupDir)
        {
            string db = ManifestPath(backupDir);
            return File.Exists(db) && !LooksLikeSqlite(db);
        }

        private static bool LooksLikeSqlite(string path)
        {
            try
            {
                using var f = File.OpenRead(path);
                var head = new byte[16];
                int n = f.Read(head, 0, 16);
                return n == 16 && System.Text.Encoding.ASCII.GetString(head).StartsWith("SQLite format 3");
            }
            catch { return false; }
        }

        private static SqliteConnection Open(string path)
        {
            var cs = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly }.ToString();
            var con = new SqliteConnection(cs);
            con.Open();
            return con;
        }

        private static readonly Regex HashRx = new(@"([0-9a-fA-F]{40})", RegexOptions.Compiled);

        /// <summary>Za heš putanju iz izlaza alata vraća "domen/putanja" (ili ulaz, ako nije pronađen).</summary>
        public string Describe(string hashedPath)
        {
            var m = HashRx.Match(hashedPath ?? "");
            if (m.Success && _byId.TryGetValue(m.Groups[1].Value, out var e))
                return e.Domain + "/" + e.RelativePath;
            return hashedPath;
        }

        /// <summary>Gde je u backup-u stvarno sačuvan dati fajl (folder sa prva dva znaka heša).</summary>
        public string PhysicalPath(Entry e) => Path.Combine(BackupDir, e.FileId.Substring(0, 2), e.FileId);

        // ════════════════════════════════════════════════════════════════
        // GLASOVNE BELEŠKE (Voice Memos)
        // ════════════════════════════════════════════════════════════════
        public sealed class VoiceMemo
        {
            public Entry Entry;
            public string Title = "";
            public DateTime? Date;
        }

        private static readonly string[] AudioExt = { ".m4a", ".qta", ".caf", ".aac", ".mp4" };

        /// <summary>Sve glasovne beleške iz backup-a, sa naslovom i datumom kad ih znamo.</summary>
        public List<VoiceMemo> FindVoiceMemos()
        {
            var memos = _byId.Values
                .Where(e =>
                    AudioExt.Any(x => e.RelativePath.EndsWith(x, StringComparison.OrdinalIgnoreCase)) &&
                    (e.Domain.IndexOf("VoiceMemos", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     e.RelativePath.IndexOf("Recordings/", StringComparison.OrdinalIgnoreCase) >= 0))
                .Select(e => new VoiceMemo { Entry = e })
                .ToList();

            // Naslovi i datumi žive u bazi CloudRecordings.db (noviji iOS) ili Recordings.db (stariji).
            var titles = ReadMemoTitles();
            foreach (var vm in memos)
            {
                string file = Path.GetFileName(vm.Entry.RelativePath);
                if (titles.TryGetValue(file, out var t))
                {
                    vm.Title = t.title;
                    vm.Date = t.date;
                }
            }
            return memos.OrderBy(m => m.Date ?? DateTime.MaxValue).ThenBy(m => m.Entry.RelativePath).ToList();
        }

        private Dictionary<string, (string title, DateTime? date)> ReadMemoTitles()
        {
            var result = new Dictionary<string, (string, DateTime?)>(StringComparer.OrdinalIgnoreCase);
            var dbEntry = _byId.Values.FirstOrDefault(e =>
                e.RelativePath.EndsWith("CloudRecordings.db", StringComparison.OrdinalIgnoreCase) ||
                (e.RelativePath.EndsWith("Recordings.db", StringComparison.OrdinalIgnoreCase) &&
                 e.RelativePath.IndexOf("Recordings", StringComparison.OrdinalIgnoreCase) >= 0));
            if (dbEntry == null) return result;
            string path = PhysicalPath(dbEntry);
            if (!File.Exists(path)) return result;

            try
            {
                using var con = Open(path);
                // Imena kolona se razlikuju po verziji iOS-a — pročitamo koje postoje.
                var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using (var info = con.CreateCommand())
                {
                    info.CommandText = "PRAGMA table_info(ZCLOUDRECORDING)";
                    using var r = info.ExecuteReader();
                    while (r.Read()) cols.Add(r.GetString(1));
                }
                if (!cols.Contains("ZPATH")) return result;

                string titleCol = new[] { "ZCUSTOMLABELFORSORTING", "ZCUSTOMLABEL", "ZENCRYPTEDTITLE" }.FirstOrDefault(cols.Contains);
                string dateCol = cols.Contains("ZDATE") ? "ZDATE" : null;

                using var cmd = con.CreateCommand();
                cmd.CommandText = $"SELECT ZPATH, {(titleCol ?? "NULL")}, {(dateCol ?? "NULL")} FROM ZCLOUDRECORDING";
                using var rr = cmd.ExecuteReader();
                while (rr.Read())
                {
                    if (rr.IsDBNull(0)) continue;
                    string file = Path.GetFileName(rr.GetString(0).Replace('\\', '/'));
                    string title = rr.IsDBNull(1) ? "" : Convert.ToString(rr.GetValue(1)) ?? "";
                    DateTime? date = null;
                    if (!rr.IsDBNull(2))
                    {
                        // Core Data čuva sekunde od 1.1.2001.
                        try { date = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(Convert.ToDouble(rr.GetValue(2))).ToLocalTime(); }
                        catch { }
                    }
                    result[file] = (title.Trim(), date);
                }
            }
            catch (Exception ex) { Logger.Write("Voice memo titles not readable: " + ex.Message); }
            return result;
        }

        /// <summary>Ime fajla bezbedno za Windows, bez nedozvoljenih znakova.</summary>
        public static string SafeFileName(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, ' ');
            name = Regex.Replace(name, @"\s+", " ").Trim().TrimEnd('.');
            return name.Length > 120 ? name[..120].Trim() : name;
        }
    }
}
