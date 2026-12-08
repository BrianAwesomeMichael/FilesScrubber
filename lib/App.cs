using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

static class App
{
    const string TaskName = "Dumpe Nightly Scan";
    const string NotificationTask = "Dumpe Nightly Notification";
    const string ActivationWindow = "FilesScrubberTray_activation";
    const string AppId = "Meditech.Dumpe";
    static readonly string Root = AppContext.BaseDirectory;
    static readonly string LocalData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    static readonly string DataDir = Path.Combine(LocalData, "Dumpe");
    static readonly string RestartFile = Path.Combine(DataDir, "update-window.json");
    static readonly string Version = typeof(App).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";
    static readonly object LogGate = new();
    static Meditech.Updates.AppUpdate? update;
    static string updatedVersion = "";

    sealed record UpdateWindow(string Version, bool Minimized);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr FindWindow(string? className, string windowName);

    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    static extern bool AllowSetForegroundWindow(uint processId);

    [STAThread]
    static void Main(string[] args)
    {
        // Keep the existing instance names so launches still reach the running copy across versions.
        using var mutex = new Mutex(true, "FilesScrubberTray_single", out bool created);
        using var activate = new EventWaitHandle(false, EventResetMode.AutoReset, "FilesScrubberTray_open");
        if (!created)
        {
            IntPtr handle = FindWindow(null, ActivationWindow);
            if (handle != IntPtr.Zero && GetWindowThreadProcessId(handle, out uint owner) != 0)
                AllowSetForegroundWindow(owner);
            activate.Set();
            return;
        }

        SetCurrentProcessExplicitAppUserModelID(AppId);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        var activation = new NativeWindow();
        activation.CreateHandle(new CreateParams { Caption = ActivationWindow });

        bool minimized = RestoreAfterUpdate(args);
        var reports = ResolveReports();
        using var dropbox = new DropboxScan(DataDir, OpenExternal, () => activate.Set());
        var actions = new ReportActions(Root, reports, dropbox);
        using var window = new ReportWindow(Root, reports, actions, OpenExternal, Log, minimized);
        using var activationTimer = new System.Windows.Forms.Timer { Interval = 150 };
        activationTimer.Tick += (_, _) => { if (activate.WaitOne(0)) window.BringForward(); };
        activationTimer.Start();
        window.Shown += (_, _) => StartUpdates(window, actions);
        try { Application.Run(window); }
        finally { activation.DestroyHandle(); }
    }

    static bool RestoreAfterUpdate(string[] args)
    {
        if (!args.Contains("/after-update", StringComparer.OrdinalIgnoreCase)) return false;
        try
        {
            // The previous version saves the window state before setup renames the app.
            string stateFile = File.Exists(RestartFile)
                ? RestartFile : Path.Combine(LocalData, "FilesScrubber", "update-window.json");
            var saved = JsonSerializer.Deserialize<UpdateWindow>(File.ReadAllText(stateFile));
            File.Delete(stateFile);
            if (saved is null) return false;
            if (saved.Version != Version) updatedVersion = Version;
            return saved.Minimized;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    static string ResolveReports()
    {
        try
        {
            using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "config.json")));
            if (config.RootElement.TryGetProperty("reportFolder", out var folder) &&
                folder.ValueKind == JsonValueKind.String && folder.GetString() is { Length: > 0 } path)
                return Environment.ExpandEnvironmentVariables(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return Path.Combine(Root, "Reports");
    }

    static void StartUpdates(ReportWindow window, ReportActions actions)
    {
        try
        {
            update = Meditech.Updates.AppUpdate.Start("Dumpe", Version,
                isIdle: () => window.IsIdle && !actions.IsScanning(),
                info: Log, warn: Log,
                exitApp: () =>
                {
                    try
                    {
                        Directory.CreateDirectory(DataDir);
                        File.WriteAllText(RestartFile, JsonSerializer.Serialize(new UpdateWindow(Version, window.IsMinimized)));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log(ex.Message); }

                    if (!window.IsDisposed) window.BeginInvoke(new Action(window.Close));
                },
                whenIdle: "when no scan is running and the window is minimized or idle for 20 minutes",
                updated: version => Volatile.Write(ref updatedVersion, version));
        }
        catch (Exception ex) { Log("Updates: couldn't start: " + ex.Message); }
    }

    public static object Info()
    {
        var (nextDig, notificationsReady) = NightlyStatus();
        return new
        {
            ok = true, nextDig, notificationsReady,
            version = Version,
            updateStatus = update?.Status.TrimEnd('.') ?? "Updates unavailable",
            updatedVersion = Volatile.Read(ref updatedVersion)
        };
    }

    public static object CheckUpdate()
    {
        if (update is null) return new { ok = false, error = "Updates unavailable." };
        update.CheckNow();
        return new { ok = true };
    }

    public static object SetupNightly(bool notificationsOnly)
    {
        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = true, WorkingDirectory = Root,
            ArgumentList = { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(Root, "Install-NightlyTask.ps1") }
        };
        if (notificationsOnly) start.ArgumentList.Add("-NotificationsOnly");
        using var process = Process.Start(start);
        return new { ok = true };
    }

    static (string NextDig, bool NotificationsReady) NightlyStatus()
    {
        try
        {
            var schedulerType = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
            dynamic scheduler = Activator.CreateInstance(schedulerType)!;
            scheduler.Connect();
            dynamic folder = scheduler.GetFolder("\\");
            dynamic scan = folder.GetTask(TaskName);
            if (!RunsHere(scan, "-Scheduled")) return ("", false);
            DateTime next = scan.NextRunTime;
            bool notificationsReady;
            try { notificationsReady = RunsHere(folder.GetTask(NotificationTask), "-NotifyOnly"); }
            catch (COMException) { notificationsReady = false; }
            string nextDig = next.Year >= 2000 ? next.ToString("ddd h:mm tt", CultureInfo.InvariantCulture) : "scheduled";
            return (nextDig, notificationsReady);
        }
        catch (Exception ex)
        {
            // No task yet (0x80070002 arrives as FileNotFoundException) just means the nightly scan is off.
            if (ex is not COMException && ex.HResult != unchecked((int)0x80070002)) Log("Nightly scan: " + ex.Message);
            return ("", false);
        }
    }

    static bool RunsHere(dynamic task, string mode)
    {
        if (!(bool)task.Enabled) return false;
        dynamic actions = task.Definition.Actions;
        foreach (dynamic action in actions)
        {
            if ((int)action.Type != 0) continue;
            string arguments = action.Arguments;
            var file = Regex.Match(arguments, @"(?:^|\s)-File\s+(?:""([^""]+)""|(\S+))\s+(.+)$", RegexOptions.IgnoreCase);
            if (!file.Success || !file.Groups[3].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                    .Contains(mode, StringComparer.OrdinalIgnoreCase)) continue;
            string script = file.Groups[1].Success ? file.Groups[1].Value : file.Groups[2].Value;
            if (Path.IsPathFullyQualified(script) && string.Equals(Path.GetFullPath(script),
                    Path.Combine(Root, "Dumpe.ps1"), StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    static void OpenExternal(string address)
    {
        try { using var process = Process.Start(new ProcessStartInfo(address) { UseShellExecute = true }); }
        catch (Exception ex) { Log("Couldn't open link: " + ex.Message); }
    }

    static void Log(string line)
    {
        lock (LogGate)
        {
            try
            {
                Directory.CreateDirectory(DataDir);
                File.AppendAllText(Path.Combine(DataDir, "app.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {line}{Environment.NewLine}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
