using HikvisionSync.Core;
using System.Net.Http;

namespace HikvisionSync.Windows;

public sealed class MainForm : Form
{
    private enum StatusKind { Info, Success, Warning, Error }

    private readonly AppConfiguration _configuration = new();
    private readonly WindowsDpapiCredentialStore _credentialStore = new();
    private readonly WindowsStartup _startup = new();
    private readonly System.Windows.Forms.Timer _timer = new();
    private readonly NotifyIcon _tray = new();
    private readonly TextBox _erpUrl = new();
    private readonly TextBox _apiKey = new();
    private readonly TextBox _apiSecret = new() { UseSystemPasswordChar = true };
    private readonly TextBox _latitude = new();
    private readonly TextBox _longitude = new();
    private readonly TextBox _erpTimeZone = new() { Text = "Asia/Karachi" };
    private readonly TextBox _deviceTimeZone = new() { Text = "Asia/Karachi" };
    private readonly NumericUpDown _shiftStartHour = new()
    {
        Minimum = 0,
        Maximum = 23,
        Value = 6,
        Width = 80
    };
    private readonly CheckBox _useIpGeolocation = new()
    {
        Text = "Get location automatically from public IP (ipinfo.io)",
        Checked = true,
        AutoSize = true
    };
    private readonly CheckBox _useFirstInLastOut = new()
    {
        Text = "Alternate IN / OUT by shift period, including punches after midnight",
        Checked = true,
        AutoSize = true
    };
    private readonly CheckBox _captureEventPictures = new()
    {
        Text = "Capture and attach the Hikvision event picture",
        Checked = true,
        AutoSize = true
    };
    private readonly CheckBox _useErpNextShifts = new()
    {
        Text = "Use ERPNext Shift Assignment and Shift Type",
        Checked = true,
        AutoSize = true
    };
    private readonly DateTimePicker _fallbackShiftStart = new()
    {
        Format = DateTimePickerFormat.Time,
        ShowUpDown = true,
        Width = 120
    };
    private readonly DateTimePicker _fallbackShiftEnd = new()
    {
        Format = DateTimePickerFormat.Time,
        ShowUpDown = true,
        Width = 120
    };
    private readonly TextBox _deviceHost = new();
    private readonly TextBox _deviceName = new();
    private readonly TextBox _deviceUser = new();
    private readonly TextBox _devicePassword = new() { UseSystemPasswordChar = true };
    private readonly ComboBox _pictureMethod = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly NumericUpDown _sdkPort = new() { Minimum = 1, Maximum = 65535, Value = 8000 };
    private readonly TextBox _httpsCertificatePin = new() { ReadOnly = true };
    private readonly CheckBox _startupCheck = new();
    private readonly Label _status = new();
    private readonly Label _connectionIndicator = new();
    private readonly ListBox _deviceList = new();
    private readonly NumericUpDown _interval = new() { Minimum = 1, Maximum = 1440, Value = 15 };
    private readonly DateTimePicker _syncFrom = new()
    {
        Format = DateTimePickerFormat.Short,
        Width = 180
    };
    private readonly DateTimePicker _syncTo = new()
    {
        Format = DateTimePickerFormat.Short,
        Width = 180
    };
    private readonly Label _deviceStatus = new();
    private readonly Label _erpStatus = new();
    private readonly Label _queueStatus = new();
    private readonly Label _lastSyncStatus = new();
    private readonly DataGridView _errorGrid = new();
    private readonly CheckBox _unknownEnabled = new() { Text = "Send blocked events for missing employees to Machine Unkown", AutoSize = true };
    private readonly Label _unknownStatus = new() { AutoSize = true };
    private bool _unknownRunning;
    private readonly ComboBox _eventView = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 185 };
    private readonly Label _pageLabel = new() { AutoSize = true };
    private readonly Button _nextPage = new() { Text = "Older →", AutoSize = true };
    private readonly Button _previousPage = new() { Text = "← Newer", AutoSize = true };
    private int _eventPage;
    private int _refreshId;
    private readonly DataGridView _blockedGrid = new();
    private readonly Label _processingStatus = new();
    private readonly DataGridView _processingGrid = new();
    private readonly Dictionary<string, int> _processingRows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Button _syncButton = new() { Text = "Sync now", AutoSize = true };
    private readonly Button _backfillButton = new() { Text = "Download old events and sync", AutoSize = true };
    private bool _syncRunning;
    private JsonConfigurationStore _configurationStore = null!;
    private AttendanceQueue _queue = null!;
    private SynchronizationEngine _engine = null!;

    public MainForm()
    {
        Text = "Hikvision Sync Manager";
        Width = 760;
        Height = 600;
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(700, 560);

        var tab = new TabControl { Dock = DockStyle.Fill };
        tab.TabPages.Add(BuildDevicesPage());
        tab.TabPages.Add(BuildErpPage());
        tab.TabPages.Add(BuildSchedulePage());
        tab.TabPages.Add(BuildStatusPage());
        Controls.Add(tab);

        var statusBar = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 42,
            BackColor = Color.WhiteSmoke,
            Padding = new Padding(10)
        };
        _connectionIndicator.Text = "● Not checked";
        _connectionIndicator.ForeColor = Color.DarkGray;
        _connectionIndicator.Dock = DockStyle.Fill;
        _connectionIndicator.Font = new Font(_connectionIndicator.Font, FontStyle.Bold);
        statusBar.Controls.Add(_connectionIndicator);
        Controls.Add(statusBar);

        _tray.Text = Text;
        _tray.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
        _tray.Visible = true;
        _tray.ContextMenuStrip = new ContextMenuStrip();
        _tray.ContextMenuStrip.Items.Add("Show", null, (_, _) => ShowWindow());
        _tray.ContextMenuStrip.Items.Add("Sync now", null, async (_, _) => await SyncNowAsync());
        _tray.ContextMenuStrip.Items.Add("Exit", null, (_, _) => ExitApplication());

        _timer.Interval = 15 * 60 * 1000;
        _timer.Tick += async (_, _) => await SyncNowAsync();

        Load += MainForm_Load;
        FormClosing += MainForm_FormClosing;
    }

    private async void MainForm_Load(object? sender, EventArgs e)
    {
        var dataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HikvisionSyncManager");
        var configPath = Path.Combine(dataDirectory, "configuration.json");
        var queuePath = Path.Combine(dataDirectory, "attendance.db");
        _configurationStore = new JsonConfigurationStore(configPath, _credentialStore);
        var loaded = await _configurationStore.LoadAsync(CancellationToken.None);
        CopyConfiguration(loaded);
        _queue = new AttendanceQueue(queuePath);
        await _queue.InitializeAsync(CancellationToken.None);
        var zone = FindTimeZone(_configuration.ErpNext.TimeZoneId);
        var hikvision = new HikvisionClient(
            new HttpClientFactoryStub(),
            zone,
            _configuration.ApiTimeoutSeconds);
        var erpNext = new ErpNextClient(new HttpClient { Timeout = TimeSpan.FromSeconds(_configuration.ApiTimeoutSeconds) });
        _engine = new SynchronizationEngine(hikvision, erpNext, _queue);
        _startupCheck.Checked = _startup.IsEnabled();
        _timer.Interval = (int)_interval.Value * 60 * 1000;
        _timer.Start();
        SetStatus("Application ready.", StatusKind.Info);
        _ = SyncNowAsync();

        if (Environment.GetCommandLineArgs().Contains("--background", StringComparer.OrdinalIgnoreCase))
            BeginInvoke(HideWindow);
    }

    private TabPage BuildDevicesPage()
    {
        var page = new TabPage("Devices");
        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            Padding = new Padding(20),
            RowCount = 12
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 35));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 65));
        AddField(panel, "Device name", _deviceName, 0);
        AddField(panel, "Device host / IP", _deviceHost, 1);
        AddField(panel, "Username", _deviceUser, 2);
        AddField(panel, "Password", _devicePassword, 3);
        AddField(panel, "Device timezone", _deviceTimeZone, 4);
        _pictureMethod.Items.AddRange(["Automatic (shared ISAPI session)", "ISAPI direct", "ISAPI shared session", "HCNetSDK (vendor runtime required)", "Disabled"]);
        _pictureMethod.SelectedIndex = 0;
        AddField(panel, "Event picture retrieval", _pictureMethod, 5);
        AddField(panel, "HCNetSDK port", _sdkPort, 6);
        AddField(panel, "Trusted HTTPS certificate SHA-256", _httpsCertificatePin, 7);
        var deviceActions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
        var trustCertificate = new Button { Text = "Read + Trust HTTPS Certificate", AutoSize = true };
        trustCertificate.Click += async (_, _) => await TrustDeviceCertificateAsync();
        deviceActions.Controls.Add(trustCertificate);
        var autoDetect = new Button { Text = "Auto-detect / Test", AutoSize = true };
        autoDetect.Click += async (_, _) => await TestDeviceAsync();
        var save = new Button { Text = "Test and Save Device", AutoSize = true };
        save.Click += async (_, _) => await AddDeviceAsync();
        deviceActions.Controls.Add(autoDetect);
        deviceActions.Controls.Add(save);
        panel.Controls.Add(deviceActions, 0, 8);
        panel.SetColumnSpan(deviceActions, 2);
        _deviceList.Dock = DockStyle.Fill;
        panel.Controls.Add(new Label
        {
            Text = "Saved devices",
            AutoSize = true,
            Anchor = AnchorStyles.Left
        }, 0, 9);
        panel.Controls.Add(_deviceList, 1, 9);
        _deviceList.SelectedIndexChanged += (_, _) =>
        {
            var index = _deviceList.SelectedIndex;
            if (index < 0 || index >= _configuration.Devices.Count) return;
            var device = _configuration.Devices[index];
            _deviceName.Text = device.Name;
            _deviceHost.Text = device.Host;
            _deviceUser.Text = device.Username;
            _devicePassword.Text = device.Password;
            _deviceTimeZone.Text = device.TimeZoneId;
            _httpsCertificatePin.Text = device.TrustedHttpsCertificateSha256;
            _pictureMethod.SelectedIndex = Math.Clamp((int)device.PictureRetrievalMethod, 0, 4);
            _sdkPort.Value = Math.Clamp(device.SdkPort, 1, 65535);
        };
        panel.Controls.Add(new Label
        {
            Text = "Enter IP or host, Hikvision username and password.",
            AutoSize = true
        }, 1, 10);
        var remove = new Button { Text = "Remove Selected Device", AutoSize = true };
        remove.Click += async (_, _) => await RemoveSelectedDeviceAsync();
        panel.Controls.Add(remove, 1, 11);
        page.Controls.Add(panel);
        return page;
    }

    private TabPage BuildErpPage()
    {
        var page = new TabPage("ERPNext");
        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            Padding = new Padding(20),
            RowCount = 9
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 35));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 65));
        AddField(panel, "ERPNext base URL", _erpUrl, 0);
        AddField(panel, "API Key", _apiKey, 1);
        AddField(panel, "API Secret", _apiSecret, 2);
        AddField(panel, "Checkin Latitude", _latitude, 3);
        AddField(panel, "Checkin Longitude", _longitude, 4);
        AddField(panel, "ERPNext timezone", _erpTimeZone, 5);
        panel.Controls.Add(_useIpGeolocation, 1, 6);
        var test = new Button { Text = "Test ERPNext connection", AutoSize = true };
        test.Click += async (_, _) => await TestErpAsync();
        panel.Controls.Add(test, 1, 7);
        var geoTest = new Button { Text = "Test Geolocation", AutoSize = true };
        geoTest.Click += async (_, _) => await TestGeolocationAsync();
        panel.Controls.Add(geoTest, 1, 8);
        var save = new Button { Text = "Save configuration", AutoSize = true };
        save.Click += async (_, _) => await SaveConfigurationAsync();
        panel.Controls.Add(_unknownEnabled, 1, 9);
        _erpUrl.TextChanged += (_, _) => _unknownEnabled.Checked = false;
        panel.Controls.Add(save, 1, 10);
        page.Controls.Add(panel);
        return page;
    }

    private TabPage BuildSchedulePage()
    {
        var page = new TabPage("Schedule");
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(20), RowCount = 13 };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 35));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 65));
        panel.Controls.Add(new Label { Text = "Sync interval (minutes)", AutoSize = true }, 0, 0);
        panel.Controls.Add(_interval, 1, 0);
        panel.Controls.Add(_startupCheck, 1, 1);
        panel.Controls.Add(new Label { Text = "Start automatically with Windows", AutoSize = true }, 0, 1);
        panel.Controls.Add(new Label { Text = "Manual backfill from date", AutoSize = true }, 0, 2);
        panel.Controls.Add(_syncFrom, 1, 2);
        panel.Controls.Add(new Label { Text = "Manual backfill to date", AutoSize = true }, 0, 3);
        panel.Controls.Add(_syncTo, 1, 3);
        _backfillButton.Click += async (_, _) => await SyncRangeAsync();
        panel.Controls.Add(_backfillButton, 1, 4);
        panel.Controls.Add(_useFirstInLastOut, 1, 5);
        panel.Controls.Add(_captureEventPictures, 1, 6);
        panel.Controls.Add(_useErpNextShifts, 1, 7);
        panel.Controls.Add(new Label { Text = "Fallback shift start", AutoSize = true }, 0, 8);
        panel.Controls.Add(_fallbackShiftStart, 1, 8);
        panel.Controls.Add(new Label { Text = "Fallback shift end", AutoSize = true }, 0, 9);
        panel.Controls.Add(_fallbackShiftEnd, 1, 9);
        AddField(panel, "Legacy shift start hour (0-23)", _shiftStartHour, 10);
        var save = new Button { Text = "Apply", AutoSize = true };
        save.Click += (_, _) =>
        {
            _startup.SetEnabled(_startupCheck.Checked);
            _timer.Interval = (int)_interval.Value * 60 * 1000;
            _configuration.SyncFromDate = _syncFrom.Value.Date;
            _configuration.SyncToDate = _syncTo.Value.Date.AddDays(1).AddTicks(-1);
            _configuration.UseFirstInLastOut = _useFirstInLastOut.Checked;
            _configuration.CaptureEventPictures = _captureEventPictures.Checked;
            _configuration.ErpNext.UseErpNextShiftAssignments = _useErpNextShifts.Checked;
            _configuration.ErpNext.FallbackShiftStartTime =
                _fallbackShiftStart.Value.TimeOfDay;
            _configuration.ErpNext.FallbackShiftEndTime =
                _fallbackShiftEnd.Value.TimeOfDay;
            _configuration.ErpNext.ShiftStartHour = (int)_shiftStartHour.Value;
            SetStatus("Startup and schedule settings applied successfully.", StatusKind.Success);
            _ = SaveConfigurationAsync(false);
        };
        panel.Controls.Add(save, 1, 11);
        page.Controls.Add(panel);
        return page;
    }

    private TabPage BuildStatusPage()
    {
        var page = new TabPage("Status");
        var sections = new TabControl { Dock = DockStyle.Fill };
        var overview = new TabPage("Overview");
        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(20),
            ColumnCount = 1,
            RowCount = 7
        };
        _status.Text = "Ready";
        _status.AutoSize = true;
        _deviceStatus.Text = "Hikvision: Not checked";
        _erpStatus.Text = "ERPNext: Not checked";
        _queueStatus.Text = "Queue: Not checked";
        _lastSyncStatus.Text = "Last sync: Never";
        foreach (var label in new[] { _deviceStatus, _erpStatus, _queueStatus, _lastSyncStatus })
            label.AutoSize = true;

        panel.Controls.Add(_status, 0, 0);
        panel.Controls.Add(_deviceStatus, 0, 1);
        panel.Controls.Add(_erpStatus, 0, 2);
        panel.Controls.Add(_queueStatus, 0, 3);
        panel.Controls.Add(_lastSyncStatus, 0, 4);

        _errorGrid.Dock = DockStyle.Fill;
        _errorGrid.ReadOnly = true;
        _errorGrid.AllowUserToAddRows = false;
        _errorGrid.AllowUserToResizeRows = false;
        _errorGrid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        panel.RowCount = 8;
        for (var n=0;n<8;n++) panel.RowStyles.Add(n==6 ? new RowStyle(SizeType.Percent,100) : new RowStyle(SizeType.AutoSize));
        var browse = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        _eventView.Items.AddRange(["All events","Today","Previous days","Missing images","Images awaiting upload",
            "Verified images","Blocked","Queued / retrying"]);
        _eventView.SelectedIndex = 0;
        _eventView.SelectedIndexChanged += async (_,_) => { _eventPage=0; await RefreshQueueTablesAsync(); };
        _nextPage.Click += async (_,_) => { _eventPage++; await RefreshQueueTablesAsync(); };
        _previousPage.Click += async (_,_) => { if (_eventPage>0) _eventPage--; await RefreshQueueTablesAsync(); };
        var history = new Button { Text = "Recover by date…", AutoSize = true };
        history.Click += (_,_) => {
            if (sections.Parent is TabPage statusPage && statusPage.Parent is TabControl tabs)
                foreach (TabPage page in tabs.TabPages)
                    if (page.Text=="Schedule") { tabs.SelectedTab=page; _syncFrom.Focus(); break; }
        };
        browse.Controls.AddRange([_eventView,_previousPage,_pageLabel,_nextPage,history]);
        panel.Controls.Add(browse,0,5);
        panel.Controls.Add(_errorGrid, 0, 6);
        _errorGrid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.DisplayedCells;

        var previewPicture = new Button { Text = "Preview Event Image", AutoSize = true };
        previewPicture.Click += async (_, _) => await PreviewEventImageAsync();
        var testPicture = new Button { Text = "Test Event Picture", AutoSize = true };
        testPicture.Click += async (_, _) => await TestEventPictureAsync();
        var retry = new Button { Text = "Retry Failed / Blocked Events", AutoSize = true };
        retry.Click += async (_, _) => await RetryFailedAsync();
        var retryPictures = new Button { Text = "Retry Failed Images", AutoSize = true };
        retryPictures.Click += async (_, _) => await RetryFailedPicturesAsync();
        var retrySelectedPicture = new Button { Text = "Retry Selected Image + Attach", AutoSize = true };
        retrySelectedPicture.Click += async (_, _) => await RetrySelectedImageAsync();
        _syncButton.Click += async (_, _) => await SyncNowAsync();
        var quit = new Button { Text = "Exit application", AutoSize = true };
        quit.Click += (_, _) => ExitApplication();
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
        actions.Controls.AddRange([previewPicture, testPicture, retrySelectedPicture, retry, retryPictures, _syncButton, quit]);
        panel.Controls.Add(actions, 0, 7);
        overview.Controls.Add(panel);
        sections.TabPages.Add(overview);

        var processingPage = new TabPage("Currently Processing");
        var processingPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(20),
            ColumnCount = 1,
            RowCount = 2
        };
        _processingStatus.Text = "No sync is currently running.";
        _processingStatus.AutoSize = true;
        processingPanel.Controls.Add(_processingStatus, 0, 0);
        ConfigureStatusGrid(_processingGrid);
        _processingGrid.Columns.Add("side", "System");
        _processingGrid.Columns.Add("target", "Device / Employee");
        _processingGrid.Columns.Add("state", "Current step");
        _processingGrid.Columns.Add("progress", "Progress");
        _processingGrid.Columns.Add("detail", "Details");
        processingPanel.Controls.Add(_processingGrid, 0, 1);
        processingPage.Controls.Add(processingPanel);
        sections.TabPages.Add(processingPage);

        var blockedPage = new TabPage("Blocked");
        var blockedPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(20),
            ColumnCount = 1,
            RowCount = 3
        };
        var blockedIntro = new Label
        {
            Text = "Latest 100 blocked events. For all pages select Overview → Blocked. Recover old images under Schedule.",
            AutoSize = true
        };
        blockedPanel.Controls.Add(blockedIntro, 0, 0);
        ConfigureStatusGrid(_blockedGrid);
        _blockedGrid.Columns.Add("employee", "Employee");
        _blockedGrid.Columns.Add("person", "Machine name of person");
        _blockedGrid.Columns.Add("serial", "Event serial");
        _blockedGrid.Columns.Add("photo", "Event image");
        _blockedGrid.Columns.Add("timestamp", "Attendance time");
        _blockedGrid.Columns.Add("device", "Device");
        _blockedGrid.Columns.Add("unknown", "Machine Unkown");
        _blockedGrid.Columns.Add("issue", "Why it is blocked");
        blockedPanel.Controls.Add(_blockedGrid, 0, 1);
        var retryBlocked = new Button { Text = "Retry Failed / Blocked Events", AutoSize = true };
        retryBlocked.Click += async (_, _) => await RetryFailedAsync();
        var blockedActions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        var probe = new Button { Text = "Test Machine Unkown", AutoSize = true };
        var transfer = new Button { Text = "Send Blocked Events (20)", AutoSize = true };
        probe.Click += async (_, _) => await TransferUnknownAsync(true);
        transfer.Click += async (_, _) => { await TransferUnknownAsync(false); await RefreshQueueTablesAsync(); };
        blockedActions.Controls.AddRange([retryBlocked, probe, transfer, _unknownStatus]);
        blockedPanel.Controls.Add(blockedActions, 0, 2);
        blockedPage.Controls.Add(blockedPanel);
        sections.TabPages.Add(blockedPage);

        page.Controls.Add(sections);
        return page;
    }

    private static void ConfigureStatusGrid(DataGridView grid)
    {
        grid.Dock = DockStyle.Fill;
        grid.ReadOnly = true;
        grid.AllowUserToAddRows = false;
        grid.AllowUserToResizeRows = false;
        grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
    }

    private static void AddField(TableLayoutPanel panel, string label, Control control, int row)
    {
        panel.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left }, 0, row);
        control.Dock = DockStyle.Fill;
        panel.Controls.Add(control, 1, row);
    }

    private async Task RemoveSelectedDeviceAsync()
    {
        if (_deviceList.SelectedIndex < 0)
        {
            SetStatus("Select a saved device from the list before removing.", StatusKind.Warning);
            return;
        }
        var index = _deviceList.SelectedIndex;
        if (index >= 0 && index < _configuration.Devices.Count)
        {
            var removed = _configuration.Devices[index];
            _configuration.Devices.RemoveAt(index);
            await SaveConfigurationAsync(false);
            RebuildEngine();
            SetStatus($"Saved device removed: {removed.Host}", StatusKind.Success);
        }
    }

    private async Task TestDeviceAsync()
    {
        SetStatus("Testing Hikvision connection...", StatusKind.Info);
        try
        {
            var device = ReadDevice();
            if (string.IsNullOrWhiteSpace(device.Host))
            {
                var discovered = await new HikvisionDiscovery().DiscoverAsync(CancellationToken.None);
                if (discovered.Count == 0)
                {
                    SetStatus("No Hikvision device detected on the local network.", StatusKind.Warning);
                    return;
                }
                _deviceHost.Text = discovered[0];
                device = ReadDevice();
            }
            var zone = FindTimeZone(_configuration.ErpNext.TimeZoneId);
            var client = new HikvisionClient(new HttpClientFactoryStub(), zone);
            var info = await client.GetDeviceInfoAsync(device, CancellationToken.None);
            SetStatus($"CONNECTED - {device.Host}: {info.Model} ({info.SerialNumber})", StatusKind.Success);
        }
        catch (Exception exception)
        {
            SetStatus($"NOT CONNECTED - {exception.Message}", StatusKind.Error);
        }
    }

    private async Task TrustDeviceCertificateAsync()
    {
        var host = _deviceHost.Text.Trim();
        if (string.IsNullOrWhiteSpace(host))
        {
            SetStatus("Enter the Hikvision IP or hostname first.", StatusKind.Warning);
            return;
        }
        try
        {
            SetStatus($"Reading the HTTPS certificate from {host} (no credentials are sent)...", StatusKind.Info);
            var certificate = await HikvisionCertificateTrust.ReadHttpsCertificateAsync(host, CancellationToken.None);
            var now = DateTime.UtcNow;
            var outsideDates = now < certificate.NotBeforeUtc || now > certificate.NotAfterUtc;
            var dateWarning = outsideDates
                ? "WARNING: This certificate is outside its validity dates. A matching SHA-256 pin still identifies this exact certificate, but verify it directly on the camera before trusting it.\r\n\r\n"
                : "";
            var prompt = $"{dateWarning}Device: {host}\r\nSubject: {certificate.Subject}\r\nIssuer: {certificate.Issuer}\r\nValid from (UTC): {certificate.NotBeforeUtc:yyyy-MM-dd HH:mm:ss}\r\nValid through (UTC): {certificate.NotAfterUtc:yyyy-MM-dd HH:mm:ss}\r\nSHA-256: {certificate.Sha256Fingerprint}\r\n\r\nTrust only this exact certificate for this saved device? Verify the fingerprint against the camera's certificate details before trusting it.";
            if (MessageBox.Show(prompt, "Trust Hikvision HTTPS Certificate", MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                SetStatus("Certificate was read but not trusted.", StatusKind.Info);
                return;
            }

            _httpsCertificatePin.Text = certificate.Sha256Fingerprint;
            var existing = _configuration.Devices.FirstOrDefault(x => x.Host.Equals(host, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                existing.TrustedHttpsCertificateSha256 = certificate.Sha256Fingerprint;
                await SaveConfigurationAsync(false);
                RebuildEngine();
                SetStatus($"Pinned the verified HTTPS certificate for {host}. Retry the selected image now.", StatusKind.Success);
            }
            else
            {
                SetStatus("Certificate pin is ready. Click Test and Save Device to save this device and pin.", StatusKind.Success);
            }
        }
        catch (Exception exception)
        {
            SetStatus($"Could not read the device HTTPS certificate: {ExceptionSummary.Describe(exception)}", StatusKind.Error);
        }
    }

    private async Task AddDeviceAsync()
    {
        var device = ReadDevice();
        if (string.IsNullOrWhiteSpace(device.Host) ||
            string.IsNullOrWhiteSpace(device.Username) ||
            string.IsNullOrWhiteSpace(device.Password))
        {
            SetStatus("Device not saved: host, username and password are required.", StatusKind.Warning);
            return;
        }

        SetStatus("Testing Hikvision connection before saving...", StatusKind.Info);
        try
        {
            var zone = FindTimeZone(_configuration.ErpNext.TimeZoneId);
            var client = new HikvisionClient(new HttpClientFactoryStub(), zone);
            var info = await client.GetDeviceInfoAsync(device, CancellationToken.None);

            var existing = _configuration.Devices.FirstOrDefault(x =>
                x.Host.Equals(device.Host, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
                _configuration.Devices.Add(device);
            else
            {
                existing.Name = string.IsNullOrWhiteSpace(device.Name) ? device.Host : device.Name;
                existing.Username = device.Username;
                existing.Password = device.Password;
                existing.Enabled = true;
                existing.TimeZoneId = device.TimeZoneId;
                existing.PictureRetrievalMethod = device.PictureRetrievalMethod;
                existing.SdkPort = device.SdkPort;
                existing.TrustedHttpsCertificateSha256 = device.TrustedHttpsCertificateSha256;
            }

            await SaveConfigurationAsync(false);
            RefreshDeviceList();
            RebuildEngine();
            SetStatus($"CONNECTED AND SAVED - {device.Host}: {info.Model} ({info.SerialNumber})",
                StatusKind.Success);
        }
        catch (Exception exception)
        {
            SetStatus($"NOT SAVED - Connection failed: {exception.Message}", StatusKind.Error);
        }
    }

    private DeviceConfiguration ReadDevice() => new()
    {
        Name = _deviceName.Text.Trim(),
        Host = _deviceHost.Text.Trim(),
        Username = _deviceUser.Text.Trim(),
        Password = _devicePassword.Text,
        TimeZoneId = _deviceTimeZone.Text.Trim(),
        PictureRetrievalMethod = (PictureRetrievalMethod)Math.Clamp(_pictureMethod.SelectedIndex, 0, 4),
        SdkPort = (int)_sdkPort.Value,
        TrustedHttpsCertificateSha256 = _httpsCertificatePin.Text.Trim()
    };

    private async Task TestErpAsync()
    {
        SetStatus("Testing ERPNext connection...", StatusKind.Info);
        try
        {
            ReadErpIntoConfiguration();
            var erp = new ErpNextClient(new HttpClient());
            var ok = await erp.PingAsync(_configuration.ErpNext, CancellationToken.None);
            SetStatus(ok
                ? "ERPNext connected successfully."
                : "ERPNext authentication failed. Check base URL, API Key and API Secret.",
                ok ? StatusKind.Success : StatusKind.Error);
        }
        catch (Exception exception)
        {
            SetStatus($"ERPNext connection failed: {exception.Message}", StatusKind.Error);
        }
    }

    private async Task TestGeolocationAsync()
    {
        SetStatus("Testing public-IP geolocation...", StatusKind.Info);
        try
        {
            ReadErpIntoConfiguration();
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var result = await new GeolocationService(http).ResolveAsync(
                _configuration.ErpNext.Latitude,
                _configuration.ErpNext.Longitude,
                CancellationToken.None);
            _latitude.Text = result.Latitude.ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            _longitude.Text = result.Longitude.ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            SetStatus($"Geolocation resolved from {result.Source}: " +
                      $"{result.Latitude}, {result.Longitude}",
                StatusKind.Success);
        }
        catch (Exception exception)
        {
            SetStatus($"Geolocation test failed: {exception.Message}", StatusKind.Error);
        }
    }

    private async Task SaveConfigurationAsync(bool showStatus = true)
    {
        if (_configurationStore is null)
            return;
        try
        {
            ReadErpIntoConfiguration();
            _configuration.SyncIntervalMinutes = (int)_interval.Value;
            _configuration.UseFirstInLastOut = _useFirstInLastOut.Checked;
            _configuration.CaptureEventPictures = _captureEventPictures.Checked;
            _configuration.ErpNext.MachineUnknownSite = _unknownEnabled.Checked
                ? _erpUrl.Text.Trim().TrimEnd('/') : "";
            await _configurationStore.SaveAsync(_configuration, CancellationToken.None);
            RefreshDeviceList();
            RebuildEngine();
            if (showStatus)
                SetStatus("Configuration saved successfully.", StatusKind.Success);
        }
        catch (Exception exception)
        {
            SetStatus($"Configuration could not be saved: {exception.Message}", StatusKind.Error);
        }
    }

    private async Task TransferUnknownAsync(bool probe, long? selected = null)
    {
        if (_unknownRunning) return;
        _unknownRunning = true;
        try
        {
            var snapshot = System.Text.Json.JsonSerializer.Deserialize<AppConfiguration>(
                System.Text.Json.JsonSerializer.Serialize(_configuration))!;
            if (snapshot.ErpNext.BaseUrl != _erpUrl.Text.Trim() || (!probe && !_unknownEnabled.Checked))
            {
                _unknownStatus.Text = "Check ERPNext settings and save configuration first.";
                return;
            }
            _unknownStatus.Text = "Checking Machine Unkown...";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var http = new HttpClient();
            var client = new ErpNextClient(http);
            var hik = new HikvisionClient(new HttpClientFactoryStub(), FindTimeZone(snapshot.ErpNext.TimeZoneId));
            _unknownStatus.Text = await client.SendUnknownAsync(snapshot, _queue, hik, probe, timeout.Token, selected);
        }
        catch (Exception ex)
        {
            _unknownStatus.Text = "Machine Unkown transfer paused. Events retained locally. " + ex.Message;
        }
        finally { _unknownRunning = false; }
    }

    private async Task SyncNowAsync()
    {
        if (_engine is null || _syncRunning)
            return;
        BeginSyncDisplay();
        SetStatus("Synchronizing devices and ERPNext queue...", StatusKind.Info);
        var progress = new Progress<SyncProgress>(ReportLiveProgress);
        try
        {
            var result = await _engine.SynchronizeAsync(
                _configuration,
                CancellationToken.None,
                progress: progress);
            var kind = result.Failed > 0 ? StatusKind.Warning : StatusKind.Success;
            SetStatus($"SYNC COMPLETE - Retrieved {result.Retrieved}, queued {result.Queued}, " +
                      $"submitted {result.Submitted}, ERPNext failed {result.Failed}, " +
                      $"picture retries failed {result.PictureFailures}.", kind);
            await RefreshStatusAsync(result);
            if (_unknownEnabled.Checked) await TransferUnknownAsync(false);
        }
        catch (Exception exception)
        {
            SetStatus($"Synchronization failed: {exception.Message}", StatusKind.Error);
        }
        finally
        {
            EndSyncDisplay();
            await RefreshQueueTablesAsync();
        }
    }

    private async Task RetryFailedAsync()
    {
        if (_queue is null)
            return;
        SetStatus("Resetting failed and blocked attendance events for manual retry...", StatusKind.Info);
        await _queue.RetryFailedAsync(CancellationToken.None);
        SetStatus("Failed / blocked events queued for retry. Running sync now...", StatusKind.Success);
        await SyncNowAsync();
    }

    private async Task RetryFailedPicturesAsync()
    {
        if (_queue is null) return;
        SetStatus("Resetting failed image attempts and retrying original Hikvision event pictures...", StatusKind.Info);
        await _queue.RetryFailedPicturesAsync(CancellationToken.None);
        await SyncNowAsync();
    }

    private async Task RetrySelectedImageAsync()
    {
        if (_queue is null || _errorGrid.CurrentRow is null || !_errorGrid.Columns.Contains("id"))
        {
            SetStatus("Select an event row first.", StatusKind.Warning);
            return;
        }
        var id = Convert.ToInt64(_errorGrid.CurrentRow.Cells["id"].Value);
        var isBlocked = _errorGrid.CurrentRow.Cells["state"].Value?.ToString()=="blocked";
        var queued = await _queue.GetByIdAsync(id, CancellationToken.None);
        if (queued is null) { SetStatus("Selected queue event no longer exists.", StatusKind.Error); return; }
        if (isBlocked && !queued.CheckinSent)
        {
            if (_unknownRunning || _syncRunning)
            {
                SetStatus("Wait for the current sync to finish.", StatusKind.Warning);
                return;
            }
            await TransferUnknownAsync(false,id);
            await RefreshQueueTablesAsync();
            SetStatus(_unknownStatus.Text, StatusKind.Info);
            return;
        }
        if (!queued.CheckinSent || string.IsNullOrWhiteSpace(queued.ERPNextCheckinName))
        {
            SetStatus("This event has no confirmed ERPNext Employee Checkin. Sync the attendance first.", StatusKind.Warning);
            return;
        }
        if (queued.AttachmentSent)
        {
            SetStatus("This event already has a verified image attachment.", StatusKind.Info);
            return;
        }
        var device = _configuration.Devices.FirstOrDefault(x => x.Enabled &&
            string.Equals(x.Host, queued.Attendance.DeviceId, StringComparison.OrdinalIgnoreCase));
        if (device is null) { SetStatus("The saved Hikvision device for this event is disabled or missing.", StatusKind.Error); return; }

        SetStatus($"Retrying the selected Hikvision image for {queued.ERPNextCheckinName}...", StatusKind.Info);
        var imageReceived = queued.Attendance.PictureData is { Length: > 0 };
        try
        {
            var attendance = queued.Attendance;
            if (attendance.PictureData is not { Length: > 0 })
            {
                var hikvision = new HikvisionClient(new HttpClientFactoryStub(),
                    FindTimeZone(_configuration.ErpNext.TimeZoneId), _configuration.ApiTimeoutSeconds);
                IReadOnlyList<AttendanceEvent> candidates;
                if (attendance.EventSerialNumber is { } serial)
                    candidates = await hikvision.GetAttendanceBySerialAsync(device, serial, CancellationToken.None);
                else
                    candidates = await hikvision.GetAttendanceAsync(device, attendance.Timestamp.AddSeconds(-2),
                        attendance.Timestamp.AddSeconds(2), CancellationToken.None);
                var matches = candidates.Where(candidate => candidate.EmployeeNumber == attendance.EmployeeNumber &&
                    (attendance.EventSerialNumber is null || candidate.EventSerialNumber == attendance.EventSerialNumber) &&
                    Math.Abs((candidate.Timestamp - attendance.Timestamp).TotalSeconds) <= 2).ToArray();
                if (matches.Length != 1 || string.IsNullOrWhiteSpace(matches[0].PictureUrl))
                    throw new InvalidOperationException(matches.Length > 1
                        ? "The device returned multiple records for this event; refusing an ambiguous image."
                        : "The device no longer returns this exact event with a picture URL.");
                attendance = matches[0];
                var picture = await hikvision.GetEventPictureAsync(device, attendance, CancellationToken.None);
                if (picture is null || !ImageValidator.Validate(picture, out var mimeType))
                    throw new InvalidDataException("The device did not return a valid image for this event.");
                var extension = mimeType == "image/png" ? "png" : "jpg";
                var fileName = $"hikvision-{attendance.Timestamp:yyyyMMdd-HHmmss}.{extension}";
                await _queue.SavePictureAsync(id, picture, mimeType, fileName, CancellationToken.None);
                attendance = attendance with { PictureData = picture, PictureMimeType = mimeType, PictureFileName = fileName };
                imageReceived = true;
            }

            ReadErpIntoConfiguration();
            var erpNext = new ErpNextClient(new HttpClient { Timeout = TimeSpan.FromSeconds(_configuration.ApiTimeoutSeconds) });
            var employee = await erpNext.GetEmployeeByAttendanceIdAsync(_configuration.ErpNext,
                attendance.EmployeeNumber, CancellationToken.None);
            if (employee is null) throw new InvalidOperationException($"No active ERPNext employee matches attendance_device_id '{attendance.EmployeeNumber}'.");
            var upload = await erpNext.AttachPictureToExistingCheckinAsync(_configuration.ErpNext,
                attendance, employee, queued.ERPNextCheckinName, CancellationToken.None);
            if (!upload.Success) throw new InvalidOperationException(upload.Error ?? "ERPNext did not verify the attachment.");
            await _queue.MarkCheckinAndAttachmentAsync(id, queued.ERPNextCheckinName,
                true, CancellationToken.None);
            SetStatus($"Image attached to existing ERPNext checkin {queued.ERPNextCheckinName}. No checkin was created.", StatusKind.Success);
        }
        catch (Exception exception)
        {
            if (imageReceived)
                await _queue.MarkCheckinAndAttachmentAsync(id, queued.ERPNextCheckinName, false,
                    CancellationToken.None, ExceptionSummary.Describe(exception));
            else
                await _queue.MarkPictureAttemptAsync(id, ExceptionSummary.Describe(exception), CancellationToken.None);
            SetStatus($"Selected image retry failed: {ExceptionSummary.Describe(exception)}", StatusKind.Error);
        }
        finally { await RefreshQueueTablesAsync(); }
    }

    private async Task PreviewEventImageAsync()
    {
        if (_queue is null || _errorGrid.CurrentRow is null || !_errorGrid.Columns.Contains("id"))
        {
            SetStatus("Select an attendance event first.", StatusKind.Warning);
            return;
        }
        var id = Convert.ToInt64(_errorGrid.CurrentRow.Cells["id"].Value);
        var bytes = await _queue.GetPictureDataAsync(id, CancellationToken.None);
        if (bytes is null)
        {
            SetStatus("This event does not have a locally stored image.", StatusKind.Warning);
            return;
        }
        try
        {
            using var stream = new MemoryStream(bytes);
            using var decoded = Image.FromStream(stream);
            var picture = new PictureBox { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, Image = decoded };
            using var preview = new Form
            {
                Text = "Hikvision Event Image",
                StartPosition = FormStartPosition.CenterParent,
                Width = 850,
                Height = 650
            };
            preview.Controls.Add(picture);
            preview.ShowDialog(this);
            picture.Image = null;
        }
        catch (Exception exception)
        {
            SetStatus($"Could not preview event image: {exception.Message}", StatusKind.Error);
        }
    }

    private async Task TestEventPictureAsync()
    {
        QueuedAttendance? selectedEvent = null;
        if (_errorGrid.CurrentRow is not null && _errorGrid.Columns.Contains("id") &&
            long.TryParse(Convert.ToString(_errorGrid.CurrentRow.Cells["id"].Value), out var queueId))
            selectedEvent = await _queue.GetByIdAsync(queueId, CancellationToken.None);

        DeviceConfiguration? device = selectedEvent is not null
            ? _configuration.Devices.FirstOrDefault(x => string.Equals(x.Host, selectedEvent.Attendance.DeviceId, StringComparison.OrdinalIgnoreCase))
            : _deviceList.SelectedIndex >= 0 && _deviceList.SelectedIndex < _configuration.Devices.Count
                ? _configuration.Devices[_deviceList.SelectedIndex]
                : _configuration.Devices.Where(x => x.Enabled).Take(2).Count() == 1
                    ? _configuration.Devices.First(x => x.Enabled)
                    : ReadDevice();
        if (device is null || string.IsNullOrWhiteSpace(device.Host) || string.IsNullOrWhiteSpace(device.Username))
        {
            SetStatus("Select an event row, or select/enter a saved device on the Devices tab.", StatusKind.Warning);
            return;
        }
        if (device.PictureRetrievalMethod == PictureRetrievalMethod.HcNetSdk)
        {
            MessageBox.Show($"HCNetSDK test unavailable. Install the official Hikvision Windows SDK runtime first. Configured SDK port: {device.SdkPort}.",
                "Test Event Picture", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        SetStatus($"Testing event image retrieval from {device.Host}...", StatusKind.Info);
        try
        {
            var client = new HikvisionClient(new HttpClientFactoryStub(), FindTimeZone(device.TimeZoneId), _configuration.ApiTimeoutSeconds);
            AttendanceEvent? attendance = selectedEvent?.Attendance;
            if (attendance is null)
            {
                var end = DateTimeOffset.Now;
                var events = await client.GetAttendanceAsync(device, end.AddDays(-1), end, CancellationToken.None);
                attendance = events.OrderByDescending(x => x.Timestamp).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.PictureUrl));
            }
            if (attendance is null)
            {
                MessageBox.Show("No event with a pictureURL was found for the selected event or in the last 24 hours.",
                    "Test Event Picture", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            byte[]? image = null;
            string result;
            try
            {
                image = await client.GetEventPictureAsync(device, attendance, CancellationToken.None);
                result = image is null ? "No picture bytes returned." : "ISAPI picture download succeeded.";
            }
            catch (Exception error)
            {
                result = $"ISAPI picture download failed: {ExceptionSummary.Describe(error)}";
                if (error is HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound } && attendance.EventSerialNumber is { } serial)
                {
                    try
                    {
                        var refreshed = await client.GetAttendanceBySerialAsync(device, serial, CancellationToken.None);
                        var exact = refreshed.Where(x => x.EventSerialNumber == serial && x.EmployeeNumber == attendance.EmployeeNumber && x.Timestamp == attendance.Timestamp).ToArray();
                        if (exact.Length == 1 && !string.IsNullOrWhiteSpace(exact[0].PictureUrl))
                        {
                            image = await client.GetEventPictureAsync(device, exact[0], CancellationToken.None);
                            result += image is null ? " Serial refresh returned no image bytes." : " Serial refresh and picture download succeeded.";
                        }
                        else result += exact.Length == 0 ? " Serial refresh did not return the same event." : " Serial refresh was ambiguous.";
                    }
                    catch (Exception refreshError) { result += $" Serial refresh failed: {ExceptionSummary.Describe(refreshError)}"; }
                }
            }
            var detail = $"Device: {device.Host}\r\nEvent serial: {attendance.EventSerialNumber?.ToString() ?? "not supplied"}\r\nEmployee: {attendance.EmployeeNumber}\r\nTimestamp: {attendance.DeviceTimestamp?.ToString("O") ?? attendance.Timestamp.ToString("O")}\r\nPicture URL: {attendance.PictureUrl}\r\nMethod: {device.PictureRetrievalMethod}\r\nResult: {result}";
            if (image is not null && ImageValidator.Validate(image, out _))
            {
                using var stream = new MemoryStream(image);
                using var decoded = Image.FromStream(stream);
                detail += $"\r\nImage: {decoded.Width} x {decoded.Height}, {image.Length:N0} bytes";
                using var dialog = new Form { Text = "Test Event Picture", Width = 850, Height = 700, StartPosition = FormStartPosition.CenterParent };
                var layout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1 };
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 150));
                layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                layout.Controls.Add(new TextBox { Multiline = true, ReadOnly = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical, Text = detail }, 0, 0);
                layout.Controls.Add(new PictureBox { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, Image = new Bitmap(decoded) }, 0, 1);
                dialog.Controls.Add(layout);
                dialog.ShowDialog(this);
                SetStatus("Event picture test succeeded.", StatusKind.Success);
            }
            else
            {
                MessageBox.Show(detail, "Test Event Picture", MessageBoxButtons.OK, image is null ? MessageBoxIcon.Warning : MessageBoxIcon.Error);
                SetStatus(result, image is null ? StatusKind.Error : StatusKind.Warning);
            }
        }
        catch (Exception exception) { SetStatus($"Event picture test failed: {exception.Message}", StatusKind.Error); }
    }

    private async Task SyncRangeAsync()
    {
        if (_engine is null)
            return;
        if (_syncRunning)
        {
            SetStatus("A sync is already running. Please try the historical sync again when it finishes.",
                StatusKind.Warning);
            return;
        }
        var historyZone = FindTimeZone(_configuration.ErpNext.TimeZoneId);
        var from = new DateTimeOffset(_syncFrom.Value.Date,
            historyZone.GetUtcOffset(_syncFrom.Value.Date));
        var to = new DateTimeOffset(_syncTo.Value.Date.AddDays(1).AddTicks(-1),
            historyZone.GetUtcOffset(_syncTo.Value.Date.AddDays(1).AddTicks(-1)));

        if (to <= from)
        {
            SetStatus("Backfill failed: 'From date' must be before 'To date'.", StatusKind.Warning);
            return;
        }

        _configuration.SyncFromDate = _syncFrom.Value.Date;
        _configuration.SyncToDate = _syncTo.Value.Date;
        await SaveConfigurationAsync(false);
        BeginSyncDisplay();
        SetStatus($"Downloading Hikvision events from {_syncFrom.Value:d} to {_syncTo.Value:d}...", StatusKind.Info);
        var progress = new Progress<SyncProgress>(ReportLiveProgress);

        try
        {
            var result = await _engine.SynchronizeAsync(
                _configuration,
                CancellationToken.None,
                from,
                to,
                progress);
            await RefreshStatusAsync(result);
            if (_unknownEnabled.Checked) await TransferUnknownAsync(false);
            SetStatus($"BACKFILL COMPLETE - {_syncFrom.Value:d} to {_syncTo.Value:d}: " +
                      $"{result.Retrieved} received, {result.Queued} queued, " +
                      $"{result.Submitted} sent to ERPNext, {result.Failed} failed.",
                      result.Failed > 0 ? StatusKind.Warning : StatusKind.Success);
        }
        catch (Exception exception)
        {
            SetStatus($"Backfill failed: {exception.Message}", StatusKind.Error);
        }
        finally
        {
            EndSyncDisplay();
            await RefreshQueueTablesAsync();
        }
    }

    private void ReadErpIntoConfiguration()
    {
        _configuration.ErpNext.BaseUrl = _erpUrl.Text.Trim();
        _configuration.ErpNext.ApiKey = _apiKey.Text.Trim();
        _configuration.ErpNext.ApiSecret = _apiSecret.Text;
        _configuration.ErpNext.Latitude =
            decimal.TryParse(_latitude.Text, out var latitude) ? latitude : null;
        _configuration.ErpNext.Longitude =
            decimal.TryParse(_longitude.Text, out var longitude) ? longitude : null;
        _configuration.ErpNext.UseAutomaticGeolocation = _useIpGeolocation.Checked;
        _configuration.ErpNext.TimeZoneId = _erpTimeZone.Text.Trim();
        _configuration.ErpNext.ShiftStartHour = (int)_shiftStartHour.Value;
        _configuration.ErpNext.UseErpNextShiftAssignments = _useErpNextShifts.Checked;
        _configuration.ErpNext.FallbackShiftStartTime = _fallbackShiftStart.Value.TimeOfDay;
        _configuration.ErpNext.FallbackShiftEndTime = _fallbackShiftEnd.Value.TimeOfDay;
    }

    private void CopyConfiguration(AppConfiguration loaded)
    {
        _configuration.Devices = loaded.Devices;
        _configuration.ErpNext = loaded.ErpNext;
        _configuration.SyncIntervalMinutes = loaded.SyncIntervalMinutes;
        _configuration.LookbackDays = loaded.LookbackDays;
        _configuration.ApiTimeoutSeconds = loaded.ApiTimeoutSeconds;
        _configuration.TimeZoneId = loaded.TimeZoneId;
        _erpUrl.Text = _configuration.ErpNext.BaseUrl;
        _unknownEnabled.Checked = _erpUrl.Text.Length > 0 &&
            _configuration.ErpNext.MachineUnknownSite == _erpUrl.Text.TrimEnd('/');
        _apiKey.Text = _configuration.ErpNext.ApiKey;
        _apiSecret.Text = _configuration.ErpNext.ApiSecret;
        _latitude.Text = _configuration.ErpNext.Latitude?.ToString(
            System.Globalization.CultureInfo.InvariantCulture) ?? "";
        _longitude.Text = _configuration.ErpNext.Longitude?.ToString(
            System.Globalization.CultureInfo.InvariantCulture) ?? "";
        _useIpGeolocation.Checked = _configuration.ErpNext.UseAutomaticGeolocation;
        _erpTimeZone.Text = _configuration.ErpNext.TimeZoneId;
        _shiftStartHour.Value = Math.Clamp(
            _configuration.ErpNext.ShiftStartHour,
            0,
            23);
        _useErpNextShifts.Checked =
            _configuration.ErpNext.UseErpNextShiftAssignments;
        _fallbackShiftStart.Value = DateTime.Today.Add(
            _configuration.ErpNext.FallbackShiftStartTime);
        _fallbackShiftEnd.Value = DateTime.Today.Add(
            _configuration.ErpNext.FallbackShiftEndTime);
        _interval.Value = Math.Clamp(_configuration.SyncIntervalMinutes, 1, 1440);
        _useFirstInLastOut.Checked = _configuration.UseFirstInLastOut;
        _captureEventPictures.Checked = _configuration.CaptureEventPictures;
        _syncFrom.Value = _configuration.SyncFromDate?.Date
            ?? DateTime.Today.AddDays(-7);
        _syncTo.Value = _configuration.SyncToDate?.Date
            ?? DateTime.Today;
        RefreshDeviceList();
    }

    private void RefreshDeviceList()
    {
        _deviceList.BeginUpdate();
        _deviceList.Items.Clear();
        foreach (var device in _configuration.Devices)
        {
            var name = string.IsNullOrWhiteSpace(device.Name) ? device.Host : device.Name;
            _deviceList.Items.Add($"{name} - {device.Host} ({(device.Enabled ? "Enabled" : "Disabled")})");
        }
        _deviceList.EndUpdate();
    }

    private void RebuildEngine()
    {
        if (_queue is null)
            return;
        var zone = FindTimeZone(_configuration.ErpNext.TimeZoneId);
        var hikvision = new HikvisionClient(
            new HttpClientFactoryStub(),
            zone,
            _configuration.ApiTimeoutSeconds);
        var erpNext = new ErpNextClient(
            new HttpClient { Timeout = TimeSpan.FromSeconds(_configuration.ApiTimeoutSeconds) });
        _engine = new SynchronizationEngine(hikvision, erpNext, _queue);
    }

    private void ReportLiveProgress(SyncProgress progress)
    {
        var message = progress.Side == "Hikvision"
            ? $"Hikvision {progress.Target}: {progress.State}"
            : $"ERPNext {progress.Target}: {progress.State}";
        if (!string.IsNullOrWhiteSpace(progress.Detail))
            message += $" — {progress.Detail}";
        if (progress.Total > 0)
            message += $" ({progress.Current}/{progress.Total})";

        var kind = progress.State == "Failed"
            ? StatusKind.Error
            : progress.State == "Received" || progress.State == "Sent"
                ? StatusKind.Success
                : StatusKind.Info;
        SetStatus(message, kind);

        if (progress.Side == "Hikvision")
            _deviceStatus.Text = progress.State == "Failed"
                ? $"Hikvision {progress.Target}: Failed — {progress.Detail}"
                : $"Hikvision {progress.Target}: {progress.State}";
        else
            _erpStatus.Text = progress.Total > 0
                ? $"ERPNext: {progress.State} {progress.Current}/{progress.Total} — {progress.Detail}"
                : $"ERPNext: {progress.State} — {progress.Detail}";

        _processingStatus.Text = $"Sync is running — {progress.Side}: {progress.State}";
        var key = $"{progress.Side}|{progress.Target}";
        if (!_processingRows.TryGetValue(key, out var rowIndex) || rowIndex >= _processingGrid.Rows.Count)
        {
            rowIndex = _processingGrid.Rows.Add(progress.Side, progress.Target, progress.State, "", "");
            _processingRows[key] = rowIndex;
        }
        var row = _processingGrid.Rows[rowIndex];
        row.Cells["state"].Value = progress.State;
        row.Cells["progress"].Value = progress.Total > 0
            ? $"{progress.Current} / {progress.Total}"
            : "—";
        row.Cells["detail"].Value = progress.Detail ?? "";
        if (progress.State == "Failed")
            row.DefaultCellStyle.BackColor = Color.MistyRose;
        else if (progress.State is "Sent" or "Received")
            row.DefaultCellStyle.BackColor = Color.Honeydew;
    }

    private void BeginSyncDisplay()
    {
        _syncRunning = true;
        _syncButton.Enabled = false;
        _processingRows.Clear();
        _processingGrid.Rows.Clear();
        _processingStatus.Text = "Sync is starting…";
    }

    private void EndSyncDisplay()
    {
        _syncRunning = false;
        _syncButton.Enabled = true;
        _processingStatus.Text = "Sync finished. The last run is shown below; run Sync now to start another.";
    }

    private async Task RefreshStatusAsync(SyncResult result)
    {
        _deviceStatus.Text = $"Hikvision: {result.Retrieved} events received";
        _erpStatus.Text = $"ERPNext: {result.Submitted} submitted, {result.Failed} failed";

        if (_queue is not null)
        {
            await RefreshQueueTablesAsync();
        }

        _lastSyncStatus.Text =
            $"Last sync: {DateTime.Now:yyyy-MM-dd HH:mm:ss} — " +
            $"{result.Retrieved} received, {result.Submitted} sent";
    }

    private async Task RefreshQueueTablesAsync()
    {
        if (_queue is not null)
        {
            var pending = await _queue.CountPendingAsync(CancellationToken.None);
            var blocked = await _queue.CountBlockedAsync(CancellationToken.None);
            _queueStatus.Text = $"SQLite queue: {pending} waiting/retrying, {blocked} blocked";
            var generation = ++_refreshId;
            var zone = FindTimeZone(_configuration.ErpNext.TimeZoneId);
            var today = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow,zone).Date;
            var utc = TimeZoneInfo.ConvertTimeToUtc(today,zone);
            var records = await _queue.BrowseAsync(101,_eventPage*100,_eventView.SelectedIndex,utc,CancellationToken.None);
            var blockedRows = await _queue.BrowseAsync(100,0,6,utc,CancellationToken.None);
            if (generation != _refreshId) return;
            _nextPage.Enabled = records.Count>100;
            _previousPage.Enabled = _eventPage>0;
            _pageLabel.Text = $"Page {_eventPage+1} · {Math.Min(records.Count,100)} events";
            string LocalTime(AttendanceRecordStatus r) => TimeZoneInfo.ConvertTime(DateTimeOffset.Parse(r.TimestampUtc),zone).ToString("yyyy-MM-dd HH:mm:ss");
            _errorGrid.Columns.Clear();
            var idColumn = new DataGridViewTextBoxColumn { Name = "id", HeaderText = "ID", Visible = false };
            _errorGrid.Columns.Add(idColumn);
            _errorGrid.Columns.Add("employee", "Employee");
            _errorGrid.Columns.Add("person", "Machine person");
            _errorGrid.Columns.Add("serial", "Event serial");
            _errorGrid.Columns.Add("timestamp", "ERPNext time");
            _errorGrid.Columns.Add("device", "Device");
            _errorGrid.Columns.Add("picture", "Image received");
            _errorGrid.Columns.Add("picture_status", "Picture status");
            _errorGrid.Columns.Add("checkin", "ERPNext checkin");
            _errorGrid.Columns.Add("attachment", "Image sent");
            _errorGrid.Columns.Add("attachment_status", "Attachment status");
            _errorGrid.Columns.Add("checkin_name", "ERPNext name");
            _errorGrid.Columns.Add("state", "State");
            _errorGrid.Columns.Add("error", "Issue");
            _errorGrid.Rows.Clear();
            _blockedGrid.Rows.Clear();
            foreach (var record in records.Take(100))
            {
                var unknown = record.QueueStatus=="blocked" && record.UnknownTransfer.Length>0;
                _errorGrid.Rows.Add(
                    record.Id,
                    record.EmployeeNumber,
                    record.MachinePerson,
                    record.Serial,
                    LocalTime(record),
                    record.DeviceId,
                    record.PictureReceived ? "Yes" : "No",
                    record.PictureStatus,
                    record.CheckinSent ? "Sent" : "Not sent",
                    record.PictureReceived
                        ? (unknown ? record.UnknownImage : record.AttachmentSent) ? "Sent" : "Pending / failed"
                        : "Not applicable",
                    unknown && record.UnknownImage ? "Verified" : record.AttachmentStatus,
                    unknown ? record.UnknownTransfer : record.ERPNextCheckinName ?? "",
                    record.QueueStatus,
                    string.Join(" | ", new[] { record.Error, record.PictureError, record.AttachmentError }
                        .Where(x => !string.IsNullOrWhiteSpace(x))));
            }
            foreach (var record in blockedRows)
            {
                _blockedGrid.Rows.Add(
                    record.EmployeeNumber,
                    record.MachinePerson,
                    record.Serial,
                    record.UnknownImage ? "Verified" : record.PictureStatus,
                    LocalTime(record),
                    record.DeviceId,
                    record.UnknownTransfer,
                    string.Join(" | ", new[] { record.Error, record.PictureError, record.AttachmentError }
                        .Where(x => !string.IsNullOrWhiteSpace(x))));
            }
        }
    }

    private static TimeZoneInfo FindTimeZone(string timezoneId)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timezoneId);
        }
        catch
        {
            return OperatingSystem.IsWindows()
                ? TimeZoneInfo.FindSystemTimeZoneById("Pakistan Standard Time")
                : TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");
        }
    }

    private void SetStatus(string message, StatusKind kind)
    {
        _status.Text = message;
        _connectionIndicator.Text = kind switch
        {
            StatusKind.Success => $"● {message}",
            StatusKind.Error => $"● {message}",
            StatusKind.Warning => $"● {message}",
            _ => $"● {message}"
        };
        _connectionIndicator.ForeColor = kind switch
        {
            StatusKind.Success => Color.FromArgb(22, 163, 74),
            StatusKind.Error => Color.FromArgb(220, 38, 38),
            StatusKind.Warning => Color.FromArgb(180, 83, 9),
            _ => Color.FromArgb(71, 85, 105)
        };
        _tray.Text = GetTrayText(message);
    }

    private static string GetTrayText(string message)
    {
        const int maxLength = 127;
        var compact = message.Replace("\r", " ").Replace("\n", " ");
        while (compact.Contains("  ", StringComparison.Ordinal))
            compact = compact.Replace("  ", " ");
        return compact.Length <= maxLength
            ? compact
            : compact[..(maxLength - 3)] + "...";
    }

    private void ShowWindow()
    {
        Show();
        ShowInTaskbar = true;
        WindowState = FormWindowState.Normal;
        Activate();
    }

    private void HideWindow()
    {
        Hide();
        ShowInTaskbar = false;
    }

    private void ExitApplication()
    {
        _tray.Visible = false;
        Application.Exit();
    }

    private void MainForm_FormClosing(object? sender, FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            HideWindow();
            _status.Text = "Running in system tray.";
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _tray.Dispose();
        base.Dispose(disposing);
    }
}
