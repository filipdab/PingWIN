using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace PingWIN
{
    internal enum ScanStatus
    {
        Pending,
        Occupied,
        Free
    }

    /// <summary>
    /// Wynik sprawdzenia jednego adresu podczas skanowania sieci.
    /// </summary>
    internal sealed class ScanResult
    {
        public ScanResult(uint key)
        {
            Key = key;
            Address = IpRange.ToAddress(key);
        }

        public uint Key { get; }
        public IPAddress Address { get; }
        public ScanStatus Status { get; set; }
        /// <summary>Sposób wykrycia: „ICMP”, „ARP” albo „TCP”.</summary>
        public string Method { get; set; }
        public long? Rtt { get; set; }
        public string HostName { get; set; }
        public string Mac { get; set; }
        /// <summary>Otwarte porty TCP (pusta lista, gdy porty nie były sprawdzane albo żaden nie jest otwarty).</summary>
        public List<int> OpenPorts { get; set; } = new List<int>();

        /// <summary>Stany portów SNMP (kolejność jak w PortChecker.ImportantPorts) albo null, gdy nie sprawdzano.</summary>
        public PortState[] Ports { get; set; }

        /// <summary>Otwarte porty TCP z nazwą usługi, a po nich wynik SNMP, np. „22 SSH, 80 HTTP, SNMP?”.</summary>
        public string PortsText
        {
            get
            {
                var parts = new List<string>();
                if (OpenPorts.Count > 0)
                    parts.Add(PortScanner.Describe(OpenPorts));
                string snmp = Ports == null ? null : PortChecker.Summary(Ports);
                if (!string.IsNullOrEmpty(snmp) && snmp != "brak" && snmp != "—")
                    parts.Add(snmp);
                return string.Join(", ", parts);
            }
        }

        /// <summary>Czy jest choć jeden port na pewno otwarty („SNMP?” bez odpowiedzi się nie liczy).</summary>
        public bool HasOpenPorts => OpenPorts.Count > 0 || (Ports != null && Ports.Contains(PortState.Open));

        public string StatusText
        {
            get
            {
                switch (Status)
                {
                    case ScanStatus.Occupied: return "Zajęty";
                    case ScanStatus.Free: return "Wolny";
                    default: return "Oczekuje";
                }
            }
        }
    }

    internal sealed class ScanOptions
    {
        public int TimeoutMs { get; set; } = 500;
        public int Parallelism { get; set; } = 64;
        public int Retries { get; set; } = 1;
        public bool UseArp { get; set; } = true;
        public bool ResolveNames { get; set; } = true;
        /// <summary>Porty TCP do sprawdzenia (pusta lista = bez skanowania portów).</summary>
        public List<int> Ports { get; set; } = new List<int>();
        /// <summary>Sprawdzać porty także na adresach, które nie odpowiedziały na ping ani ARP.</summary>
        public bool PortsForAll { get; set; }
        /// <summary>Sprawdzanie SNMP 161/udp i SNMP Trap 162/udp na zajętych adresach.</summary>
        public bool CheckSnmp { get; set; }
    }

    /// <summary>
    /// Zamiana zapisu zakresu adresów IPv4 na listę adresów.
    /// Obsługuje: 192.168.1.0/24, 192.168.1.10-192.168.1.50, 192.168.1.10-50,
    /// 192.168.1.*, pojedyncze adresy oraz kilka wpisów rozdzielonych przecinkiem.
    /// </summary>
    internal static class IpRange
    {
        /// <summary>Powyżej tej liczby adresów (więcej niż /20) program pyta o potwierdzenie i podaje szacowany czas.</summary>
        public const int ConfirmThreshold = 4096;

        /// <summary>Twardy limit liczby adresów w jednym skanowaniu (/12).</summary>
        public const int MaxAddresses = 1 << 20;

        public static List<uint> Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                throw new FormatException("Podaj zakres adresów do skanowania.");

            var set = new HashSet<uint>();
            foreach (string raw in text.Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string entry = new string(raw.Where(c => !char.IsWhiteSpace(c)).ToArray());
                if (entry.Length == 0)
                    continue;

                uint first, last;
                ParseEntry(entry, out first, out last);

                if ((long)last - first + 1 + set.Count > MaxAddresses)
                    throw new FormatException(string.Format(CultureInfo.CurrentCulture,
                        "Zakres jest za duży – maksymalnie {0:N0} adresów w jednym skanowaniu.", MaxAddresses));

                for (uint a = first; ; a++)
                {
                    set.Add(a);
                    if (a == last)
                        break;
                }
            }

            List<uint> result = set.ToList();
            result.Sort();
            return result;
        }

        private static void ParseEntry(string entry, out uint first, out uint last)
        {
            // Notacja CIDR: 192.168.1.0/24
            int slash = entry.IndexOf('/');
            if (slash >= 0)
            {
                int prefix;
                if (!int.TryParse(entry.Substring(slash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out prefix)
                    || prefix < 0 || prefix > 32)
                    throw new FormatException($"„{entry}”: maska musi być liczbą od 0 do 32.");

                CidrBounds(ParseAddress(entry.Substring(0, slash), entry), prefix, out first, out last);
                return;
            }

            // Symbole wieloznaczne: 192.168.1.* albo 10.0.*.*
            if (entry.Contains("*"))
            {
                string[] octets = entry.Split('.');
                if (octets.Length != 4)
                    throw new FormatException($"„{entry}” nie jest prawidłowym zakresem.");

                int fixedOctets = 0;
                while (fixedOctets < 4 && octets[fixedOctets] != "*")
                    fixedOctets++;
                if (fixedOctets == 0 || octets.Skip(fixedOctets).Any(o => o != "*"))
                    throw new FormatException($"„{entry}”: gwiazdki mogą stać tylko na końcu adresu, np. 192.168.1.*");

                string baseAddress = string.Join(".", octets.Select(o => o == "*" ? "0" : o));
                CidrBounds(ParseAddress(baseAddress, entry), fixedOctets * 8, out first, out last);
                return;
            }

            // Zakres: 192.168.1.10-192.168.1.50 lub skrótowo 192.168.1.10-50
            int dash = entry.IndexOf('-');
            if (dash >= 0)
            {
                string left = entry.Substring(0, dash).Trim();
                string right = entry.Substring(dash + 1).Trim();
                first = ParseAddress(left, entry);

                if (!right.Contains("."))
                {
                    int lastOctet;
                    if (!int.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out lastOctet) || lastOctet > 255)
                        throw new FormatException($"„{entry}” nie jest prawidłowym zakresem.");
                    last = (first & 0xFFFFFF00u) | (uint)lastOctet;
                }
                else
                {
                    last = ParseAddress(right, entry);
                }

                if (last < first)
                    throw new FormatException($"„{entry}”: adres końcowy jest mniejszy niż początkowy.");
                return;
            }

            first = last = ParseAddress(entry, entry);
        }

        private static void CidrBounds(uint address, int prefix, out uint first, out uint last)
        {
            uint mask = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
            first = address & mask;
            last = first | ~mask;

            // Adres sieci i rozgłoszeniowy nie należą do hostów (nie dotyczy /31 i /32).
            if (prefix <= 30)
            {
                first++;
                last--;
            }
        }

        private static uint ParseAddress(string text, string entry)
        {
            IPAddress address;
            if (text.Count(c => c == '.') != 3 || !IPAddress.TryParse(text, out address)
                || address.AddressFamily != AddressFamily.InterNetwork)
                throw new FormatException($"„{entry}” nie jest prawidłowym adresem ani zakresem IPv4.");
            return ToUInt(address);
        }

        public static uint ToUInt(IPAddress address)
        {
            byte[] b = address.GetAddressBytes();
            return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        }

        public static IPAddress ToAddress(uint value)
        {
            return new IPAddress(new[]
            {
                (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value
            });
        }

        public static int PrefixLength(IPAddress mask)
        {
            uint m = ToUInt(mask);
            int bits = 0;
            while ((m & 0x80000000u) != 0)
            {
                bits++;
                m <<= 1;
            }
            return bits;
        }
    }

    /// <summary>
    /// Podsieć IPv4, do której komputer jest bezpośrednio podłączony.
    /// </summary>
    internal struct LocalSubnet
    {
        public uint Address;
        public uint Mask;

        public bool Contains(uint address)
        {
            return (address & Mask) == (Address & Mask);
        }

        public override string ToString()
        {
            int prefix = IpRange.PrefixLength(IpRange.ToAddress(Mask));
            return IpRange.ToAddress(Address & Mask) + "/" + prefix;
        }
    }

    /// <summary>
    /// Sprawdzanie dostępności adresów: ping (ICMP), zapytanie ARP w sieci lokalnej i nazwa z DNS.
    /// </summary>
    internal static class NetworkScanner
    {
        private const int DnsTimeoutMs = 2000;

        /// <summary>Zapas ponad timeout pingu, po którym uznajemy, że ping „zawisł”.</summary>
        private const int PingWatchdogMarginMs = 3000;

        /// <summary>Typowy czas, przez jaki Windows czeka na odpowiedź ARP od nieistniejącego hosta.</summary>
        private const int ArpWaitMs = 3000;

        /// <summary>
        /// Zapytania DNS w .NET Framework blokują wątek nawet na kilka–kilkanaście sekund
        /// (Windows próbuje kolejno DNS, LLMNR i NetBIOS). Limit chroni przed zablokowaniem
        /// wszystkich wątków, a z nimi pingów i całego interfejsu.
        /// </summary>
        private static readonly SemaphoreSlim DnsSlots = new SemaphoreSlim(8);

        private const ushort DNS_TYPE_PTR = 12;
        private const int DnsFreeRecordList = 1;

        [DllImport("dnsapi.dll", EntryPoint = "DnsQuery_W", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int DnsQuery(string name, ushort type, uint options, IntPtr extra,
            out IntPtr results, IntPtr reserved);

        [DllImport("dnsapi.dll", ExactSpelling = true)]
        private static extern void DnsRecordListFree(IntPtr recordList, int freeType);

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern int SendARP(uint destIp, uint srcIp, byte[] macAddress, ref uint macAddressLength);

        /// <summary>Podsieci aktywnych kart sieciowych (bez pętli zwrotnej i adresów APIPA).</summary>
        public static List<LocalSubnet> GetLocalSubnets()
        {
            var result = new List<LocalSubnet>();
            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up
                        || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                        continue;

                    foreach (UnicastIPAddressInformation ua in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null)
                            continue;

                        uint address = IpRange.ToUInt(ua.Address);
                        uint mask = IpRange.ToUInt(ua.IPv4Mask);
                        if ((address >> 16) == 0xA9FE || mask == 0) // 169.254.x.x
                            continue;

                        result.Add(new LocalSubnet { Address = address, Mask = mask });
                    }
                }
            }
            catch (NetworkInformationException)
            {
            }
            return result;
        }

        /// <summary>Propozycja zakresu do skanowania – podsieć pierwszej aktywnej karty sieciowej.</summary>
        public static string SuggestRange()
        {
            LocalSubnet? subnet = GetLocalSubnets()
                .Where(s => IpRange.PrefixLength(IpRange.ToAddress(s.Mask)) >= 16)
                .Cast<LocalSubnet?>()
                .FirstOrDefault();
            return subnet.HasValue ? subnet.Value.ToString() : "192.168.1.0/24";
        }

        public static async Task ScanAsync(IList<ScanResult> results, ScanOptions options,
            Action<ScanResult> onCompleted, CancellationToken cancellation)
        {
            List<LocalSubnet> localSubnets = options.UseArp ? GetLocalSubnets() : new List<LocalSubnet>();
            int next = -1;

            // Stała liczba „pracowników” pobierających kolejne adresy – ogranicza liczbę równoczesnych pingów.
            Func<Task> worker = async () =>
            {
                int index;
                while (!cancellation.IsCancellationRequested
                       && (index = Interlocked.Increment(ref next)) < results.Count)
                {
                    ScanResult result = results[index];
                    await ProbeAsync(result, options, localSubnets, cancellation);
                    onCompleted?.Invoke(result);
                }
            };

            int workers = Math.Max(1, Math.Min(options.Parallelism, results.Count));
            await Task.WhenAll(Enumerable.Range(0, workers).Select(_ => worker()));
        }

        private static async Task ProbeAsync(ScanResult result, ScanOptions options,
            List<LocalSubnet> localSubnets, CancellationToken cancellation)
        {
            for (int attempt = 0; attempt <= options.Retries && !cancellation.IsCancellationRequested; attempt++)
            {
                try
                {
                    PingReply reply = await PingAsync(result.Address, options.TimeoutMs);
                    if (reply != null && reply.Status == IPStatus.Success)
                    {
                        result.Status = ScanStatus.Occupied;
                        result.Method = "ICMP";
                        result.Rtt = reply.RoundtripTime;
                        break;
                    }
                }
                catch (Exception ex) when (ex is PingException || ex is InvalidOperationException)
                {
                    // Traktujemy jak brak odpowiedzi.
                }
            }

            if (cancellation.IsCancellationRequested && result.Status != ScanStatus.Occupied)
                return; // Wynik niepewny – adres zostaje jako „Oczekuje” i nie trafia do eksportu.

            // Komputery z zaporą często nie odpowiadają na ping, ale zawsze odpowiadają na ARP.
            if (localSubnets.Any(s => s.Contains(result.Key)))
            {
                string mac = await ResolveMacAsync(result.Address);
                if (mac != null)
                {
                    result.Mac = mac;
                    if (result.Status != ScanStatus.Occupied)
                    {
                        result.Status = ScanStatus.Occupied;
                        result.Method = "ARP";
                    }
                }
            }

            // Porty TCP: otwarty port albo odmowa połączenia (RST) też dowodzi, że host istnieje.
            if (options.Ports.Count > 0 && !cancellation.IsCancellationRequested
                && (result.Status == ScanStatus.Occupied || options.PortsForAll))
            {
                PortScanResult ports = await PortScanner.ScanAsync(result.Address, options.Ports,
                    options.TimeoutMs, cancellation);
                result.OpenPorts = ports.Open;
                if (ports.Alive && result.Status != ScanStatus.Occupied)
                {
                    result.Status = ScanStatus.Occupied;
                    result.Method = "TCP";
                }
            }

            if (result.Status != ScanStatus.Occupied)
            {
                result.Status = ScanStatus.Free;
                return;
            }

            if (options.CheckSnmp && !cancellation.IsCancellationRequested)
            {
                // UDP tylko dla zajętych – przy nieistniejącym hoście cisza nic by nie znaczyła.
                result.Ports = await PortChecker.CheckAsync(result.Address, options.TimeoutMs, tcp: false, udp: true);
            }

            if (options.ResolveNames)
                result.HostName = await ReverseLookupAsync(result.Address);
        }

        internal static Task<string> ResolveMacAsync(IPAddress address)
        {
            // SendARP blokuje wątek nawet na kilka sekund, dlatego dostaje własny wątek
            // zamiast zajmować pulę wątków.
            return Task.Factory.StartNew(() =>
            {
                try
                {
                    var mac = new byte[6];
                    uint length = (uint)mac.Length;
                    uint destination = BitConverter.ToUInt32(address.GetAddressBytes(), 0);
                    if (SendARP(destination, 0, mac, ref length) != 0 || length == 0 || mac.All(b => b == 0))
                        return null;
                    return string.Join("-", mac.Take((int)length).Select(b => b.ToString("X2")));
                }
                catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException)
                {
                    return null;
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        /// <summary>
        /// Ping z zabezpieczeniem: jeśli odpowiedź nie nadejdzie mimo upływu timeoutu
        /// (zdarza się w .NET Framework), zwraca null zamiast czekać w nieskończoność.
        /// </summary>
        public static async Task<PingReply> PingAsync(IPAddress address, int timeoutMs)
        {
            var ping = new Ping();
            Task<PingReply> task;
            try
            {
                task = ping.SendPingAsync(address, timeoutMs);
            }
            catch
            {
                ping.Dispose();
                throw;
            }

            if (await Task.WhenAny(task, Task.Delay(timeoutMs + PingWatchdogMarginMs)) != task)
            {
                // Porzucony ping – zwalniamy go dopiero, gdy kiedyś się zakończy.
                _ = task.ContinueWith(t =>
                {
                    _ = t.Exception;
                    ping.Dispose();
                }, TaskScheduler.Default);
                return null;
            }

            ping.Dispose();
            return await task;
        }

        /// <summary>
        /// Zamiana nazwy hosta na adres IP (preferowany IPv4) z limitem czasu.
        /// Rzuca SocketException, gdy nazwa nie istnieje, i TimeoutException, gdy DNS nie odpowiada.
        /// </summary>
        public static async Task<IPAddress> ResolveHostAsync(string host, int timeoutMs)
        {
            Task<IPAddress[]> lookup = RunDnsAsync(() => Dns.GetHostAddresses(host), timeoutMs);
            if (await Task.WhenAny(lookup, Task.Delay(timeoutMs)) != lookup)
                throw new TimeoutException("Serwer DNS nie odpowiedział w ciągu " + timeoutMs / 1000.0 + " s.");

            IPAddress[] addresses = await lookup;
            IPAddress address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                                ?? addresses.FirstOrDefault();
            if (address == null)
                throw new SocketException((int)SocketError.HostNotFound);
            return address;
        }

        /// <summary>Orientacyjny, pesymistyczny czas skanowania podanej liczby adresów.</summary>
        public static TimeSpan EstimateDuration(int count, ScanOptions options)
        {
            double perAddressMs = options.TimeoutMs * (options.Retries + 1) + (options.UseArp ? ArpWaitMs : 0)
                                  + (options.Ports.Count > 0 ? options.TimeoutMs * Math.Ceiling(options.Ports.Count / 512.0) : 0)
                                  + (options.CheckSnmp ? options.TimeoutMs : 0);
            int parallel = Math.Max(1, Math.Min(options.Parallelism, count));
            return TimeSpan.FromMilliseconds(Math.Ceiling(count / (double)parallel) * perAddressMs);
        }

        /// <summary>
        /// Nazwa hosta z rekordu PTR w DNS (to samo, co pokazuje Resolve-DnsName), bez końcowej kropki,
        /// np. „SERWER01.firma.local”. Zwraca null, gdy rekordu nie ma albo DNS nie odpowiedział w 2 s.
        /// </summary>
        public static async Task<string> ReverseLookupAsync(IPAddress address)
        {
            Task<string> lookup = RunDnsAsync(() => QueryPtr(address), DnsTimeoutMs);
            if (await Task.WhenAny(lookup, Task.Delay(DnsTimeoutMs)) != lookup)
                return null;

            try
            {
                string name = await lookup;
                return string.IsNullOrEmpty(name) || name == address.ToString() ? null : name;
            }
            catch (Exception ex) when (ex is SocketException || ex is ArgumentException || ex is TimeoutException)
            {
                return null;
            }
        }

        /// <summary>
        /// Zapytanie wprost o rekord PTR przez DnsQuery (dnsapi.dll). Dns.GetHostEntry z .NET Framework
        /// po odczycie PTR robi jeszcze zapytanie w drugą stronę i sięga po NetBIOS/LLMNR – bywa wolne
        /// i potrafi zwrócić inną nazwę niż ta zapisana w DNS.
        /// </summary>
        private static string QueryPtr(IPAddress address)
        {
            if (address.AddressFamily != AddressFamily.InterNetwork)
                return Dns.GetHostEntry(address).HostName;

            byte[] b = address.GetAddressBytes();
            string query = $"{b[3]}.{b[2]}.{b[1]}.{b[0]}.in-addr.arpa";

            IntPtr records;
            try
            {
                if (DnsQuery(query, DNS_TYPE_PTR, 0, IntPtr.Zero, out records, IntPtr.Zero) != 0)
                    return null; // np. 9003 – brak rekordu
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException)
            {
                return Dns.GetHostEntry(address).HostName; // Poza Windows – zwykła metoda .NET.
            }

            try
            {
                // Układ DNS_RECORD: pNext, pName, wType (ushort), wDataLength, Flags, dwTtl, dwReserved, Data.
                int typeOffset = 2 * IntPtr.Size;
                int dataOffset = 2 * IntPtr.Size + 16;
                for (IntPtr record = records; record != IntPtr.Zero; record = Marshal.ReadIntPtr(record))
                {
                    if ((ushort)Marshal.ReadInt16(record, typeOffset) != DNS_TYPE_PTR)
                        continue;

                    string name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(record, dataOffset));
                    if (!string.IsNullOrEmpty(name))
                        return name.TrimEnd('.');
                }
                return null;
            }
            finally
            {
                DnsRecordListFree(records, DnsFreeRecordList);
            }
        }

        /// <summary>
        /// Uruchamia blokujące zapytanie DNS we własnym wątku (poza pulą wątków), nie więcej
        /// niż 8 naraz. Miejsce w limicie zwalnia się dopiero po faktycznym zakończeniu zapytania,
        /// nawet jeśli wywołujący przestał już czekać. Zwraca null, gdy limit jest zajęty zbyt długo.
        /// </summary>
        private static Task<T> RunDnsAsync<T>(Func<T> query, int waitMs)
        {
            if (!DnsSlots.Wait(0))
            {
                return DnsSlots.WaitAsync(waitMs).ContinueWith(t => t.Result
                        ? StartDnsThread(query)
                        : Task.FromException<T>(new TimeoutException("Zbyt wiele oczekujących zapytań DNS.")),
                    TaskScheduler.Default).Unwrap();
            }
            return StartDnsThread(query);
        }

        private static Task<T> StartDnsThread<T>(Func<T> query)
        {
            Task<T> task = Task.Factory.StartNew(() =>
            {
                try
                {
                    return query();
                }
                finally
                {
                    DnsSlots.Release();
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            // Wyjątek porzuconego zapytania nie może trafić do UnobservedTaskException.
            _ = task.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return task;
        }
    }
}
