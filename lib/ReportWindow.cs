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
    readonly Action startScan;
    readonly Func<bool> isScanning;
    readonly Action<string> openExternal, log;
    FormWindowState lastState;
    bool showingEmpty;
    volatile bool minimized;
    long lastInput = Stopwatch.GetTimestamp();

    public bool IsMinimized => minimized;
    public bool IsIdle => minimized || Stopwatch.GetElapsedTime(Interlocked.Read(ref lastInput)) >= TimeSpan.FromMinutes(20);

    sealed record Placement(int X, int Y, int Width, int Height, bool Maximized);

    public ReportWindow(string root, string reports, Action startScan, Func<bool> isScanning,
        Action<string> openExternal, Action<string> log, bool startMinimized)
    {
        this.root = root;
        this.reports = reports;
        this.startScan = startScan;
        this.isScanning = isScanning;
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
        waitForReport.Tick += (_, _) => { if (File.Exists(latest) && !isScanning()) LoadReport(); };
        Shown += async (_, _) => await InitializeAsync();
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
            new Api(root, reports, token).Register(web);
            using var script = new StreamReader(typeof(ReportWindow).Assembly.GetManifestResourceStream("DesktopSidebar.js")!);
            await web.AddScriptToExecuteOnDocumentCreatedAsync(await script.ReadToEndAsync());
            if (IsDisposed) return;
            web.NavigationStarting += (_, args) =>
            {
                if (showingEmpty && args.Uri == "about:blank") return;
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
                if (showingEmpty && args.Source == "about:blank" &&
                    args.WebMessageAsJson == JsonSerializer.Serialize(token)) startScan();
            };

            if (File.Exists(latest)) LoadReport();
            else ShowEmpty();
        }
        catch (Exception ex)
        {
            if (IsDisposed) return;
            log("Report window: " + ex.Message);
            waitForReport.Stop();
            view.Hide();
            Controls.Add(new Label
            {
                Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter,
                Text = "Couldn't open the report. See app.log."
            });
        }
    }

    void LoadReport()
    {
        waitForReport.Stop();
        showingEmpty = false;
        view.CoreWebView2.Navigate(Api.Origin + "/latest.html?t=" + token);
    }

    void ShowEmpty()
    {
        var template = File.ReadAllText(Path.Combine(root, "lib", "report.html"));
        int start = template.IndexOf("<style>", StringComparison.Ordinal) + "<style>".Length;
        string styles = template[start..template.IndexOf("</style>", start, StringComparison.Ordinal)];
        string artDir = Path.Combine(root, "lib", "dumpe");
        string art = Convert.ToBase64String(File.ReadAllBytes(Path.Combine(artDir, "sleeping.webp")));
        string font = Convert.ToBase64String(File.ReadAllBytes(Path.Combine(artDir, "fraunces-700.woff2")));
        showingEmpty = true;
        view.NavigateToString($$"""
            <!doctype html>
            <html lang="en">
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Dumpé</title>
            <style>
            {{styles}}
            @font-face{font-family:Fraunces;src:url(data:font/woff2;base64,{{font}});font-weight:700}
            body{min-height:100vh;display:grid;place-items:center;padding:24px}
            main.card{text-align:center;width:min(100%,440px);padding:32px}
            main h1{font:700 30px var(--serif)}
            main img{width:160px;max-width:100%}
            </style>
            <main class="card">
              <img alt="" src="data:image/webp;base64,{{art}}">
              <h1>Nothing dug up yet</h1>
              <button class="btn pri" onclick="window.chrome.webview.postMessage('{{token}}')">Scan all drives</button>
            </main>
            </html>
            """);
        waitForReport.Start();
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
            appIcon?.Dispose();
        }
        base.Dispose(disposing);
    }
}
