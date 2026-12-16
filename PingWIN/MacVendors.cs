using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PingWIN
{
    /// <summary>
    /// Producent karty sieciowej na podstawie prefiksu adresu MAC (OUI).
    /// Baza to plik „manuf” z projektu Wireshark – program pobiera go przy pierwszym
    /// skanowaniu do PingWIN.manuf.txt (obok ustawień) i odświeża co 60 dni.
    /// </summary>
    internal static class MacVendors
    {
        public const string RandomMacLabel = "Adres losowy (prywatny)";
        public const string CacheFileName = "PingWIN.manuf.txt";

        private const string SourceUrl = "https://www.wireshark.org/download/automated/data/manuf";
        private static readonly TimeSpan MaxAge = TimeSpan.FromDays(60);

        private static readonly object Sync = new object();
        private static Dictionary<uint, string> table = new Dictionary<uint, string>();
        private static bool loadedFromDisk;
        private static bool downloadAttempted;

        /// <summary>Producent dla adresu w zapisie AA-BB-CC-DD-EE-FF (lub z dwukropkami) albo null.</summary>
        public static string Lookup(string mac)
        {
            if (string.IsNullOrEmpty(mac))
                return null;

            string[] parts = mac.Split('-', ':');
            if (parts.Length != 6)
                return null;

            var bytes = new byte[3];
            for (int i = 0; i < 3; i++)
            {
                if (!byte.TryParse(parts[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i]))
                    return null;
            }

            // Bit „locally administered” – adresy losowane przez iOS, Androida, Windows i macOS.
            if ((bytes[0] & 0x02) != 0)
                return RandomMacLabel;

            uint key = ((uint)bytes[0] << 16) | ((uint)bytes[1] << 8) | bytes[2];
            lock (Sync)
            {
                string vendor;
                return table.TryGetValue(key, out vendor) ? vendor : null;
            }
        }

        public static bool IsRandom(string mac)
        {
            return Lookup(mac) == RandomMacLabel;
        }

        /// <summary>
        /// Wczytuje bazę z dysku, a gdy jej brak lub jest stara – pobiera nową.
        /// Zwraca true, gdy baza się zmieniła (warto odświeżyć widok).
        /// </summary>
        public static async Task<bool> PrepareAsync(string folder)
        {
            string path = Path.Combine(folder, CacheFileName);
            bool changed = false;

            bool loadFromDisk;
            lock (Sync)
            {
                loadFromDisk = !loadedFromDisk;
                loadedFromDisk = true;
            }

            if (loadFromDisk && File.Exists(path))
            {
                Dictionary<uint, string> parsed = await Task.Run(() =>
                {
                    try { return Parse(File.ReadAllText(path, Encoding.UTF8)); }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return null; }
                }).ConfigureAwait(false);

                if (parsed != null && parsed.Count > 0)
                {
                    lock (Sync) table = parsed;
                    changed = true;
                }
            }

            bool stale = !File.Exists(path) || DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > MaxAge;
            bool download;
            lock (Sync)
            {
                download = stale && !downloadAttempted;
                downloadAttempted = true;
            }

            if (download && await DownloadAsync(path).ConfigureAwait(false))
                changed = true;

            return changed;
        }

        private static async Task<bool> DownloadAsync(string path)
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                using (var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) })
                {
                    client.DefaultRequestHeaders.UserAgent.ParseAdd("PingWIN/1.3 (Windows)");
                    string text = await client.GetStringAsync(SourceUrl).ConfigureAwait(false);

                    Dictionary<uint, string> parsed = Parse(text);
                    if (parsed.Count < 1000)
                        return false; // To nie jest baza producentów.

                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(path));
                        File.WriteAllText(path, text, new UTF8Encoding(false));
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        // Brak zapisu nie przeszkadza – baza zostaje w pamięci do końca działania programu.
                    }

                    lock (Sync) table = parsed;
                    return true;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException
                                       || ex is WebException || ex is IOException)
            {
                return false;
            }
        }

        /// <summary>Linie w formacie „00:00:0C&lt;TAB&gt;Cisco&lt;TAB&gt;Cisco Systems, Inc” (bierzemy pełną nazwę, gdy jest).</summary>
        public static Dictionary<uint, string> Parse(string text)
        {
            var result = new Dictionary<uint, string>(40000);
            foreach (string rawLine in text.Split('\n'))
            {
                string line = rawLine.TrimEnd('\r');
                if (line.Length == 0 || line[0] == '#')
                    continue;

                string[] fields = line.Split(new[] { '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length < 2)
                    continue;

                // Tylko pełne prefiksy 24-bitowe (pomijamy zakresy /28 i /36).
                string prefix = fields[0].Trim();
                string[] octets = prefix.Split(':', '-');
                if (prefix.Length != 8 || octets.Length != 3)
                    continue;

                var bytes = new byte[3];
                bool ok = true;
                for (int i = 0; i < 3 && ok; i++)
                    ok = byte.TryParse(octets[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i]);
                if (!ok)
                    continue;

                string name = (fields.Length >= 3 ? fields[2] : fields[1]).Trim();
                if (name.Length > 0)
                    result[((uint)bytes[0] << 16) | ((uint)bytes[1] << 8) | bytes[2]] = name;
            }
            return result;
        }
    }
}
