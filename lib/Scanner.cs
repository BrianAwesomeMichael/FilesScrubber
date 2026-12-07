// Fast disk scanner used by FilesScrubber.ps1 (compiled at runtime with Add-Type, C# 5 syntax).
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace FilesScrubber
{
    public class Node
    {
        public string Name;
        public long Size;
        public long Files;
        public long Newest;   // unix seconds of newest file change
        public long Oldest;   // unix seconds of oldest file change
        public bool Denied;
        public List<Node> Kids;
        public List<FileEnt> Fs;   // individual files big enough to draw on the map
    }

    public class FileEnt { public string Name; public long Size; public long M; }

    public class FileHit
    {
        public string Path;
        public long Size;
        public long Modified;
        public long Created;
        public long Accessed;
    }

    public class ExtStat { public string Ext; public long Bytes; public long Count; }

    public class Delta
    {
        public string Path; public long Before; public long After; public long Change; public bool Leaf = true; public bool IsNew;
    }

    public class Scanner
    {
        [StructLayout(LayoutKind.Sequential)]
        struct FT { public uint Low; public uint High; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct FD
        {
            public uint Attr; public FT C; public FT A; public FT W;
            public uint SizeHigh; public uint SizeLow; public uint R0; public uint R1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string Alt;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr FindFirstFileExW(string name, int level, out FD data, int op, IntPtr filter, int flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool FindNextFileW(IntPtr h, out FD data);
        [DllImport("kernel32.dll")]
        static extern bool FindClose(IntPtr h);
        static readonly IntPtr INVALID = new IntPtr(-1);

        const uint ATTR_DIR = 0x10, ATTR_REPARSE = 0x400, ATTR_OFFLINE = 0x1000, ATTR_RECALL_OPEN = 0x40000, ATTR_RECALL_DATA = 0x400000;

        public DateTime Deadline = DateTime.MaxValue;
        public bool TimedOut;
        public bool Collect = true;          // false = just measure (no big-file / type stats)
        public long KeepMin = 100L * 1024 * 1024;
        public int MaxKeepDepth = 40;
        public long MapFileMin = 10L * 1024 * 1024;
        public int TopN = 1000;
        public long RecentMin = 50L * 1024 * 1024;
        public long RecentSince;             // unix seconds
        public long CloudOnlyBytes, CloudOnlyFiles, DeniedDirs, TotalFiles, TotalDirs;
        public List<string> DeniedSamples = new List<string>();
        public List<FileHit> Big = new List<FileHit>();
        public List<FileHit> Recent = new List<FileHit>();
        public Dictionary<string, ExtStat> Ext = new Dictionary<string, ExtStat>(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public string Current = "";
        long bigFloor = 0;
        int tick;

        static long Unix(FT f)
        {
            long ft = ((long)f.High << 32) | f.Low;
            if (ft <= 0) return 0;
            return (ft - 116444736000000000L) / 10000000L;
        }

        // root like "C:\" or "D:\Some\Folder"
        public Node Scan(string root)
        {
            string p = root.TrimEnd('\\');
            Node n = ScanDir(p, p, 0);
            Finish();
            return n;
        }

        public Node Measure(string path)
        {
            string p = path.TrimEnd('\\');
            return ScanDir(p, p, 0);
        }

        Node ScanDir(string path, string name, int depth)
        {
            Node n = new Node();
            n.Name = name;
            if (TimedOut) return n;
            if ((++tick & 31) == 0)
            {
                Current = path;
                if (DateTime.Now > Deadline) { TimedOut = true; return n; }
            }
            FD d;
            IntPtr h = FindFirstFileExW(@"\\?\" + path + @"\*", 1, out d, 0, IntPtr.Zero, 2);
            if (h == INVALID)
            {
                int e = Marshal.GetLastWin32Error();
                if (e == 5)
                {
                    n.Denied = true; DeniedDirs++;
                    if (DeniedSamples.Count < 300) DeniedSamples.Add(path);
                }
                return n;
            }
            List<Node> kids = null;
            try
            {
                do
                {
                    string fn = d.Name;
                    if (fn == "." || fn == "..") continue;
                    if ((d.Attr & ATTR_DIR) != 0)
                    {
                        if ((d.Attr & ATTR_REPARSE) != 0) continue; // junction / symlink: avoid double counting
                        string full = path + "\\" + fn;
                        if (Skip.Contains(full)) continue;
                        TotalDirs++;
                        Node c = ScanDir(full, fn, depth + 1);
                        n.Size += c.Size; n.Files += c.Files;
                        if (c.Newest > n.Newest) n.Newest = c.Newest;
                        if (c.Oldest > 0 && (n.Oldest == 0 || c.Oldest < n.Oldest)) n.Oldest = c.Oldest;
                        if ((c.Size >= KeepMin || c.Kids != null || c.Fs != null) && depth < MaxKeepDepth)
                        {
                            if (kids == null) kids = new List<Node>();
                            kids.Add(c);
                        }
                        else { c.Kids = null; c.Fs = null; }
                        if (TimedOut) break;
                    }
                    else
                    {
                        long sz = ((long)d.SizeHigh << 32) | d.SizeLow;
                        if ((d.Attr & (ATTR_OFFLINE | ATTR_RECALL_OPEN | ATTR_RECALL_DATA)) != 0)
                        {
                            CloudOnlyBytes += sz; CloudOnlyFiles++;
                            continue; // online-only cloud file: not using local disk
                        }
                        n.Size += sz; n.Files++; TotalFiles++;
                        long m = Unix(d.W);
                        long cr = Unix(d.C);
                        if (m > n.Newest) n.Newest = m;
                        if (m > 0 && (n.Oldest == 0 || m < n.Oldest)) n.Oldest = m;
                        if (!Collect) continue;
                        if (sz >= MapFileMin)
                        {
                            if (n.Fs == null) n.Fs = new List<FileEnt>();
                            FileEnt fe = new FileEnt(); fe.Name = fn; fe.Size = sz; fe.M = m; n.Fs.Add(fe);
                        }

                        int dot = fn.LastIndexOf('.');
                        string ext = (dot > 0 && fn.Length - dot <= 12) ? fn.Substring(dot).ToLowerInvariant() : "(none)";
                        ExtStat es;
                        if (!Ext.TryGetValue(ext, out es)) { es = new ExtStat(); es.Ext = ext; Ext[ext] = es; }
                        es.Bytes += sz; es.Count++;

                        if (sz >= bigFloor && sz > 0)
                        {
                            Big.Add(Hit(path + "\\" + fn, sz, m, cr, Unix(d.A)));
                            if (Big.Count > TopN * 2) TrimBig();
                        }
                        if (sz >= RecentMin && Math.Max(m, cr) >= RecentSince && Recent.Count < 5000)
                            Recent.Add(Hit(path + "\\" + fn, sz, m, cr, Unix(d.A)));
                    }
                } while (FindNextFileW(h, out d));
            }
            finally { FindClose(h); }
            if (kids != null)
            {
                kids.Sort(delegate (Node a, Node b) { return b.Size.CompareTo(a.Size); });
                n.Kids = kids;
            }
            if (n.Fs != null) n.Fs.Sort(delegate (FileEnt a, FileEnt b) { return b.Size.CompareTo(a.Size); });
            return n;
        }

        static FileHit Hit(string p, long s, long m, long c, long a)
        {
            FileHit f = new FileHit(); f.Path = p; f.Size = s; f.Modified = m; f.Created = c; f.Accessed = a; return f;
        }

        void TrimBig()
        {
            Big.Sort(delegate (FileHit a, FileHit b) { return b.Size.CompareTo(a.Size); });
            if (Big.Count > TopN) Big.RemoveRange(TopN, Big.Count - TopN);
            bigFloor = Big[Big.Count - 1].Size;
        }

        public void Finish()
        {
            if (Big.Count > 0) TrimBig();
            Recent.Sort(delegate (FileHit a, FileHit b) { return b.Size.CompareTo(a.Size); });
            if (Recent.Count > 1500) Recent.RemoveRange(1500, Recent.Count - 1500);
        }

        public List<ExtStat> TopExt(int n)
        {
            List<ExtStat> l = new List<ExtStat>(Ext.Values);
            l.Sort(delegate (ExtStat a, ExtStat b) { return b.Bytes.CompareTo(a.Bytes); });
            if (l.Count > n) l.RemoveRange(n, l.Count - n);
            return l;
        }

        // ---------- JSON ----------
        public static string Esc(string s)
        {
            StringBuilder sb = new StringBuilder(s.Length + 8);
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '<': sb.Append("\\u003c"); break;
                    case '>': sb.Append("\\u003e"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20 || c == '\u2028' || c == '\u2029') sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        public static string TreeJson(Node root)
        {
            StringBuilder sb = new StringBuilder(1 << 16);
            WriteNode(sb, root);
            return sb.ToString();
        }

        static void WriteNode(StringBuilder sb, Node n)
        {
            sb.Append("{\"n\":").Append(Esc(n.Name)).Append(",\"s\":").Append(n.Size).Append(",\"f\":").Append(n.Files)
              .Append(",\"m\":").Append(n.Newest);
            if (n.Denied) sb.Append(",\"d\":1");
            if (n.Kids != null && n.Kids.Count > 0)
            {
                sb.Append(",\"k\":[");
                for (int i = 0; i < n.Kids.Count; i++) { if (i > 0) sb.Append(','); WriteNode(sb, n.Kids[i]); }
                sb.Append(']');
            }
            if (n.Fs != null && n.Fs.Count > 0)
            {
                sb.Append(",\"x\":[");
                for (int i = 0; i < n.Fs.Count; i++)
                {
                    FileEnt fe = n.Fs[i];
                    if (i > 0) sb.Append(',');
                    sb.Append('[').Append(Esc(fe.Name)).Append(',').Append(fe.Size).Append(',').Append(fe.M).Append(']');
                }
                sb.Append(']');
            }
            sb.Append('}');
        }

        public static string FilesJson(List<FileHit> l)
        {
            StringBuilder sb = new StringBuilder(l.Count * 120 + 2);
            sb.Append('[');
            for (int i = 0; i < l.Count; i++)
            {
                FileHit f = l[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"p\":").Append(Esc(f.Path)).Append(",\"s\":").Append(f.Size).Append(",\"m\":").Append(f.Modified)
                  .Append(",\"c\":").Append(f.Created).Append(",\"a\":").Append(f.Accessed).Append('}');
            }
            sb.Append(']');
            return sb.ToString();
        }

        // ---------- history snapshots ----------
        public static Dictionary<string, long> Flatten(Node root, int maxDepth, long minSize)
        {
            Dictionary<string, long> d = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            Flat(root, null, 0, maxDepth, minSize, d);
            return d;
        }

        static void Flat(Node n, string prefix, int depth, int maxDepth, long minSize, Dictionary<string, long> d)
        {
            string p = prefix == null ? n.Name : prefix + "\\" + n.Name;
            if (depth > 0 && n.Size < minSize) return;
            d[p] = n.Size;
            if (n.Kids == null || depth >= maxDepth) return;
            foreach (Node k in n.Kids) Flat(k, p, depth + 1, maxDepth, minSize, d);
        }

        public static void SaveTsv(Dictionary<string, long> d, string file)
        {
            using (StreamWriter w = new StreamWriter(file, false, new UTF8Encoding(false)))
                foreach (KeyValuePair<string, long> kv in d) { w.Write(kv.Value); w.Write('\t'); w.WriteLine(kv.Key); }
        }

        public static Dictionary<string, long> LoadTsv(string file)
        {
            Dictionary<string, long> d = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in File.ReadAllLines(file, Encoding.UTF8))
            {
                int t = line.IndexOf('\t');
                if (t <= 0) continue;
                long v;
                if (long.TryParse(line.Substring(0, t), out v)) d[line.Substring(t + 1)] = v;
            }
            return d;
        }

        public static List<Delta> Diff(Dictionary<string, long> cur, Dictionary<string, long> prev, long minDelta, long keepMin)
        {
            Dictionary<string, Delta> map = new Dictionary<string, Delta>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, long> kv in cur)
            {
                long before; bool had = prev.TryGetValue(kv.Key, out before);
                if (!had)
                {
                    // Folder below the threshold last time (or brand new). Only count if parent was known.
                    string par = Parent(kv.Key);
                    if (par != null && !prev.ContainsKey(par)) continue;
                    before = 0;
                }
                long ch = kv.Value - before;
                if (Math.Abs(ch) < minDelta) continue;
                Delta x = new Delta(); x.Path = kv.Key; x.Before = before; x.After = kv.Value; x.Change = ch; x.IsNew = !had;
                map[kv.Key] = x;
            }
            foreach (KeyValuePair<string, long> kv in prev)
            {
                if (cur.ContainsKey(kv.Key)) continue;
                string par = Parent(kv.Key);
                if (par != null && !cur.ContainsKey(par)) continue;
                long after = 0; // now below threshold or deleted
                long ch = after - kv.Value;
                if (Math.Abs(ch) < minDelta || kv.Value < keepMin) continue;
                Delta x = new Delta(); x.Path = kv.Key; x.Before = kv.Value; x.After = after; x.Change = ch;
                map[kv.Key] = x;
            }
            // A parent is not a "leaf" if one of its children explains most of its change.
            foreach (Delta x in map.Values)
            {
                string par = Parent(x.Path);
                while (par != null)
                {
                    Delta pd;
                    if (map.TryGetValue(par, out pd) && Math.Sign(pd.Change) == Math.Sign(x.Change) && Math.Abs(x.Change) >= Math.Abs(pd.Change) * 0.6)
                        pd.Leaf = false;
                    par = Parent(par);
                }
            }
            List<Delta> l = new List<Delta>(map.Values);
            l.Sort(delegate (Delta a, Delta b) { return Math.Abs(b.Change).CompareTo(Math.Abs(a.Change)); });
            if (l.Count > 800) l.RemoveRange(800, l.Count - 800);
            return l;
        }

        static string Parent(string p)
        {
            int i = p.LastIndexOf('\\');
            return i > 0 ? p.Substring(0, i) : null;
        }
    }
}
