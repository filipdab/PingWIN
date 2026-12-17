using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

namespace PingWIN
{
    /// <summary>
    /// Zakładka skanowania podsieci: sprawdza, które adresy są zajęte, a które wolne,
    /// i pozwala zapisać wyniki do plików lub dodać znalezione hosty do monitora.
    /// </summary>
    internal sealed class ScanView : UserControl
    {
        private static readonly Color StartColor = Color.FromArgb(46, 160, 98);
        private static readonly Color StopColor = Color.FromArgb(214, 69, 85);

        private readonly AppSettings settings;
        private readonly Func<string, string, bool> addToMonitor;

        private readonly TextBox txtRange;
        private readonly NumericUpDown numTimeout;
        private readonly NumericUpDown numParallel;
        private readonly NumericUpDown numRetries;
        private readonly CheckBox chkArp;
        private readonly CheckBox chkDns;
        private readonly CheckBox chkShowFree;
        private readonly CheckBox chkPorts;
        private readonly CheckBox chkSnmp;
        private readonly TextBox txtPorts;
        private readonly Button btnPresets;
        private readonly CheckBox chkPortsForAll;
        private readonly CheckBox chkOnlyOpen;
        private readonly Button btnScan;
        private readonly Button btnCsv;
        private readonly Button btnTxt;
        private readonly Button btnHtml;
        private readonly Button btnAddToMonitor;
        private readonly ProgressStrip progress;
        private readonly Label lblProgress;
        private readonly DataGridView grid;
        private readonly System.Windows.Forms.Timer refreshTimer;

        private readonly DataGridViewTextBoxColumn colIp;
        private readonly DataGridViewTextBoxColumn colStatus;
        private readonly DataGridViewTextBoxColumn colMethod;
        private readonly DataGridViewTextBoxColumn colRtt;
        private readonly DataGridViewTextBoxColumn colName;
        private readonly DataGridViewTextBoxColumn colMac;
        private readonly DataGridViewTextBoxColumn colVendor;
        private readonly DataGridViewTextBoxColumn colPorts;

        private List<ScanResult> results = new List<ScanResult>();
        private List<ScanResult> visible = new List<ScanResult>();
        private CancellationTokenSource cancellation;
        private string scannedRange;
        private DateTime scanStarted;
        private TimeSpan scanDuration;
        private ScanOptions scanOptions;
        private double? smoothedRemainingSec;
        private bool scanCancelled;
        private int doneCount, occupiedCount, freeCount, withPortsCount;

        /// <summary>Zmiana stanu skanowania – np. by pokazać postęp na zakładce.</summary>
        public event EventHandler StatusChanged;

        public bool IsScanning => cancellation != null;

        /// <summary>Postęp bieżącego skanowania w zakresie 0–1.</summary>
        public double Progress => results.Count == 0 ? 0 : (double)doneCount / results.Count;

        /// <summary>Szacowany czas do końca bieżącego skanowania (null, gdy nic nie jest skanowane).</summary>
        public TimeSpan? Remaining { get; private set; }

        public ScanView(AppSettings settings, Func<string, string, bool> addToMonitor)
        {
            this.settings = settings;
            this.addToMonitor = addToMonitor;

            SuspendLayout();

            BackColor = Theme.Background;
            ForeColor = Theme.Text;
            Font = new Font("Segoe UI", 9.75F);
            Padding = new Padding(16, 12, 16, 12);

            var toolTip = new ToolTip();

            // --- Ustawienia skanowania ---
            txtRange = new TextBox
            {
                BackColor = Theme.Surface,
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Segoe UI", 10.5F),
                ForeColor = Theme.Text,
                Margin = new Padding(0, 2, 8, 0),
                Width = 240,
                Text = settings.GetString("Scan.Range", NetworkScanner.SuggestRange())
            };
            txtRange.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter)
                {
                    e.SuppressKeyPress = true;
                    btnScan.PerformClick();
                }
            };
            toolTip.SetToolTip(txtRange, "Np. 192.168.1.0/24, 192.168.1.10-50, 10.0.0.* – kilka zakresów rozdziel przecinkiem");

            numTimeout = MakeNumber(100, 5000, 100, settings.GetInt("Scan.Timeout", 500));
            numParallel = MakeNumber(1, 256, 8, settings.GetInt("Scan.Parallel", 64));
            numRetries = MakeNumber(0, 5, 1, settings.GetInt("Scan.Retries", 1));
            toolTip.SetToolTip(numParallel, "Ile adresów sprawdzać jednocześnie");
            toolTip.SetToolTip(numRetries, "Dodatkowe próby pingu, gdy adres nie odpowiada");

            chkArp = MakeCheckBox("ARP", settings.GetBool("Scan.Arp", true));
            toolTip.SetToolTip(chkArp,
                "W sieci lokalnej wykrywa też komputery, które blokują ping (np. Windows z zaporą),\n" +
                "i odczytuje adres MAC. Nie działa dla sieci za routerem.");
            chkDns = MakeCheckBox("Nazwy DNS", settings.GetBool("Scan.Dns", true));
            toolTip.SetToolTip(chkDns, "Nazwa hosta z rekordu PTR w DNS (jak Resolve-DnsName) dla zajętych adresów");

            btnScan = MakeButton("▶  Skanuj", StartColor, Color.White, bold: true);
            btnScan.Margin = new Padding(0, 0, 24, 0);
            btnScan.MinimumSize = new Size(130, 34);
            btnScan.Click += btnScan_Click;

            var flowOptions = MakeFlow(DockStyle.Top);
            flowOptions.Controls.AddRange(new Control[]
            {
                MakeLabel("Zakres:"), txtRange, btnScan,
                MakeLabel("Timeout (ms):"), numTimeout,
                MakeLabel("Równolegle:"), numParallel,
                MakeLabel("Powtórzenia:"), numRetries,
                chkArp, chkDns
            });

            // --- Porty TCP ---
            chkPorts = MakeCheckBox("Porty TCP:", settings.GetBool("Scan.Ports", false));
            chkPorts.Margin = new Padding(0, 7, 8, 0);
            toolTip.SetToolTip(chkPorts, "Sprawdza, które porty TCP są otwarte na znalezionych hostach");
            txtPorts = new TextBox
            {
                BackColor = Theme.Surface,
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Consolas", 10F),
                ForeColor = Theme.Text,
                Margin = new Padding(0, 4, 8, 0),
                Width = 420,
                Text = settings.GetString("Scan.PortList", PortScanner.Presets[0].Ports)
            };
            toolTip.SetToolTip(txtPorts,
                $"Porty i zakresy rozdzielone przecinkami, np. 22, 80, 443, 8000-8100 (najwyżej {PortScanner.MaxPorts})");

            var presetMenu = new ContextMenuStrip
            {
                BackColor = Theme.Panel,
                ForeColor = Theme.Text,
                Font = new Font("Segoe UI", 9.75F),
                Renderer = new ToolStripProfessionalRenderer(new DarkColorTable())
            };
            foreach (PortPreset preset in PortScanner.Presets)
            {
                PortPreset chosen = preset;
                var item = new ToolStripMenuItem(chosen.Name + ":  " + chosen.Ports) { ForeColor = Theme.Text };
                item.Click += (s, e) =>
                {
                    txtPorts.Text = chosen.Ports;
                    chkPorts.Checked = true;
                };
                presetMenu.Items.Add(item);
            }
            btnPresets = MakeButton("Gotowe zestawy ▾", Theme.Surface, Theme.Text, bold: false);
            btnPresets.Margin = new Padding(0, 0, 16, 0);
            btnPresets.Click += (s, e) => presetMenu.Show(btnPresets, new Point(0, btnPresets.Height));

            chkPortsForAll = MakeCheckBox("także adresy bez odpowiedzi na ping", settings.GetBool("Scan.PortsForAll", false));
            toolTip.SetToolTip(chkPortsForAll,
                "Wolniej, ale znajduje hosty, które blokują ping, a mają otwarty port (lub odrzucają połączenie)\n" +
                "– np. w innych podsieciach, gdzie nie działa ARP.");

            chkSnmp = MakeCheckBox("SNMP (UDP 161/162)", settings.GetBool("Scan.Snmp", false));
            toolTip.SetToolTip(chkSnmp,
                "SNMP 161/udp i SNMP Trap 162/udp – dla zajętych adresów; „SNMP?” oznacza brak odpowiedzi:\n" +
                "usługa może działać (milczy na pusty pakiet) albo zapora odrzuca ruch.\n" +
                "Program nie wysyła zapytań SNMP z nazwą społeczności. Wydłuża skanowanie o jeden timeout na adres.");

            chkPorts.CheckedChanged += (s, e) => UpdatePortControls();

            var flowPorts = MakeFlow(DockStyle.Top);
            flowPorts.Padding = new Padding(0, 4, 0, 0);
            flowPorts.Controls.AddRange(new Control[] { chkPorts, txtPorts, btnPresets, chkPortsForAll, chkSnmp });

            List<LocalSubnet> subnets = NetworkScanner.GetLocalSubnets();
            var lblHint = new Label
            {
                AutoSize = true,
                Dock = DockStyle.Top,
                ForeColor = Theme.MutedText,
                Padding = new Padding(0, 6, 0, 6),
                Text = "Przykłady: 192.168.1.0/24 · 192.168.1.10-50 · 10.0.0.* · kilka zakresów po przecinku" +
                       (subnets.Count > 0
                           ? "      Twoje podsieci: " + string.Join(", ", subnets.Select(s => s.ToString()).Distinct())
                           : string.Empty)
            };

            // --- Postęp ---
            progress = new ProgressStrip { Dock = DockStyle.Top, Height = 6 };
            lblProgress = new Label
            {
                AutoSize = false,
                Dock = DockStyle.Top,
                Height = 30,
                ForeColor = Theme.MutedText,
                TextAlign = ContentAlignment.MiddleLeft,
                Text = "Podaj zakres i kliknij „Skanuj”."
            };
            var panelProgress = new Panel { Dock = DockStyle.Top, Height = 44, Padding = new Padding(0, 4, 0, 4) };
            panelProgress.Controls.Add(lblProgress);
            panelProgress.Controls.Add(progress);

            // --- Wyniki ---
            colIp = MakeColumn("ADRES IP", 16);
            colStatus = MakeColumn("STATUS", 12);
            colMethod = MakeColumn("WYKRYTO PRZEZ", 12);
            colRtt = MakeColumn("CZAS", 9);
            colName = MakeColumn("NAZWA DNS", 30);
            colMac = MakeColumn("MAC", 16);
            colVendor = MakeColumn("PRODUCENT", 18);
            colPorts = MakeColumn("OTWARTE PORTY", 24);

            grid = new DataGridView
            {
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                BackgroundColor = Theme.Panel,
                BorderStyle = BorderStyle.None,
                CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
                ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None,
                ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
                ColumnHeadersHeight = 36,
                Dock = DockStyle.Fill,
                EnableHeadersVisualStyles = false,
                GridColor = Theme.Border,
                ReadOnly = true,
                RowHeadersVisible = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                VirtualMode = true
            };
            grid.RowTemplate.Height = 30;
            grid.ColumnHeadersDefaultCellStyle.BackColor = Theme.Surface;
            grid.ColumnHeadersDefaultCellStyle.ForeColor = Theme.MutedText;
            grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = Theme.Surface;
            grid.ColumnHeadersDefaultCellStyle.SelectionForeColor = Theme.MutedText;
            grid.ColumnHeadersDefaultCellStyle.Font = new Font("Segoe UI Semibold", 9F, FontStyle.Bold);
            grid.ColumnHeadersDefaultCellStyle.Padding = new Padding(8, 0, 0, 0);
            grid.DefaultCellStyle.BackColor = Theme.Panel;
            grid.DefaultCellStyle.ForeColor = Theme.Text;
            grid.DefaultCellStyle.SelectionBackColor = Theme.Surface;
            grid.DefaultCellStyle.SelectionForeColor = Theme.Text;
            grid.DefaultCellStyle.Padding = new Padding(8, 0, 0, 0);
            grid.Columns.AddRange(colIp, colStatus, colMethod, colRtt, colName, colMac, colVendor, colPorts);
            grid.ShowCellToolTips = true;
            grid.CellToolTipTextNeeded += grid_CellToolTipTextNeeded;
            grid.CellValueNeeded += grid_CellValueNeeded;
            grid.CellFormatting += grid_CellFormatting;
            grid.CellMouseDown += grid_CellMouseDown;
            typeof(Control).GetProperty("DoubleBuffered", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(grid, true, null);

            var menuCopy = new ToolStripMenuItem("Kopiuj adresy");
            menuCopy.Click += (s, e) => CopySelectedAddresses();
            var menuCopyMac = new ToolStripMenuItem("Kopiuj adresy MAC");
            menuCopyMac.Click += (s, e) => CopySelectedMacs();
            var menuCopyPorts = new ToolStripMenuItem("Kopiuj adresy z portami");
            menuCopyPorts.Click += (s, e) => CopySelectedPorts();
            var menuAdd = new ToolStripMenuItem("Dodaj do monitora");
            menuAdd.Click += (s, e) => AddToMonitor();
            var gridMenu = new ContextMenuStrip
            {
                BackColor = Theme.Panel,
                ForeColor = Theme.Text,
                Font = new Font("Segoe UI", 9.75F),
                Renderer = new ToolStripProfessionalRenderer(new DarkColorTable())
            };
            gridMenu.Items.AddRange(new ToolStripItem[] { menuCopy, menuCopyMac, menuCopyPorts, menuAdd });
            gridMenu.Opening += (s, e) => e.Cancel = grid.SelectedRows.Count == 0;
            grid.ContextMenuStrip = gridMenu;

            var panelGrid = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Panel, Padding = new Padding(1) };
            panelGrid.Controls.Add(grid);

            // --- Eksport i dodawanie do monitora ---
            btnCsv = MakeButton("⇩  Eksport CSV", Theme.Surface, Theme.Text, bold: false);
            btnCsv.Click += btnCsv_Click;
            btnTxt = MakeButton("⇩  Eksport TXT (zajęte + wolne)", Theme.Surface, Theme.Text, bold: false);
            btnTxt.Click += btnTxt_Click;
            btnHtml = MakeButton("⇩  Raport HTML", Theme.Surface, Theme.Text, bold: false);
            btnHtml.Click += btnHtml_Click;
            btnAddToMonitor = MakeButton("＋  Dodaj zajęte do monitora", Theme.Accent, Color.White, bold: true);
            btnAddToMonitor.Click += (s, e) => AddToMonitor();

            chkShowFree = MakeCheckBox("Pokaż wolne adresy", settings.GetBool("Scan.ShowFree", true));
            chkShowFree.Margin = new Padding(16, 8, 0, 0);
            chkShowFree.CheckedChanged += (s, e) => RefreshView();
            chkOnlyOpen = MakeCheckBox("Tylko z otwartymi portami", false);
            chkOnlyOpen.Margin = new Padding(16, 8, 0, 0);
            chkOnlyOpen.CheckedChanged += (s, e) =>
            {
                chkShowFree.Enabled = !chkOnlyOpen.Checked;
                RefreshView();
            };

            var flowBottom = MakeFlow(DockStyle.Bottom);
            flowBottom.Padding = new Padding(0, 12, 0, 0);
            flowBottom.Controls.AddRange(new Control[] { btnCsv, btnTxt, btnHtml, btnAddToMonitor, chkShowFree, chkOnlyOpen });

            // Kolejność dodawania ustala dokowanie: ostatnio dodany kontrolek „Top” trafia najwyżej.
            Controls.Add(panelGrid);
            Controls.Add(flowBottom);
            Controls.Add(panelProgress);
            Controls.Add(lblHint);
            Controls.Add(flowPorts);
            Controls.Add(flowOptions);

            refreshTimer = new System.Windows.Forms.Timer { Interval = 250 };
            refreshTimer.Tick += (s, e) => RefreshView();

            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ResumeLayout(false);
            PerformLayout();

            UpdatePortControls();
            UpdateButtons();
        }

        #region Cykl życia

        public void FocusRange()
        {
            txtRange.Focus();
            txtRange.SelectAll();
        }

        /// <summary>Wywoływane przy zamykaniu programu: przerywa skanowanie i zapisuje ustawienia.</summary>
        public void Shutdown()
        {
            cancellation?.Cancel();
            refreshTimer.Stop();
            StoreSettings();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                refreshTimer.Dispose();
            base.Dispose(disposing);
        }

        private void StoreSettings()
        {
            settings.Set("Scan.Range", txtRange.Text.Trim());
            settings.Set("Scan.Timeout", (int)numTimeout.Value);
            settings.Set("Scan.Parallel", (int)numParallel.Value);
            settings.Set("Scan.Retries", (int)numRetries.Value);
            settings.Set("Scan.Arp", chkArp.Checked);
            settings.Set("Scan.Dns", chkDns.Checked);
            settings.Set("Scan.ShowFree", chkShowFree.Checked);
            settings.Set("Scan.Ports", chkPorts.Checked);
            settings.Set("Scan.Snmp", chkSnmp.Checked);
            settings.Set("Scan.PortList", txtPorts.Text.Trim());
            settings.Set("Scan.PortsForAll", chkPortsForAll.Checked);
        }

        private void UpdatePortControls()
        {
            bool idle = cancellation == null;
            chkPorts.Enabled = chkSnmp.Enabled = idle;
            txtPorts.Enabled = btnPresets.Enabled = chkPortsForAll.Enabled = idle && chkPorts.Checked;
        }

        #endregion

        #region Skanowanie

        private async void btnScan_Click(object sender, EventArgs e)
        {
            if (cancellation != null)
            {
                // Drugie kliknięcie w trakcie skanowania – anulowanie.
                scanCancelled = true;
                cancellation.Cancel();
                btnScan.Enabled = false;
                btnScan.Text = "Anulowanie…";
                return;
            }

            List<uint> addresses;
            try
            {
                addresses = IpRange.Parse(txtRange.Text);
            }
            catch (FormatException ex)
            {
                MessageBox.Show(this, ex.Message, "PingWIN", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                txtRange.Focus();
                return;
            }

            List<int> ports = new List<int>();
            if (chkPorts.Checked)
            {
                try
                {
                    ports = PortScanner.Parse(txtPorts.Text);
                }
                catch (FormatException ex)
                {
                    MessageBox.Show(this, ex.Message, "PingWIN", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    txtPorts.Focus();
                    return;
                }
            }

            if (addresses.Count == 0)
                return;

            var options = new ScanOptions
            {
                TimeoutMs = (int)numTimeout.Value,
                Parallelism = (int)numParallel.Value,
                Retries = (int)numRetries.Value,
                UseArp = chkArp.Checked,
                ResolveNames = chkDns.Checked,
                Ports = ports,
                PortsForAll = chkPortsForAll.Checked,
                CheckSnmp = chkSnmp.Checked
            };

            if (addresses.Count > IpRange.ConfirmThreshold &&
                MessageBox.Show(this,
                    $"Zakres obejmuje {addresses.Count:N0} adresów.\n" +
                    $"Szacowany czas skanowania: do {Format(NetworkScanner.EstimateDuration(addresses.Count, options))}" +
                    (options.UseArp ? " (każdy wolny adres w sieci lokalnej to kilka sekund oczekiwania na ARP)" : "") +
                    ".\n\nKontynuować?",
                    "PingWIN", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            results = addresses.Select(a => new ScanResult(a)).ToList();
            scannedRange = txtRange.Text.Trim();
            scanStarted = DateTime.Now;
            scanCancelled = false;
            scanOptions = options;
            smoothedRemainingSec = null;
            Remaining = null;
            doneCount = occupiedCount = freeCount = withPortsCount = 0;
            StoreSettings();

            cancellation = new CancellationTokenSource();
            SetScanning(true);
            refreshTimer.Start();

            if (options.UseArp)
            {
                // Baza producentów kart sieciowych – wczytywana / pobierana w tle.
                string folder = Path.GetDirectoryName(settings.FilePath);
                _ = MacVendors.PrepareAsync(folder).ContinueWith(t =>
                {
                    if (t.Status == System.Threading.Tasks.TaskStatus.RanToCompletion && t.Result && IsHandleCreated)
                        BeginInvoke((Action)RefreshVendors);
                }, System.Threading.Tasks.TaskScheduler.Default);
            }
            RefreshView();

            try
            {
                await NetworkScanner.ScanAsync(results, options, OnAddressScanned, cancellation.Token);
            }
            catch (Exception ex)
            {
                if (!IsDisposed)
                    MessageBox.Show(this, "Błąd podczas skanowania:\n" + ex.Message, "PingWIN",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                scanDuration = DateTime.Now - scanStarted;
                cancellation.Dispose();
                cancellation = null;

                if (!IsDisposed)
                {
                    refreshTimer.Stop();
                    SetScanning(false);
                    RefreshView();
                }
            }
        }

        private void OnAddressScanned(ScanResult result)
        {
            // Wywoływane w wątku interfejsu (kontynuacje await wracają do niego).
            if (result.Status == ScanStatus.Pending)
                return;

            doneCount++;
            if (result.HasOpenPorts)
                withPortsCount++;
            if (result.Status == ScanStatus.Occupied)
                occupiedCount++;
            else
                freeCount++;
        }

        private void SetScanning(bool scanning)
        {
            btnScan.Enabled = true;
            btnScan.Text = scanning ? "■  Anuluj" : "▶  Skanuj";
            btnScan.BackColor = scanning ? StopColor : StartColor;

            foreach (Control c in new Control[] { txtRange, numTimeout, numParallel, numRetries, chkArp, chkDns })
                c.Enabled = !scanning;
            UpdatePortControls();

            UpdateButtons();
        }

        private void UpdateButtons()
        {
            bool idle = cancellation == null;
            bool hasResults = doneCount > 0;
            btnCsv.Enabled = btnTxt.Enabled = btnHtml.Enabled = idle && hasResults;
            btnAddToMonitor.Enabled = occupiedCount > 0;
        }

        private void RefreshView()
        {
            if (IsDisposed)
                return;

            bool showFree = chkShowFree.Checked;
            visible = chkOnlyOpen.Checked
                ? results.Where(r => r.HasOpenPorts).ToList()
                : results.Where(r => r.Status == ScanStatus.Occupied || (showFree && r.Status == ScanStatus.Free)).ToList();

            if (grid.RowCount != visible.Count)
                grid.RowCount = visible.Count;
            grid.Invalidate();

            int total = results.Count;
            progress.Value = total == 0 ? 0 : (double)doneCount / total;

            string counts = $"Zajęte: {occupiedCount}   ·   Wolne: {freeCount}";
            if (scanOptions != null && (scanOptions.Ports.Count > 0 || scanOptions.CheckSnmp))
                counts += $"   ·   Z otwartymi portami: {withPortsCount}";
            if (cancellation != null)
            {
                TimeSpan elapsed = DateTime.Now - scanStarted;
                Remaining = EstimateRemaining(elapsed, total);
                string eta = $"pozostało ok. {Format(Remaining.Value)} (koniec ok. {DateTime.Now + Remaining.Value:HH:mm})";
                lblProgress.Text = $"Sprawdzono {doneCount:N0} z {total:N0} ({Progress:0%})   ·   {counts}   ·   " +
                                   $"trwa {Format(elapsed)}   ·   {eta}";
            }
            else if (total > 0)
            {
                string prefix = scanCancelled
                    ? $"Anulowano – sprawdzono {doneCount:N0} z {total:N0} adresów"
                    : $"Gotowe – sprawdzono {doneCount:N0} adresów";
                lblProgress.Text = $"{prefix} w {Format(scanDuration)}   ·   {counts}";
                Remaining = null;
            }

            UpdateButtons();
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// Czas do końca skanowania. Na początku – z parametrów skanowania (timeout, powtórki, ARP),
        /// potem z faktycznego tempa, wygładzany, żeby liczba nie skakała przy każdym odświeżeniu.
        /// </summary>
        private TimeSpan EstimateRemaining(TimeSpan elapsed, int total)
        {
            int left = total - doneCount;
            if (left <= 0)
                return TimeSpan.Zero;

            double estimateSec;
            if (doneCount < 20 || elapsed.TotalSeconds < 3)
            {
                // Za mało danych o tempie – szacunek z ustawień, pomniejszony o czas, który już minął.
                estimateSec = Math.Max(0, NetworkScanner.EstimateDuration(total, scanOptions).TotalSeconds - elapsed.TotalSeconds);
            }
            else
            {
                double perAddressSec = elapsed.TotalSeconds / doneCount;
                estimateSec = perAddressSec * left;
            }

            if (smoothedRemainingSec.HasValue && doneCount >= 20)
            {
                // Poprzedni szacunek pomniejszony o upływ czasu, uśredniony z nowym.
                double carried = Math.Max(0, smoothedRemainingSec.Value - refreshTimer.Interval / 1000.0);
                estimateSec = 0.85 * carried + 0.15 * estimateSec;
            }

            smoothedRemainingSec = estimateSec;
            return TimeSpan.FromSeconds(Math.Ceiling(estimateSec));
        }

        private static string Format(TimeSpan time)
        {
            return time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"mm\:ss");
        }

        #endregion

        #region Siatka wyników

        private void grid_CellValueNeeded(object sender, DataGridViewCellValueEventArgs e)
        {
            if (e.RowIndex < 0 || e.RowIndex >= visible.Count)
                return;

            ScanResult r = visible[e.RowIndex];
            if (e.ColumnIndex == colIp.Index) e.Value = r.Address.ToString();
            else if (e.ColumnIndex == colStatus.Index) e.Value = r.StatusText;
            else if (e.ColumnIndex == colMethod.Index) e.Value = r.Method ?? "—";
            else if (e.ColumnIndex == colRtt.Index) e.Value = r.Rtt.HasValue ? r.Rtt + " ms" : "—";
            else if (e.ColumnIndex == colName.Index) e.Value = r.HostName ?? "—";
            else if (e.ColumnIndex == colMac.Index) e.Value = r.Mac ?? "—";
            else if (e.ColumnIndex == colVendor.Index) e.Value = MacVendors.Lookup(r.Mac) ?? (r.Mac != null ? "nieznany" : "—");
            else if (e.ColumnIndex == colPorts.Index) e.Value = r.PortsText;
        }

        private void grid_CellToolTipTextNeeded(object sender, DataGridViewCellToolTipTextNeededEventArgs e)
        {
            if (e.RowIndex < 0 || e.RowIndex >= visible.Count || e.ColumnIndex != colPorts.Index)
                return;
            e.ToolTipText = PortChecker.Details(visible[e.RowIndex].Ports);
        }

        private void grid_CellFormatting(object sender, DataGridViewCellFormattingEventArgs e)
        {
            if (e.RowIndex < 0 || e.RowIndex >= visible.Count)
                return;

            ScanResult r = visible[e.RowIndex];
            Color color;
            if (e.ColumnIndex == colStatus.Index)
                color = r.Status == ScanStatus.Occupied ? Theme.Online : Theme.MutedText;
            else if (e.ColumnIndex == colMac.Index && MacVendors.IsRandom(r.Mac))
                color = Theme.Slow; // adres losowy (prywatny) – telefony, laptopy
            else if (e.ColumnIndex == colVendor.Index && r.Status == ScanStatus.Occupied)
                color = Theme.MutedText;
            else if (e.ColumnIndex == colPorts.Index)
                color = Theme.Accent;
            else if (r.Status == ScanStatus.Free)
                color = Theme.MutedText;
            else
                return;

            e.CellStyle.ForeColor = color;
            e.CellStyle.SelectionForeColor = color;
        }

        private void grid_CellMouseDown(object sender, DataGridViewCellMouseEventArgs e)
        {
            // Prawy przycisk zaznacza wiersz pod kursorem, by menu dotyczyło właściwego adresu.
            if (e.Button == MouseButtons.Right && e.RowIndex >= 0 && !grid.Rows[e.RowIndex].Selected)
            {
                grid.ClearSelection();
                grid.Rows[e.RowIndex].Selected = true;
            }
        }

        private List<ScanResult> SelectedResults()
        {
            return grid.SelectedRows.Cast<DataGridViewRow>()
                .Select(row => row.Index)
                .Where(i => i >= 0 && i < visible.Count)
                .OrderBy(i => i)
                .Select(i => visible[i])
                .ToList();
        }

        private void CopySelectedAddresses()
        {
            List<ScanResult> selected = SelectedResults();
            if (selected.Count > 0)
                Clipboard.SetText(string.Join(Environment.NewLine, selected.Select(r => r.Address.ToString())));
        }

        /// <summary>Linie „adres&lt;TAB&gt;MAC&lt;TAB&gt;producent” dla zaznaczonych wierszy z adresem MAC.</summary>
        private void CopySelectedMacs()
        {
            List<string> lines = SelectedResults().Where(r => r.Mac != null)
                .Select(r => r.Address + "\t" + r.Mac + "\t" + (MacVendors.Lookup(r.Mac) ?? string.Empty))
                .ToList();
            if (lines.Count > 0)
                Clipboard.SetText(string.Join(Environment.NewLine, lines));
        }

        /// <summary>Linie „adres: 22 SSH, 80 HTTP” dla zaznaczonych wierszy z otwartymi portami.</summary>
        private void CopySelectedPorts()
        {
            List<string> lines = SelectedResults().Where(r => r.HasOpenPorts)
                .Select(r => r.Address + ": " + r.PortsText)
                .ToList();
            if (lines.Count > 0)
                Clipboard.SetText(string.Join(Environment.NewLine, lines));
        }

        /// <summary>Odświeża kolumnę producentów po wczytaniu lub pobraniu bazy.</summary>
        public void RefreshVendors()
        {
            grid.Invalidate();
        }

        private void AddToMonitor()
        {
            List<ScanResult> selected = SelectedResults().Where(r => r.Status == ScanStatus.Occupied).ToList();
            List<ScanResult> candidates = selected.Count > 0
                ? selected
                : results.Where(r => r.Status == ScanStatus.Occupied).ToList();

            if (candidates.Count == 0)
            {
                MessageBox.Show(this, "Brak zajętych adresów do dodania.", "PingWIN",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string what = selected.Count > 0 ? "zaznaczonych zajętych adresów" : "wszystkich zajętych adresów";
            if (MessageBox.Show(this, $"Dodać do monitora {candidates.Count} {what}?", "PingWIN",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            int added = 0;
            foreach (ScanResult r in candidates)
            {
                if (addToMonitor(r.Address.ToString(), ShortName(r.HostName)))
                    added++;
            }

            int skipped = candidates.Count - added;
            MessageBox.Show(this,
                $"Dodano do monitora: {added}" + (skipped > 0 ? $"\nPominięto (już na liście): {skipped}" : string.Empty),
                "PingWIN", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        /// <summary>„laptop.dom.lan” → „laptop”.</summary>
        private static string ShortName(string hostName)
        {
            if (string.IsNullOrEmpty(hostName))
                return string.Empty;
            int dot = hostName.IndexOf('.');
            return dot > 0 ? hostName.Substring(0, dot) : hostName;
        }

        #endregion

        #region Eksport

        private List<ScanResult> ExportableResults()
        {
            return results.Where(r => r.Status != ScanStatus.Pending).ToList();
        }

        private void btnCsv_Click(object sender, EventArgs e)
        {
            string path = AskForFile("Plik CSV (*.csv)|*.csv", ".csv", "Eksport wyników do CSV");
            if (path == null)
                return;

            if (TryExport(() => ScanExporter.ExportCsv(path, ExportableResults())))
                OfferToOpen(path);
        }

        private void btnTxt_Click(object sender, EventArgs e)
        {
            string path = AskForFile("Pliki tekstowe (*.txt)|*.txt", ".txt",
                "Nazwa bazowa – powstaną pliki …_zajete.txt i …_wolne.txt");
            if (path == null)
                return;

            string[] files = null;
            if (TryExport(() => files = ScanExporter.ExportTxt(path, ExportableResults())))
            {
                MessageBox.Show(this, "Zapisano pliki:\n\n" + string.Join("\n", files), "PingWIN",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private void btnHtml_Click(object sender, EventArgs e)
        {
            string path = AskForFile("Raport HTML (*.html)|*.html", ".html", "Zapis raportu HTML");
            if (path == null)
                return;

            if (TryExport(() => ScanExporter.ExportHtml(path, scannedRange, scanStarted, ExportableResults())))
                OfferToOpen(path);
        }

        private string AskForFile(string filter, string extension, string title)
        {
            string folder = settings.GetString("Scan.ExportFolder", null);
            if (folder == null || !Directory.Exists(folder))
                folder = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

            using (var dialog = new SaveFileDialog
            {
                Filter = filter,
                DefaultExt = extension,
                AddExtension = true,
                FileName = ScanExporter.FileNameFor(scannedRange, scanStarted) + extension,
                InitialDirectory = folder,
                OverwritePrompt = true,
                Title = title
            })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK)
                    return null;

                settings.Set("Scan.ExportFolder", Path.GetDirectoryName(dialog.FileName));
                return dialog.FileName;
            }
        }

        private bool TryExport(Action export)
        {
            try
            {
                export();
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                MessageBox.Show(this, "Nie udało się zapisać pliku:\n" + ex.Message, "PingWIN",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
        }

        private void OfferToOpen(string path)
        {
            if (MessageBox.Show(this, "Zapisano plik:\n" + path + "\n\nOtworzyć go teraz?", "PingWIN",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Information) != DialogResult.Yes)
                return;

            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is FileNotFoundException)
            {
                MessageBox.Show(this, "Nie udało się otworzyć pliku:\n" + ex.Message, "PingWIN",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        #endregion

        #region Tworzenie kontrolek

        private static FlowLayoutPanel MakeFlow(DockStyle dock)
        {
            return new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Dock = dock,
                WrapContents = true,
                Margin = Padding.Empty
            };
        }

        private static Label MakeLabel(string text)
        {
            return new Label
            {
                AutoSize = true,
                ForeColor = Theme.MutedText,
                Margin = new Padding(0, 8, 6, 0),
                Text = text
            };
        }

        private static NumericUpDown MakeNumber(int min, int max, int increment, int value)
        {
            return new NumericUpDown
            {
                BackColor = Theme.Surface,
                BorderStyle = BorderStyle.FixedSingle,
                ForeColor = Theme.Text,
                Increment = increment,
                Margin = new Padding(0, 4, 16, 0),
                Maximum = max,
                Minimum = min,
                Value = Math.Max(min, Math.Min(max, value)),
                Width = 76
            };
        }

        private static CheckBox MakeCheckBox(string text, bool isChecked)
        {
            return new CheckBox
            {
                AutoSize = true,
                Checked = isChecked,
                Cursor = Cursors.Hand,
                ForeColor = Theme.Text,
                Margin = new Padding(0, 7, 14, 0),
                Text = text
            };
        }

        private static Button MakeButton(string text, Color back, Color fore, bool bold)
        {
            var button = new Button
            {
                AutoSize = true,
                BackColor = back,
                Cursor = Cursors.Hand,
                FlatStyle = FlatStyle.Flat,
                Font = new Font(bold ? "Segoe UI Semibold" : "Segoe UI", 9.75F, bold ? FontStyle.Bold : FontStyle.Regular),
                ForeColor = fore,
                Margin = new Padding(0, 0, 10, 0),
                MinimumSize = new Size(0, 34),
                Padding = new Padding(10, 0, 10, 0),
                Text = text,
                UseVisualStyleBackColor = false
            };
            button.FlatAppearance.BorderColor = Theme.Border;
            button.FlatAppearance.BorderSize = back == Theme.Surface ? 1 : 0;
            return button;
        }

        private static DataGridViewTextBoxColumn MakeColumn(string header, float weight)
        {
            return new DataGridViewTextBoxColumn
            {
                HeaderText = header,
                FillWeight = weight,
                ReadOnly = true,
                SortMode = DataGridViewColumnSortMode.NotSortable
            };
        }

        /// <summary>Cienki pasek postępu w kolorach motywu (systemowy ProgressBar nie daje się przekolorować).</summary>
        private sealed class ProgressStrip : Control
        {
            private double value;

            public ProgressStrip()
            {
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                         | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            }

            public double Value
            {
                get { return value; }
                set
                {
                    double clamped = Math.Max(0, Math.Min(1, value));
                    if (Math.Abs(clamped - this.value) > 0.0001)
                    {
                        this.value = clamped;
                        Invalidate();
                    }
                }
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                using (var back = new SolidBrush(Theme.Surface))
                    e.Graphics.FillRectangle(back, ClientRectangle);
                using (var fill = new SolidBrush(Theme.Accent))
                    e.Graphics.FillRectangle(fill, 0, 0, (float)(ClientSize.Width * value), ClientSize.Height);
            }
        }

        #endregion
    }
}
