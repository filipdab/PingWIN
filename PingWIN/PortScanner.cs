using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace PingWIN
{
    internal sealed class PortPreset
    {
        public PortPreset(string name, string ports)
        {
            Name = name;
            Ports = ports;
        }

        public string Name { get; }
        public string Ports { get; }
    }

    /// <summary>
    /// Sprawdzanie portów TCP (samo nawiązanie połączenia, bez wysyłania danych).
    /// Porty jednego adresu są sprawdzane równolegle. Odmowa połączenia (RST) oznacza
    /// zamknięty port, ale jednocześnie dowodzi, że host istnieje.
    /// </summary>
    internal static class PortScanner
    {
        public const int MaxPorts = 4096;

        /// <summary>Najwięcej równoczesnych prób połączenia w całym programie.</summary>
        private static readonly SemaphoreSlim Gate = new SemaphoreSlim(512);

        public static readonly PortPreset[] Presets =
        {
            new PortPreset("Podstawowe", "21, 22, 23, 25, 53, 80, 110, 135, 139, 143, 443, 445, 3389, 5900, 8080"),
            new PortPreset("WWW", "80, 443, 8000, 8008, 8080, 8443, 8888"),
            new PortPreset("Zdalny dostęp", "22, 23, 3389, 5900, 5938, 7070, 5985, 5986"),
            new PortPreset("Udostępnianie plików", "21, 139, 445, 548, 2049"),
            new PortPreset("Sieć / routery", "22, 23, 53, 80, 443, 161, 8291, 8728, 8729"),
            new PortPreset("IoT / przemysł", "502, 554, 1883, 8883, 102, 20000, 47808"),
            new PortPreset("Drukarki", "515, 631, 9100"),
            new PortPreset("Bazy danych", "1433, 1521, 3306, 5432, 6379, 9200, 27017"),
            new PortPreset("Pierwsze 1024", "1-1024")
        };

        private static readonly Dictionary<int, string> ServiceNames = new Dictionary<int, string>
        {
            [20] = "FTP-data", [21] = "FTP", [22] = "SSH", [23] = "Telnet", [25] = "SMTP", [53] = "DNS",
            [80] = "HTTP", [102] = "S7", [110] = "POP3", [135] = "RPC", [139] = "NetBIOS", [143] = "IMAP",
            [161] = "SNMP", [443] = "HTTPS", [445] = "SMB", [502] = "Modbus", [515] = "LPD", [548] = "AFP",
            [554] = "RTSP", [587] = "SMTP", [631] = "IPP", [993] = "IMAPS", [995] = "POP3S",
            [1433] = "MSSQL", [1521] = "Oracle", [1883] = "MQTT", [2049] = "NFS", [3306] = "MySQL",
            [3389] = "RDP", [5432] = "PostgreSQL", [5900] = "VNC", [5938] = "TeamViewer",
            [5985] = "WinRM", [5986] = "WinRM-S", [6379] = "Redis", [7070] = "AnyDesk",
            [8000] = "HTTP-alt", [8008] = "HTTP-alt", [8080] = "HTTP-alt", [8291] = "Winbox",
            [8443] = "HTTPS-alt", [8728] = "RouterOS API", [8729] = "RouterOS API-S", [8883] = "MQTTS",
            [8888] = "HTTP-alt", [9100] = "JetDirect", [9200] = "Elastic", [20000] = "DNP3",
            [27017] = "MongoDB", [47808] = "BACnet"
        };

        /// <summary>„22 SSH”, „8291 Winbox” albo sam numer.</summary>
        public static string Describe(int port)
        {
            string name;
            return ServiceNames.TryGetValue(port, out name)
                ? port.ToString(CultureInfo.InvariantCulture) + " " + name
                : port.ToString(CultureInfo.InvariantCulture);
        }

        public static string Describe(IEnumerable<int> ports)
        {
            return ports == null ? string.Empty : string.Join(", ", ports.Select(Describe));
        }

        /// <summary>„22, 80, 443, 8000-8100” → posortowana lista portów bez powtórzeń.</summary>
        public static List<int> Parse(string text)
        {
            var set = new SortedSet<int>();
            foreach (string raw in (text ?? string.Empty).Split(new[] { ',', ';', ' ', '\n', '\r', '\t' },
                         StringSplitOptions.RemoveEmptyEntries))
            {
                string[] parts = raw.Split('-');
                int first, last;
                if (parts.Length > 2 || !TryPort(parts[0], out first) || !TryPort(parts[parts.Length - 1], out last))
                    throw new FormatException($"„{raw}” nie jest prawidłowym portem ani zakresem portów (1–65535).");
                if (first > last)
                    throw new FormatException($"„{raw}”: port końcowy jest mniejszy niż początkowy.");
                if (last - first + 1 + set.Count > MaxPorts)
                    throw new FormatException($"Za dużo portów – maksymalnie {MaxPorts} w jednym skanowaniu.");

                for (int port = first; port <= last; port++)
                    set.Add(port);
            }

            if (set.Count == 0)
                throw new FormatException("Podaj porty do sprawdzenia, np. 22, 80, 443 albo 8000-8100.");
            return set.ToList();
        }

        private static bool TryPort(string text, out int port)
        {
            port = 0;
            return text.Length > 0 && text.All(char.IsDigit)
                   && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port)
                   && port >= 1 && port <= 65535;
        }

        /// <summary>Otwarte porty i to, czy host w ogóle odpowiedział (otwarty port albo odmowa połączenia).</summary>
        public static async Task<PortScanResult> ScanAsync(IPAddress address, IList<int> ports, int timeoutMs,
            CancellationToken cancellation)
        {
            var result = new PortScanResult();
            Task<PortState>[] checks = ports.Select(p => CheckAsync(address, p, timeoutMs, cancellation)).ToArray();
            PortState[] states = await Task.WhenAll(checks).ConfigureAwait(false);

            for (int i = 0; i < states.Length; i++)
            {
                if (states[i] == PortState.Open)
                    result.Open.Add(ports[i]);
                if (states[i] != PortState.NoAnswer)
                    result.Alive = true;
            }
            return result;
        }

        private enum PortState { Open, Refused, NoAnswer }

        private static async Task<PortState> CheckAsync(IPAddress address, int port, int timeoutMs,
            CancellationToken cancellation)
        {
            try
            {
                await Gate.WaitAsync(cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return PortState.NoAnswer;
            }

            var client = new TcpClient(address.AddressFamily);
            try
            {
                Task connect = client.ConnectAsync(address, port);
                Task finished = await Task.WhenAny(connect, Task.Delay(timeoutMs, cancellation)).ConfigureAwait(false);
                if (finished != connect)
                {
                    // Brak odpowiedzi w czasie – zamknięcie gniazda przerywa próbę; wyjątek z niej ignorujemy.
                    _ = connect.ContinueWith(t => { _ = t.Exception; }, TaskScheduler.Default);
                    return PortState.NoAnswer;
                }

                await connect.ConfigureAwait(false);
                return PortState.Open;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
            {
                return PortState.Refused;
            }
            catch (Exception ex) when (ex is SocketException || ex is ObjectDisposedException
                                       || ex is OperationCanceledException)
            {
                return PortState.NoAnswer;
            }
            finally
            {
                client.Close();
                Gate.Release();
            }
        }
    }

    internal sealed class PortScanResult
    {
        public List<int> Open { get; } = new List<int>();
        public bool Alive { get; set; }
    }
}
