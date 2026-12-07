using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.VisualBasic.FileIO;

sealed class ReportActions(string root, string reports, DropboxScan dropbox)
{
    const StringComparison IgnoreCase = StringComparison.OrdinalIgnoreCase;
    const double GiB = 1024 * 1024 * 1024;
    const string Missing = "It is not there anymore.";
    static readonly object actionGate = new();
    static Process? startedScan;
    readonly string actionLog = Path.Combine(reports, "actions.log");
    DateTime dataTime;
    JsonElement data;

    public object Invoke(string action, string body = "")
    {
        try
        {
            if (action == "appinfo") return App.Info();
            if (action == "ping") return new { ok = true };
            if (action == "status") return new { ok = true, scanning = IsScanning(), generated = Generated() };

            var args = body.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(body);
            if (action.StartsWith("dropbox/", StringComparison.Ordinal))
                return dropbox.Invoke(action[8..], args);
            // Match the old listener's ordering across requests, even if the report window is reopened.
            lock (actionGate)
            {
                string path = Value(args, "path");
                return action switch
                {
                    "setupnightly" => App.SetupNightly(notificationsOnly: false),
                    "setupnotifications" => App.SetupNightly(notificationsOnly: true),
                    "checkupdate" => App.CheckUpdate(),
                    "actionlog" => OpenActionLog(),
                    "scan" => Scan(Value(args, "drive")),
                    "open" => Explorer(path, select: true),
                    "browse" => Explorer(path, select: false),
                    "recycle" or "delete" or "move" => ActOnItem(action, path, args),
                    "clean" => Clean(path, Number(args, "days")),
                    "emptybin" => EmptyBin(Value(args, "drive")),
                    "uninstall" => Uninstall(Number(args, "id")),
                    "tool" => Tool(Value(args, "name")),
                    _ => Error($"Unknown action {action}")
                };
            }
        }
        catch (Exception ex)
        {
            return Error(ex.Message);
        }
    }

    public string? GetBlocked(string path)
    {
        string full;
        try { full = Path.GetFullPath(path).TrimEnd('\\'); }
        catch (Exception) { return "Invalid path"; }

        if (Regex.IsMatch(full, @"^[A-Za-z]:$")) return "Refusing to touch a whole drive.";
        string windows = Env("windir"), profile = Env("USERPROFILE");
        string[] core =
        [
            windows, windows + @"\System32", Env("ProgramFiles"), Env("ProgramFiles(x86)"),
            Env("ProgramData"), Env("SystemDrive") + @"\Users", profile, Env("APPDATA"), Env("LOCALAPPDATA"),
            profile + @"\AppData", profile + @"\Documents", profile + @"\Desktop", profile + @"\Pictures",
            profile + @"\Videos", profile + @"\Music", profile + @"\Downloads", windows + @"\WinSxS",
            windows + @"\Installer"
        ];
        if (core.Any(folder => folder.Length > 0 && full.Equals(folder.TrimEnd('\\'), IgnoreCase)))
            return "That's a core Windows or user folder. Pick something inside it instead.";

        if (full.StartsWith(windows + "\\", IgnoreCase))
        {
            string[] allowed = [@"Temp", @"SoftwareDistribution\Download", "Minidump", "LiveKernelReports", "MEMORY.DMP", "Prefetch"];
            if (!allowed.Any(folder => AtOrInside(full, windows + "\\" + folder)))
                return "Windows system folder. Use Disk Cleanup instead.";
        }

        if (Regex.IsMatch(full, @"\\(System Volume Information|\$Recycle\.Bin)(\\|$)", RegexOptions.IgnoreCase))
            return "Protected system area.";
        if (Regex.IsMatch(full, @"^[A-Za-z]:\\(pagefile|hiberfil|swapfile)\.sys$", RegexOptions.IgnoreCase))
            return "System file. Change it in Windows settings.";
        if (full.StartsWith(root.TrimEnd('\\'), IgnoreCase)) return "That's Dumpé itself.";
        return null;
    }

    static bool AtOrInside(string path, string folder) =>
        path.Equals(folder, IgnoreCase) || path.StartsWith(folder + "\\", IgnoreCase);

    object ActOnItem(string action, string path, JsonElement args)
    {
        bool isDirectory = Directory.Exists(path);
        if (!isDirectory && !File.Exists(path)) return Error(Missing);
        if (GetBlocked(path) is { } reason) return Error(reason);

        switch (action)
        {
            case "recycle":
                if (isDirectory)
                    FileSystem.DeleteDirectory(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                else
                    FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                Log($"RECYCLED  {path}");
                return new { ok = true };

            case "delete":
                var item = Item(path, isDirectory);
                long before = Measure(item);
                int failed = 0;
                DeleteTree(item, ref failed);
                long freed = before - Measure(Item(path, isDirectory));
                Log($"DELETED   {path}  ({freed / GiB:N1} GB freed, {failed} errors)");
                return new { ok = true, freed, failed };

            default:
                string dest = Environment.ExpandEnvironmentVariables(Value(args, "dest"));
                if (!Regex.IsMatch(dest, @"^[A-Za-z]:\\"))
                    return Error(@"Pick a full destination like D:\Moved");
                if (dest.StartsWith(path, IgnoreCase))
                    return Error("Destination is inside the source.");
                var start = PowerShell("lib\\Move-Item.ps1");
                foreach (string arg in new[] { "-Source", path, "-Destination", dest, "-Log", actionLog })
                    start.ArgumentList.Add(arg);
                if (isDirectory && Property(args, "link").ValueKind == JsonValueKind.True)
                    start.ArgumentList.Add("-LeaveLink");
                Launch(start);
                return new { ok = true };
        }
    }

    object Clean(string path, int days)
    {
        if (!Rows("temps").Any(row => Value(row, "action").Equals("clean", IgnoreCase) &&
                                     Value(row, "path").Equals(path, IgnoreCase)))
            return Error("Clean only works on the temp/cache folders in the list.");
        if (!Directory.Exists(path)) return new { ok = true, freed = 0L, failed = 0 };

        DateTime cutoff = DateTime.UtcNow.AddDays(-(double)days);
        long freed = 0;
        int failed = 0;
        CleanTree(new DirectoryInfo(path), cutoff, ref freed, ref failed);
        Log($"CLEANED   {path}  ({freed / GiB:N2} GB freed, {failed} in use)");
        return new { ok = true, freed, failed };
    }

    static void CleanTree(DirectoryInfo folder, DateTime cutoff, ref long freed, ref int failed)
    {
        foreach (var child in Children(folder))
        {
            if (child is DirectoryInfo directory)
            {
                if (IsLink(directory)) continue;
                CleanTree(directory, cutoff, ref freed, ref failed);
                // Nonempty or inaccessible directories are left alone.
                try { directory.Delete(); }
                catch (Exception ex) when (IsFileError(ex)) { }
            }
            else
            {
                var file = (FileInfo)child;
                try
                {
                    if (file.LastWriteTimeUtc >= cutoff) continue;
                    long size = file.Length;
                    DeleteItem(file);
                    freed += size;
                }
                catch (Exception ex) when (IsFileError(ex)) { failed++; }
            }
        }
    }

    static void DeleteTree(FileSystemInfo item, ref int failed)
    {
        foreach (var child in Children(item)) DeleteTree(child, ref failed);
        try { DeleteItem(item); }
        catch (Exception ex) when (IsFileError(ex)) { failed++; }
    }

    static void DeleteItem(FileSystemInfo item)
    {
        var attributes = item.Attributes;
        if (attributes != (FileAttributes)(-1) && attributes.HasFlag(FileAttributes.ReadOnly) && !IsLink(item))
            item.Attributes = attributes & ~FileAttributes.ReadOnly;
        item.Delete();
    }

    static long Measure(FileSystemInfo item)
    {
        try
        {
            if (item is FileInfo file) return file.Exists ? file.Length : 0;
            return Children(item).Sum(Measure);
        }
        catch (Exception ex) when (IsFileError(ex)) { return 0; }
    }

    static FileSystemInfo[] Children(FileSystemInfo item)
    {
        // Never walk into junctions or directory symlinks when measuring or removing files.
        try
        {
            if (item is DirectoryInfo folder && !IsLink(folder))
                return folder.GetFileSystemInfos();
        }
        catch (Exception ex) when (IsFileError(ex)) { }
        return [];
    }

    static bool IsLink(FileSystemInfo item) => item.Attributes.HasFlag(FileAttributes.ReparsePoint);
    static bool IsFileError(Exception ex) => ex is IOException or UnauthorizedAccessException;
    static FileSystemInfo Item(string path, bool isDirectory) =>
        isDirectory ? new DirectoryInfo(path) : new FileInfo(path);

    JsonElement.ArrayEnumerator Rows(string key)
    {
        string path = Path.Combine(reports, "latest.json");
        var time = File.GetLastWriteTimeUtc(path);
        if (data.ValueKind == JsonValueKind.Undefined || time != dataTime)
        {
            data = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(path));
            dataTime = time;
        }
        var rows = Property(data, key);
        return rows.ValueKind == JsonValueKind.Array ? rows.EnumerateArray() : default;
    }

    object Uninstall(int id)
    {
        foreach (var program in Rows("programs"))
        {
            if (Number(program, "id") != id) continue;
            string command = Value(program, "uninstall");
            if (command.Length == 0) break;
            Log($"UNINSTALL {Value(program, "name")}  ->  {command}");
            Launch(new("cmd.exe", $"/c \"{command}\"") { UseShellExecute = true });
            return new { ok = true };
        }
        return Error("No uninstaller registered.");
    }

    object OpenActionLog()
    {
        if (!File.Exists(actionLog)) return new { ok = true, message = "Nothing moved or deleted yet." };
        using var process = Process.Start(new ProcessStartInfo("notepad.exe") { ArgumentList = { actionLog } });
        return new { ok = true };
    }

    public void StartAllDrives() => Invoke("scan");

    object Scan(string drive)
    {
        if (IsScanning()) return Error("A scan is already running. Wait for it to finish.");
        startedScan?.Dispose();
        startedScan = null;

        var start = PowerShell("FilesScrubber.ps1", hidden: true);
        if (IsDrive(drive))
        {
            start.ArgumentList.Add("-Drives");
            start.ArgumentList.Add(drive[..1]);
        }
        startedScan = Process.Start(start);
        Log($"SCAN      {(drive.Length == 0 ? "all drives" : drive)}");
        return new { ok = true };
    }

    ProcessStartInfo PowerShell(string script, bool hidden = false)
    {
        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = !hidden,
            CreateNoWindow = hidden,
            WorkingDirectory = root,
            ArgumentList = { "-NoProfile", "-ExecutionPolicy", "Bypass" }
        };
        if (hidden)
        {
            start.ArgumentList.Add("-WindowStyle");
            start.ArgumentList.Add("Hidden");
        }
        start.ArgumentList.Add("-File");
        start.ArgumentList.Add(Path.Combine(root, script));
        return start;
    }

    public bool IsScanning()
    {
        try
        {
            if (Volatile.Read(ref startedScan) is { HasExited: false }) return true;
            string lockPath = Path.Combine(reports, "scan.lock");
            if (!int.TryParse(File.ReadAllText(lockPath).Trim(), out int pid) || pid <= 0)
                return DateTime.Now - File.GetLastWriteTime(lockPath) < TimeSpan.FromMinutes(2);
            using var process = Process.GetProcessById(pid);
            return process.ProcessName.StartsWith("powershell", IgnoreCase);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    string Generated()
    {
        try
        {
            foreach (string line in File.ReadLines(Path.Combine(reports, "status.txt")))
                if (line.StartsWith("generated=", IgnoreCase)) return line[10..];
        }
        catch (Exception ex) when (IsFileError(ex)) { }
        return "";
    }

    static object Explorer(string path, bool select)
    {
        path = path.Replace('/', '\\');
        if (!Directory.Exists(path) && (!select || !File.Exists(path)))
            return Error(select ? Missing : "That folder is not there anymore.");

        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        bool driveRoot = Regex.IsMatch(path, @"^[A-Za-z]:\\$");
        bool root = Path.GetPathRoot(path)?.TrimEnd('\\').Equals(path.TrimEnd('\\'), IgnoreCase) == true;
        string target = driveRoot ? path : $"\"{path}\"";
        AllowSetForegroundWindow(uint.MaxValue); // ASFW_ANY, including Explorer's existing shell process.
        Launch(new("explorer.exe", select && !root ? "/select," + target : target) { UseShellExecute = true });
        return new { ok = true };
    }

    object EmptyBin(string drive)
    {
        if (!IsDrive(drive)) return Error("Pick a drive.");
        string letter = drive[..1];
        const uint noConfirmation = 1, noProgress = 2, noSound = 4;
        SHEmptyRecycleBin(IntPtr.Zero, letter + ":\\", noConfirmation | noProgress | noSound);
        Log($"EMPTIED   Recycle Bin {letter}:");
        return new { ok = true };
    }

    static object Tool(string name)
    {
        ProcessStartInfo? start = name switch
        {
            "cleanmgr" => new("cleanmgr.exe", "/d " + Env("SystemDrive").TrimEnd(':')),
            "storagesense" => new("ms-settings:storagesense"),
            "apps" => new("ms-settings:appsfeatures"),
            "dism" => Elevated("Write-Host Cleaning up the Windows component store. This can take 10-30 minutes...; Dism.exe /Online /Cleanup-Image /StartComponentCleanup"),
            "hibernate" => Elevated("powercfg /h off; Write-Host Hibernation is off and hiberfil.sys was removed. Turn it back on any time with: powercfg /h on"),
            "restore" => new("SystemPropertiesProtection.exe"),
            _ => null
        };
        if (start is null) return Error("Unknown tool");
        start.UseShellExecute = true;
        Launch(start);
        return new { ok = true };
    }

    static ProcessStartInfo Elevated(string command) =>
        new("powershell.exe", "-NoExit -Command " + command) { Verb = "runas" };

    static void Launch(ProcessStartInfo start) => Process.Start(start)?.Dispose();
    void Log(string message) => File.AppendAllText(actionLog, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");

    static object Error(string error) => new { ok = false, error };
    static bool IsDrive(string drive) => Regex.IsMatch(drive, @"\A[A-Za-z]:?\z");
    static string Env(string name) => Environment.GetEnvironmentVariable(name) ?? "";
    static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;
    static string Value(JsonElement value, string name) => Property(value, name).ToString();
    static int Number(JsonElement value, string name) => int.TryParse(Value(value, name), out int number) ? number : 0;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool AllowSetForegroundWindow(uint processId);

    [DllImport("shell32.dll", EntryPoint = "SHEmptyRecycleBinW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int SHEmptyRecycleBin(IntPtr hwnd, string rootPath, uint flags);
}
