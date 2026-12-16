using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace PingWIN
{
    /// <summary>
    /// Ustawienia programu w prostym pliku tekstowym „klucz=wartość”.
    /// Plik leży obok listy hostów, więc przenosi się razem z programem.
    /// </summary>
    internal sealed class AppSettings
    {
        private readonly Dictionary<string, string> values =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private AppSettings(string filePath)
        {
            FilePath = filePath;
        }

        public string FilePath { get; }

        public static AppSettings Load(string filePath)
        {
            var settings = new AppSettings(filePath);
            try
            {
                if (File.Exists(filePath))
                {
                    foreach (string line in File.ReadAllLines(filePath, Encoding.UTF8))
                    {
                        if (line.Length == 0 || line[0] == '#')
                            continue;

                        int eq = line.IndexOf('=');
                        if (eq > 0)
                            settings.values[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // Brak ustawień nie jest błędem krytycznym – zostają wartości domyślne.
            }
            return settings;
        }

        public bool Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                var lines = new List<string> { "# Ustawienia PingWIN" };
                lines.AddRange(values.OrderBy(v => v.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(v => v.Key + "=" + v.Value));
                File.WriteAllLines(FilePath, lines, Encoding.UTF8);
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return false;
            }
        }

        public string GetString(string key, string defaultValue)
        {
            string value;
            return values.TryGetValue(key, out value) && value.Length > 0 ? value : defaultValue;
        }

        public int GetInt(string key, int defaultValue)
        {
            int result;
            return int.TryParse(GetString(key, null), NumberStyles.Integer, CultureInfo.InvariantCulture, out result)
                ? result : defaultValue;
        }

        public bool GetBool(string key, bool defaultValue)
        {
            bool result;
            return bool.TryParse(GetString(key, null), out result) ? result : defaultValue;
        }

        public Rectangle? GetRectangle(string key)
        {
            string[] parts = (GetString(key, null) ?? string.Empty).Split(',');
            if (parts.Length != 4)
                return null;

            var numbers = new int[4];
            for (int i = 0; i < 4; i++)
            {
                if (!int.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out numbers[i]))
                    return null;
            }
            return new Rectangle(numbers[0], numbers[1], numbers[2], numbers[3]);
        }

        public void Set(string key, string value)
        {
            values[key] = (value ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ');
        }

        public void Set(string key, int value)
        {
            values[key] = value.ToString(CultureInfo.InvariantCulture);
        }

        public void Set(string key, bool value)
        {
            values[key] = value ? "true" : "false";
        }

        public void Set(string key, Rectangle value)
        {
            values[key] = string.Join(",", new[] { value.X, value.Y, value.Width, value.Height }
                .Select(n => n.ToString(CultureInfo.InvariantCulture)));
        }
    }
}
