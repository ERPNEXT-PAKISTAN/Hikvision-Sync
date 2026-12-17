using HikvisionSync.Core;
using System.Net.Http;

namespace HikvisionSync.Windows;

public sealed class MainForm : Form
{
    private readonly AppConfiguration _configuration = new();
    private readonly WindowsDpapiCredentialStore _credentialStore = new();
    private readonly WindowsStartup _startup = new();
    private readonly System.Windows.Forms.Timer _timer = new();
    private readonly NotifyIcon _tray = new();
    private readonly TextBox _erpUrl = new();
    private readonly TextBox _apiKey = new();
    private readonly TextBox _apiSecret = new() { UseSystemPasswordChar = true };
    private readonly TextBox _deviceHost = new();
    private readonly TextBox _deviceName = new();
    private readonly TextBox _deviceUser = new();
    private readonly TextBox _devicePassword = new() { UseSystemPasswordChar = true };
    private readonly CheckBox _startupCheck = new();
    private readonly Label _status = new();
    private readonly NumericUpDown _interval = new() { Minimum = 1, Maximum = 1440, Value = 15 };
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

        _tray.Text = Text;
        _tray.Icon = SystemIcons.Application;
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
        var zone = TimeZoneInfo.FindSystemTimeZoneById(
            OperatingSystem.IsWindows() ? "Central European Standard Time" : "Europe/Berlin");
        var hikvision = new HikvisionClient(
            new HttpClientFactoryStub(),
            zone,
            _configuration.ApiTimeoutSeconds);
        var erpNext = new ErpNextClient(new HttpClient { Timeout = TimeSpan.FromSeconds(_configuration.ApiTimeoutSeconds) });
        _engine = new SynchronizationEngine(hikvision, erpNext, _queue);
        _startupCheck.Checked = _startup.IsEnabled();
        _timer.Interval = (int)_interval.Value * 60 * 1000;
        _timer.Start();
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
            RowCount = 6
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 35));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 65));
        AddField(panel, "Device name", _deviceName, 0);
        AddField(panel, "Device host / IP", _deviceHost, 1);
        AddField(panel, "Username", _deviceUser, 2);
        AddField(panel, "Password", _devicePassword, 3);
        var autoDetect = new Button { Text = "Auto-detect / Test", AutoSize = true };
        autoDetect.Click += async (_, _) => await TestDeviceAsync();
        panel.Controls.Add(autoDetect, 0, 4);
        var add = new Button { Text = "Add device", AutoSize = true };
        add.Click += async (_, _) => await AddDeviceAsync();
        panel.Controls.Add(add, 1, 4);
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
            RowCount = 5
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 35));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 65));
        AddField(panel, "ERPNext base URL", _erpUrl, 0);
        AddField(panel, "API Key", _apiKey, 1);
        AddField(panel, "API Secret", _apiSecret, 2);
        var test = new Button { Text = "Test ERPNext connection", AutoSize = true };
        test.Click += async (_, _) => await TestErpAsync();
        panel.Controls.Add(test, 1, 3);
        var save = new Button { Text = "Save configuration", AutoSize = true };
        save.Click += async (_, _) => await SaveConfigurationAsync();
        panel.Controls.Add(save, 1, 4);
        page.Controls.Add(panel);
        return page;
    }

    private TabPage BuildSchedulePage()
    {
        var page = new TabPage("Schedule");
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(20), RowCount = 4 };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 35));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 65));
        panel.Controls.Add(new Label { Text = "Sync interval (minutes)", AutoSize = true }, 0, 0);
        panel.Controls.Add(_interval, 1, 0);
        panel.Controls.Add(_startupCheck, 1, 1);
        panel.Controls.Add(new Label { Text = "Start automatically with Windows", AutoSize = true }, 0, 1);
        var save = new Button { Text = "Apply", AutoSize = true };
        save.Click += (_, _) =>
        {
            _startup.SetEnabled(_startupCheck.Checked);
            _timer.Interval = (int)_interval.Value * 60 * 1000;
            _status.Text = "Startup and schedule settings applied.";
        };
        panel.Controls.Add(save, 1, 2);
        page.Controls.Add(panel);
        return page;
    }

    private TabPage BuildStatusPage()
    {
        var page = new TabPage("Status");
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(20), RowCount = 3 };
        _status.Text = "Ready";
        _status.AutoSize = true;
        panel.Controls.Add(_status, 0, 0);
        var sync = new Button { Text = "Sync now", AutoSize = true };
        sync.Click += async (_, _) => await SyncNowAsync();
        panel.Controls.Add(sync, 0, 1);
        var quit = new Button { Text = "Exit application", AutoSize = true };
        quit.Click += (_, _) => ExitApplication();
        panel.Controls.Add(quit, 0, 2);
        page.Controls.Add(panel);
        return page;
    }

    private static void AddField(TableLayoutPanel panel, string label, Control control, int row)
    {
        panel.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left }, 0, row);
        control.Dock = DockStyle.Fill;
        panel.Controls.Add(control, 1, row);
    }

    private async Task TestDeviceAsync()
    {
        try
        {
            var device = ReadDevice();
            if (string.IsNullOrWhiteSpace(device.Host))
            {
                var discovered = await new HikvisionDiscovery().DiscoverAsync(CancellationToken.None);
                if (discovered.Count == 0)
                {
                    _status.Text = "No Hikvision device detected on the local network.";
                    return;
                }
                _deviceHost.Text = discovered[0];
                device = ReadDevice();
            }
            var zone = TimeZoneInfo.FindSystemTimeZoneById(
                OperatingSystem.IsWindows() ? "Central European Standard Time" : "Europe/Berlin");
            var client = new HikvisionClient(new HttpClientFactoryStub(), zone);
            var info = await client.GetDeviceInfoAsync(device, CancellationToken.None);
            _status.Text = $"Device connected: {info.Model} / {info.SerialNumber}";
        }
        catch (Exception exception)
        {
            _status.Text = $"Device test failed: {exception.Message}";
        }
    }

    private async Task AddDeviceAsync()
    {
        var device = ReadDevice();
        if (string.IsNullOrWhiteSpace(device.Host) || string.IsNullOrWhiteSpace(device.Username))
        {
            _status.Text = "Host and username are required.";
            return;
        }
        _configuration.Devices.Add(device);
        await SaveConfigurationAsync();
        _status.Text = $"Added device {device.Name}";
    }

    private DeviceConfiguration ReadDevice() => new()
    {
        Name = _deviceName.Text.Trim(),
        Host = _deviceHost.Text.Trim(),
        Username = _deviceUser.Text.Trim(),
        Password = _devicePassword.Text
    };

    private async Task TestErpAsync()
    {
        try
        {
            ReadErpIntoConfiguration();
            var erp = new ErpNextClient(new HttpClient());
            var ok = await erp.PingAsync(_configuration.ErpNext, CancellationToken.None);
            _status.Text = ok ? "ERPNext connection successful." : "ERPNext authentication failed.";
        }
        catch (Exception exception)
        {
            _status.Text = $"ERPNext test failed: {exception.Message}";
        }
    }

    private async Task SaveConfigurationAsync()
    {
        if (_configurationStore is null)
            return;
        ReadErpIntoConfiguration();
        _configuration.SyncIntervalMinutes = (int)_interval.Value;
        await _configurationStore.SaveAsync(_configuration, CancellationToken.None);
        _status.Text = "Configuration saved.";
    }

    private async Task SyncNowAsync()
    {
        if (_engine is null)
            return;
        try
        {
            var result = await _engine.SynchronizeAsync(_configuration, CancellationToken.None);
            _status.Text = $"Synced: {result.Retrieved} retrieved, {result.Queued} queued, " +
                           $"{result.Submitted} submitted, {result.Failed} failed.";
            _tray.Text = _status.Text;
        }
        catch (Exception exception)
        {
            _status.Text = $"Synchronization error: {exception.Message}";
        }
    }

    private void ReadErpIntoConfiguration()
    {
        _configuration.ErpNext.BaseUrl = _erpUrl.Text.Trim();
        _configuration.ErpNext.ApiKey = _apiKey.Text.Trim();
        _configuration.ErpNext.ApiSecret = _apiSecret.Text;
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
        _apiKey.Text = _configuration.ErpNext.ApiKey;
        _apiSecret.Text = _configuration.ErpNext.ApiSecret;
        _interval.Value = Math.Clamp(_configuration.SyncIntervalMinutes, 1, 1440);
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
