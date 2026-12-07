// FilesScrubber tray app. Compiled by Install-App.ps1 with the .NET Framework C# compiler (C# 5).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

static class App
{
    const string TaskName = "FilesScrubber Nightly Scan";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    static string Root, Reports, UrlFile, SeenFile;
    static NotifyIcon tray;
    static Process server, scan;
    static ToolStripMenuItem miOpen, miScan, miLast, miNext, miStartup;
    static SynchronizationContext ui;
    static DateTime lastNotified = DateTime.MinValue;
    static string nextRun = "";
    static DateTime nextRunChecked = DateTime.MinValue;
    static bool wasScanning;

    [STAThread]
    static void Main(string[] args)
    {
        bool created;
        Mutex mutex = new Mutex(true, "FilesScrubberTray_single", out created);
        EventWaitHandle evt = new EventWaitHandle(false, EventResetMode.AutoReset, "FilesScrubberTray_open");
        if (!created) { evt.Set(); return; } // already running: ask it to open the report

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Root = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
        Reports = ResolveReports();
        UrlFile = Path.Combine(Path.GetTempPath(), "FilesScrubber_server.url");
        string dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FilesScrubber");
        Directory.CreateDirectory(dataDir);
        SeenFile = Path.Combine(dataDir, "last-notified.txt");
        if (File.Exists(SeenFile)) DateTime.TryParse(File.ReadAllText(SeenFile).Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out lastNotified);

        ui = new WindowsFormsSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(ui);
        BuildTray();

        Thread t = new Thread(delegate () { while (true) { evt.WaitOne(); ui.Post(delegate { OpenReport(); }, null); } });
        t.IsBackground = true; t.Start();

        System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        timer.Interval = 15000;
        timer.Tick += delegate { Refresh(); };
        timer.Start();
        Refresh();

        if (Array.Exists(args, delegate (string a) { return a.Equals("/open", StringComparison.OrdinalIgnoreCase); })) OpenReport();
        Application.Run();
        GC.KeepAlive(mutex);
    }

    static string ResolveReports()
    {
        try
        {
            string cfg = File.ReadAllText(Path.Combine(Root, "config.json"));
            Match m = Regex.Match(cfg, "\"reportFolder\"\\s*:\\s*\"([^\"]*)\"");
            if (m.Success && m.Groups[1].Value.Length > 0)
                return Environment.ExpandEnvironmentVariables(m.Groups[1].Value.Replace("\\\\", "\\"));
        }
        catch { }
        return Path.Combine(Root, "Reports");
    }

    static void BuildTray()
    {
        tray = new NotifyIcon();
        string ico = Path.Combine(Root, "lib", "app.ico");
        tray.Icon = File.Exists(ico) ? new Icon(ico, SystemInformation.SmallIconSize) : SystemIcons.Application;
        tray.Text = "FilesScrubber";

        ContextMenuStrip menu = new ContextMenuStrip();
        miOpen = new ToolStripMenuItem("Open report", null, delegate { OpenReport(); });
        miOpen.Font = new Font(miOpen.Font, FontStyle.Bold);
        miScan = new ToolStripMenuItem("Scan now");
        miScan.DropDownItems.Add("(loading)");
        miScan.DropDownOpening += delegate { FillScanMenu(); };
        miLast = new ToolStripMenuItem("Last scan: never"); miLast.Enabled = false;
        miNext = new ToolStripMenuItem("Nightly scan: checking...", null, delegate { if (nextRun == "") SetupNightly(); });
        miStartup = new ToolStripMenuItem("Start with Windows", null, delegate { ToggleStartup(); });
        miStartup.Checked = IsStartup();

        menu.Items.Add(miOpen);
        menu.Items.Add(miScan);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(miLast);
        menu.Items.Add(miNext);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Open reports folder", null, delegate { Shell(Reports); }));
        menu.Items.Add(new ToolStripMenuItem("Settings (config.json)", null, delegate { Shell("notepad.exe", "\"" + Path.Combine(Root, "config.json") + "\""); }));
        menu.Items.Add(new ToolStripMenuItem("Action log", null, delegate { string f = Path.Combine(Reports, "actions.log"); if (File.Exists(f)) Shell("notepad.exe", "\"" + f + "\""); else Balloon("Nothing yet", "No files have been deleted or moved yet.", ToolTipIcon.Info); }));
        menu.Items.Add(miStartup);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Exit", null, delegate { Quit(); }));
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += delegate { OpenReport(); };
        tray.MouseClick += delegate (object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) OpenReport(); };
        tray.BalloonTipClicked += delegate { OpenReport(); };
        tray.Visible = true;
    }

    // ---------- actions ----------
    static Process RunPs(string script, string args)
    {
        ProcessStartInfo psi = new ProcessStartInfo("powershell.exe",
            "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + Path.Combine(Root, script) + "\" " + args);
        psi.UseShellExecute = false; psi.CreateNoWindow = true; psi.WorkingDirectory = Root;
        return Process.Start(psi);
    }

    static void Shell(string file) { Shell(file, null); }
    static void Shell(string file, string args)
    {
        try { ProcessStartInfo p = new ProcessStartInfo(file); if (args != null) p.Arguments = args; p.UseShellExecute = true; Process.Start(p); }
        catch (Exception ex) { Balloon("Couldn't open", ex.Message, ToolTipIcon.Warning); }
    }

    static void OpenReport()
    {
        if (!File.Exists(Path.Combine(Reports, "latest.html")))
        {
            Balloon("No report yet", "Running the first scan now - you'll get a notification when it's ready.", ToolTipIcon.Info);
            StartScan();
            return;
        }
        if (server != null && !server.HasExited && File.Exists(UrlFile))
        {
            Shell(File.ReadAllText(UrlFile).Trim());
            return;
        }
        try { File.Delete(UrlFile); } catch { }
        server = RunPs("Open-Report.ps1", "-NoBrowser -TokenFile \"" + UrlFile + "\"");
        DateTime until = DateTime.Now.AddSeconds(20);
        System.Windows.Forms.Timer w = new System.Windows.Forms.Timer();
        w.Interval = 250;
        w.Tick += delegate
        {
            string url = null;
            try { if (File.Exists(UrlFile)) url = File.ReadAllText(UrlFile).Trim(); } catch { }
            if (!string.IsNullOrEmpty(url)) { w.Stop(); w.Dispose(); Shell(url); }
            else if (DateTime.Now > until || server.HasExited) { w.Stop(); w.Dispose(); Balloon("Report server didn't start", "Try Open-Report.bat in the FilesScrubber folder to see what went wrong.", ToolTipIcon.Warning); }
        };
        w.Start();
    }

    static void FillScanMenu()
    {
        miScan.DropDownItems.Clear();
        ToolStripMenuItem all = new ToolStripMenuItem("All drives", null, delegate { StartScan(null); });
        all.Font = new Font(all.Font, FontStyle.Bold);
        miScan.DropDownItems.Add(all);
        miScan.DropDownItems.Add(new ToolStripSeparator());
        foreach (DriveInfo di in DriveInfo.GetDrives())
        {
            if (di.DriveType != DriveType.Fixed || !di.IsReady) continue;
            string letter = di.Name.Substring(0, 2);
            string label = "";
            try { label = di.VolumeLabel; } catch { }
            string text = letter + (label.Length > 0 ? "  " + label : "") + "   (" + Gb(di.AvailableFreeSpace) + " free)";
            miScan.DropDownItems.Add(new ToolStripMenuItem(text, null, delegate { StartScan(letter.Substring(0, 1)); }));
        }
    }

    static void StartScan() { StartScan(null); }
    static void StartScan(string drive)
    {
        if (IsScanning()) { Balloon("Already scanning", "You'll get a notification when it's done.", ToolTipIcon.Info); return; }
        scan = RunPs("FilesScrubber.ps1", drive == null ? "" : "-Drives " + drive);
        wasScanning = true;
        Balloon(drive == null ? "Scanning all drives" : "Scanning " + drive + ":", "This runs in the background. You'll get a notification when the report is ready.", ToolTipIcon.Info);
        Refresh();
    }

    static void SetupNightly()
    {
        Shell("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -File \"" + Path.Combine(Root, "Install-NightlyTask.ps1") + "\"");
        nextRunChecked = DateTime.MinValue;
    }

    static bool IsStartup()
    {
        using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue("FilesScrubber") != null;
    }

    static void ToggleStartup()
    {
        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            if (IsStartup()) k.DeleteValue("FilesScrubber", false);
            else k.SetValue("FilesScrubber", "\"" + Application.ExecutablePath + "\"");
        }
        miStartup.Checked = IsStartup();
    }

    static void Quit()
    {
        try { if (server != null && !server.HasExited) server.Kill(); } catch { }
        tray.Visible = false;
        Application.Exit();
    }

    static void Balloon(string title, string text, ToolTipIcon icon)
    {
        tray.BalloonTipTitle = title; tray.BalloonTipText = text; tray.BalloonTipIcon = icon;
        tray.ShowBalloonTip(8000);
    }

    // ---------- status ----------
    static bool IsScanning()
    {
        if (scan != null && !scan.HasExited) return true;
        string lockFile = Path.Combine(Reports, "scan.lock");
        if (!File.Exists(lockFile)) return false;
        try
        {
            int pid = int.Parse(File.ReadAllText(lockFile).Trim());
            Process p = Process.GetProcessById(pid);
            return !p.HasExited && p.ProcessName.ToLowerInvariant().Contains("powershell");
        }
        catch { return false; }
    }

    static string Gb(double b)
    {
        double a = Math.Abs(b);
        if (a >= 1099511627776) return (b / 1099511627776).ToString("0.00") + " TB";
        if (a >= 1073741824) return (b / 1073741824).ToString(a >= 107374182400 ? "0" : "0.0") + " GB";
        return (b / 1048576).ToString("0") + " MB";
    }

    static void Refresh()
    {
        bool scanning = IsScanning();
        miScan.Text = scanning ? "Scanning now..." : "Scan now";
        miScan.Enabled = !scanning;

        string status = Path.Combine(Reports, "status.txt");
        string tip = "FilesScrubber";
        if (File.Exists(status))
        {
            DateTime gen = DateTime.MinValue; bool partial = false;
            List<string[]> drives = new List<string[]>();
            foreach (string line in File.ReadAllLines(status))
            {
                string l = line.Trim('﻿', ' ');
                if (l.StartsWith("generated=")) DateTime.TryParse(l.Substring(10), CultureInfo.InvariantCulture, DateTimeStyles.None, out gen);
                else if (l.StartsWith("partial=")) partial = l.EndsWith("1");
                else if (l.StartsWith("drive=")) drives.Add(l.Substring(6).Split('|'));
            }
            // the fullest drive is the headline
            string[] worst = null; double worstPct = 2;
            foreach (string[] d in drives)
            {
                double free = double.Parse(d[1]), size = double.Parse(d[2]);
                if (size > 0 && free / size < worstPct) { worstPct = free / size; worst = d; }
            }
            string when = gen == DateTime.MinValue ? "?" : (gen.Date == DateTime.Today ? "today " : gen.Date == DateTime.Today.AddDays(-1) ? "yesterday " : gen.ToString("ddd MMM d ")) + gen.ToString("h:mm tt");
            miLast.Text = "Last scan: " + when + (partial ? " (ran out of time)" : "");
            if (worst != null)
            {
                double free = double.Parse(worst[1]), chg = double.Parse(worst[3]);
                tip = "FilesScrubber - " + worst[0] + " " + Gb(free) + " free";
                if (Math.Abs(chg) >= 1073741824 / 10.0) tip += (chg < 0 ? ", lost " : ", gained ") + Gb(Math.Abs(chg));
                if (gen > lastNotified && !scanning)
                {
                    string body = "";
                    foreach (string[] d in drives)
                    {
                        double f = double.Parse(d[1]), c = double.Parse(d[3]);
                        if (d == worst || Math.Abs(c) >= 1073741824.0)
                            body += d[0] + " " + Gb(f) + " free" + (Math.Abs(c) >= 104857600 ? (c < 0 ? " (lost " : " (gained ") + Gb(Math.Abs(c)) + ")" : "") + "\n";
                    }
                    Balloon(worstPct < 0.05 ? "Report ready - " + worst[0] + " is almost full!" : "New disk report ready", body.TrimEnd() + "\nClick to see what changed.", worstPct < 0.05 ? ToolTipIcon.Warning : ToolTipIcon.Info);
                    lastNotified = gen;
                    try { File.WriteAllText(SeenFile, gen.ToString("s")); } catch { }
                }
            }
        }
        if (scanning) tip = "FilesScrubber - scanning...";
        tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
        wasScanning = scanning;

        if (DateTime.Now - nextRunChecked > TimeSpan.FromMinutes(10)) { nextRunChecked = DateTime.Now; CheckTask(); }
    }

    static void CheckTask()
    {
        ThreadPool.QueueUserWorkItem(delegate
        {
            string next = "";
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe", "/Query /TN \"" + TaskName + "\" /FO LIST /V");
                psi.UseShellExecute = false; psi.CreateNoWindow = true; psi.RedirectStandardOutput = true;
                using (Process p = Process.Start(psi))
                {
                    string o = p.StandardOutput.ReadToEnd(); p.WaitForExit();
                    if (p.ExitCode == 0)
                    {
                        Match m = Regex.Match(o, @"Next Run Time:\s*(.+)");
                        next = m.Success ? m.Groups[1].Value.Trim() : "scheduled";
                    }
                }
            }
            catch { }
            ui.Post(delegate
            {
                nextRun = next;
                if (next == "") { miNext.Text = "Nightly scan is OFF - click to set up"; miNext.Enabled = true; }
                else
                {
                    DateTime d; string nice = next;
                    if (DateTime.TryParse(next, out d)) nice = (d.Date == DateTime.Today ? "tonight " : d.Date == DateTime.Today.AddDays(1) ? "tonight " : d.ToString("ddd ")) + d.ToString("h:mm tt");
                    if (DateTime.TryParse(next, out d) && d.Date == DateTime.Today.AddDays(1) && d.Hour >= 6) nice = "tomorrow " + d.ToString("h:mm tt");
                    miNext.Text = "Next scan: " + nice + " (stops by 5 AM)"; miNext.Enabled = false;
                }
            }, null);
        });
    }
}
