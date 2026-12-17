using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace PingWIN
{
    internal enum PortState
    {
        /// <summary>Nie sprawdzano.</summary>
        NotChecked,
        /// <summary>TCP: połączenie nawiązane. UDP: przyszła odpowiedź.</summary>
        Open,
        /// <summary>Host odpowiedział odmową (TCP RST lub ICMP „port nieosiągalny”) – host działa, usługa nie.</summary>
        Closed,
        /// <summary>TCP: brak jakiejkolwiek odpowiedzi – port filtrowany przez zaporę albo host nie istnieje.</summary>
        NoResponse,
        /// <summary>UDP: brak odpowiedzi – usługa może działać, ale milczy, albo zapora odrzuca pakiety.</summary>
        OpenOrFiltered
    }

    internal sealed class PortDefinition
    {
        public PortDefinition(string name, int port, bool udp)
        {
            Name = name;
            Port = port;
            Udp = udp;
        }

        public string Name { get; }
        public int Port { get; }
        public bool Udp { get; }

        public string Label => $"{Name} {Port}/{(Udp ? "udp" : "tcp")}";
    }

    /// <summary>
    /// Sprawdzanie ważnych portów: SSH, RDP (TCP) oraz SNMP i SNMP Trap (UDP).
    /// </summary>
    internal static class PortChecker
    {
        public static readonly PortDefinition[] ImportantPorts =
        {
            new PortDefinition("SSH", 22, udp: false),
            new PortDefinition("RDP", 3389, udp: false),
            new PortDefinition("SNMP", 161, udp: true),
            new PortDefinition("SNMP Trap", 162, udp: true)
        };

        /// <summary>Opis stanu portu do raportów i eksportu.</summary>
        public static string Describe(PortState state)
        {
            switch (state)
            {
                case PortState.Open: return "otwarty";
                case PortState.Closed: return "zamknięty";
                case PortState.NoResponse: return "brak odpowiedzi (filtrowany)";
                case PortState.OpenOrFiltered: return "otwarty lub filtrowany";
                default: return string.Empty;
            }
        }

        /// <summary>
        /// Sprawdza wybrane porty równolegle. Zwraca tablicę stanów w kolejności <see cref="ImportantPorts"/>;
        /// porty pominięte (np. UDP przy <paramref name="udp"/> = false) mają stan NotChecked.
        /// </summary>
        public static async Task<PortState[]> CheckAsync(IPAddress address, int timeoutMs, bool tcp = true, bool udp = true,
            PortState[] previous = null)
        {
            PortState[] states = previous != null
                ? (PortState[])previous.Clone()
                : new PortState[ImportantPorts.Length];

            var checks = new List<Task>();
            for (int i = 0; i < ImportantPorts.Length; i++)
            {
                PortDefinition port = ImportantPorts[i];
                if (port.Udp ? !udp : !tcp)
                    continue;

                int index = i;
                Task<PortState> check = port.Udp
                    ? CheckUdpAsync(address, port.Port, timeoutMs)
                    : CheckTcpAsync(address, port.Port, timeoutMs);
                checks.Add(check.ContinueWith(t => states[index] = t.Status == TaskStatus.RanToCompletion
                    ? t.Result
                    : PortState.NoResponse, TaskScheduler.Default));
            }

            await Task.WhenAll(checks);
            return states;
        }

        /// <summary>Czy wynik TCP dowodzi, że pod adresem jest działający host (połączenie lub odmowa).</summary>
        public static bool HostAnswered(PortState[] states)
        {
            if (states == null)
                return false;
            for (int i = 0; i < states.Length; i++)
            {
                if (!ImportantPorts[i].Udp && (states[i] == PortState.Open || states[i] == PortState.Closed))
                    return true;
            }
            return false;
        }

        /// <summary>Krótki zapis do tabeli: otwarte porty, a UDP bez odpowiedzi ze znakiem zapytania – np. „SSH, RDP, SNMP?”.</summary>
        public static string Summary(PortState[] states)
        {
            if (states == null)
                return "—";

            var parts = new List<string>();
            for (int i = 0; i < states.Length; i++)
            {
                if (states[i] == PortState.Open)
                    parts.Add(ImportantPorts[i].Name);
                else if (states[i] == PortState.OpenOrFiltered)
                    parts.Add(ImportantPorts[i].Name + "?");
            }
            return parts.Count > 0 ? string.Join(", ", parts) : "brak";
        }

        /// <summary>Pełny opis wszystkich sprawdzonych portów, po jednym w linii.</summary>
        public static string Details(PortState[] states)
        {
            if (states == null)
                return string.Empty;

            return string.Join(Environment.NewLine, ImportantPorts
                .Select((p, i) => new { Port = p, State = states[i] })
                .Where(x => x.State != PortState.NotChecked)
                .Select(x => $"{x.Port.Label}: {Describe(x.State)}"));
        }

        private static async Task<PortState> CheckTcpAsync(IPAddress address, int port, int timeoutMs)
        {
            var client = new TcpClient(address.AddressFamily);
            try
            {
                Task connect = client.ConnectAsync(address, port);
                if (await Task.WhenAny(connect, Task.Delay(timeoutMs)) != connect)
                {
                    _ = connect.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    return PortState.NoResponse;
                }

                await connect;
                return PortState.Open;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
            {
                return PortState.Closed;
            }
            catch (Exception ex) when (ex is SocketException || ex is ObjectDisposedException)
            {
                return PortState.NoResponse;
            }
            finally
            {
                client.Close();
            }
        }

        /// <summary>
        /// UDP nie ma połączenia, więc wysyłamy pusty datagram i patrzymy, co wróci:
        /// odpowiedź – port otwarty; ICMP „port nieosiągalny” (w Windows SocketException ConnectionReset)
        /// – zamknięty; cisza – otwarty lub filtrowany. Nie wysyłamy zapytań SNMP z nazwą społeczności,
        /// żeby nie zgadywać haseł do urządzeń.
        /// </summary>
        private static async Task<PortState> CheckUdpAsync(IPAddress address, int port, int timeoutMs)
        {
            using (var udp = new UdpClient(address.AddressFamily))
            {
                try
                {
                    udp.Connect(address, port);
                    await udp.SendAsync(new byte[0], 0);

                    Task<UdpReceiveResult> receive = udp.ReceiveAsync();
                    if (await Task.WhenAny(receive, Task.Delay(timeoutMs)) != receive)
                    {
                        _ = receive.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                        return PortState.OpenOrFiltered;
                    }

                    await receive;
                    return PortState.Open;
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset
                                                 || ex.SocketErrorCode == SocketError.ConnectionRefused)
                {
                    return PortState.Closed;
                }
                catch (Exception ex) when (ex is SocketException || ex is ObjectDisposedException)
                {
                    return PortState.OpenOrFiltered;
                }
            }
        }
    }
}
