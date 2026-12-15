using System;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace UltraIDevice
{
    /// <summary>
    /// Pre ažuriranja proverava koji je najnoviji iOS koji Apple TRENUTNO potpisuje
    /// za dati model (javni servis api.ipsw.me, isti podatak koji koristi i
    /// idevicerestore --latest). Tako korisnik pre početka zna da li uopšte ima šta
    /// da se ažurira. Ako provera ne uspe (nema interneta), ne smeta — ažuriranje
    /// ide kao i ranije, samo bez te informacije.
    /// </summary>
    public static class UpdateCheck
    {
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(12) };

        /// <summary>Najnovija potpisana verzija (npr. "27.1") ili null ako ne može da se sazna.</summary>
        public static async Task<string> LatestSignedAsync(string productType, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(productType)) return null;
            try
            {
                string url = "https://api.ipsw.me/v4/device/" + Uri.EscapeDataString(productType.Trim()) + "?type=ipsw";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.UserAgent.ParseAdd("UltraIDevice");
                req.Headers.Accept.ParseAdd("application/json");
                using var resp = await Http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode) return null;
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (!doc.RootElement.TryGetProperty("firmwares", out var fws)) return null;

                return fws.EnumerateArray()
                    .Where(f => f.TryGetProperty("signed", out var s) && s.ValueKind == JsonValueKind.True)
                    .Select(f => f.TryGetProperty("version", out var v) ? v.GetString() : null)
                    .Where(v => !string.IsNullOrEmpty(v))
                    .OrderByDescending(v => ParseVersion(v))
                    .FirstOrDefault();
            }
            catch (Exception ex)
            {
                Logger.Write("Update check failed: " + ex.Message);
                return null;
            }
        }

        public static Version ParseVersion(string v)
        {
            var parts = (v ?? "").Split('.').Select(p => int.TryParse(new string(p.TakeWhile(char.IsDigit).ToArray()), out int n) ? n : 0).ToList();
            while (parts.Count < 3) parts.Add(0);
            return new Version(parts[0], parts[1], parts[2]);
        }

        /// <summary>-1 = a je starija, 0 = iste, 1 = a je novija.</summary>
        public static int Compare(string a, string b) => ParseVersion(a).CompareTo(ParseVersion(b));
    }
}
