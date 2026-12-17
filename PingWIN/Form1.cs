using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PingWIN
{
    public partial class Form1 : Form
    {
        private const int SlowThresholdMs = 150;
        private const int DnsTimeoutMs = 3000;
        private static readonly TimeSpan DnsCacheTime = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan ReverseDnsRefresh = TimeSpan.FromMinutes(10);
        private const int EM_SETCUEBANNER = 0x1501;
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

        private static readonly Color StartColor = Color.FromArgb(46, 160, 98);
        private static readonly Color StopColor = Color.FromArgb(214, 69, 85);

        private readonly List<HostEntry> hosts = new List<HostEntry>();
        private readonly Dictionary<HostEntry, DataGridViewRow> rowsByHost = new Dictionary<HostEntry, DataGridViewRow>();
        private const string PortableHostsFileName = "PingWIN.hosts.txt";
        private const string SettingsFileName = "PingWIN.settings.ini";

        // Dawna lokalizacja listy – używana, gdy folderu programu nie da się zapisać.
        private static readonly string LegacyHostsFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PingWIN", "hosts.txt");

        private readonly string hostsFile = ResolveHostsFile();
        private readonly AppSettings settings;

        private bool running;

        private DataGridViewTextBoxColumn colMac;
        private ToolStripMenuItem menuCopyMac;
        private List<LocalSubnet> localSubnets = new List<LocalSubnet>();
        private DateTime localSubnetsAtUtc = DateTime.MinValue;
        private static readonly TimeSpan MacRefreshTime = TimeSpan.FromMinutes(10);

        private ScanView scanView;
        private FlowLayoutPanel tabBar;
        private Button tabMonitor;
        private Button tabScan;
        private bool scanTabActive;

        private DataGridViewTextBoxColumn colDns;
        private ToolStripMenuItem menuNameFromDns;
        private ToolStripMenuItem menuCheckPorts;

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        public Form1()
        {
            InitializeComponent();

            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            gridMenu.Renderer = new ToolStripProfessionalRenderer(new DarkColorTable());
            EnableDoubleBuffering(grid);

            settings = AppSettings.Load(Path.Combine(Path.GetDirectoryName(hostsFile), SettingsFileName));
            ApplySettings();
            CreateTabs();

            CreateMacColumn();
            CreateDnsColumn();
            CreateExtraMenuItems();

            LoadHosts();
            _ = LoadMacVendorsAsync();
            UpdateButtons();

            // Nazwy z DNS dla całej listy – w tle, nie blokuje otwierania okna.
            foreach (HostEntry entry in hosts.ToList())
                _ = RefreshDnsNameAsync(entry, force: false);
        }

        #region Cykl życia formularza

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);

            // Ciemny pasek tytułu w Windows 10 (20H1+) i Windows 11.
            int useDark = 1;
            try { DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDark, sizeof(int)); }
            catch (DllNotFoundException) { }
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            SendMessage(txtAddress.Handle, EM_SETCUEBANNER, (IntPtr)1, "Adres IP lub nazwa hosta");
            SendMessage(txtName.Handle, EM_SETCUEBANNER, (IntPtr)1, "Nazwa (opcjonalnie)");
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);

            // Skalowanie DPI zmienia szerokości kolumn, a tym samym ich wagi – przywracamy proporcje.
            colStatus.FillWeight = 15;
            colName.FillWeight = 12;
            colAddress.FillWeight = 12;
            colDns.FillWeight = 14;
            colMac.FillWeight = 12;
            colRtt.FillWeight = 8;
            colAvg.FillWeight = 8;
            colMinMax.FillWeight = 10;
            colLoss.FillWeight = 7;
            colSentReceived.FillWeight = 9;
            colHistory.FillWeight = 19;

            grid.ClearSelection();
            txtAddress.Focus();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            pingTimer.Stop();
            scanView.Shutdown();
            SaveHosts();
            StoreSettings();
            settings.Save();
            base.OnFormClosing(e);
        }

        #endregion

        #region Ustawienia

        /// <summary>Przywraca interwał, timeout oraz położenie i rozmiar okna z poprzedniego uruchomienia.</summary>
        private void ApplySettings()
        {
            numInterval.Value = Clamp(numInterval, settings.GetInt("Interval", (int)numInterval.Value));
            numTimeout.Value = Clamp(numTimeout, settings.GetInt("Timeout", (int)numTimeout.Value));

            Rectangle? bounds = settings.GetRectangle("Window");
            if (bounds.HasValue && bounds.Value.Width >= MinimumSize.Width && bounds.Value.Height >= MinimumSize.Height
                && Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(bounds.Value)))
            {
                StartPosition = FormStartPosition.Manual;
                Bounds = bounds.Value;
            }

            if (settings.GetBool("WindowMaximized", false))
                WindowState = FormWindowState.Maximized;
        }

        private void StoreSettings()
        {
            settings.Set("Interval", (int)numInterval.Value);
            settings.Set("Timeout", (int)numTimeout.Value);
            settings.Set("Window", WindowState == FormWindowState.Normal ? Bounds : RestoreBounds);
            settings.Set("WindowMaximized", WindowState == FormWindowState.Maximized);
        }

        private static decimal Clamp(NumericUpDown control, int value)
        {
            return Math.Max(control.Minimum, Math.Min(control.Maximum, value));
        }

        #endregion

        #region Zakładki

        /// <summary>
        /// Pasek zakładek pod nagłówkiem: „Monitor hostów” i „Skanowanie sieci”.
        /// Monitorowanie działa dalej w tle, gdy otwarta jest zakładka skanera.
        /// </summary>
        private void CreateTabs()
        {
            SuspendLayout();

            scanView = new ScanView(settings, AddHostFromScan)
            {
                Dock = DockStyle.Fill,
                Visible = false
            };
            scanView.StatusChanged += (s, e) => UpdateTabCaptions();
            Controls.Add(scanView);
            scanView.BringToFront(); // Wypełnia miejsce pozostałe po panelach zadokowanych u góry i u dołu.

            tabMonitor = CreateTabButton("Monitor hostów");
            tabMonitor.Click += (s, e) => SelectTab(scan: false);
            tabScan = CreateTabButton("Skanowanie sieci");
            tabScan.Click += (s, e) => SelectTab(scan: true);

            tabBar = new FlowLayoutPanel
            {
                BackColor = panelHeader.BackColor,
                Dock = DockStyle.Top,
                Height = Scale(42),
                Margin = Padding.Empty,
                Padding = new Padding(Scale(16), 0, Scale(16), 0),
                WrapContents = false
            };
            tabBar.Paint += (s, e) =>
            {
                using (var pen = new Pen(Theme.Border))
                    e.Graphics.DrawLine(pen, 0, tabBar.Height - 1, tabBar.Width, tabBar.Height - 1);
            };
            tabBar.Controls.Add(tabMonitor);
            tabBar.Controls.Add(tabScan);

            // Kolejność dokowania: nagłówek, pod nim zakładki, dalej reszta.
            Controls.Add(tabBar);
            Controls.SetChildIndex(tabBar, Controls.GetChildIndex(panelHeader));

            ResumeLayout(true);
            SelectTab(scan: false);
        }

        private Button CreateTabButton(string text)
        {
            var button = new Button
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = panelHeader.BackColor,
                Cursor = Cursors.Hand,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI Semibold", 10F, FontStyle.Bold),
                Margin = new Padding(0, 0, Scale(4), 0),
                MinimumSize = new Size(0, Scale(42)),
                Padding = new Padding(Scale(12), 0, Scale(12), 0),
                TabStop = false,
                Text = text,
                UseVisualStyleBackColor = false
            };
            button.FlatAppearance.BorderSize = 0;
            button.FlatAppearance.MouseOverBackColor = Theme.Surface;
            button.FlatAppearance.MouseDownBackColor = Theme.Surface;
            button.Paint += (s, e) =>
            {
                // Aktywna zakładka ma pasek w kolorze akcentu przy dolnej krawędzi.
                if (button == (scanTabActive ? tabScan : tabMonitor))
                {
                    int h = Scale(3);
                    using (var brush = new SolidBrush(Theme.Accent))
                        e.Graphics.FillRectangle(brush, 0, button.Height - h, button.Width, h);
                }
            };
            return button;
        }

        private void SelectTab(bool scan)
        {
            scanTabActive = scan;

            SuspendLayout();
            panelInput.Visible = !scan;
            panelGrid.Visible = !scan;
            panelBottom.Visible = !scan;
            scanView.Visible = scan;
            ResumeLayout(true);

            UpdateTabCaptions();

            if (scan)
                scanView.FocusRange();
            else
                txtAddress.Focus();
        }

        private void UpdateTabCaptions()
        {
            tabMonitor.ForeColor = scanTabActive ? Theme.MutedText : Theme.Text;
            tabScan.ForeColor = scanTabActive ? Theme.Text : Theme.MutedText;

            // Postęp skanowania widoczny także z zakładki monitora.
            string scanText = "Skanowanie sieci";
            if (scanView.IsScanning)
            {
                scanText += $"  ·  {scanView.Progress:0%}";
                if (scanView.Remaining.HasValue)
                    scanText += "  ·  jeszcze " + FormatShort(scanView.Remaining.Value);
            }
            if (tabScan.Text != scanText)
                tabScan.Text = scanText;

            tabMonitor.Invalidate();
            tabScan.Invalidate();
        }

        /// <summary>Krótki zapis czasu na zakładkę: „45 s”, „12 min”, „1 h 05 min”.</summary>
        private static string FormatShort(TimeSpan time)
        {
            if (time.TotalSeconds < 60)
                return Math.Max(1, (int)Math.Ceiling(time.TotalSeconds)) + " s";
            if (time.TotalHours < 1)
                return (int)Math.Ceiling(time.TotalMinutes) + " min";
            return (int)time.TotalHours + " h " + time.Minutes.ToString("00") + " min";
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            // Ctrl+1 / Ctrl+2 / Ctrl+Tab – przełączanie zakładek.
            switch (keyData)
            {
                case Keys.Control | Keys.D1:
                    SelectTab(scan: false);
                    return true;
                case Keys.Control | Keys.D2:
                    SelectTab(scan: true);
                    return true;
                case Keys.Control | Keys.Tab:
                case Keys.Control | Keys.Shift | Keys.Tab:
                    SelectTab(!scanTabActive);
                    return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        /// <summary>Przelicza wymiar podany dla 100% skalowania ekranu na bieżące DPI.</summary>
        private int Scale(int value)
        {
            // Formularz skaluje się w trybie DPI, więc bieżące wymiary skalowania to DPI ekranu.
            return (int)Math.Round(value * CurrentAutoScaleDimensions.Width / 96.0);
        }

        /// <summary>Dodaje host znaleziony przez skaner. Zwraca false, gdy adres już jest na liście.</summary>
        private bool AddHostFromScan(string address, string name)
        {
            HostEntry entry = AddHost(address, name, showErrors: false);
            if (entry == null)
                return false;

            SaveHosts();
            if (running)
                _ = PingHostAsync(entry);
            return true;
        }

        #endregion

        #region Dodawanie i usuwanie hostów

        private void btnAdd_Click(object sender, EventArgs e)
        {
            HostEntry entry = AddHost(txtAddress.Text, txtName.Text, showErrors: true);
            if (entry == null)
                return;

            txtAddress.Clear();
            txtName.Clear();
            txtAddress.Focus();
            SaveHosts();

            if (running)
                _ = PingHostAsync(entry);
        }

        private void InputBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                btnAdd.PerformClick();
            }
        }

        private HostEntry AddHost(string address, string name, bool showErrors)
        {
            address = (address ?? string.Empty).Trim();
            name = (name ?? string.Empty).Trim();

            string error = null;
            if (address.Length == 0)
                error = "Podaj adres IP lub nazwę hosta.";
            else if (Uri.CheckHostName(address) == UriHostNameType.Unknown)
                error = $"„{address}” nie jest prawidłowym adresem IP ani nazwą hosta.";
            else if (hosts.Any(h => string.Equals(h.Address, address, StringComparison.OrdinalIgnoreCase)))
                error = $"Adres „{address}” jest już na liście.";

            if (error != null)
            {
                if (showErrors)
                {
                    MessageBox.Show(this, error, "PingWIN", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    txtAddress.Focus();
                    txtAddress.SelectAll();
                }
                return null;
            }

            // Bez wpisanej nazwy program sam weźmie ją z DNS, gdy tylko ją pozna.
            var entry = new HostEntry(name.Length > 0 ? name : address, address)
            {
                AutoName = name.Length == 0 || string.Equals(name, address, StringComparison.OrdinalIgnoreCase)
            };
            hosts.Add(entry);

            int index = grid.Rows.Add();
            DataGridViewRow row = grid.Rows[index];
            row.Tag = entry;
            rowsByHost[entry] = row;
            UpdateRow(row);
            UpdateButtons();
            lblSummary.Invalidate();
            return entry;
        }

        private void btnRemove_Click(object sender, EventArgs e)
        {
            RemoveSelected();
        }

        private void grid_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Delete && !grid.IsCurrentCellInEditMode)
            {
                e.Handled = true;
                RemoveSelected();
            }
        }

        private void RemoveSelected()
        {
            List<DataGridViewRow> rows = grid.SelectedRows.Cast<DataGridViewRow>().ToList();
            if (rows.Count == 0)
                return;

            if (rows.Count > 1 &&
                MessageBox.Show(this, $"Usunąć {rows.Count} zaznaczonych hostów?", "PingWIN",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            foreach (DataGridViewRow row in rows)
            {
                var entry = (HostEntry)row.Tag;
                hosts.Remove(entry);
                rowsByHost.Remove(entry);
                grid.Rows.Remove(row);
            }

            grid.ClearSelection();
            SaveHosts();
            UpdateButtons();
            lblSummary.Invalidate();
        }

        #endregion

        #region Pingowanie

        private void btnStartStop_Click(object sender, EventArgs e)
        {
            running = !running;

            if (running)
            {
                pingTimer.Interval = (int)numInterval.Value;
                pingTimer.Start();
                PingAll(hosts);
            }
            else
            {
                pingTimer.Stop();
            }

            btnStartStop.Text = running ? "■  Stop" : "▶  Start";
            btnStartStop.BackColor = running ? StopColor : StartColor;
            lblSubtitle.Text = running
                ? "Monitorowanie aktywne…"
                : "Monitor dostępności hostów w czasie rzeczywistym";
        }

        private void numInterval_ValueChanged(object sender, EventArgs e)
        {
            pingTimer.Interval = (int)numInterval.Value;
        }

        private void pingTimer_Tick(object sender, EventArgs e)
        {
            PingAll(hosts);
        }

        private void btnPingNow_Click(object sender, EventArgs e)
        {
            PingAll(SelectedOrAllHosts());
        }

        private void btnAbout_Click(object sender, EventArgs e)
        {
            using (var about = new AboutForm())
            {
                about.ShowDialog(this);
            }
        }

        private void PingAll(IEnumerable<HostEntry> targets)
        {
            foreach (HostEntry entry in targets.ToList())
            {
                if (!entry.Busy)
                    _ = PingHostAsync(entry);
            }
        }

        private async Task PingHostAsync(HostEntry entry)
        {
            entry.Busy = true;
            try
            {
                IPAddress target = await ResolveTargetAsync(entry);
                PingReply reply = await NetworkScanner.PingAsync(target, (int)numTimeout.Value);

                // null – ping „zawisł” mimo upływu timeoutu; liczymy go jako brak odpowiedzi.
                if (reply == null)
                    entry.RecordReply(IPStatus.TimedOut, 0, SlowThresholdMs);
                else
                    entry.RecordReply(reply.Status, reply.RoundtripTime, SlowThresholdMs);

                if (reply != null && reply.Status == IPStatus.Success)
                    await UpdateMacAsync(entry, target);
            }
            catch (SocketException ex)
            {
                entry.RecordError("Nie znaleziono hosta", ex.Message);
            }
            catch (TimeoutException ex)
            {
                entry.RecordError("Brak odpowiedzi DNS", ex.Message);
            }
            catch (PingException ex) when (ex.InnerException is SocketException)
            {
                entry.RecordError("Nie znaleziono hosta", ex.InnerException.Message);
            }
            catch (Exception ex)
            {
                entry.RecordError("Błąd", (ex.InnerException ?? ex).Message);
            }
            finally
            {
                entry.Busy = false;
            }

            // Host mógł zostać usunięty w trakcie oczekiwania na odpowiedź.
            DataGridViewRow row = FindRow(entry);
            if (row != null)
            {
                UpdateRow(row);
                lblSummary.Invalidate();
                _ = RefreshDnsNameAsync(entry, force: false);
            }
        }

        /// <summary>
        /// Adres do pingowania. Nazwy hostów rozwiązujemy sami, asynchronicznie i z limitem czasu –
        /// Ping w .NET Framework robi to synchronicznie, co przy wolnym DNS potrafiło
        /// zamrozić okno na kilka sekund przy każdym cyklu.
        /// </summary>
        private static async Task<IPAddress> ResolveTargetAsync(HostEntry entry)
        {
            IPAddress address;
            if (IPAddress.TryParse(entry.Address, out address))
                return address;

            bool cacheValid = entry.ResolvedAddress != null && DateTime.UtcNow - entry.ResolvedAtUtc < DnsCacheTime;
            if (cacheValid)
                return entry.ResolvedAddress;

            try
            {
                entry.ResolvedAddress = await NetworkScanner.ResolveHostAsync(entry.Address, DnsTimeoutMs);
                entry.ResolvedAtUtc = DateTime.UtcNow;
            }
            catch (Exception ex) when (ex is TimeoutException && entry.ResolvedAddress != null)
            {
                // DNS chwilowo nie odpowiada – używamy ostatnio znanego adresu.
            }
            catch (SocketException)
            {
                entry.ResolvedAddress = null;
                throw;
            }
            return entry.ResolvedAddress;
        }

        #endregion

        #region Adresy MAC

        /// <summary>Kolumna „MAC” za kolumną adresu i pozycja „Kopiuj adres MAC” w menu kontekstowym.</summary>
        private void CreateMacColumn()
        {
            colMac = new DataGridViewTextBoxColumn
            {
                HeaderText = "MAC",
                MinimumWidth = 110,
                Name = "colMac",
                ReadOnly = true,
                SortMode = DataGridViewColumnSortMode.NotSortable,
                FillWeight = 14
            };
            colMac.DefaultCellStyle.Font = new Font("Consolas", 9.75F);
            grid.Columns.Insert(colAddress.Index + 1, colMac);

            menuCopyMac = new ToolStripMenuItem("Kopiuj adres MAC")
            {
                ForeColor = menuCopy.ForeColor
            };
            menuCopyMac.Click += (s, e) =>
            {
                List<string> macs = SelectedHosts().Where(h => h.Mac != null)
                    .Select(h => h.Mac + "\t" + (MacVendors.Lookup(h.Mac) ?? string.Empty)).ToList();
                if (macs.Count > 0)
                    Clipboard.SetText(string.Join(Environment.NewLine, macs));
            };
            gridMenu.Items.Insert(gridMenu.Items.IndexOf(menuCopy) + 1, menuCopyMac);
        }

        /// <summary>Baza producentów kart sieciowych – wczytywana / pobierana w tle przy starcie.</summary>
        private async Task LoadMacVendorsAsync()
        {
            if (await MacVendors.PrepareAsync(Path.GetDirectoryName(settings.FilePath)))
            {
                foreach (DataGridViewRow row in grid.Rows)
                    UpdateRow(row);
                scanView.RefreshVendors();
            }
        }

        /// <summary>
        /// Odczyt adresu MAC przez ARP po udanym pingu – tylko w sieci lokalnej
        /// i najwyżej raz na 10 minut na host (adres MAC zmienia się rzadko).
        /// </summary>
        private async Task UpdateMacAsync(HostEntry entry, IPAddress target)
        {
            if (target == null || target.AddressFamily != AddressFamily.InterNetwork)
                return;
            if (entry.Mac != null && DateTime.UtcNow - entry.MacCheckedUtc < MacRefreshTime)
                return;

            if (DateTime.UtcNow - localSubnetsAtUtc > TimeSpan.FromMinutes(1))
            {
                localSubnets = NetworkScanner.GetLocalSubnets();
                localSubnetsAtUtc = DateTime.UtcNow;
            }

            uint key = IpRange.ToUInt(target);
            if (!localSubnets.Any(s => s.Contains(key)))
                return;

            entry.MacCheckedUtc = DateTime.UtcNow;
            string mac = await NetworkScanner.ResolveMacAsync(target);
            if (mac != null)
                entry.Mac = mac;
        }

        #endregion

        #region Nazwy z DNS i porty

        private void CreateDnsColumn()
        {
            colDns = new DataGridViewTextBoxColumn
            {
                HeaderText = "NAZWA W DNS",
                MinimumWidth = Scale(70),
                ReadOnly = true,
                SortMode = DataGridViewColumnSortMode.NotSortable
            };
            grid.Columns.Insert(colAddress.Index + 1, colDns);
        }

        private void CreateExtraMenuItems()
        {
            menuNameFromDns = new ToolStripMenuItem("Ustaw nazwę z DNS");
            menuNameFromDns.Click += async (s, e) => await SetNamesFromDnsAsync();
            menuCheckPorts = new ToolStripMenuItem("Sprawdź porty (SSH, RDP, SNMP)");
            menuCheckPorts.Click += async (s, e) => await CheckPortsOfSelectedAsync();

            int index = gridMenu.Items.IndexOf(menuSeparator);
            gridMenu.Items.Insert(index, menuCheckPorts);
            gridMenu.Items.Insert(index, menuNameFromDns);
        }

        /// <summary>Adres IP hosta: wpisany wprost albo ustalony z nazwy.</summary>
        private static IPAddress KnownAddress(HostEntry entry)
        {
            IPAddress address;
            return IPAddress.TryParse(entry.Address, out address) ? address : entry.ResolvedAddress;
        }

        /// <summary>
        /// Odczyt rekordu PTR (co 10 minut). Dla hostów bez ręcznie wpisanej nazwy ustawia też nazwę;
        /// przy ręcznej nazwie innej niż w DNS kolumna „NAZWA W DNS” zmienia kolor.
        /// </summary>
        private async Task RefreshDnsNameAsync(HostEntry entry, bool force)
        {
            if (entry.DnsBusy || (!force && DateTime.UtcNow - entry.DnsCheckedUtc < ReverseDnsRefresh))
                return;

            IPAddress address = KnownAddress(entry);
            if (address == null)
            {
                try
                {
                    address = await ResolveTargetAsync(entry);
                }
                catch (Exception ex) when (ex is SocketException || ex is TimeoutException)
                {
                    return;
                }
            }

            entry.DnsBusy = true;
            try
            {
                entry.DnsName = await NetworkScanner.ReverseLookupAsync(address);
                entry.DnsCheckedUtc = DateTime.UtcNow;
            }
            finally
            {
                entry.DnsBusy = false;
            }

            if (entry.AutoName && entry.DnsName != null)
            {
                string shortName = HostEntry.ShortName(entry.DnsName);
                if (entry.Name != shortName)
                {
                    entry.Name = shortName;
                    SaveHosts();
                }
            }

            DataGridViewRow row = FindRow(entry);
            if (row != null)
                UpdateRow(row);
        }

        private async Task SetNamesFromDnsAsync()
        {
            List<HostEntry> selected = SelectedHosts().ToList();
            await Task.WhenAll(selected.Select(h => RefreshDnsNameAsync(h, force: true)));

            List<HostEntry> withoutPtr = selected.Where(h => h.DnsName == null).ToList();
            foreach (HostEntry entry in selected.Where(h => h.DnsName != null))
            {
                entry.Name = HostEntry.ShortName(entry.DnsName);
                entry.AutoName = true;
                DataGridViewRow row = FindRow(entry);
                if (row != null)
                    UpdateRow(row);
            }
            SaveHosts();

            if (withoutPtr.Count > 0)
            {
                MessageBox.Show(this,
                    "Brak rekordu PTR w DNS dla:\n\n" + string.Join("\n", withoutPtr.Select(h => $"{h.Name} ({h.Address})")),
                    "PingWIN", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private async Task CheckPortsOfSelectedAsync()
        {
            List<HostEntry> selected = SelectedHosts().Take(20).ToList();
            if (selected.Count == 0)
                return;

            string subtitle = lblSubtitle.Text;
            lblSubtitle.Text = "Sprawdzanie portów…";
            menuCheckPorts.Enabled = false;
            int timeout = Math.Max(1000, (int)numTimeout.Value);

            try
            {
                string[] reports = await Task.WhenAll(selected.Select(async h =>
                {
                    string header = h.Name == h.Address ? h.Address : $"{h.Name} ({h.Address})";
                    try
                    {
                        IPAddress address = await ResolveTargetAsync(h);
                        PortState[] states = await PortChecker.CheckAsync(address, timeout);
                        string ip = h.Address == address.ToString() ? string.Empty : $" → {address}";
                        return header + ip + Environment.NewLine + Indent(PortChecker.Details(states));
                    }
                    catch (Exception ex) when (ex is SocketException || ex is TimeoutException)
                    {
                        return header + Environment.NewLine + "    nie udało się ustalić adresu: " + ex.Message;
                    }
                }));

                MessageBox.Show(this,
                    string.Join(Environment.NewLine + Environment.NewLine, reports) + Environment.NewLine + Environment.NewLine +
                    "„otwarty lub filtrowany” (UDP) – brak odpowiedzi na pusty pakiet: usługa może działać albo zapora go odrzuca.",
                    "PingWIN – porty", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            finally
            {
                lblSubtitle.Text = subtitle;
                menuCheckPorts.Enabled = true;
            }
        }

        private static string Indent(string text)
        {
            return "    " + text.Replace(Environment.NewLine, Environment.NewLine + "    ");
        }

        #endregion

        #region Pozostałe akcje

        private void btnReset_Click(object sender, EventArgs e)
        {
            foreach (HostEntry entry in SelectedOrAllHosts())
            {
                entry.ResetStatistics();
                DataGridViewRow row = FindRow(entry);
                if (row != null)
                    UpdateRow(row);
            }
            lblSummary.Invalidate();
        }

        private void menuCopy_Click(object sender, EventArgs e)
        {
            List<HostEntry> selected = SelectedHosts().ToList();
            if (selected.Count > 0)
                Clipboard.SetText(string.Join(Environment.NewLine, selected.Select(h => h.Address)));
        }

        private void gridMenu_Opening(object sender, System.ComponentModel.CancelEventArgs e)
        {
            e.Cancel = grid.SelectedRows.Count == 0;
        }

        private void grid_CellMouseDown(object sender, DataGridViewCellMouseEventArgs e)
        {
            // Prawy przycisk zaznacza wiersz pod kursorem, by menu dotyczyło właściwego hosta.
            if (e.Button == MouseButtons.Right && e.RowIndex >= 0 && !grid.Rows[e.RowIndex].Selected)
            {
                grid.ClearSelection();
                grid.Rows[e.RowIndex].Selected = true;
            }
        }

        private void grid_SelectionChanged(object sender, EventArgs e)
        {
            UpdateButtons();
        }

        private void grid_EditingControlShowing(object sender, DataGridViewEditingControlShowingEventArgs e)
        {
            e.Control.BackColor = Theme.Surface;
            e.Control.ForeColor = Theme.Text;
        }

        private void grid_CellEndEdit(object sender, DataGridViewCellEventArgs e)
        {
            if (e.ColumnIndex != colName.Index)
                return;

            DataGridViewRow row = grid.Rows[e.RowIndex];
            var entry = (HostEntry)row.Tag;
            string newName = Convert.ToString(row.Cells[colName.Index].Value)?.Trim();

            entry.Name = string.IsNullOrEmpty(newName) ? entry.Address : newName;
            entry.AutoName = string.IsNullOrEmpty(newName);
            if (entry.AutoName && entry.DnsName != null)
                entry.Name = HostEntry.ShortName(entry.DnsName);
            UpdateRow(row);
            row.Cells[colName.Index].Value = entry.Name;
            SaveHosts();
        }

        private void UpdateButtons()
        {
            bool hasSelection = grid.SelectedRows.Count > 0;
            btnRemove.Enabled = hasSelection;
            btnReset.Text = hasSelection ? "↺  Resetuj zaznaczone" : "↺  Resetuj statystyki";
            btnPingNow.Text = hasSelection ? "⚡  Pinguj zaznaczone" : "⚡  Pinguj teraz";
        }

        private IEnumerable<HostEntry> SelectedHosts()
        {
            return grid.SelectedRows.Cast<DataGridViewRow>().Select(r => (HostEntry)r.Tag);
        }

        private IEnumerable<HostEntry> SelectedOrAllHosts()
        {
            return grid.SelectedRows.Count > 0 ? SelectedHosts().ToList() : hosts.ToList();
        }

        private DataGridViewRow FindRow(HostEntry entry)
        {
            DataGridViewRow row;
            return rowsByHost.TryGetValue(entry, out row) ? row : null;
        }

        #endregion

        #region Prezentacja

        private void UpdateRow(DataGridViewRow row)
        {
            var h = (HostEntry)row.Tag;
            bool hasData = h.Received > 0;

            row.Cells[colStatus.Index].Value = h.StatusText;
            row.Cells[colStatus.Index].ToolTipText = h.ErrorMessage ?? string.Empty;
            if (!row.Cells[colName.Index].IsInEditMode)
                row.Cells[colName.Index].Value = h.Name;
            row.Cells[colAddress.Index].Value = h.Address;
            row.Cells[colAddress.Index].ToolTipText = h.ResolvedAddress != null ? h.ResolvedAddress.ToString() : string.Empty;
            string vendor = MacVendors.Lookup(h.Mac);
            row.Cells[colMac.Index].Value = h.Mac ?? "—";
            row.Cells[colMac.Index].ToolTipText = h.Mac == null
                ? "Adres MAC jest znany tylko dla hostów IPv4 z sieci lokalnej"
                : vendor ?? "Producent nieznany";
            Color macColor = h.Mac == null ? Theme.MutedText : vendor == MacVendors.RandomMacLabel ? Theme.Slow : Theme.Text;
            row.Cells[colMac.Index].Style.ForeColor = macColor;
            row.Cells[colMac.Index].Style.SelectionForeColor = macColor;

            DataGridViewCell dnsCell = row.Cells[colDns.Index];
            dnsCell.Value = h.DnsName ?? (h.DnsCheckedUtc == default(DateTime) ? "…" : "—");
            Color dnsColor = h.NameDiffersFromDns ? Theme.Slow : h.DnsName != null ? Theme.Text : Theme.MutedText;
            dnsCell.Style.ForeColor = dnsColor;
            dnsCell.Style.SelectionForeColor = dnsColor;
            dnsCell.ToolTipText = h.NameDiffersFromDns
                ? $"Nazwa „{h.Name}” różni się od nazwy w DNS: {h.DnsName}.\nPrawy przycisk → „Ustaw nazwę z DNS”."
                : h.DnsName != null ? "Rekord PTR w DNS" : "Brak rekordu PTR w DNS";
            row.Cells[colRtt.Index].Value = h.LastRtt.HasValue ? h.LastRtt + " ms" : "—";
            row.Cells[colAvg.Index].Value = hasData ? $"{h.AverageRtt:0} ms" : "—";
            row.Cells[colMinMax.Index].Value = hasData ? $"{h.MinRtt} / {h.MaxRtt} ms" : "—";
            row.Cells[colLoss.Index].Value = h.Sent > 0 ? $"{h.LossPercent:0.#}%" : "—";
            row.Cells[colSentReceived.Index].Value = $"{h.Sent} / {h.Received}";

            Color lossColor = h.Sent == 0 || h.LossPercent == 0 ? Theme.Text
                : h.LossPercent < 50 ? Theme.Slow : Theme.Offline;
            row.Cells[colLoss.Index].Style.ForeColor = lossColor;
            row.Cells[colLoss.Index].Style.SelectionForeColor = lossColor;

            Color rttColor = !h.LastRtt.HasValue ? Theme.MutedText
                : h.LastRtt > SlowThresholdMs ? Theme.Slow : Theme.Online;
            row.Cells[colRtt.Index].Style.ForeColor = rttColor;
            row.Cells[colRtt.Index].Style.SelectionForeColor = rttColor;

            grid.InvalidateCell(colHistory.Index, row.Index);
        }

        private void grid_CellPainting(object sender, DataGridViewCellPaintingEventArgs e)
        {
            if (e.RowIndex < 0)
                return;

            var entry = grid.Rows[e.RowIndex].Tag as HostEntry;
            if (entry == null)
                return;

            if (e.ColumnIndex == colStatus.Index)
                PaintStatusCell(e, entry);
            else if (e.ColumnIndex == colHistory.Index)
                PaintHistoryCell(e, entry);
        }

        private static void PaintStatusCell(DataGridViewCellPaintingEventArgs e, HostEntry entry)
        {
            e.Paint(e.ClipBounds, DataGridViewPaintParts.All & ~DataGridViewPaintParts.ContentForeground);

            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            Color color = Theme.ForState(entry.State);
            const int size = 10;
            var dot = new Rectangle(e.CellBounds.X + 14, e.CellBounds.Y + (e.CellBounds.Height - size) / 2, size, size);

            using (var glow = new SolidBrush(Color.FromArgb(55, color)))
                g.FillEllipse(glow, Rectangle.Inflate(dot, 4, 4));
            using (var brush = new SolidBrush(color))
                g.FillEllipse(brush, dot);

            var textBounds = new Rectangle(dot.Right + 12, e.CellBounds.Y,
                e.CellBounds.Right - dot.Right - 14, e.CellBounds.Height);
            bool selected = (e.State & DataGridViewElementStates.Selected) != 0;
            TextRenderer.DrawText(g, entry.StatusText, e.CellStyle.Font, textBounds,
                selected ? e.CellStyle.SelectionForeColor : e.CellStyle.ForeColor,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);

            e.Handled = true;
        }

        private static void PaintHistoryCell(DataGridViewCellPaintingEventArgs e, HostEntry entry)
        {
            e.Paint(e.ClipBounds, DataGridViewPaintParts.All & ~DataGridViewPaintParts.ContentForeground);

            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            Rectangle area = Rectangle.Inflate(e.CellBounds, -10, -8);
            if (area.Width <= 0 || area.Height <= 0)
            {
                e.Handled = true;
                return;
            }

            using (var basePen = new Pen(Theme.Border))
                g.DrawLine(basePen, area.Left, area.Bottom, area.Right, area.Bottom);

            long?[] history = entry.History.ToArray();
            if (history.Length > 0)
            {
                long peak = history.Where(v => v.HasValue).Select(v => v.Value).DefaultIfEmpty(0).Max();
                double scale = Math.Max(100, peak);
                float slot = area.Width / (float)HostEntry.HistorySize;
                float barWidth = Math.Max(1f, slot - 2f);

                for (int i = 0; i < history.Length; i++)
                {
                    float x = area.Right - (history.Length - i) * slot + (slot - barWidth) / 2f;
                    long? value = history[i];

                    float height;
                    Color color;
                    if (value.HasValue)
                    {
                        // Skala pierwiastkowa – niskie czasy (kilka ms) nadal są dobrze widoczne.
                        height = Math.Max(3f, (float)(area.Height * Math.Sqrt(value.Value / scale)));
                        color = value.Value > SlowThresholdMs ? Theme.Slow : Theme.Online;
                    }
                    else
                    {
                        height = area.Height;
                        color = Color.FromArgb(170, Theme.Offline);
                    }

                    using (var brush = new SolidBrush(color))
                        g.FillRectangle(brush, x, area.Bottom - height, barWidth, height);
                }
            }

            e.Handled = true;
        }

        private void lblSummary_Paint(object sender, PaintEventArgs e)
        {
            var parts = new List<Tuple<string, Color?>>
            {
                Tuple.Create($"Hostów: {hosts.Count}", (Color?)null),
                Tuple.Create($"Online: {hosts.Count(h => h.State == HostState.Online)}", (Color?)Theme.Online),
                Tuple.Create($"Wolne: {hosts.Count(h => h.State == HostState.Slow)}", (Color?)Theme.Slow),
                Tuple.Create($"Offline: {hosts.Count(h => h.State == HostState.Offline)}", (Color?)Theme.Offline),
            };

            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Font font = lblSummary.Font;
            const int dotSize = 8, dotGap = 6, partGap = 22;
            int x = lblSummary.ClientSize.Width;
            int midY = lblSummary.ClientSize.Height / 2;

            for (int i = parts.Count - 1; i >= 0; i--)
            {
                string text = parts[i].Item1;
                Color? dotColor = parts[i].Item2;
                Size textSize = TextRenderer.MeasureText(g, text, font, Size.Empty, TextFormatFlags.NoPadding);

                x -= textSize.Width;
                TextRenderer.DrawText(g, text, font, new Point(x, midY - textSize.Height / 2),
                    dotColor.HasValue ? Theme.Text : Theme.MutedText, TextFormatFlags.NoPadding);

                if (dotColor.HasValue)
                {
                    x -= dotGap + dotSize;
                    using (var brush = new SolidBrush(dotColor.Value))
                        g.FillEllipse(brush, x, midY - dotSize / 2, dotSize, dotSize);
                }

                x -= partGap;
            }
        }

        private static void EnableDoubleBuffering(Control control)
        {
            typeof(Control)
                .GetProperty("DoubleBuffered", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(control, true, null);
        }

        #endregion

        #region Zapis i odczyt listy

        /// <summary>
        /// Lista hostów trzymana jest obok pliku exe, dzięki czemu przenosi się razem z programem.
        /// Gdy folderu programu nie da się zapisać (np. Program Files), używany jest %APPDATA%.
        /// </summary>
        private static string ResolveHostsFile()
        {
            string folder = AppDomain.CurrentDomain.BaseDirectory;
            string portable = Path.Combine(folder, PortableHostsFileName);

            if (File.Exists(portable) || IsFolderWritable(folder))
                return portable;

            return LegacyHostsFile;
        }

        private static bool IsFolderWritable(string folder)
        {
            try
            {
                string probe = Path.Combine(folder, Path.GetRandomFileName());
                using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { }
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return false;
            }
        }

        private void LoadHosts()
        {
            string source = hostsFile;
            bool migrate = false;

            if (!File.Exists(source) && File.Exists(LegacyHostsFile))
            {
                // Przeniesienie listy zapisanej przez starsze wersje w %APPDATA%.
                source = LegacyHostsFile;
                migrate = true;
            }

            if (!File.Exists(source))
            {
                // Pierwsze uruchomienie – kilka przykładowych adresów.
                AddHost("8.8.8.8", "Google DNS", showErrors: false);
                AddHost("1.1.1.1", "Cloudflare DNS", showErrors: false);
                AddHost("127.0.0.1", "Localhost", showErrors: false);
                SaveHosts();
                return;
            }

            try
            {
                foreach (string line in File.ReadAllLines(source, Encoding.UTF8))
                {
                    string[] parts = line.Split('\t');
                    if (parts.Length == 2)
                        AddHost(parts[1], parts[0], showErrors: false);
                }
            }
            catch (IOException ex)
            {
                MessageBox.Show(this, "Nie udało się wczytać listy hostów:\n" + ex.Message, "PingWIN",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            if (migrate)
                SaveHosts();
        }

        private void SaveHosts()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(hostsFile));
                File.WriteAllLines(hostsFile,
                    hosts.Select(h => h.Name.Replace('\t', ' ') + "\t" + h.Address), Encoding.UTF8);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                MessageBox.Show(this, "Nie udało się zapisać listy hostów:\n" + ex.Message, "PingWIN",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        #endregion
    }
}
