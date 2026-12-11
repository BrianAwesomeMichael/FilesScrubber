using System.Diagnostics;
using System.Drawing;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

sealed class ReportWindow : Form, IMessageFilter
{
    static readonly Color Night = Color.FromArgb(0x10, 0x18, 0x2F);
    readonly WebView2 view = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Night };
    readonly System.Windows.Forms.Timer waitForReport = new() { Interval = 1000 };
    readonly string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    readonly string root, reports, dataDir, latest, placementFile;
    readonly Icon? appIcon;
    readonly ReportActions actions;
    readonly Action<string> openExternal, log;
    FormWindowState lastState;
    readonly TableLayoutPanel startup = new() { Dock = DockStyle.Fill, BackColor = Night, ColumnCount = 1, RowCount = 3 };
    readonly Label startupMessage = new() { AutoSize = true, Anchor = AnchorStyles.None, TextAlign = ContentAlignment.MiddleCenter, Font = new Font("Segoe UI", 12f) };
    // Cream button, dark text: the form's navy would otherwise leave black text on dark blue.
    readonly Button startupAction = new()
    {
        AutoSize = true, Anchor = AnchorStyles.None, FlatStyle = FlatStyle.Flat, Padding = new Padding(10, 4, 10, 4),
        Margin = new Padding(0, 14, 0, 0), BackColor = Color.FromArgb(0xFF, 0xF0, 0xD0), ForeColor = Night,
        UseVisualStyleBackColor = false
    };
    readonly System.Windows.Forms.Timer loadTimeout = new() { Interval = 20000 };
    bool loadingReport;
    volatile bool minimized;
    long lastInput = Stopwatch.GetTimestamp();

    public bool IsMinimized => minimized;
    public bool IsIdle => minimized || Stopwatch.GetElapsedTime(Interlocked.Read(ref lastInput)) >= TimeSpan.FromMinutes(20);

    sealed record Placement(int X, int Y, int Width, int Height, bool Maximized);

    public ReportWindow(string root, string reports, ReportActions actions,
        Action<string> openExternal, Action<string> log, bool startMinimized)
    {
        this.root = root;
        this.reports = reports;
        this.actions = actions;
        this.openExternal = openExternal;
        this.log = log;
        dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Dumpe");
        placementFile = Path.Combine(dataDir, "window.json");
        latest = Path.Combine(reports, "latest.html");

        Text = "Dumpé";
        BackColor = Night;
        ForeColor = Color.FromArgb(0xFF, 0xF0, 0xD0);
        var iconPath = Path.Combine(root, "lib", "app.ico");
        if (File.Exists(iconPath)) Icon = appIcon = new Icon(iconPath);
        Size = new Size(1100, 750);
        StartPosition = FormStartPosition.CenterScreen;
        RestorePlacement();
        lastState = WindowState;
        Resize += (_, _) =>
        {
            minimized = WindowState == FormWindowState.Minimized;
            if (!minimized)
            {
                lastState = WindowState;
                MarkInput();
            }
        };
        if (startMinimized) WindowState = FormWindowState.Minimized;
        minimized = startMinimized;
        Application.AddMessageFilter(this);
        FormClosed += (_, _) => SavePlacement();
        Controls.Add(view);
        startup.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        startup.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        startup.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        var content = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, Anchor = AnchorStyles.None, WrapContents = false };
        content.Controls.Add(startupMessage);
        content.Controls.Add(startupAction);
        startup.Controls.Add(content, 0, 1);
        Controls.Add(startup);
        startup.BringToFront();
        startupAction.Click += (_, _) =>
        {
            if (File.Exists(latest)) { openExternal(latest); return; }
            actions.StartAllDrives();
            ShowScanStatus();
        };
        loadTimeout.Tick += (_, _) => ShowReportFailure("The embedded report did not load within 20 seconds.");
        waitForReport.Tick += async (_, _) =>
        {
            if (File.Exists(latest) && !actions.IsScanning())
            {
                waitForReport.Stop();
                await InitializeAsync();
            }
            else ShowScanStatus();
        };
        Shown += async (_, _) =>
        {
            if (File.Exists(latest)) await InitializeAsync();
            else
            {
                ShowScanStatus();
                waitForReport.Start();
            }
        };
    }

    public void BringForward()
    {
        if (WindowState == FormWindowState.Minimized) WindowState = lastState;
        Activate();
    }

    void MarkInput() => Interlocked.Exchange(ref lastInput, Stopwatch.GetTimestamp());

    public bool PreFilterMessage(ref Message message)
    {
        if ((message.Msg is >= 0x100 and <= 0x109 or >= 0x200 and <= 0x20E or >= 0xA0 and <= 0xAD) &&
            ((IsHandleCreated && message.HWnd == Handle) || Control.FromChildHandle(message.HWnd)?.FindForm() == this))
            MarkInput();
        return false;
    }

    async Task InitializeAsync()
    {
        loadingReport = true;
        startupMessage.Text = "Opening your disk report…";
        startupAction.Hide();
        loadTimeout.Start();
        try
        {
            var environment = await CoreWebView2Environment.CreateAsync(
                userDataFolder: Path.Combine(dataDir, "WebView2"));
            if (IsDisposed) return;
            await view.EnsureCoreWebView2Async(environment);
            if (IsDisposed) return;

            var web = view.CoreWebView2;
            web.Settings.AreDefaultContextMenusEnabled = false;
            web.Settings.IsStatusBarEnabled = false;
#if !DEBUG
            web.Settings.AreDevToolsEnabled = false;
#endif
            new Api(root, reports, token, actions).Register(web);
            using var script = new StreamReader(typeof(ReportWindow).Assembly.GetManifestResourceStream("DesktopSidebar.js")!);
            await web.AddScriptToExecuteOnDocumentCreatedAsync(await script.ReadToEndAsync());
            if (IsDisposed) return;
            web.NavigationStarting += (_, args) =>
            {

                if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) &&
                    Api.IsReportOrigin(uri) && uri.AbsolutePath == "/latest.html") return;
                args.Cancel = true;
                OpenExternal(args.Uri);
            };
            web.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                OpenExternal(args.Uri);
            };
            web.WebMessageReceived += (_, args) =>
            {
                if (args.WebMessageAsJson == "\"desktop-input\"" &&
                    Uri.TryCreate(args.Source, UriKind.Absolute, out var source) && Api.IsReportOrigin(source))
                    MarkInput();
            };
            web.NavigationCompleted += (_, args) =>
            {
                // Startup navigation may also complete for WebView2's initial blank document.
                if (!loadingReport || !Uri.TryCreate(web.Source, UriKind.Absolute, out var uri) ||
                    !Api.IsReportOrigin(uri) || uri.AbsolutePath != "/latest.html") return;
                if (!args.IsSuccess || args.HttpStatusCode >= 400)
                {
                    ShowReportFailure($"Navigation failed: {args.WebErrorStatus}, HTTP {args.HttpStatusCode}.");
                    return;
                }
                loadingReport = false;
                loadTimeout.Stop();
                startup.Hide();
            };
            web.ProcessFailed += (_, args) => ShowReportFailure($"WebView2 process failed: {args.ProcessFailedKind}.");
            if (loadingReport) web.Navigate(Api.Origin + "/latest.html?t=" + token);
        }
        catch (Exception ex)
        {
            if (!IsDisposed) ShowReportFailure(ex.Message);
        }
    }

    void ShowScanStatus()
    {
        bool scanning = actions.IsScanning();
        startupMessage.Text = scanning
            ? "Digging through your drives…\nThe report opens when the scan finishes."
            : "First disk scan\nScan your drives to see what is taking up space.";
        startupAction.Text = "Scan all drives";
        startupAction.Visible = !scanning;
    }

    void ShowReportFailure(string reason)
    {
        loadingReport = false;
        loadTimeout.Stop();
        log("Report window: " + reason);
        startupMessage.Text = "Dumpe couldn't open the embedded report.\nDetails are in %LOCALAPPDATA%\\Dumpe\\app.log.";
        startupAction.Text = "Open saved report in browser";
        startupAction.Visible = File.Exists(latest);
        startup.Show();
        startup.BringToFront();
    }

    void OpenExternal(string address)
    {
        if (Uri.TryCreate(address, UriKind.Absolute, out var uri) &&
            (uri.Scheme is "http" or "https" or "mailto") && !Api.IsReportOrigin(uri)) openExternal(address);
    }

    void RestorePlacement()
    {
        WindowState = FormWindowState.Maximized;
        try
        {
            var saved = JsonSerializer.Deserialize<Placement>(File.ReadAllText(placementFile));
            if (saved is null || saved.Width < 320 || saved.Height < 240) return;
            var bounds = new Rectangle(saved.X, saved.Y, saved.Width, saved.Height);
            var visible = Rectangle.Intersect(Screen.FromRectangle(bounds).WorkingArea, bounds);
            if (visible.Width < 100 || visible.Height < 80) return;
            StartPosition = FormStartPosition.Manual;
            WindowState = FormWindowState.Normal;
            Bounds = bounds;
            WindowState = saved.Maximized ? FormWindowState.Maximized : FormWindowState.Normal;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    void SavePlacement()
    {
        var bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        try
        {
            Directory.CreateDirectory(dataDir);
            File.WriteAllText(placementFile, JsonSerializer.Serialize(
                new Placement(bounds.X, bounds.Y, bounds.Width, bounds.Height, lastState == FormWindowState.Maximized)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log("Window position: " + ex.Message); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Application.RemoveMessageFilter(this);
            waitForReport.Dispose();
            loadTimeout.Dispose();
            appIcon?.Dispose();
        }
        base.Dispose(disposing);
    }
}
