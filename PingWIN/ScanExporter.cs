using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;

namespace PingWIN
{
    /// <summary>
    /// Zapis wyników skanowania do plików CSV, TXT i HTML.
    /// </summary>
    internal static class ScanExporter
    {
        // BOM pozwala Excelowi poprawnie rozpoznać polskie znaki.
        private static readonly Encoding Utf8Bom = new UTF8Encoding(true);

        /// <summary>CSV ze średnikiem – polska wersja Excela otwiera go od razu w kolumnach.</summary>
        public static void ExportCsv(string path, IEnumerable<ScanResult> results)
        {
            var sb = new StringBuilder();
            List<ScanResult> list = results.ToList();
            bool withSnmp = list.Any(r => r.Ports != null);
            List<int> snmpIndexes = Enumerable.Range(0, PortChecker.ImportantPorts.Length)
                .Where(i => PortChecker.ImportantPorts[i].Udp).ToList();

            var header = new List<string> { "Adres IP", "Status", "Wykryto przez", "Czas [ms]", "Nazwa DNS", "MAC", "Producent", "Otwarte porty" };
            if (withSnmp)
                header.AddRange(snmpIndexes.Select(i => PortChecker.ImportantPorts[i].Label));
            sb.AppendLine(string.Join(";", header.Select(CsvField)));

            foreach (ScanResult r in list)
            {
                var fields = new List<string>
                {
                    r.Address.ToString(),
                    r.StatusText,
                    r.Method ?? string.Empty,
                    r.Rtt.HasValue ? r.Rtt.Value.ToString() : string.Empty,
                    r.HostName ?? string.Empty,
                    r.Mac ?? string.Empty,
                    MacVendors.Lookup(r.Mac) ?? string.Empty,
                    string.Join(" ", r.OpenPorts)
                };
                if (withSnmp)
                {
                    fields.AddRange(snmpIndexes.Select(i =>
                        r.Ports == null ? string.Empty : PortChecker.Describe(r.Ports[i])));
                }
                sb.AppendLine(string.Join(";", fields.Select(CsvField)));
            }
            File.WriteAllText(path, sb.ToString(), Utf8Bom);
        }

        /// <summary>Dwa pliki z adresami (jeden w linii): zajęte i wolne. Zwraca ścieżki zapisanych plików.</summary>
        public static string[] ExportTxt(string basePath, IList<ScanResult> results)
        {
            string folder = Path.GetDirectoryName(basePath) ?? string.Empty;
            string name = Path.GetFileNameWithoutExtension(basePath);
            string occupiedPath = Path.Combine(folder, name + "_zajete.txt");
            string freePath = Path.Combine(folder, name + "_wolne.txt");

            File.WriteAllLines(occupiedPath, results.Where(r => r.Status == ScanStatus.Occupied)
                .Select(r => r.Address.ToString()), Encoding.ASCII);
            File.WriteAllLines(freePath, results.Where(r => r.Status == ScanStatus.Free)
                .Select(r => r.Address.ToString()), Encoding.ASCII);

            return new[] { occupiedPath, freePath };
        }

        /// <summary>Raport HTML z kolorowymi statusami – wygodny do wysłania mailem.</summary>
        public static void ExportHtml(string path, string range, DateTime scanTime, IList<ScanResult> results)
        {
            int occupied = results.Count(r => r.Status == ScanStatus.Occupied);
            int free = results.Count(r => r.Status == ScanStatus.Free);
            bool withPorts = results.Any(r => r.Ports != null);

            var sb = new StringBuilder();
            sb.AppendLine("<!DOCTYPE html>");
            sb.AppendLine("<html lang=\"pl\"><head><meta charset=\"utf-8\">");
            sb.AppendLine("<title>PingWIN – skan " + Html(range) + "</title>");
            sb.AppendLine("<style>");
            sb.AppendLine("body{font-family:'Segoe UI',sans-serif;background:#1e1e2e;color:#e6e6f0;margin:32px}");
            sb.AppendLine("h1{margin:0 0 4px}p.meta{color:#9696b4;margin:0 0 20px}");
            sb.AppendLine(".sum span{display:inline-block;margin-right:20px;font-weight:600}");
            sb.AppendLine("table{border-collapse:collapse;margin-top:16px;min-width:720px}");
            sb.AppendLine("th,td{padding:6px 14px;text-align:left;border-bottom:1px solid #3a3a54}");
            sb.AppendLine("th{background:#2d2d44;color:#9696b4;font-weight:600}");
            sb.AppendLine(".occ{color:#3ddc84;font-weight:600}.free{color:#9696b4}");
            sb.AppendLine("td.mono{font-family:Consolas,monospace}");
            sb.AppendLine("</style></head><body>");
            sb.AppendLine("<h1>Skanowanie sieci " + Html(range) + "</h1>");
            sb.AppendLine("<p class=\"meta\">" + scanTime.ToString("yyyy-MM-dd HH:mm:ss") + " · PingWIN</p>");
            sb.AppendLine("<div class=\"sum\"><span>Sprawdzono: " + results.Count + "</span>"
                + "<span class=\"occ\">Zajęte: " + occupied + "</span>"
                + "<span class=\"free\">Wolne: " + free + "</span></div>");
            sb.AppendLine("<table><thead><tr><th>Adres IP</th><th>Status</th><th>Wykryto przez</th>"
                + "<th>Czas</th><th>Nazwa DNS</th><th>MAC</th><th>Producent</th><th>Otwarte porty</th></tr></thead><tbody>");

            foreach (ScanResult r in results)
            {
                string css = r.Status == ScanStatus.Occupied ? "occ" : "free";
                sb.Append("<tr>")
                  .Append("<td class=\"mono\">").Append(Html(r.Address.ToString())).Append("</td>")
                  .Append("<td class=\"").Append(css).Append("\">").Append(Html(r.StatusText)).Append("</td>")
                  .Append("<td>").Append(Html(r.Method)).Append("</td>")
                  .Append("<td>").Append(r.Rtt.HasValue ? r.Rtt.Value + " ms" : "").Append("</td>")
                  .Append("<td>").Append(Html(r.HostName)).Append("</td>")
                  .Append("<td class=\"mono\">").Append(Html(r.Mac)).Append("</td>")
                  .Append("<td>").Append(Html(MacVendors.Lookup(r.Mac))).Append("</td>")
                  .Append("<td title=\"").Append(Html(PortChecker.Details(r.Ports))).Append("\">")
                  .Append(Html(r.PortsText)).Append("</td>")
                  .AppendLine("</tr>");
            }

            sb.AppendLine("</tbody></table></body></html>");
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        }

        /// <summary>Bezpieczna nazwa pliku z zapisu zakresu, np. „192.168.1.0-24”.</summary>
        public static string FileNameFor(string range, DateTime time)
        {
            string cleaned = (range ?? "skan").Replace('/', '-').Replace('*', 'x').Replace(',', '_').Replace(' ', '_');
            foreach (char c in Path.GetInvalidFileNameChars())
                cleaned = cleaned.Replace(c, '_');
            if (cleaned.Length > 60)
                cleaned = cleaned.Substring(0, 60);
            return "skan_" + cleaned + "_" + time.ToString("yyyy-MM-dd_HHmm");
        }

        private static string CsvField(string value)
        {
            if (value.IndexOfAny(new[] { ';', '"', '\n', '\r' }) < 0)
                return value;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }

        private static string Html(string value)
        {
            return WebUtility.HtmlEncode(value ?? string.Empty);
        }
    }
}
