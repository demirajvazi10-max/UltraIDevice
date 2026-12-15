using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using NAudio.Wave;                 // ToSampleProvider() i ostale NAudio ekstenzije

namespace UltraIDevice
{
    /// <summary>
    /// Ubacivanje muzike (i, eksperimentalno, melodija zvona) u Apple-ove
    /// aplikacije na iPhone-u — bez iTunes-a i bez Apple-ove zatvorene sinhronizacije.
    ///
    /// Kako radi (isti postupak koji koristi ByeTunes, MIT licenca,
    /// github.com/EduAlexxis/ByeTunes — odatle je preuzeto znanje o izgledu baze):
    ///   1. sa telefona se preuzme baza muzike iTunes_Control/iTunes/MediaLibrary.sqlitedb
    ///      (sa -wal/-shm delovima, da uđu i najnovije izmene),
    ///   2. na računaru se u nju upišu nove pesme (naslov, izvođač, album, žanr,
    ///      trajanje, omot...), uz poštovanje postojećih izvođača/albuma,
    ///   3. pesme i omoti se pošalju u iTunes_Control/Music/Fxx i .../Artwork/Originals,
    ///   4. nova baza se postavi umesto stare (prvo kao .temp, pa zamena),
    ///   5. telefonu se pošalje poruka „sinhronizacija završena“, kao iz iTunes-a;
    ///      za svaki slučaj korisniku se ponudi i restart telefona.
    ///
    /// Sve ide preko našeg alata ideviceafc (AFC fajl servis + notification_proxy).
    /// </summary>
    public static class MusicSync
    {
        // ── Podaci o pesmi ───────────────────────────────────────────────
        public sealed class Song
        {
            public string LocalPath = "";
            public string Title = "";
            public string Artist = "";
            public string AlbumArtist;           // null = isti kao izvođač
            public string Album = "";
            public string Genre = "";
            public int Year;
            public int? Track, TrackCount, Disc, DiscCount;
            public long DurationMs;
            public long FileSize;
            public byte[] Artwork;
            public int BitRateKbps;
            public double SampleRate;
            public int CodecType;                // Apple AudioFormatID (FourCC)
            public string RemoteFilename = "";

            public string Display(bool sr)
            {
                var t = TimeSpan.FromMilliseconds(DurationMs);
                string dur = t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");
                return $"{Title} — {Artist} ({Album}), {dur}";
            }
        }

        public static readonly string[] MusicExtensions = { ".mp3", ".m4a", ".aac", ".wav", ".flac" };
        public static readonly string[] RingtoneExtensions = { ".m4r", ".m4a", ".mp3", ".aac", ".wav", ".flac" };
        public const int RingtoneMaxSeconds = 40;   // iOS ne prihvata duže melodije zvona

        private const string ItunesDir = "/iTunes_Control/iTunes";
        private const string DbRemote = ItunesDir + "/MediaLibrary.sqlitedb";
        private const string ArtworkRoot = ItunesDir + "/Artwork/Originals";
        private const string RingtoneRoot = "/iTunes_Control/Ringtones";
        private const string RingtoneLegacyRoot = "/iTunes_Control/Ringtons";

        private static bool Sr => LanguageManager.Current == "sr";
        private static readonly Random Rng = new();

        // ── Čitanje oznaka (ID3 / MP4 / FLAC) ───────────────────────────
        public static Song ReadSong(string path)
        {
            var s = new Song { LocalPath = path, FileSize = new FileInfo(path).Length };
            string ext = Path.GetExtension(path).ToLowerInvariant();
            try
            {
                using var f = TagLib.File.Create(path);
                var tag = f.Tag;
                s.Title = (tag.Title ?? "").Trim();
                s.Artist = (tag.FirstPerformer ?? "").Trim();
                string aa = (tag.FirstAlbumArtist ?? "").Trim();
                s.AlbumArtist = aa.Length > 0 ? aa : null;
                s.Album = (tag.Album ?? "").Trim();
                s.Genre = (tag.FirstGenre ?? "").Trim();
                s.Year = (int)tag.Year;
                if (tag.Track > 0) s.Track = (int)tag.Track;
                if (tag.TrackCount > 0) s.TrackCount = (int)tag.TrackCount;
                if (tag.Disc > 0) s.Disc = (int)tag.Disc;
                if (tag.DiscCount > 0) s.DiscCount = (int)tag.DiscCount;
                var pic = tag.Pictures?.FirstOrDefault();
                if (pic?.Data?.Data is { Length: > 0 } bytes) s.Artwork = bytes;
                if (f.Properties != null)
                {
                    s.DurationMs = (long)f.Properties.Duration.TotalMilliseconds;
                    s.BitRateKbps = f.Properties.AudioBitrate;
                    s.SampleRate = f.Properties.AudioSampleRate;
                    string desc = f.Properties.Description ?? "";
                    if (ext is ".m4a" && desc.IndexOf("alac", StringComparison.OrdinalIgnoreCase) >= 0) s.CodecType = FourCC("alac");
                }
            }
            catch (Exception ex) { Logger.Write("Tag read failed for " + path + ": " + ex.Message); }

            if (s.Title.Length == 0) s.Title = Path.GetFileNameWithoutExtension(path);
            if (s.Artist.Length == 0) s.Artist = Sr ? "Nepoznat izvođač" : "Unknown Artist";
            if (s.Album.Length == 0) s.Album = Sr ? "Nepoznat album" : "Unknown Album";
            if (s.CodecType == 0)
                s.CodecType = ext switch
                {
                    ".mp3" => FourCC(".mp3"),
                    ".m4a" or ".aac" or ".m4r" => FourCC("aac "),
                    ".flac" => FourCC("flac"),
                    ".wav" => FourCC("lpcm"),
                    _ => 0,
                };
            s.RemoteFilename = RandomName(12, true) + ext;
            return s;
        }

        // ── Pomoćne funkcije koje prate format Apple-ove baze ────────────
        private static string RandomName(int len, bool digits)
        {
            string letters = digits ? "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789" : "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
            lock (Rng) return new string(Enumerable.Range(0, len).Select(_ => letters[Rng.Next(letters.Length)]).ToArray());
        }

        /// <summary>Nasumičan „persistent ID“ (kao u Apple-ovoj bazi): 10^18 .. Int64.Max.</summary>
        public static long NewPid()
        {
            Span<byte> b = stackalloc byte[8];
            RandomNumberGenerator.Fill(b);
            ulong r = BitConverter.ToUInt64(b);
            const ulong min = 1_000_000_000_000_000_000UL;
            ulong range = (ulong)long.MaxValue - min + 1;
            return (long)(min + r % range);
        }

        public static int FourCC(string s)
        {
            var p = Encoding.ASCII.GetBytes((s + "    ")[..4]);
            return (p[0] << 24) | (p[1] << 16) | (p[2] << 8) | p[3];
        }

        private static int AudioFormatForExtension(string ext) => ext.TrimStart('.').ToLowerInvariant() switch
        {
            "mp3" => 301,
            "flac" => FourCC("fLaC"),
            "m4a" or "aac" or "m4r" => FourCC("aac "),
            "wav" or "wave" => FourCC("WAVE"),
            _ => 0,
        };

        /// <summary>
        /// Ključ za grupisanje/sortiranje: A–Z → 1–26, razmak → 4, kosa crta → 10;
        /// ostalo se preskače. Slova sa kvačicama (Č, Ć, Š, Ž, Đ...) se prvo svode
        /// na osnovno slovo, da „Željko“ stoji pod Z, a ne da mu se prvo slovo izgubi.
        /// </summary>
        public static byte[] GroupingKey(string text)
        {
            var r = new List<byte>();
            foreach (char c in Fold(text))
            {
                if (c >= 'A' && c <= 'Z') r.Add((byte)(c - 'A' + 1));
                else if (c == ' ') r.Add(0x04);
                else if (c == '/') r.Add(0x0A);
            }
            return r.ToArray();
        }

        private static string Hex(byte[] b) => string.Concat(b.Select(x => x.ToString("x2")));

        private static string CanonicalGenre(string raw)
        {
            string t = (raw ?? "").Trim();
            if (t.Length == 0) return "Music";
            string low = t.ToLowerInvariant();
            if (low is "unknown" or "unknown genre" or "n/a" or "na" or "none" or "null" or "(null)") return "Music";
            return t;
        }

        /// <summary>Uklanja kvačice i svodi na velika slova (Đ → D, jer Đ nema rastavljanje).</summary>
        public static string Fold(string s) =>
            StripDiacritics(s).Replace('Đ', 'D').Replace('đ', 'd').ToUpperInvariant();

        private static string StripDiacritics(string s)
        {
            var norm = (s ?? "").Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder();
            foreach (var ch in norm)
                if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) sb.Append(ch);
            return sb.ToString().Normalize(NormalizationForm.FormC);
        }

        private static long Now() => (long)(DateTime.UtcNow - new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;

        // ── Verzija šeme (isto pravilo kao ByeTunes DatabaseVersion) ─────
        private sealed class SchemaInfo
        {
            public int Major, Minor;
            public bool HasAlbumArtistSortColumns => Major is >= 17 and <= 26;
            public bool HasAlbumStoreId => Major is >= 17 and <= 26;
            public bool SupportsLocalArtwork => Major > 26 || (Major == 26 && Minor >= 4);
        }

        private static SchemaInfo Schema(string productVersion)
        {
            var p = (productVersion ?? "").Split('.');
            int.TryParse(p.ElementAtOrDefault(0), out int major);
            int.TryParse(p.ElementAtOrDefault(1), out int minor);
            return new SchemaInfo { Major = major == 0 ? 16 : major, Minor = minor };
        }

        // ════════════════════════════════════════════════════════════════
        // RAD SA TELEFONOM (ideviceafc)
        // ════════════════════════════════════════════════════════════════
        private static string Tool => AfcEngine.NewToolPath ?? throw new Exception(Sr
            ? "Za ovo treba novija verzija alata. Idi na Alati, Instaliraj / ažuriraj alate, pa pokušaj ponovo."
            : "This needs a newer version of the tools. Go to Tools, Install / update device tools, then try again.");

        private static async Task<(int code, string outp, string err)> Afc(string udid, CancellationToken ct, params string[] cmd)
        {
            var args = new List<string> { "-u", udid };
            args.AddRange(cmd);
            var so = new StringBuilder();
            var se = new StringBuilder();
            int code = await DeviceEngine.RunAsync(Tool, args, null, ct, so, se);
            return (code, so.ToString(), se.ToString());
        }

        private static async Task<bool> GetIfExistsAsync(string udid, string remote, string local, CancellationToken ct)
        {
            var (code, _, _) = await Afc(udid, ct, "get", remote, local);
            if (code != 0) { try { File.Delete(local); } catch { } return false; }
            return File.Exists(local);
        }

        private static async Task PutAsync(string udid, string local, string remote, CancellationToken ct)
        {
            var (code, _, err) = await Afc(udid, ct, "put", local, remote);
            if (code != 0)
                throw new Exception((Sr ? "Slanje na telefon nije uspelo: " : "Sending to the phone failed: ")
                    + (DeviceEngine.LastError(err) ?? remote));
        }

        private static Task QuietAsync(string udid, CancellationToken ct, params string[] cmd) => Afc(udid, ct, cmd);

        /// <summary>Šalje telefonu iste poruke koje iTunes šalje oko sinhronizacije.</summary>
        public static async Task<bool> PostSyncNotificationsAsync(string udid, CancellationToken ct)
        {
            var (code, _, _) = await Afc(udid, ct, "notify",
                "com.apple.itunes-mobdev.syncWillStart",
                "com.apple.itunes-mobdev.syncLockRequest",
                "com.apple.itunes-mobdev.syncDidStart",
                "com.apple.itunes-mobdev.syncDidFinish");
            return code == 0;
        }

        // ── Preuzimanje baze, sa proverom ispravnosti ────────────────────
        private static async Task<string> DownloadDatabaseAsync(string udid, string workDir, CancellationToken ct, Action<string> say)
        {
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                string db = Path.Combine(workDir, "MediaLibrary.sqlitedb");
                foreach (var f in new[] { db, db + "-wal", db + "-shm" }) try { File.Delete(f); } catch { }

                if (!await GetIfExistsAsync(udid, DbRemote, db, ct))
                    throw new Exception(Sr
                        ? "Na telefonu još ne postoji baza muzike. Otvori jednom aplikaciju Muzika na telefonu, zatvori je, pa pokušaj ponovo."
                        : "The phone has no music library yet. Open the Music app on the phone once, close it, then try again.");
                await GetIfExistsAsync(udid, DbRemote + "-wal", db + "-wal", ct);
                await GetIfExistsAsync(udid, DbRemote + "-shm", db + "-shm", ct);

                if (CheckpointAndVerify(db)) return db;
                say(Sr ? $"Baza je bila zauzeta, čitam je ponovo ({attempt} od 3)..." : $"The library was busy, reading it again ({attempt} of 3)...");
                await Task.Delay(3000, ct);
            }
            throw new Exception(Sr
                ? "Baza muzike na telefonu nije ispravna ili je stalno zauzeta. Zatvori aplikaciju Muzika na telefonu, restartuj telefon i pokušaj ponovo."
                : "The phone's music library is damaged or keeps changing. Close the Music app on the phone, restart the phone and try again.");
        }

        /// <summary>Primeni -wal izmene u glavni fajl, proveri ispravnost, pređi na jedan fajl (bez WAL-a).</summary>
        private static bool CheckpointAndVerify(string dbPath)
        {
            try
            {
                using (var con = OpenRw(dbPath))
                {
                    Exec(con, "PRAGMA wal_checkpoint(TRUNCATE)");
                    string check = Scalar(con, "PRAGMA quick_check")?.ToString() ?? "";
                    if (!string.Equals(check, "ok", StringComparison.OrdinalIgnoreCase))
                    {
                        Logger.Write("MediaLibrary quick_check: " + check);
                        return false;
                    }
                    Exec(con, "PRAGMA journal_mode=DELETE");
                }
                SqliteConnection.ClearAllPools();
                return true;
            }
            catch (Exception ex)
            {
                Logger.Write("MediaLibrary open failed: " + ex.Message);
                SqliteConnection.ClearAllPools();
                return false;
            }
        }

        /// <summary>
        /// Postavlja novu bazu na telefon: prvo kao .temp, pa zamena preimenovanjem
        /// (stara se drži kao .backup dok zamena ne uspe). Ako alat ne zna za
        /// preimenovanje (stara verzija), baza se upiše direktno.
        /// </summary>
        private static async Task UploadDatabaseAsync(string udid, string localDb, CancellationToken ct)
        {
            string temp = DbRemote + ".temp", backup = DbRemote + ".backup";
            await PutAsync(udid, localDb, temp, ct);
            await QuietAsync(udid, ct, "rm", DbRemote + "-shm");
            await QuietAsync(udid, ct, "rm", DbRemote + "-wal");
            await QuietAsync(udid, ct, "rm", backup);

            var (mv1, _, _) = await Afc(udid, ct, "mv", DbRemote, backup);
            if (mv1 == 1)
            {
                // Stari ideviceafc (bez "mv"): upiši preko postojeće baze.
                await QuietAsync(udid, ct, "rm", temp);
                await PutAsync(udid, localDb, DbRemote, ct);
                return;
            }
            var (mv2, _, err) = await Afc(udid, ct, "mv", temp, DbRemote);
            if (mv2 != 0)
            {
                if (mv1 == 0) await QuietAsync(udid, ct, "mv", backup, DbRemote);   // vrati staru
                await QuietAsync(udid, ct, "rm", temp);
                throw new Exception((Sr ? "Nova baza nije mogla da se postavi; stara je ostala. " : "The new library could not be put in place; the old one was kept. ")
                    + (DeviceEngine.LastError(err) ?? ""));
            }
            await QuietAsync(udid, ct, "rm", backup);
        }

        // ════════════════════════════════════════════════════════════════
        // SQLITE POMOĆ
        // ════════════════════════════════════════════════════════════════
        private static SqliteConnection OpenRw(string path)
        {
            var con = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
            con.Open();
            return con;
        }

        private static void Exec(SqliteConnection con, string sql, params (string name, object value)[] ps)
        {
            using var cmd = con.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }

        private static object Scalar(SqliteConnection con, string sql, params (string name, object value)[] ps)
        {
            using var cmd = con.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
            var r = cmd.ExecuteScalar();
            return r is DBNull ? null : r;
        }

        private static bool ColumnExists(SqliteConnection con, string table, string column)
        {
            using var cmd = con.CreateCommand();
            cmd.CommandText = $"PRAGMA table_info({table})";
            using var r = cmd.ExecuteReader();
            while (r.Read()) if (string.Equals(r.GetString(1), column, StringComparison.Ordinal)) return true;
            return false;
        }

        private static bool TableExists(SqliteConnection con, string table) =>
            Convert.ToInt64(Scalar(con, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$n", ("$n", table)) ?? 0L) > 0;

        private static Dictionary<string, long> NameMap(SqliteConnection con, string sql)
        {
            var d = new Dictionary<string, long>(StringComparer.Ordinal);
            using var cmd = con.CreateCommand();
            cmd.CommandText = sql;
            using var r = cmd.ExecuteReader();
            while (r.Read()) if (!r.IsDBNull(0)) d[r.GetString(0)] = r.GetInt64(1);
            return d;
        }

        private static (long order, int section) SortMap(SqliteConnection con, string name)
        {
            using (var cmd = con.CreateCommand())
            {
                cmd.CommandText = "SELECT name_order, name_section FROM sort_map WHERE name = $n";
                cmd.Parameters.AddWithValue("$n", name);
                using var r = cmd.ExecuteReader();
                if (r.Read()) return (r.GetInt64(0), r.GetInt32(1));
            }
            long max = Convert.ToInt64(Scalar(con, "SELECT IFNULL(MAX(name_order), 0) FROM sort_map") ?? 0L);
            long order = max + 1;
            int section = 26;
            string norm = Fold(name);
            if (norm.Length > 0 && norm[0] >= 'A' && norm[0] <= 'Z') section = norm[0] - 'A';
            Exec(con, $"INSERT OR IGNORE INTO sort_map (name, name_order, name_section, sort_key) VALUES ($n, $o, $s, X'{Hex(GroupingKey(name))}')",
                ("$n", name), ("$o", order), ("$s", section));
            return (order, section);
        }

        private static void DeleteItemRows(SqliteConnection con, long pid, IEnumerable<string> tables)
        {
            foreach (var t in tables)
                if (TableExists(con, t)) Exec(con, $"DELETE FROM {t} WHERE item_pid = $p", ("$p", pid));
        }

        private const string FallbackColorJson =
            "{\"ColorAnalysis\":{\"1\":{\"primaryTextColorLight\":\"NO\",\"secondaryTextColorLight\":\"NO\",\"secondaryTextColor\":\"#FFFFFF\",\"tertiaryTextColorLight\":\"NO\",\"primaryTextColor\":\"#FFFFFF\",\"tertiaryTextColor\":\"#CCCCCC\",\"backgroundColorLight\":\"NO\",\"backgroundColor\":\"#333333\"}}}";

        private sealed class ArtworkJob { public long ItemPid; public string RelativePath = ""; public byte[] Data; }

        // ════════════════════════════════════════════════════════════════
        // UPIS PESAMA U BAZU
        // ════════════════════════════════════════════════════════════════
        private static List<ArtworkJob> InsertSongs(SqliteConnection con, IList<Song> songs, SchemaInfo ver)
        {
            long now = Now();
            var artists = NameMap(con, "SELECT item_artist, item_artist_pid FROM item_artist");
            var albumArtists = NameMap(con, "SELECT album_artist, album_artist_pid FROM album_artist");
            var genres = NameMap(con, "SELECT genre, genre_id FROM genre");
            var albums = new Dictionary<string, (long pid, int year)>(StringComparer.Ordinal);
            using (var cmd = con.CreateCommand())
            {
                cmd.CommandText = "SELECT album, album_pid, album_year FROM album";
                using var r = cmd.ExecuteReader();
                while (r.Read()) if (!r.IsDBNull(0)) albums[r.GetString(0)] = (r.GetInt64(1), r.IsDBNull(2) ? 0 : r.GetInt32(2));
            }

            // Ista pesma (naslov|izvođač|album) već postoji → koristi njen ID (zameni je).
            var signatures = new Dictionary<string, long>(StringComparer.Ordinal);
            using (var cmd = con.CreateCommand())
            {
                cmd.CommandText = @"SELECT item.item_pid, item_extra.title, item_artist.item_artist, album.album
                    FROM item LEFT JOIN item_extra ON item.item_pid = item_extra.item_pid
                    LEFT JOIN item_artist ON item.item_artist_pid = item_artist.item_artist_pid
                    LEFT JOIN album ON item.album_pid = album.album_pid
                    WHERE item.media_type = 8";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    string t = r.IsDBNull(1) ? "" : r.GetString(1);
                    if (t.Length == 0) continue;
                    signatures[$"{t}|{(r.IsDBNull(2) ? "" : r.GetString(2))}|{(r.IsDBNull(3) ? "" : r.GetString(3))}"] = r.GetInt64(0);
                }
            }

            long trackNum = Convert.ToInt64(Scalar(con, "SELECT COUNT(*) FROM item") ?? 0L) + 1;

            var newArtists = new Dictionary<string, long>();
            var newAlbumArtists = new Dictionary<string, long>();
            var newAlbums = new Dictionary<string, long>();
            var newGenres = new Dictionary<string, long>();
            var updateAlbumYears = new Dictionary<string, (long pid, int year)>();
            var artistRep = new Dictionary<string, long>();
            var albumArtistRep = new Dictionary<string, long>();
            var albumRep = new Dictionary<string, long>();
            var genreRep = new Dictionary<string, long>();
            var processedAlbumArt = new HashSet<long>();
            var artworkJobs = new List<ArtworkJob>();

            bool hasLyrics = TableExists(con, "lyrics");
            bool lyricsHasDownloaded = hasLyrics && ColumnExists(con, "lyrics", "downloaded_catalog_lyrics_available");
            bool hasChapter = TableExists(con, "chapter");
            bool hasItemVideo = TableExists(con, "item_video");
            bool artVariant = ColumnExists(con, "artwork", "artwork_variant_type");
            bool tokVariant = ColumnExists(con, "artwork_token", "artwork_variant_type");
            bool bestVariant = ColumnExists(con, "best_artwork_token", "artwork_variant_type");
            bool localArtSource = ver.SupportsLocalArtwork && ColumnExists(con, "artwork_token", "primary_text_color");
            bool hasCopyright = ColumnExists(con, "item_extra", "copyright");
            string[] itemTables = { "item", "item_extra", "item_playback", "item_stats", "item_store", "item_search" };

            foreach (var song in songs)
            {
                string sig = $"{song.Title}|{song.Artist}|{song.Album}";
                long itemPid = signatures.TryGetValue(sig, out long existing) ? existing : NewPid();

                if (!artists.TryGetValue(song.Artist, out long artistPid))
                {
                    artistPid = NewPid();
                    artists[song.Artist] = artistPid; newArtists[song.Artist] = artistPid; artistRep[song.Artist] = itemPid;
                }
                string aaName = song.AlbumArtist ?? song.Artist;
                if (!albumArtists.TryGetValue(aaName, out long aaPid))
                {
                    aaPid = NewPid();
                    albumArtists[aaName] = aaPid; newAlbumArtists[aaName] = aaPid; albumArtistRep[aaName] = itemPid;
                }
                long albumPid;
                if (albums.TryGetValue(song.Album, out var alb))
                {
                    albumPid = alb.pid;
                    if ((alb.year == 0 || alb.year == 2003 || alb.year != song.Year) && song.Year != 0)
                    {
                        updateAlbumYears[song.Album] = (albumPid, song.Year);
                        albums[song.Album] = (albumPid, song.Year);
                    }
                }
                else
                {
                    albumPid = NewPid();
                    albums[song.Album] = (albumPid, song.Year); newAlbums[song.Album] = albumPid; albumRep[song.Album] = itemPid;
                }
                string genre = CanonicalGenre(song.Genre);
                if (!genres.TryGetValue(genre, out long genreId))
                {
                    genreId = NewPid();
                    genres[genre] = genreId; newGenres[genre] = genreId; genreRep[genre] = itemPid;
                }

                var titleSort = SortMap(con, song.Title);
                var artistSort = SortMap(con, song.Artist);
                var albumSort = SortMap(con, song.Album);
                var genreSort = SortMap(con, genre);
                SortMap(con, aaName);

                long dbTrack = song.Track ?? trackNum;
                int dbTrackCount = song.TrackCount ?? 1, dbDisc = song.Disc ?? 1, dbDiscCount = song.DiscCount ?? 1;

                DeleteItemRows(con, itemPid, itemTables);

                Exec(con, $@"INSERT INTO item (
                    item_pid, media_type, title_order, title_order_section,
                    item_artist_pid, item_artist_order, item_artist_order_section,
                    series_name_order, series_name_order_section,
                    album_pid, album_order, album_order_section,
                    album_artist_pid, album_artist_order, album_artist_order_section,
                    composer_pid, composer_order, composer_order_section,
                    genre_id, genre_order, genre_order_section,
                    disc_number, track_number, episode_sort_id,
                    base_location_id, remote_location_id,
                    exclude_from_shuffle, keep_local, keep_local_status, keep_local_status_reason, keep_local_constraints,
                    in_my_library, is_compilation, date_added, show_composer, is_music_show, date_downloaded, download_source_container_pid
                ) VALUES (
                    {itemPid}, 8, {titleSort.order}, {titleSort.section},
                    {artistPid}, {artistSort.order}, {artistSort.section},
                    0, 26,
                    {albumPid}, {albumSort.order}, {albumSort.section},
                    {aaPid}, {artistSort.order}, {artistSort.section},
                    0, 0, 26,
                    {genreId}, {genreSort.order}, {genreSort.section},
                    {dbDisc}, {dbTrack}, 1,
                    3840, 0,
                    0, 1, 2, 0, 0,
                    1, 0, {now}, 0, 0, {now}, 0)");

                Exec(con, $@"INSERT INTO item_extra (
                    item_pid, title, sort_title, disc_count, track_count, total_time_ms, year,
                    location, file_size, integrity, is_audible_audio_book, date_modified,
                    media_kind, content_rating, content_rating_level, is_user_disabled, bpm, genius_id,
                    location_kind_id{(hasCopyright ? ", copyright" : "")}
                ) VALUES (
                    {itemPid}, $title, $title, {dbDiscCount}, {dbTrackCount}, {song.DurationMs}, {song.Year},
                    $loc, {song.FileSize}, X'', 0, {now},
                    1, 0, 0, 0, 0, 0,
                    42{(hasCopyright ? ", ''" : "")})",
                    ("$title", song.Title), ("$loc", song.RemoteFilename));

                int fmt = AudioFormatForExtension(Path.GetExtension(song.RemoteFilename));
                int br = song.BitRateKbps > 0 ? song.BitRateKbps : 320;
                double sr = song.SampleRate > 0 ? song.SampleRate : 44100.0;
                Exec(con, $@"INSERT INTO item_playback (
                    item_pid, audio_format, bit_rate, codec_type, codec_subtype, data_kind,
                    duration, has_video, relative_volume, sample_rate
                ) VALUES ({itemPid}, {fmt}, {br}, {song.CodecType}, 0, 0, 0, 0, 0, $sr)", ("$sr", sr));

                Exec(con, $"INSERT OR REPLACE INTO item_stats (item_pid, date_accessed) VALUES ({itemPid}, {now})");

                long placeholder = 9_000_000_000L + Math.Abs(itemPid % 900_000_000L);
                Exec(con, $@"INSERT OR REPLACE INTO item_store (
                    item_pid, sync_id, sync_in_my_library, is_subscription,
                    store_saga_id, match_redownload_params, cloud_status,
                    store_xid, store_item_id, storefront_id,
                    store_composer_id, store_genre_id, store_playlist_id,
                    date_released, subscription_store_item_id,
                    is_mastered_for_itunes, store_flavor,
                    cloud_asset_available, cloud_in_my_library,
                    playback_endpoint_type, cloud_playback_endpoint_type
                ) VALUES (
                    {itemPid}, {NewPid()}, 1, 0,
                    {placeholder}, '', 8,
                    '', {placeholder}, 143441,
                    0, 0, {placeholder},
                    0, {placeholder},
                    0, '',
                    0, 1,
                    0, 0)");

                if (hasItemVideo) Exec(con, $"INSERT OR REPLACE INTO item_video (item_pid, hls_asset_traits) VALUES ({itemPid}, 0)");

                Exec(con, $@"INSERT OR REPLACE INTO item_search (item_pid, search_title, search_album, search_artist, search_composer, search_album_artist)
                    VALUES ({itemPid}, {titleSort.order}, {albumSort.order}, {artistSort.order}, 0, {artistSort.order})");

                if (hasLyrics)
                    Exec(con, lyricsHasDownloaded
                        ? $"INSERT OR REPLACE INTO lyrics (item_pid, lyrics, store_lyrics_available, time_synced_lyrics_available, downloaded_catalog_lyrics_available) VALUES ({itemPid}, '', 1, 1, 0)"
                        : $"INSERT OR REPLACE INTO lyrics (item_pid, lyrics, store_lyrics_available, time_synced_lyrics_available) VALUES ({itemPid}, '', 1, 1)");
                if (hasChapter) Exec(con, $"INSERT OR REPLACE INTO chapter (item_pid) VALUES ({itemPid})");

                // Omot: token = ID pesme; fajl ide u Artwork/Originals/<prva 2 hex>/<ostatak SHA1>.
                if (song.Artwork is { Length: > 0 })
                {
                    string token = itemPid.ToString(CultureInfo.InvariantCulture);
                    string sha = Hex(SHA1.HashData(Encoding.UTF8.GetBytes(token)));
                    string rel = sha[..2] + "/" + sha[2..];
                    artworkJobs.Add(new ArtworkJob { ItemPid = itemPid, RelativePath = rel, Data = song.Artwork });

                    string v = artVariant ? ", artwork_variant_type" : "", vv = artVariant ? ", 0" : "";
                    Exec(con, $"INSERT OR REPLACE INTO artwork (artwork_token, artwork_source_type, relative_path, artwork_type, interest_data{v}) VALUES ($t, 1, $rel, 1, $c{vv})",
                        ("$t", token), ("$rel", rel), ("$c", FallbackColorJson));

                    string tv = tokVariant ? ", artwork_variant_type" : "", tvv = tokVariant ? ", 0" : "";
                    foreach (var (pid, type) in new[] { (itemPid, 0), (albumPid, 1), (albumPid, 4), (artistPid, 2) })
                        Exec(con, $"INSERT OR REPLACE INTO artwork_token (artwork_token, artwork_source_type, artwork_type, entity_pid, entity_type{tv}) VALUES ($t, 1, 1, {pid}, {type}{tvv})", ("$t", token));

                    string bv = bestVariant ? ", artwork_variant_type" : "", bvv = bestVariant ? ", 0" : "";
                    var best = new List<(long, int)> { (itemPid, 0) };
                    if (!processedAlbumArt.Contains(albumPid)) { best.Add((albumPid, 1)); best.Add((albumPid, 4)); processedAlbumArt.Add(albumPid); }
                    best.Add((artistPid, 2));
                    foreach (var (pid, type) in best)
                        Exec(con, $"INSERT OR REPLACE INTO best_artwork_token (entity_pid, entity_type, artwork_type, available_artwork_token, fetchable_artwork_token, fetchable_artwork_source_type{bv}) VALUES ({pid}, {type}, 1, $t, '', 0{bvv})", ("$t", token));

                    if (localArtSource)
                    {
                        // iOS 26.4+: dodatni „lokalni izvor“ omota (300) da se omot prikaže.
                        Exec(con, "INSERT OR REPLACE INTO artwork (artwork_token, artwork_source_type, relative_path, artwork_type, interest_data, artwork_variant_type) VALUES ($t, 300, $rel, 6, $c, 0)",
                            ("$t", token), ("$rel", rel), ("$c", FallbackColorJson));
                        Exec(con, $"INSERT OR REPLACE INTO artwork_token (artwork_token, artwork_source_type, artwork_type, entity_pid, entity_type, artwork_variant_type) VALUES ($t, 300, 1, {itemPid}, 0, 0)", ("$t", token));
                        Exec(con, $"INSERT OR REPLACE INTO best_artwork_token (entity_pid, entity_type, artwork_type, available_artwork_token, fetchable_artwork_token, fetchable_artwork_source_type, artwork_variant_type) VALUES ({itemPid}, 0, 1, $t, '', 0, 0)", ("$t", token));
                        Exec(con, $"INSERT OR REPLACE INTO artwork_token (artwork_token, artwork_source_type, artwork_type, entity_pid, entity_type, artwork_variant_type) VALUES ($t, 300, 6, {albumPid}, 4, 0)", ("$t", token));
                        Exec(con, $"INSERT OR REPLACE INTO best_artwork_token (entity_pid, entity_type, artwork_type, available_artwork_token, fetchable_artwork_token, fetchable_artwork_source_type, artwork_variant_type) VALUES ({albumPid}, 4, 6, $t, '', 0, 0)", ("$t", token));
                    }
                }
                trackNum++;
            }

            foreach (var (name, pid) in newArtists)
                Exec(con, $"INSERT INTO item_artist (item_artist_pid, item_artist, sort_item_artist, series_name, grouping_key, sync_id, keep_local, representative_item_pid, store_id) VALUES ({pid}, $n, $n, '', X'{Hex(GroupingKey(name))}', {NewPid()}, 1, {artistRep.GetValueOrDefault(name)}, 0)", ("$n", name));

            bool aaSort = ver.HasAlbumArtistSortColumns && ColumnExists(con, "album_artist", "sort_order");
            bool aaName2 = ver.HasAlbumArtistSortColumns && ColumnExists(con, "album_artist", "name_order");
            foreach (var (name, pid) in newAlbumArtists)
            {
                var so = SortMap(con, name);
                string gk = Hex(GroupingKey(name));
                long rep = albumArtistRep.GetValueOrDefault(name);
                if (aaSort && aaName2)
                    Exec(con, $"INSERT INTO album_artist (album_artist_pid, album_artist, sort_album_artist, grouping_key, sync_id, keep_local, representative_item_pid, sort_order, sort_order_section, name_order, store_id) VALUES ({pid}, $n, $n, X'{gk}', {NewPid()}, 1, {rep}, {so.order}, {so.section}, {so.order}, 0)", ("$n", name));
                else if (aaSort)
                    Exec(con, $"INSERT INTO album_artist (album_artist_pid, album_artist, sort_album_artist, grouping_key, sync_id, keep_local, representative_item_pid, sort_order, sort_order_section, store_id) VALUES ({pid}, $n, $n, X'{gk}', {NewPid()}, 1, {rep}, {so.order}, {so.section}, 0)", ("$n", name));
                else
                    Exec(con, $"INSERT INTO album_artist (album_artist_pid, album_artist, sort_album_artist, grouping_key, sync_id, keep_local, representative_item_pid, store_id) VALUES ({pid}, $n, $n, X'{gk}', {NewPid()}, 1, {rep}, 0)", ("$n", name));
            }

            bool albumStore = ver.HasAlbumStoreId && ColumnExists(con, "album", "store_id");
            foreach (var (name, pid) in newAlbums)
            {
                var song = songs.First(s => s.Album == name);
                long aa = albumArtists.GetValueOrDefault(song.AlbumArtist ?? song.Artist);
                string gk = Hex(GroupingKey(name));
                long rep = albumRep.GetValueOrDefault(name);
                Exec(con, albumStore
                    ? $"INSERT INTO album (album_pid, album, sort_album, album_artist_pid, grouping_key, album_year, keep_local, sync_id, representative_item_pid, store_id) VALUES ({pid}, $n, $n, {aa}, X'{gk}', {song.Year}, 1, {NewPid()}, {rep}, 0)"
                    : $"INSERT INTO album (album_pid, album, sort_album, album_artist_pid, grouping_key, album_year, keep_local, sync_id, representative_item_pid) VALUES ({pid}, $n, $n, {aa}, X'{gk}', {song.Year}, 1, {NewPid()}, {rep})",
                    ("$n", name));
            }
            foreach (var (_, v) in updateAlbumYears)
                if (!newAlbums.ContainsValue(v.pid))
                    Exec(con, $"UPDATE album SET album_year = {v.year} WHERE album_pid = {v.pid}");

            foreach (var (name, id) in newGenres)
                Exec(con, $"INSERT INTO genre (genre_id, genre, grouping_key, representative_item_pid) VALUES ({id}, $n, X'{Hex(GroupingKey(name))}', {genreRep.GetValueOrDefault(name)})", ("$n", name));

            Exec(con, "UPDATE album SET sync_id = abs(random()), keep_local = 1 WHERE sync_id = 0");
            Exec(con, "UPDATE album_artist SET sync_id = abs(random()), keep_local = 1 WHERE sync_id = 0");
            Exec(con, "UPDATE item_artist SET sync_id = abs(random()), keep_local = 1 WHERE sync_id = 0");
            return artworkJobs;
        }

        /// <summary>Preračuna abecedni redosled (sort_map) da nove pesme stoje na pravom mestu.</summary>
        private static void RepairAlphabeticalOrdering(SqliteConnection con)
        {
            Exec(con, @"UPDATE sort_map SET name_section =
                CASE
                    WHEN UNICODE(UPPER(SUBSTR(name, 1, 1))) BETWEEN 65 AND 90 THEN UNICODE(UPPER(SUBSTR(name, 1, 1))) - 65
                    WHEN UNICODE(UPPER(SUBSTR(name, 1, 1))) BETWEEN 192 AND 197 THEN 0
                    WHEN UNICODE(UPPER(SUBSTR(name, 1, 1))) = 199 THEN 2
                    WHEN UNICODE(UPPER(SUBSTR(name, 1, 1))) BETWEEN 200 AND 203 THEN 4
                    WHEN UNICODE(UPPER(SUBSTR(name, 1, 1))) BETWEEN 204 AND 207 THEN 8
                    WHEN UNICODE(UPPER(SUBSTR(name, 1, 1))) = 209 THEN 13
                    WHEN UNICODE(UPPER(SUBSTR(name, 1, 1))) BETWEEN 210 AND 214 THEN 14
                    WHEN UNICODE(UPPER(SUBSTR(name, 1, 1))) BETWEEN 217 AND 220 THEN 20
                    WHEN UNICODE(UPPER(SUBSTR(name, 1, 1))) = 221 THEN 24
                    ELSE 26
                END");

            // Slova sa kvačicama koja gornji SQL ne zna (Č, Ć, Š, Ž, Đ...) → odeljak osnovnog slova.
            var fixes = new List<(string name, int section)>();
            using (var cmd = con.CreateCommand())
            {
                cmd.CommandText = "SELECT name FROM sort_map WHERE name_section = 26";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (r.IsDBNull(0)) continue;
                    string n = r.GetString(0), f = Fold(n);
                    if (f.Length > 0 && f[0] >= 'A' && f[0] <= 'Z' && !(n[0] >= 'A' && n[0] <= 'Z') && !(n[0] >= 'a' && n[0] <= 'z'))
                        fixes.Add((n, f[0] - 'A'));
                }
            }
            foreach (var (n, sec) in fixes)
                Exec(con, "UPDATE sort_map SET name_section = $s WHERE name = $n", ("$s", sec), ("$n", n));

            Exec(con, "DROP TABLE IF EXISTS _sort_reorder");
            Exec(con, @"CREATE TEMP TABLE _sort_reorder AS
                SELECT name, name_order AS old_order, name_section,
                       ROW_NUMBER() OVER (ORDER BY CASE name_section WHEN 26 THEN -1 ELSE name_section END ASC, sort_key ASC) AS new_order
                FROM sort_map");
            Exec(con, @"UPDATE item SET
                title_order = COALESCE((SELECT new_order FROM _sort_reorder WHERE old_order = item.title_order), title_order),
                title_order_section = COALESCE((SELECT name_section FROM _sort_reorder WHERE old_order = item.title_order), title_order_section),
                item_artist_order = COALESCE((SELECT new_order FROM _sort_reorder WHERE old_order = item.item_artist_order), item_artist_order),
                item_artist_order_section = COALESCE((SELECT name_section FROM _sort_reorder WHERE old_order = item.item_artist_order), item_artist_order_section),
                album_order = COALESCE((SELECT new_order FROM _sort_reorder WHERE old_order = item.album_order), album_order),
                album_order_section = COALESCE((SELECT name_section FROM _sort_reorder WHERE old_order = item.album_order), album_order_section),
                album_artist_order = COALESCE((SELECT new_order FROM _sort_reorder WHERE old_order = item.album_artist_order), album_artist_order),
                album_artist_order_section = COALESCE((SELECT name_section FROM _sort_reorder WHERE old_order = item.album_artist_order), album_artist_order_section),
                genre_order = COALESCE((SELECT new_order FROM _sort_reorder WHERE old_order = item.genre_order), genre_order),
                genre_order_section = COALESCE((SELECT name_section FROM _sort_reorder WHERE old_order = item.genre_order), genre_order_section)");
            Exec(con, "UPDATE sort_map SET name_order = -(name_order + 1)");
            Exec(con, "UPDATE sort_map SET name_order = (SELECT new_order FROM _sort_reorder WHERE _sort_reorder.name = sort_map.name)");
            Exec(con, @"UPDATE item_search SET
                search_title = (SELECT title_order FROM item WHERE item.item_pid = item_search.item_pid),
                search_album = (SELECT album_order FROM item WHERE item.item_pid = item_search.item_pid),
                search_artist = (SELECT item_artist_order FROM item WHERE item.item_pid = item_search.item_pid),
                search_album_artist = (SELECT album_artist_order FROM item WHERE item.item_pid = item_search.item_pid)");
            Exec(con, "DROP TABLE IF EXISTS _sort_reorder");
        }

        private static string MusicDirFromDb(SqliteConnection con)
        {
            try
            {
                string p = Scalar(con, "SELECT path FROM base_location WHERE base_location_id = 3840 LIMIT 1")?.ToString() ?? "";
                p = "/" + p.Replace('\\', '/').TrimStart('/');
                if (p.StartsWith("/iTunes_Control/Music/", StringComparison.Ordinal)) return p.TrimEnd('/');
            }
            catch { }
            return "/iTunes_Control/Music/F00";
        }

        // ════════════════════════════════════════════════════════════════
        // GLAVNI POSTUPAK: MUZIKA
        // ════════════════════════════════════════════════════════════════
        /// <summary>Ubacuje pesme u aplikaciju Muzika. progress(tekst, procenat ili -1).</summary>
        public static async Task<int> ImportSongsAsync(string udid, string productVersion, IList<Song> songs,
            Action<string, double> progress, CancellationToken ct)
        {
            if (songs.Count == 0) return 0;
            _ = Tool;
            var ver = Schema(productVersion);
            string work = Path.Combine(Path.GetTempPath(), "UltraIDevice-music-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(work);
            try
            {
                progress(Sr ? "Preuzimam bazu muzike sa telefona..." : "Downloading the phone's music library...", -1);
                string db = await DownloadDatabaseAsync(udid, work, ct, t => progress(t, -1));

                progress(Sr ? "Upisujem pesme u bazu..." : "Adding the songs to the library...", -1);
                string musicDir = "/iTunes_Control/Music/F00";
                List<ArtworkJob> art = null;
                await Task.Run(() =>
                {
                    using var con = OpenRw(db);
                    musicDir = MusicDirFromDb(con);
                    Exec(con, "INSERT OR IGNORE INTO base_location (base_location_id, path) VALUES (3840, 'iTunes_Control/Music/F00')");
                    using (var tx = con.BeginTransaction())
                    {
                        art = InsertSongs(con, songs, ver);
                        tx.Commit();
                    }
                    RepairAlphabeticalOrdering(con);
                    Exec(con, "PRAGMA journal_mode=DELETE");
                }, ct);
                SqliteConnection.ClearAllPools();

                // Fascikle na telefonu (greška = već postoji, to je u redu).
                foreach (var dir in new[] { "/iTunes_Control", "/iTunes_Control/Music", musicDir, ItunesDir,
                                            ItunesDir + "/Artwork", ArtworkRoot })
                    await QuietAsync(udid, ct, "mkdir", dir);

                for (int i = 0; i < songs.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var s = songs[i];
                    progress(Sr ? $"Šaljem pesmu {i + 1} od {songs.Count}: {s.Title}" : $"Sending song {i + 1} of {songs.Count}: {s.Title}",
                        (i + 1) * 90.0 / songs.Count);
                    await PutAsync(udid, s.LocalPath, musicDir + "/" + s.RemoteFilename, ct);
                }

                if (art != null && art.Count > 0)
                {
                    progress(Sr ? "Šaljem omote albuma..." : "Sending album artwork...", 92);
                    foreach (var a in art)
                    {
                        string folder = ArtworkRoot + "/" + a.RelativePath[..2];
                        await QuietAsync(udid, ct, "mkdir", folder);
                        string tmp = Path.Combine(work, "art-" + a.ItemPid);
                        await File.WriteAllBytesAsync(tmp, a.Data, ct);
                        try { await PutAsync(udid, tmp, ArtworkRoot + "/" + a.RelativePath, ct); }
                        catch (Exception ex) { Logger.Write("Artwork upload failed: " + ex.Message); }   // pesma i dalje radi
                    }
                }

                progress(Sr ? "Postavljam novu bazu muzike na telefon..." : "Putting the new music library on the phone...", 96);
                await UploadDatabaseAsync(udid, db, ct);

                progress(Sr ? "Javljam telefonu da je sinhronizacija gotova..." : "Telling the phone the sync is finished...", 99);
                await PostSyncNotificationsAsync(udid, ct);
                return songs.Count;
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                try { Directory.Delete(work, true); } catch { }
            }
        }

        // ════════════════════════════════════════════════════════════════
        // MUZIKA SA TELEFONA NA RAČUNAR
        // ════════════════════════════════════════════════════════════════
        public sealed class DeviceSong
        {
            public long Pid;
            public string Title = "", Artist = "", Album = "";
            public int Year, Track, Disc;
            public long DurationMs, FileSize;
            public string RemotePath = "";      // npr. /iTunes_Control/Music/F00/ABCD.mp3; "" = nije na telefonu
            public bool Protected;              // Apple Music / DRM — ne može da se pusti drugde
            public bool IsRingtone;             // melodija zvona (iTunes_Control/Ringtones)

            public bool CanCopy => !Protected && RemotePath.Length > 0;

            public string Display(bool sr)
            {
                var t = TimeSpan.FromMilliseconds(DurationMs);
                string dur = t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");
                string line = IsRingtone
                    ? (sr ? $"{Title} — melodija zvona, {dur}" : $"{Title} — ringtone, {dur}")
                    : $"{Title} — {Artist} ({Album}), {dur}";
                if (Protected) line += IsRingtone
                    ? (sr ? " — kupljena (zaštićena), ne može da se kopira" : " — purchased (protected), can't be copied")
                    : (sr ? " — zaštićeno (Apple Music), ne može da se kopira" : " — protected (Apple Music), can't be copied");
                else if (RemotePath.Length == 0) line += sr ? " — nije preuzeto na telefon" : " — not downloaded to the phone";
                return line;
            }
        }

        /// <summary>Čita spisak pesama iz baze muzike na telefonu (samo čitanje — ništa se ne menja).</summary>
        public static async Task<List<DeviceSong>> ListDeviceSongsAsync(string udid, Action<string> say, CancellationToken ct)
        {
            _ = Tool;
            string work = Path.Combine(Path.GetTempPath(), "UltraIDevice-list-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(work);
            try
            {
                string db = await DownloadDatabaseAsync(udid, work, ct, say);
                var songs = await Task.Run(() =>
                {
                    var list = new List<DeviceSong>();
                    using var con = OpenRw(db);
                    bool hasProt = ColumnExists(con, "item_store", "is_protected");
                    bool hasSub = ColumnExists(con, "item_store", "is_subscription");
                    string prot = (hasProt ? "IFNULL(s.is_protected,0)" : "0") + " + " + (hasSub ? "IFNULL(s.is_subscription,0)" : "0");
                    using var cmd = con.CreateCommand();
                    cmd.CommandText = $@"SELECT i.item_pid, IFNULL(e.title,''), IFNULL(a.item_artist,''), IFNULL(al.album,''),
                            IFNULL(e.year,0), IFNULL(i.track_number,0), IFNULL(i.disc_number,0),
                            IFNULL(e.total_time_ms,0), IFNULL(e.file_size,0), IFNULL(e.location,''), IFNULL(b.path,''), {prot}
                        FROM item i
                        LEFT JOIN item_extra e ON e.item_pid = i.item_pid
                        LEFT JOIN item_artist a ON a.item_artist_pid = i.item_artist_pid
                        LEFT JOIN album al ON al.album_pid = i.album_pid
                        LEFT JOIN base_location b ON b.base_location_id = i.base_location_id
                        LEFT JOIN item_store s ON s.item_pid = i.item_pid
                        WHERE i.media_type = 8";
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        var d = new DeviceSong
                        {
                            Pid = r.GetInt64(0), Title = r.GetString(1), Artist = r.GetString(2), Album = r.GetString(3),
                            Year = r.GetInt32(4), Track = r.GetInt32(5), Disc = r.GetInt32(6),
                            DurationMs = r.GetInt64(7), FileSize = r.GetInt64(8),
                        };
                        string loc = r.GetString(9).Replace('\\', '/');
                        string basePath = r.GetString(10).Replace('\\', '/').Trim('/');
                        if (loc.Length > 0 && basePath.Length > 0)
                            d.RemotePath = "/" + basePath + "/" + loc.TrimStart('/');
                        d.Protected = r.GetInt64(11) > 0 || loc.EndsWith(".m4p", StringComparison.OrdinalIgnoreCase);
                        if (d.Title.Length == 0) d.Title = Path.GetFileNameWithoutExtension(loc);
                        list.Add(d);
                    }
                    return list.OrderBy(x => x.Artist, StringComparer.CurrentCultureIgnoreCase)
                               .ThenBy(x => x.Album, StringComparer.CurrentCultureIgnoreCase)
                               .ThenBy(x => x.Disc).ThenBy(x => x.Track)
                               .ThenBy(x => x.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
                }, ct);
                SqliteConnection.ClearAllPools();

                // Melodije zvona idu na kraj spiska.
                try { songs.AddRange(await ListDeviceRingtonesAsync(udid, work, ct)); }
                catch (Exception ex) { Logger.Write("Ringtone list failed: " + ex.Message); }
                return songs;
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                try { Directory.Delete(work, true); } catch { }
            }
        }

        /// <summary>
        /// Melodije zvona sa telefona: imena i trajanje iz Ringtones.plist, plus
        /// .m4r fajlovi iz fascikle kojih nema u spisku (pod imenom fajla).
        /// </summary>
        private static async Task<List<DeviceSong>> ListDeviceRingtonesAsync(string udid, string work, CancellationToken ct)
        {
            var result = new List<DeviceSong>();
            string plistutil = ToolManager.Find("plistutil");
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in new[] { RingtoneRoot, RingtoneLegacyRoot })
            {
                var known = new Dictionary<string, (string name, long ms, bool prot)>(StringComparer.OrdinalIgnoreCase);
                string local = Path.Combine(work, "rt-" + Path.GetFileName(root) + ".plist");
                if (await GetIfExistsAsync(udid, root + "/Ringtones.plist", local, ct)
                    && await ReadPlistAsync(local, plistutil, ct) is { } dict
                    && dict.TryGetValue("Ringtones", out var rt) && rt is Dictionary<string, object> tones)
                {
                    foreach (var (file, v) in tones)
                    {
                        if (v is not Dictionary<string, object> e) continue;
                        string name = e.TryGetValue("Name", out var n) ? Convert.ToString(n, CultureInfo.InvariantCulture) ?? "" : "";
                        long ms = e.TryGetValue("Total Time", out var t) && t is long l ? l : 0;
                        bool prot = e.TryGetValue("Protected Content", out var p) && p is true;
                        known[file] = (name, ms, prot);
                    }
                }

                var (code, outp, _) = await Afc(udid, ct, "ls", root);
                if (code != 0) continue;
                foreach (var raw in outp.Split('\n'))
                {
                    var parts = raw.TrimEnd('\r').Split('\t', 3);
                    if (parts.Length < 3 || parts[0] != "f") continue;
                    string file = parts[2];
                    if (!file.EndsWith(".m4r", StringComparison.OrdinalIgnoreCase) || !seen.Add(file)) continue;
                    known.TryGetValue(file, out var k);
                    long.TryParse(parts[1], out long size);
                    result.Add(new DeviceSong
                    {
                        IsRingtone = true,
                        Title = string.IsNullOrWhiteSpace(k.name) ? Path.GetFileNameWithoutExtension(file) : k.name,
                        DurationMs = k.ms, FileSize = size, Protected = k.prot,
                        RemotePath = root + "/" + file,
                        Pid = file.GetHashCode(),
                    });
                }
            }
            return result.OrderBy(r => r.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        /// <summary>
        /// Kopira izabrane pesme na računar: fascikla Izvođač\Album, ime
        /// „Izvođač - Naslov.ext“. Zaštićene i nepreuzete se preskaču.
        /// Vraća (kopirano, preskočeno).
        /// </summary>
        public static async Task<(int copied, int skipped)> ExportDeviceSongsAsync(string udid, IList<DeviceSong> songs, string folder,
            Action<string, double> progress, CancellationToken ct)
        {
            _ = Tool;
            int copied = 0, skipped = 0;
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < songs.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var s = songs[i];
                if (!s.CanCopy) { skipped++; continue; }
                progress(Sr ? $"Kopiram {i + 1} od {songs.Count}: {s.Title}" : $"Copying {i + 1} of {songs.Count}: {s.Title}",
                    (i + 1) * 100.0 / songs.Count);

                string dir, baseName;
                if (s.IsRingtone)
                {
                    dir = Path.Combine(folder, Sr ? "Melodije zvona" : "Ringtones");
                    baseName = BackupManifest.SafeFileName(s.Title);
                }
                else
                {
                    string artist = BackupManifest.SafeFileName(s.Artist.Length > 0 ? s.Artist : (Sr ? "Nepoznat izvođač" : "Unknown Artist"));
                    string album = BackupManifest.SafeFileName(s.Album.Length > 0 ? s.Album : (Sr ? "Nepoznat album" : "Unknown Album"));
                    dir = Path.Combine(folder, artist, album);
                    baseName = BackupManifest.SafeFileName($"{s.Artist} - {s.Title}");
                }
                Directory.CreateDirectory(dir);
                string ext = Path.GetExtension(s.RemotePath);
                if (baseName.Length == 0) baseName = "Track " + (i + 1);
                string dst = Path.Combine(dir, baseName + ext);
                for (int k = 2; used.Contains(dst) || File.Exists(dst); k++) dst = Path.Combine(dir, $"{baseName} ({k}){ext}");
                used.Add(dst);

                var (code, _, err) = await Afc(udid, ct, "get", s.RemotePath, dst);
                if (code != 0 || !File.Exists(dst))
                {
                    Logger.Write($"Export failed for {s.RemotePath}: {DeviceEngine.LastError(err)}");
                    try { File.Delete(dst); } catch { }
                    skipped++;
                    continue;
                }
                copied++;
            }
            return (copied, skipped);
        }

        // ════════════════════════════════════════════════════════════════
        // MELODIJE ZVONA (eksperimentalno)
        // ════════════════════════════════════════════════════════════════
        public sealed class Ringtone
        {
            public string LocalPath = "";     // već pripremljen .m4r
            public string Name = "";
            public long DurationMs;
            public long FileSize;
            public string RemoteFilename = "";
        }

        /// <summary>
        /// Priprema melodiju zvona: .m4r/.m4a do 40 s ide kakva jeste; sve ostalo
        /// (mp3, wav, flac ili duže od 40 s) se pretvara u AAC i skraćuje na 40 s
        /// Windows-ovim ugrađenim koderom (Media Foundation).
        /// </summary>
        public static Ringtone PrepareRingtone(string source, string workDir)
        {
            string ext = Path.GetExtension(source).ToLowerInvariant();
            string name = Path.GetFileNameWithoutExtension(source);
            long durMs = 0;
            try { using var f = TagLib.File.Create(source); durMs = (long)f.Properties.Duration.TotalMilliseconds; } catch { }

            string outPath = Path.Combine(workDir, RandomName(8, true) + ".m4r");
            bool asIs = (ext == ".m4r" || ext == ".m4a") && durMs > 0 && durMs <= RingtoneMaxSeconds * 1000;
            if (asIs)
            {
                File.Copy(source, outPath, true);
            }
            else
            {
                NAudio.MediaFoundation.MediaFoundationApi.Startup();
                using var reader = new MediaFoundationReader(source);
                if (durMs <= 0) durMs = (long)reader.TotalTime.TotalMilliseconds;
                var take = TimeSpan.FromMilliseconds(Math.Min(durMs, RingtoneMaxSeconds * 1000L));
                ISampleProvider samples = reader.ToSampleProvider();
                // Apple-ov/Windows AAC koder prima samo 44,1 ili 48 kHz.
                if (samples.WaveFormat.SampleRate != 44100 && samples.WaveFormat.SampleRate != 48000)
                    samples = new NAudio.Wave.SampleProviders.WdlResamplingSampleProvider(samples, 44100);
                var trimmed = new NAudio.Wave.SampleProviders.OffsetSampleProvider(samples) { Take = take };
                var pcm16 = new NAudio.Wave.SampleProviders.SampleToWaveProvider16(trimmed);
                string tmpM4a = Path.ChangeExtension(outPath, ".m4a");
                MediaFoundationEncoder.EncodeToAac(pcm16, tmpM4a, 192000);
                File.Move(tmpM4a, outPath, true);
                durMs = (long)take.TotalMilliseconds;
            }
            return new Ringtone
            {
                LocalPath = outPath, Name = name, DurationMs = durMs,
                FileSize = new FileInfo(outPath).Length,
                RemoteFilename = RandomName(4, false) + ".m4r",
            };
        }

        public static async Task<int> ImportRingtonesAsync(string udid, string productVersion, IList<string> files,
            Action<string, double> progress, CancellationToken ct)
        {
            if (files.Count == 0) return 0;
            _ = Tool;
            string plistutil = ToolManager.Find("plistutil");
            var ver = Schema(productVersion);
            string work = Path.Combine(Path.GetTempPath(), "UltraIDevice-tones-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(work);
            try
            {
                // 1) Priprema (pretvaranje/skraćivanje) na računaru.
                var tones = new List<Ringtone>();
                for (int i = 0; i < files.Count; i++)
                {
                    progress(Sr ? $"Pripremam melodiju {i + 1} od {files.Count}: {Path.GetFileNameWithoutExtension(files[i])}"
                                : $"Preparing ringtone {i + 1} of {files.Count}: {Path.GetFileNameWithoutExtension(files[i])}",
                        (i + 1) * 30.0 / files.Count);
                    var src = files[i];
                    tones.Add(await Task.Run(() => PrepareRingtone(src, work), ct));
                }

                // 2) Postojeći spisak melodija (Ringtones.plist) — da ne obrišemo stare.
                progress(Sr ? "Čitam spisak melodija sa telefona..." : "Reading the phone's ringtone list...", 35);
                string root = RingtoneRoot;
                var rootDict = new Dictionary<string, object>();
                string localPlist = Path.Combine(work, "Ringtones.plist");
                bool got = await GetIfExistsAsync(udid, RingtoneRoot + "/Ringtones.plist", localPlist, ct);
                if (!got && await GetIfExistsAsync(udid, RingtoneLegacyRoot + "/Ringtones.plist", localPlist, ct)) { got = true; root = RingtoneLegacyRoot; }
                if (got) rootDict = await ReadPlistAsync(localPlist, plistutil, ct)
                    ?? throw new Exception(Sr
                        ? "Ne mogu da pročitam postojeći spisak melodija na telefonu, pa ništa nisam menjao (da se ne izgube postojeće melodije)."
                        : "Can't read the phone's existing ringtone list, so nothing was changed (to keep existing ringtones).");
                var tonesDict = rootDict.TryGetValue("Ringtones", out var rt) && rt is Dictionary<string, object> d ? d : new Dictionary<string, object>();
                string mirror = root == RingtoneRoot ? RingtoneLegacyRoot : RingtoneRoot;

                foreach (var dir in new[] { "/iTunes_Control", RingtoneRoot, RingtoneRoot + "/Sync", RingtoneLegacyRoot, RingtoneLegacyRoot + "/Sync" })
                    await QuietAsync(udid, ct, "mkdir", dir);

                // 3) Slanje fajlova (u glavnu i „rezervnu“ fasciklu, kao ByeTunes).
                for (int i = 0; i < tones.Count; i++)
                {
                    var t = tones[i];
                    progress(Sr ? $"Šaljem melodiju {i + 1} od {tones.Count}: {t.Name}" : $"Sending ringtone {i + 1} of {tones.Count}: {t.Name}",
                        40 + (i + 1) * 40.0 / tones.Count);
                    await PutAsync(udid, t.LocalPath, root + "/" + t.RemoteFilename, ct);
                    await QuietAsync(udid, ct, "put", t.LocalPath, mirror + "/" + t.RemoteFilename);
                    tonesDict[t.RemoteFilename] = new Dictionary<string, object>
                    {
                        ["Name"] = t.Name,
                        ["Total Time"] = t.DurationMs,
                        ["PID"] = NewPid(),
                        ["Protected Content"] = false,
                        ["GUID"] = NewPid().ToString("X16"),
                    };
                }
                rootDict["Ringtones"] = tonesDict;

                progress(Sr ? "Upisujem spisak melodija..." : "Writing the ringtone list...", 85);
                string newPlist = await WritePlistAsync(rootDict, Path.Combine(work, "Ringtones.new.plist"), plistutil, ct);
                await PutAsync(udid, newPlist, root + "/Ringtones.plist", ct);
                await QuietAsync(udid, ct, "put", newPlist, mirror + "/Ringtones.plist");
                string anchor = await WritePlistAsync(new Dictionary<string, object> { ["syncAnchor"] = "1" }, Path.Combine(work, "SyncAnchor.plist"), plistutil, ct);
                await QuietAsync(udid, ct, "put", anchor, root + "/SyncAnchor.plist");
                await QuietAsync(udid, ct, "put", anchor, mirror + "/SyncAnchor.plist");

                // 4) iOS 18 i stariji traže i red u bazi muzike za svaku melodiju.
                if (ver.Major <= 18)
                {
                    progress(Sr ? "Upisujem melodije u bazu..." : "Adding the ringtones to the library...", 90);
                    string db = await DownloadDatabaseAsync(udid, work, ct, s => progress(s, -1));
                    await Task.Run(() =>
                    {
                        using var con = OpenRw(db);
                        InsertRingtones(con, tones);
                        Exec(con, "PRAGMA journal_mode=DELETE");
                    }, ct);
                    SqliteConnection.ClearAllPools();
                    await UploadDatabaseAsync(udid, db, ct);
                }

                progress(Sr ? "Javljam telefonu da je sinhronizacija gotova..." : "Telling the phone the sync is finished...", 98);
                await PostSyncNotificationsAsync(udid, ct);
                return tones.Count;
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                try { Directory.Delete(work, true); } catch { }
            }
        }

        private static void InsertRingtones(SqliteConnection con, IList<Ringtone> tones)
        {
            long now = Now();
            Exec(con, "INSERT OR IGNORE INTO base_location (base_location_id, path) VALUES (3900, 'iTunes_Control/Ringtones')");
            int fmt = AudioFormatForExtension("m4r");
            foreach (var t in tones)
            {
                long pid = NewPid();
                var ts = SortMap(con, t.Name);
                Exec(con, $@"INSERT INTO item (
                    item_pid, media_type, title_order, title_order_section,
                    item_artist_pid, item_artist_order, item_artist_order_section,
                    series_name_order, series_name_order_section,
                    album_pid, album_order, album_order_section,
                    album_artist_pid, album_artist_order, album_artist_order_section,
                    composer_pid, composer_order, composer_order_section,
                    genre_id, genre_order, genre_order_section,
                    disc_number, track_number, episode_sort_id,
                    base_location_id, remote_location_id,
                    exclude_from_shuffle, keep_local, keep_local_status, keep_local_status_reason, keep_local_constraints,
                    in_my_library, is_compilation, date_added, show_composer, is_music_show, date_downloaded, download_source_container_pid
                ) VALUES (
                    {pid}, 16384, {ts.order}, {ts.section},
                    0, 0, 0, 0, 26,
                    33003300, 0, 0,
                    0, 0, 0, 0, 0, 26,
                    0, 0, 0, 0, 0, 0,
                    3900, 0,
                    1, 1, 2, 0, 0,
                    1, 0, {now}, 0, 0, {now}, 0)");
                string integrity = Hex(Encoding.UTF8.GetBytes("iTunes_Control/Ringtones/" + t.RemoteFilename)).ToUpperInvariant();
                Exec(con, $@"INSERT INTO item_extra (
                    item_pid, title, sort_title, disc_count, track_count, total_time_ms, year,
                    location, file_size, integrity, is_audible_audio_book, date_modified,
                    media_kind, content_rating, content_rating_level, is_user_disabled, bpm, genius_id, location_kind_id
                ) VALUES ({pid}, $n, $n, 0, 0, {t.DurationMs}, 0, $loc, {t.FileSize}, X'{integrity}', 0, {now}, 16384, 0, 0, 0, 0, 0, 42)",
                    ("$n", t.Name), ("$loc", t.RemoteFilename));
                Exec(con, $"INSERT INTO item_playback (item_pid, audio_format, bit_rate, codec_type, codec_subtype, data_kind, duration, has_video, relative_volume, sample_rate) VALUES ({pid}, {fmt}, 320, 0, 0, 0, 0, 0, 0, 44100.0)");
                Exec(con, $"INSERT INTO item_stats (item_pid, date_accessed) VALUES ({pid}, {now})");
                Exec(con, $"INSERT INTO item_store (item_pid, sync_id, sync_in_my_library) VALUES ({pid}, {NewPid()}, 1)");
            }
        }

        // ── plist preko plistutil-a (binarni ⇄ XML) ─────────────────────
        private static async Task<Dictionary<string, object>> ReadPlistAsync(string path, string plistutil, CancellationToken ct)
        {
            try
            {
                byte[] head = File.ReadAllBytes(path);
                string xmlPath = path;
                if (head.Length >= 6 && Encoding.ASCII.GetString(head, 0, 6) == "bplist")
                {
                    if (plistutil == null) return null;
                    xmlPath = path + ".xml";
                    int code = await DeviceEngine.RunAsync(plistutil, new[] { "-i", path, "-o", xmlPath, "-f", "xml" }, null, ct, null, new StringBuilder());
                    if (code != 0 || !File.Exists(xmlPath)) return null;
                }
                return PlistXml.Parse(File.ReadAllText(xmlPath)) as Dictionary<string, object>;
            }
            catch (Exception ex) { Logger.Write("Plist read failed: " + ex.Message); return null; }
        }

        /// <summary>Upisuje plist; ako ima plistutil, pravi binarni (kao Apple), inače XML.</summary>
        private static async Task<string> WritePlistAsync(Dictionary<string, object> dict, string path, string plistutil, CancellationToken ct)
        {
            string xmlPath = path + ".xml";
            await File.WriteAllTextAsync(xmlPath, PlistXml.Write(dict), new UTF8Encoding(false), ct);
            if (plistutil != null)
            {
                int code = await DeviceEngine.RunAsync(plistutil, new[] { "-i", xmlPath, "-o", path, "-f", "bin" }, null, ct, null, new StringBuilder());
                if (code == 0 && File.Exists(path)) return path;
            }
            return xmlPath;
        }
    }
}
