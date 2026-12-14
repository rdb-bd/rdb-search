// RDB Search - instant file search for Windows, inspired by Everything.
// Not affiliated with voidtools. No administrator permission needed.
// No install needed. Copyright 2026 RDB.BD. Licensed under the
// Apache License, Version 2.0 - credit to RDB.BD must be kept.
// Support our non-profit work: https://rdb-bd.github.io/donate/
// Builds with the C# compiler that already ships inside Windows
// (C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe).
//
// How it works without admin:
//   Everything reads the NTFS Master File Table directly, which needs
//   admin. This app instead crawls every drive once in the background
//   (hidden and system files included), saves a compact index in
//   %LocalAppData%\RDBSearch, loads it instantly on the next start,
//   and keeps it live with FileSystemWatcher. Searching the in-memory
//   index takes milliseconds.
//   Limit of no-admin: folders Windows protects from your account
//   (another user's private folders, System Volume Information)
//   cannot be listed by any non-admin program. Everything else,
//   hidden or not, is found.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Collections.Specialized;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace RDBSearch
{
    public class FileEntry
    {
        public string FullPath;
        public string LowerName; // for fast search, computed once
        public string LowerDir;  // shared between files in one folder
        public string Ext;       // lowercase, no dot, "" for folders
        public long Size;        // -1 for folders
        public DateTime Modified;
        public bool IsDir;
        // Display strings, built once when the row is first shown
        // and reused on every repaint instead of rebuilt per frame.
        public string ShownFolder;
        public string ShownSize;
        public string ShownDate;
        public string ShownType;
        public int ShownIcon = -1;

        public string Name
        {
            get
            {
                int i = FullPath.LastIndexOf('\\');
                return i >= 0 && i < FullPath.Length - 1
                    ? FullPath.Substring(i + 1) : FullPath;
            }
        }

        public string Dir
        {
            get
            {
                int i = FullPath.LastIndexOf('\\');
                return i > 0 ? FullPath.Substring(0, i) : "";
            }
        }
    }

    public static class IndexStore
    {
        public static string AppDir
        {
            get
            {
                string d = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "RDBSearch");
                Directory.CreateDirectory(d);
                return d;
            }
        }

        public static string IndexFile { get { return Path.Combine(AppDir, "index.dat"); } }

        public static void Save(List<FileEntry> entries, bool complete)
        {
            string tmp = IndexFile + ".tmp";
            using (FileStream fs = new FileStream(tmp, FileMode.Create, FileAccess.Write,
                       FileShare.None, 1048576))
            using (BinaryWriter w = new BinaryWriter(fs, Encoding.UTF8))
            {
                w.Write(0x52444233); // "RDB3"
                w.Write(complete);
                w.Write(entries.Count);
                foreach (FileEntry e in entries)
                {
                    w.Write(e.FullPath);
                    w.Write(e.Size);
                    w.Write(e.Modified.Ticks);
                    w.Write(e.IsDir);
                }
            }
            if (File.Exists(IndexFile)) File.Delete(IndexFile);
            File.Move(tmp, IndexFile);
            if (complete)
            {
                try { if (File.Exists(JournalFile)) File.Delete(JournalFile); }
                catch { }
            }
        }

        // Live changes are appended to a tiny journal instead of
        // rewriting the whole index. Replayed on the next start.
        public static string JournalFile
        {
            get { return Path.Combine(AppDir, "journal.txt"); }
        }

        public static void AppendJournal(List<string> paths)
        {
            if (paths.Count == 0) return;
            try
            {
                File.AppendAllLines(JournalFile, paths.ToArray(), Encoding.UTF8);
            }
            catch { }
        }

        public static List<string> LoadJournal()
        {
            List<string> list = new List<string>();
            try
            {
                if (File.Exists(JournalFile))
                    list.AddRange(File.ReadAllLines(JournalFile, Encoding.UTF8));
            }
            catch { }
            return list;
        }

        public static List<FileEntry> Load(out bool complete)
        {
            complete = false;
            List<FileEntry> list = new List<FileEntry>();
            if (!File.Exists(IndexFile)) return list;
            try
            {
                using (FileStream fs = new FileStream(IndexFile, FileMode.Open, FileAccess.Read,
                       FileShare.Read, 1048576))
                using (BinaryReader r = new BinaryReader(fs, Encoding.UTF8))
                {
                    if (r.ReadInt32() != 0x52444233) return new List<FileEntry>();
                    complete = r.ReadBoolean();
                    int count = r.ReadInt32();
                    for (int i = 0; i < count; i++)
                    {
                        string path = r.ReadString();
                        long size = r.ReadInt64();
                        long ticks = r.ReadInt64();
                        bool isDir = r.ReadBoolean();
                        list.Add(MakeEntry(path, size, new DateTime(ticks), isDir));
                    }
                }
            }
            catch { complete = false; return new List<FileEntry>(); }
            return list;
        }

        static ConcurrentDictionary<string, string> interned =
            new ConcurrentDictionary<string, string>();

        public static string Intern(string value)
        {
            return interned.GetOrAdd(value, value);
        }

        // Crawler fast path: folder lowercase is computed once per
        // folder, not once per file.
        public static FileEntry MakeEntryFast(string path, string name,
            string lowerDir, long size, DateTime modified, bool isDir)
        {
            FileEntry e = new FileEntry();
            e.FullPath = path;
            e.LowerName = name.ToLowerInvariant();
            e.LowerDir = lowerDir;
            e.IsDir = isDir;
            e.Size = isDir ? -1 : size;
            e.Modified = modified;
            if (isDir) e.Ext = "";
            else
            {
                int dot = name.LastIndexOf('.');
                e.Ext = dot > 0
                    ? Intern(name.Substring(dot + 1).ToLowerInvariant()) : "";
            }
            return e;
        }

        public static FileEntry MakeEntry(string path, long size, DateTime modified, bool isDir)
        {
            FileEntry e = new FileEntry();
            e.FullPath = path;
            int slash = path.LastIndexOf('\\');
            string name = slash >= 0 && slash < path.Length - 1
                ? path.Substring(slash + 1) : path;
            string dir = slash > 0 ? path.Substring(0, slash) : "";
            e.LowerName = name.ToLowerInvariant();
            e.LowerDir = Intern(dir.ToLowerInvariant());
            e.IsDir = isDir;
            e.Size = isDir ? -1 : size;
            e.Modified = modified;
            if (isDir) e.Ext = "";
            else
            {
                int dot = name.LastIndexOf('.');
                e.Ext = dot > 0
                    ? Intern(name.Substring(dot + 1).ToLowerInvariant()) : "";
            }
            return e;
        }
    }

    public class Crawler
    {
        public bool FastMode = true;
        public int Found;
        public int Skipped;
        public volatile bool Cancelled;
        public string CurrentDrive = "";
        // Everything found so far, shared so the app can save progress
        // in the background while the first crawl is still running.
        public List<FileEntry> Partial = new List<FileEntry>();
        object partialGate = new object();

        public List<FileEntry> SnapshotPartial()
        {
            lock (partialGate) { return new List<FileEntry>(Partial); }
        }

        void AddBatch(List<FileEntry> batch)
        {
            if (batch.Count == 0) return;
            lock (partialGate) { Partial.AddRange(batch); }
            batch.Clear();
        }

        public List<FileEntry> CrawlAll()
        {
            List<string> roots = new List<string>();
            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady) continue;
                    if (d.DriveType == DriveType.Fixed ||
                        d.DriveType == DriveType.Removable ||
                        d.DriveType == DriveType.Network)
                        roots.Add(d.RootDirectory.FullName);
                }
                catch { }
            }

            Semaphore gate = new Semaphore(2, 2);
            List<Thread> threads = new List<Thread>();
            foreach (string root in roots)
            {
                string r = root;
                Thread t = new Thread(delegate()
                {
                    gate.WaitOne();
                    try { CrawlRoot(r); }
                    finally { gate.Release(); }
                });
                t.IsBackground = true;
                t.Priority = ThreadPriority.BelowNormal;
                threads.Add(t);
                t.Start();
            }
            foreach (Thread t in threads) t.Join();
            return SnapshotPartial();
        }

        // Fast directory reading: one Windows call returns name, size,
        // date and attributes together. The old way asked Windows three
        // separate questions per file, which made the first scan slow.
        [StructLayout(LayoutKind.Sequential)]
        struct FileTime
        {
            public uint Low;
            public uint High;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct FindData
        {
            public uint Attributes;
            public FileTime Creation;
            public FileTime LastAccess;
            public FileTime LastWrite;
            public uint SizeHigh;
            public uint SizeLow;
            public uint Reserved0;
            public uint Reserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string FileName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
            public string AlternateFileName;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr FindFirstFileEx(string fileName, int infoLevel,
            out FindData findData, int searchOp, IntPtr searchFilter, uint flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool FindNextFile(IntPtr handle, out FindData findData);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool FindClose(IntPtr handle);

        static DateTime ToDateTime(FileTime ft)
        {
            long value = ((long)ft.High << 32) | ft.Low;
            if (value <= 0) return DateTime.MinValue;
            try { return DateTime.FromFileTimeUtc(value).ToLocalTime(); }
            catch { return DateTime.MinValue; }
        }

        bool SkipDescending(string dir, string name, string child)
        {
            if (!FastMode) return false;
            string lowerName = name.ToLowerInvariant();
            if (lowerName == "system volume information" ||
                lowerName == "$recycle.bin" ||
                lowerName == "node_modules" ||
                lowerName == ".git")
                return true;
            // System drive root: Windows and installed programs are
            // most of the file count and almost never what he searches.
            if (dir.Length == 2 && dir[1] == ':')
            {
                string windows = Environment.GetFolderPath(
                    Environment.SpecialFolder.Windows);
                bool systemDrive = windows.Length >= 2 &&
                    char.ToUpperInvariant(windows[0]) ==
                    char.ToUpperInvariant(dir[0]);
                if (systemDrive &&
                    (lowerName == "windows" ||
                     lowerName == "program files" ||
                     lowerName == "program files (x86)" ||
                     lowerName == "programdata" ||
                     lowerName == "recovery"))
                    return true;
            }
            string lowerChild = child.ToLowerInvariant();
            // Browser and app internals: thousands of hash-named cache
            // files that bury real results. Never what he searches for.
            if (lowerChild.IndexOf("\\appdata\\local\\temp") >= 0 ||
                lowerChild.IndexOf("\\appdata\\local\\packages") >= 0 ||
                lowerChild.IndexOf("\\appdata\\local\\google") >= 0 ||
                lowerChild.IndexOf("\\appdata\\local\\microsoft") >= 0 ||
                lowerChild.IndexOf("\\appdata\\local\\mozilla") >= 0 ||
                lowerChild.IndexOf("\\appdata\\roaming\\mozilla") >= 0 ||
                lowerChild.IndexOf("\\appdata\\roaming\\google") >= 0 ||
                lowerName == "cache" || lowerName == "code cache" ||
                lowerName == "gpucache" || lowerName == "shadercache" ||
                lowerName == "crashpad" || lowerName == "service worker" ||
                lowerName == "indexeddb" || lowerName == "local storage" ||
                lowerName == "session storage" ||
                (lowerName.Length > 1 && lowerName[0] == '.'))
                return true;
            return false;
        }

        public void CrawlRoot(string root)
        {
            CurrentDrive = root;
            List<FileEntry> batch = new List<FileEntry>(8192);
            Stack<string> stack = new Stack<string>();
            stack.Push(root.TrimEnd('\\'));
            while (stack.Count > 0 && !Cancelled)
            {
                string dir = stack.Pop();
                string lowerDir = IndexStore.Intern(dir.ToLowerInvariant());
                FindData data;
                // FindExInfoBasic = 1, large fetch = 2: fastest listing.
                IntPtr handle = FindFirstFileEx(dir + "\\*", 1, out data,
                    0, IntPtr.Zero, 2);
                if (handle == new IntPtr(-1))
                {
                    Interlocked.Increment(ref Skipped);
                    continue;
                }
                try
                {
                    do
                    {
                        string name = data.FileName;
                        if (name == "." || name == "..") continue;
                        if (FastMode &&
                            (name.Equals("pagefile.sys",
                                StringComparison.OrdinalIgnoreCase) ||
                             name.Equals("swapfile.sys",
                                StringComparison.OrdinalIgnoreCase) ||
                             name.Equals("hiberfil.sys",
                                StringComparison.OrdinalIgnoreCase) ||
                             name.Equals("DumpStack.log.tmp",
                                StringComparison.OrdinalIgnoreCase)))
                            continue;
                        string child = dir + "\\" + name;
                        bool isDir = (data.Attributes & 0x10) != 0;
                        bool reparse = (data.Attributes & 0x400) != 0;
                        long size = isDir ? -1
                            : ((long)data.SizeHigh << 32) | data.SizeLow;
                        batch.Add(IndexStore.MakeEntryFast(child, name,
                            lowerDir, size, ToDateTime(data.LastWrite), isDir));
                        if (batch.Count >= 8192) AddBatch(batch);
                        Interlocked.Increment(ref Found);
                        // Index junctions themselves, do not walk into
                        // them: that creates endless loops.
                        if (isDir && !reparse && !SkipDescending(dir, name, child))
                            stack.Push(child);
                    }
                    while (!Cancelled && FindNextFile(handle, out data));
                }
                finally { FindClose(handle); }
            }
            AddBatch(batch);
        }
    }

    public static class SearchEngine
    {
        static readonly HashSet<string> DocExt = new HashSet<string>(
            "pdf doc docx xls xlsx ppt pptx txt rtf odt ods odp csv md epub".Split(' '));
        static readonly HashSet<string> ImgExt = new HashSet<string>(
            "jpg jpeg png gif bmp webp svg ico tif tiff heic".Split(' '));
        static readonly HashSet<string> VidExt = new HashSet<string>(
            "mp4 mkv avi mov wmv flv webm m4v mpg mpeg 3gp".Split(' '));
        static readonly HashSet<string> AudExt = new HashSet<string>(
            "mp3 wav flac ogg m4a aac wma opus".Split(' '));
        static readonly HashSet<string> ArcExt = new HashSet<string>(
            "zip rar 7z tar gz bz2 xz iso".Split(' '));
        static readonly HashSet<string> ExeExt = new HashSet<string>(
            "exe msi bat cmd com scr dll".Split(' '));

        public static bool InCategory(FileEntry e, string category)
        {
            if (category == "All") return true;
            if (category == "Files") return !e.IsDir;
            if (category == "Folders") return e.IsDir;
            if (e.IsDir) return false;
            if (category == "Documents") return DocExt.Contains(e.Ext);
            if (category == "Images") return ImgExt.Contains(e.Ext);
            if (category == "Videos") return VidExt.Contains(e.Ext);
            if (category == "Audio") return AudExt.Contains(e.Ext);
            if (category == "Archives") return ArcExt.Contains(e.Ext);
            if (category == "Programs") return ExeExt.Contains(e.Ext);
            return true;
        }

        // Split on spaces, keep "quoted phrases" together.
        public static List<string> SplitTerms(string query)
        {
            List<string> terms = new List<string>();
            StringBuilder cur = new StringBuilder();
            bool inQuote = false;
            foreach (char c in query)
            {
                if (c == '"') { inQuote = !inQuote; continue; }
                if (c == ' ' && !inQuote)
                {
                    if (cur.Length > 0) { terms.Add(cur.ToString().ToLowerInvariant()); cur.Length = 0; }
                }
                else cur.Append(c);
            }
            if (cur.Length > 0) terms.Add(cur.ToString().ToLowerInvariant());
            return terms;
        }

        static bool WildcardMatch(string text, string pattern)
        {
            // Iterative * and ? matching, case-insensitive, whole string.
            int t = 0, p = 0, starP = -1, starT = 0;
            string lt = text;
            string lp = pattern;
            while (t < lt.Length)
            {
                if (p < lp.Length && (lp[p] == '?' || lp[p] == lt[t])) { t++; p++; }
                else if (p < lp.Length && lp[p] == '*') { starP = p++; starT = t; }
                else if (starP >= 0) { p = starP + 1; t = ++starT; }
                else return false;
            }
            while (p < lp.Length && lp[p] == '*') p++;
            return p == lp.Length;
        }

        static long ParseSize(string s)
        {
            s = s.Trim().ToLowerInvariant();
            long mult = 1;
            if (s.EndsWith("kb")) { mult = 1024L; s = s.Substring(0, s.Length - 2); }
            else if (s.EndsWith("mb")) { mult = 1024L * 1024; s = s.Substring(0, s.Length - 2); }
            else if (s.EndsWith("gb")) { mult = 1024L * 1024 * 1024; s = s.Substring(0, s.Length - 2); }
            else if (s.EndsWith("k")) { mult = 1024L; s = s.Substring(0, s.Length - 1); }
            else if (s.EndsWith("m")) { mult = 1024L * 1024; s = s.Substring(0, s.Length - 1); }
            else if (s.EndsWith("g")) { mult = 1024L * 1024 * 1024; s = s.Substring(0, s.Length - 1); }
            double v;
            if (!double.TryParse(s, System.Globalization.NumberStyles.Any,
                    System.Globalization.CultureInfo.InvariantCulture, out v))
                return -1;
            return (long)(v * mult);
        }

        // Terms arrive lowercase, entry name and folder are stored
        // lowercase, so matching is plain fast substring work.
        public static bool Matches(FileEntry e, List<string> terms)
        {
            foreach (string term in terms)
            {
                if (term.StartsWith("ext:"))
                {
                    string want = term.Substring(4).TrimStart('.');
                    if (e.IsDir || e.Ext != want) return false;
                }
                else if (term.StartsWith("type:"))
                {
                    string want = term.Substring(5);
                    if (want == "folder" && !e.IsDir) return false;
                    if (want == "file" && e.IsDir) return false;
                }
                else if (term.StartsWith("path:"))
                {
                    string want = term.Substring(5);
                    if (e.LowerDir.IndexOf(want, StringComparison.Ordinal) < 0 &&
                        e.LowerName.IndexOf(want, StringComparison.Ordinal) < 0)
                        return false;
                }
                else if (term.StartsWith("size:"))
                {
                    if (e.IsDir) return false;
                    string rest = term.Substring(5);
                    if (rest.StartsWith(">"))
                    {
                        long v = ParseSize(rest.Substring(1));
                        if (v < 0 || e.Size <= v) return false;
                    }
                    else if (rest.StartsWith("<"))
                    {
                        long v = ParseSize(rest.Substring(1));
                        if (v < 0 || e.Size >= v) return false;
                    }
                    else return false;
                }
                else if (term.Contains("*") || term.Contains("?"))
                {
                    if (!WildcardMatch(e.LowerName, term)) return false;
                }
                else if (term.IndexOf('\\') >= 0)
                {
                    string full = e.LowerDir + "\\" + e.LowerName;
                    if (full.IndexOf(term, StringComparison.Ordinal) < 0)
                        return false;
                }
                else
                {
                    // Name only, like Everything. Folder search is
                    // path:word. Scanning every folder path for every
                    // keystroke was a main cause of slow search.
                    if (e.LowerName.IndexOf(term, StringComparison.Ordinal) < 0)
                        return false;
                }
            }
            return true;
        }

        public static string FormatSize(long size)
        {
            if (size < 0) return "";
            if (size < 1024) return size + " B";
            if (size < 1024L * 1024) return (size / 1024.0).ToString("0.#") + " KB";
            if (size < 1024L * 1024 * 1024) return (size / 1048576.0).ToString("0.#") + " MB";
            return (size / 1073741824.0).ToString("0.##") + " GB";
        }
    }
}

namespace RDBSearch
{
    public class MainForm : Form
    {
        TextBox searchBox;
        ComboBox categoryBox;
        Button rescanBtn;
        CheckBox startWithWindowsBox;
        Button uninstallBtn;
        CheckBox fastModeBox;
        bool uninstalling;
        object searchGate = new object();
        bool formReady;
        EventWaitHandle showSignal;
        ListView list;
        Label statusLabel;
        Panel topPanel;
        Panel searchPanel;
        Label titleLabel;
        Label subtitleLabel;
        List<Button> chipButtons = new List<Button>();
        Button historyBtn;
        Button exportBtn;
        CheckBox previewBox;
        SplitContainer split;
        Panel previewPanel;
        PictureBox previewImage;
        Label previewName;
        Label previewMeta;
        TextBox previewText;
        ProgressBar indexProgress;
        System.Windows.Forms.Timer previewTimer;
        System.Windows.Forms.Timer fadeTimer;
        bool darkMode;
        // Minimal editorial palette: pale sage paper, slate ink,
        // deep navy accent, hairlines, zero black.
        static readonly Color Accent = Color.FromArgb(26, 46, 82);
        static readonly Color AccentSoft = Color.FromArgb(233, 239, 234);
        static readonly Color Paper = Color.FromArgb(247, 248, 246);
        static readonly Color Ink = Color.FromArgb(34, 51, 58);
        static readonly Color Muted = Color.FromArgb(113, 128, 138);
        static readonly Color Hairline = Color.FromArgb(201, 210, 206);
        string highlightTerm = "";
        // Cached drawing objects. Owner-draw runs per visible cell
        // on every repaint, so allocating pens, brushes and fonts
        // there was steady garbage and visible lag while scrolling.
        static readonly SolidBrush WhiteBrush = new SolidBrush(Color.White);
        static readonly SolidBrush HoverBrush =
            new SolidBrush(Color.FromArgb(243, 246, 244));
        static readonly SolidBrush SelectedBrush = new SolidBrush(AccentSoft);
        static readonly SolidBrush AccentBrush = new SolidBrush(Accent);
        static readonly Pen RowLinePen =
            new Pen(Color.FromArgb(240, 243, 241));
        static readonly Pen HairlinePen = new Pen(Hairline);
        static readonly Pen AccentPen2 = new Pen(Accent, 2f);
        static readonly Font HeaderFont =
            new Font("Segoe UI", 8f, FontStyle.Bold);
        static readonly Font RowBoldFont =
            new Font("Segoe UI", 10.5f, FontStyle.Bold);
        static readonly Font TabFont = new Font("Segoe UI", 9.5f);
        static readonly Font TabFontBold =
            new Font("Segoe UI", 9.5f, FontStyle.Bold);
        static readonly string[] PreviewImageExts = new string[] {
            "jpg", "jpeg", "png", "gif", "bmp", "webp" };
        static readonly string[] PreviewTextExts = new string[] {
            "txt", "md", "csv", "log", "json", "xml", "ini",
            "bat", "cs", "html", "htm", "js", "css" };
        static readonly string HomePath = Environment.GetFolderPath(
            Environment.SpecialFolder.UserProfile);
        Button menuBtn;
        Button donationBtn;
        ContextMenuStrip mainMenu;
        ToolStripMenuItem fastMenuItem;
        ToolStripMenuItem autoMenuItem;
        ToolStripMenuItem previewMenuItem;
        NotifyIcon tray;
        ContextMenuStrip rowMenu;
        System.Windows.Forms.Timer uiTimer;
        System.Windows.Forms.Timer searchTimer;
        System.Windows.Forms.Timer watchTimer;

        List<FileEntry> entries = new List<FileEntry>();
        Dictionary<string, FileEntry> byPath =
            new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
        List<FileEntry> results = new List<FileEntry>();
        List<FileEntry> recentCache;
        int hoverIndex = -1;
        Dictionary<string, int> iconCache =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        object entriesGate = new object();

        Crawler crawler;
        volatile bool indexing;
        bool indexComplete;
        DateTime lastBackgroundSave = DateTime.MinValue;
        int searchVersion;
        int sortColumn = 0;
        bool sortAsc = true;
        bool reallyClose;
        List<FileSystemWatcher> watchers = new List<FileSystemWatcher>();
        Queue<string> pendingWatch = new Queue<string>();
        HashSet<string> pendingSet = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase);
        object watchGate = new object();
        ImageList images;

        [DllImport("user32.dll")]
        static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll")]
        static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);
        const int WM_HOTKEY = 0x0312;
        const int EM_SETCUEBANNER = 0x1501;

        public MainForm(bool startHidden)
        {
            Text = "RDB Search";
            Width = 1240;
            Height = 760;
            MinimumSize = new Size(900, 540);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 10f);
            BackColor = Paper;
            ForeColor = Ink;
            KeyPreview = true;
            KeyDown += FormKeyDown;
            Opacity = 0;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            Panel top = new Panel();
            topPanel = top;
            top.Dock = DockStyle.Top;
            top.Height = 180;
            top.BackColor = Paper;
            top.Paint += delegate(object sender, PaintEventArgs ev)
            {
                ev.Graphics.DrawLine(HairlinePen, 0, top.Height - 1,
                    top.Width, top.Height - 1);
            };
            Controls.Add(top);

            titleLabel = new Label();
            titleLabel.Text = "RDB  Search";
            titleLabel.Font = new Font("Georgia", 22f, FontStyle.Regular);
            titleLabel.ForeColor = Ink;
            titleLabel.Location = new Point(32, 16);
            titleLabel.AutoSize = true;
            top.Controls.Add(titleLabel);

            subtitleLabel = new Label();
            subtitleLabel.Text = "I N S T A N T   F I L E   S E A R C H   ·   L O C A L   O N L Y   ·   N O   A D M I N I S T R A T O R";
            subtitleLabel.Font = new Font("Segoe UI", 8f);
            subtitleLabel.ForeColor = Muted;
            subtitleLabel.Location = new Point(34, 54);
            subtitleLabel.AutoSize = true;
            top.Controls.Add(subtitleLabel);

            searchPanel = new Panel();
            searchPanel.Location = new Point(16, 60);
            searchPanel.Height = 38;
            searchPanel.BackColor = Paper;
            searchPanel.Paint += PaintSearchPanel;
            top.Controls.Add(searchPanel);

            searchBox = new TextBox();
            searchBox.Font = new Font("Segoe UI Light", 20f);
            searchBox.BorderStyle = BorderStyle.None;
            searchBox.Location = new Point(2, 8);
            searchBox.BackColor = Paper;
            searchBox.ForeColor = Ink;
            searchBox.Width = 520;
            searchBox.TextChanged += delegate { RestartSearchTimer(); };
            searchBox.KeyDown += SearchBoxKeyDown;
            searchPanel.Controls.Add(searchBox);

            categoryBox = new ComboBox();
            categoryBox.DropDownStyle = ComboBoxStyle.DropDownList;
            categoryBox.Items.AddRange(new object[] {
                "All", "Files", "Folders", "Documents", "Images",
                "Videos", "Audio", "Archives", "Programs" });
            categoryBox.SelectedIndex = 0;
            categoryBox.Location = new Point(584, 14);
            categoryBox.Width = 130;
            categoryBox.Anchor = AnchorStyles.Right | AnchorStyles.Top;
            categoryBox.SelectedIndexChanged += delegate { RunSearch(); };
            top.Controls.Add(categoryBox);

            rescanBtn = new Button();
            rescanBtn.Text = "Rescan drives";
            rescanBtn.Location = new Point(722, 13);
            rescanBtn.Width = 118;
            rescanBtn.Height = 32;
            rescanBtn.Anchor = AnchorStyles.Right | AnchorStyles.Top;
            rescanBtn.Click += delegate { StartIndexing(); };
            top.Controls.Add(rescanBtn);

            startWithWindowsBox = new CheckBox();
            startWithWindowsBox.Text = "Auto start";
            startWithWindowsBox.Location = new Point(848, 18);
            startWithWindowsBox.Width = 92;
            startWithWindowsBox.Anchor = AnchorStyles.Right | AnchorStyles.Top;
            startWithWindowsBox.Checked = IsStartWithWindows();
            startWithWindowsBox.CheckedChanged += delegate
            {
                SetStartWithWindows(startWithWindowsBox.Checked);
            };
            top.Controls.Add(startWithWindowsBox);

            fastModeBox = new CheckBox();
            fastModeBox.Text = "Fast mode";
            fastModeBox.Width = 92;
            fastModeBox.Anchor = AnchorStyles.Right | AnchorStyles.Top;
            fastModeBox.Checked = LoadFastMode();
            fastModeBox.CheckedChanged += delegate
            {
                SaveFastMode(fastModeBox.Checked);
                if (formReady && !indexing) StartIndexing();
            };
            top.Controls.Add(fastModeBox);

            uninstallBtn = new Button();
            uninstallBtn.Text = "Uninstall";
            uninstallBtn.Width = 90;
            uninstallBtn.Height = 32;
            uninstallBtn.Anchor = AnchorStyles.Right | AnchorStyles.Top;
            uninstallBtn.ForeColor = Color.FromArgb(176, 32, 40);
            uninstallBtn.Click += delegate { UninstallApp(); };
            top.Controls.Add(uninstallBtn);

            string[] chips = new string[] {
                "All", "Documents", "Images", "Videos", "Audio",
                "Archives", "Programs", "Folders" };
            foreach (string chip in chips)
            {
                Button b = new Button();
                b.Text = chip;
                b.Tag = chip;
                b.FlatStyle = FlatStyle.Flat;
                b.FlatAppearance.BorderSize = 0;
                b.FlatAppearance.MouseOverBackColor = Paper;
                b.FlatAppearance.MouseDownBackColor = Paper;
                b.BackColor = Paper;
                b.Font = TabFont;
                b.TextAlign = ContentAlignment.MiddleLeft;
                b.Height = 32;
                b.Width = chip.Length * 8 + 26;
                b.Paint += PaintTab;
                b.Cursor = Cursors.Hand;
                b.Click += delegate(object sender, EventArgs ev)
                {
                    categoryBox.SelectedItem = (string)((Button)sender).Tag;
                    StyleChips();
                };
                chipButtons.Add(b);
                top.Controls.Add(b);
            }

            historyBtn = MakeHeaderButton("History");
            historyBtn.Click += delegate { ShowHistoryMenu(); };
            top.Controls.Add(historyBtn);

            exportBtn = MakeHeaderButton("Export");
            exportBtn.Click += delegate { ExportResults(); };
            top.Controls.Add(exportBtn);

            previewBox = new CheckBox();
            previewBox.Text = "Preview";
            previewBox.Width = 78;
            previewBox.Checked = true;
            previewBox.Anchor = AnchorStyles.Right | AnchorStyles.Top;
            previewBox.CheckedChanged += delegate
            {
                if (split != null) split.Panel2Collapsed = !previewBox.Checked;
            };
            top.Controls.Add(previewBox);

            categoryBox.Visible = false;
            rescanBtn.Visible = false;
            startWithWindowsBox.Visible = false;
            fastModeBox.Visible = false;
            uninstallBtn.Visible = false;
            historyBtn.Visible = false;
            exportBtn.Visible = false;
            previewBox.Visible = false;
            previewBox.Checked = false;

            menuBtn = new Button();
            menuBtn.Text = "···";
            menuBtn.Font = new Font("Segoe UI", 16f, FontStyle.Bold);
            menuBtn.FlatStyle = FlatStyle.Flat;
            menuBtn.FlatAppearance.BorderSize = 0;
            menuBtn.FlatAppearance.MouseOverBackColor = AccentSoft;
            menuBtn.BackColor = Paper;
            menuBtn.ForeColor = Muted;
            menuBtn.Width = 48;
            menuBtn.Height = 40;
            menuBtn.Cursor = Cursors.Hand;
            menuBtn.Click += delegate { ShowMainMenu(); };
            top.Controls.Add(menuBtn);

            // Donation button: opens the RDB.BD donation page in the
            // browser. This is the only place the app touches the
            // internet, and only when the user clicks it.
            donationBtn = new Button();
            donationBtn.Text = "Donation";
            donationBtn.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
            donationBtn.FlatStyle = FlatStyle.Flat;
            donationBtn.FlatAppearance.BorderSize = 1;
            donationBtn.FlatAppearance.BorderColor = Color.FromArgb(11, 93, 59);
            donationBtn.FlatAppearance.MouseOverBackColor =
                Color.FromArgb(11, 93, 59);
            donationBtn.BackColor = Paper;
            donationBtn.ForeColor = Color.FromArgb(11, 93, 59);
            donationBtn.Width = 118;
            donationBtn.Height = 40;
            donationBtn.Cursor = Cursors.Hand;
            donationBtn.MouseEnter += delegate
            {
                donationBtn.BackColor = Color.FromArgb(11, 93, 59);
                donationBtn.ForeColor = Color.White;
            };
            donationBtn.MouseLeave += delegate
            {
                donationBtn.BackColor = Paper;
                donationBtn.ForeColor = Color.FromArgb(11, 93, 59);
            };
            donationBtn.Click += delegate
            {
                try
                {
                    Process.Start(new ProcessStartInfo(
                        "https://rdb-bd.github.io/donate/")
                        { UseShellExecute = true });
                }
                catch { }
            };
            top.Controls.Add(donationBtn);

            top.Resize += delegate { LayoutTop(top); };
            StyleChips();

            images = new ImageList();
            images.ImageSize = new Size(20, 20);
            images.ColorDepth = ColorDepth.Depth32Bit;
            images.Images.Add(MakeFolderIcon());
            images.Images.Add(MakeFileIcon());

            list = new ListView();
            list.Dock = DockStyle.Fill;
            list.View = View.Details;
            list.VirtualMode = true;
            list.FullRowSelect = true;
            list.MultiSelect = true;
            list.GridLines = false;
            list.HideSelection = false;
            list.OwnerDraw = true;
            list.Font = new Font("Segoe UI", 10.5f);
            list.BorderStyle = BorderStyle.None;
            list.DrawColumnHeader += DrawHeader;
            list.DrawItem += DrawRowItem;
            list.DrawSubItem += DrawRowSubItem;
            list.SelectedIndexChanged += delegate { RestartPreviewTimer(); };
            list.MouseMove += delegate(object sender, MouseEventArgs ev)
            {
                if (hoverIndex >= 0 && hoverIndex < list.VirtualListSize &&
                    list.GetItemRect(hoverIndex).Contains(ev.Location))
                    return;
                ListViewItem item = list.GetItemAt(ev.X, ev.Y);
                int index = item == null ? -1 : item.Index;
                if (index == hoverIndex) return;
                int old = hoverIndex;
                hoverIndex = index;
                if (old >= 0 && old < list.VirtualListSize)
                    list.Invalidate(list.GetItemRect(old));
                if (index >= 0)
                    list.Invalidate(list.GetItemRect(index));
            };
            list.MouseLeave += delegate
            {
                int old = hoverIndex;
                hoverIndex = -1;
                if (old >= 0 && old < list.VirtualListSize)
                    list.Invalidate(list.GetItemRect(old));
            };
            list.ItemDrag += delegate
            {
                string[] paths = SelectedPaths();
                if (paths.Length > 0)
                    list.DoDragDrop(new DataObject(DataFormats.FileDrop, paths),
                        DragDropEffects.Copy);
            };
            list.SmallImageList = images;
            try
            {
                typeof(ListView).GetProperty("DoubleBuffered",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic)
                    .SetValue(list, true, null);
            }
            catch { }
            list.Columns.Add("Name", 360);
            list.Columns.Add("Folder", 420);
            list.Columns.Add("Size", 92);
            list.Columns.Add("Modified", 152);
            list.Columns.Add("Type", 142);
            list.RetrieveVirtualItem += RetrieveItem;
            list.ColumnClick += ColumnClicked;
            list.DoubleClick += delegate { OpenSelected(false); };
            list.KeyDown += ListKeyDown;
            split = new SplitContainer();
            split.Dock = DockStyle.Fill;
            split.SplitterWidth = 4;
            split.BackColor = Hairline;
            split.Panel1.BackColor = Color.White;
            split.Panel2Collapsed = true;
            split.Panel2.BackColor = Paper;
            split.Panel1.Controls.Add(list);
            BuildPreviewPanel(split.Panel2);
            Controls.Add(split);
            split.BringToFront();
            Load += delegate
            {
                try { split.SplitterDistance = Math.Max(560, Width - 360); }
                catch { }
            };

            Panel bottom = new Panel();
            bottom.Dock = DockStyle.Bottom;
            bottom.Height = 34;
            bottom.BackColor = Paper;
            bottom.Paint += delegate(object sender, PaintEventArgs ev)
            {
                ev.Graphics.DrawLine(HairlinePen, 0, 0, bottom.Width, 0);
            };
            Controls.Add(bottom);

            statusLabel = new Label();
            statusLabel.Dock = DockStyle.Fill;
            statusLabel.TextAlign = ContentAlignment.MiddleLeft;
            statusLabel.Padding = new Padding(32, 0, 0, 0);
            statusLabel.ForeColor = Muted;
            statusLabel.Font = new Font("Segoe UI", 8.5f);
            bottom.Controls.Add(statusLabel);
            indexProgress = new ProgressBar();
            indexProgress.Style = ProgressBarStyle.Marquee;
            indexProgress.MarqueeAnimationSpeed = 30;
            indexProgress.Width = 180;
            indexProgress.Height = 14;
            indexProgress.Anchor = AnchorStyles.Right | AnchorStyles.Top;
            indexProgress.Location = new Point(900, 10);
            indexProgress.Visible = false;
            bottom.Controls.Add(indexProgress);
            bottom.Resize += delegate
            {
                indexProgress.Location = new Point(
                    bottom.ClientSize.Width - 212, 10);
            };

            rowMenu = new ContextMenuStrip();
            StyleMenu(rowMenu);
            rowMenu.Items.Add("Open", null, delegate { OpenSelected(false); });
            rowMenu.Items.Add("Open containing folder", null, delegate { OpenSelected(true); });
            rowMenu.Items.Add("Copy full path", null, delegate { CopySelectedPath(); });
            rowMenu.Items.Add("Copy name", null, delegate
            {
                FileEntry e = SelectedEntry();
                if (e != null) Clipboard.SetText(e.Name);
            });
            rowMenu.Items.Add(new ToolStripSeparator());
            rowMenu.Items.Add("Copy file (Ctrl+C)", null,
                delegate { CopySelectedFiles(); });
            rowMenu.Items.Add("Rename (F2)", null,
                delegate { RenameSelected(); });
            rowMenu.Items.Add("Properties", null,
                delegate { ShowProperties(); });
            rowMenu.Items.Add("Delete to Recycle Bin", null,
                delegate { DeleteSelectedToRecycleBin(); });
            list.ContextMenuStrip = rowMenu;
            list.MouseDown += delegate(object s, MouseEventArgs ev)
            {
                if (ev.Button == MouseButtons.Right)
                {
                    ListViewItem item = list.GetItemAt(ev.X, ev.Y);
                    if (item != null && !list.SelectedIndices.Contains(item.Index))
                    {
                        list.SelectedIndices.Clear();
                        list.SelectedIndices.Add(item.Index);
                    }
                }
            };

            tray = new NotifyIcon();
            tray.Text = "RDB Search (Ctrl+Alt+F)";
            try { tray.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch { tray.Icon = SystemIcons.Application; }
            ContextMenuStrip trayMenu = new ContextMenuStrip();
            StyleMenu(trayMenu);
            trayMenu.Items.Add("Show RDB Search", null, delegate { ShowWindow(); });
            trayMenu.Items.Add("Rescan drives", null, delegate { StartIndexing(); });
            trayMenu.Items.Add("Uninstall RDB Search", null,
                delegate { UninstallApp(); });
            trayMenu.Items.Add("Exit", null, delegate { reallyClose = true; Close(); });
            tray.ContextMenuStrip = trayMenu;
            tray.DoubleClick += delegate { ShowWindow(); };
            tray.Visible = true;

            uiTimer = new System.Windows.Forms.Timer();
            uiTimer.Interval = 400;
            uiTimer.Tick += delegate { UpdateStatus(); };
            uiTimer.Start();

            searchTimer = new System.Windows.Forms.Timer();
            searchTimer.Interval = 40;
            searchTimer.Tick += delegate { searchTimer.Stop(); RunSearch(); };

            watchTimer = new System.Windows.Forms.Timer();
            watchTimer.Interval = 4000;
            watchTimer.Tick += delegate
            {
                ApplyWatchEvents();
                BackgroundSaveIfNeeded();
            };
            watchTimer.Start();

            previewTimer = new System.Windows.Forms.Timer();
            previewTimer.Interval = 160;
            previewTimer.Tick += delegate
            {
                previewTimer.Stop();
                UpdatePreview();
            };

            fadeTimer = new System.Windows.Forms.Timer();
            fadeTimer.Interval = 16;
            fadeTimer.Tick += delegate
            {
                Opacity = Math.Min(1.0, Opacity + 0.25);
                if (Opacity >= 1.0) fadeTimer.Stop();
            };
            fadeTimer.Start();

            FormClosing += delegate(object s, FormClosingEventArgs ev)
            {
                // The X button closes the app fully, like any normal
                // program. Hiding to the tray here trapped the user:
                // the window was gone but the app was still running,
                // so reopening only showed "already running".
                reallyClose = true;
                if (showSignal != null)
                {
                    try { showSignal.Set(); } catch { }
                }
            };
            Load += delegate
            {
                LayoutTop(top);
                SendMessage(searchBox.Handle, EM_SETCUEBANNER, IntPtr.Zero,
                    "Search files...");
                RegisterHotKey(Handle, 1, 0x0002 | 0x0001, (uint)Keys.F); // Ctrl+Alt+F
                RunSearch();
                searchBox.Focus();
                if (startHidden) Hide();
            };
            FormClosed += delegate
            {
                // Last background save, so nothing learned is lost.
                try
                {
                    if (uninstalling) { }
                    else
                    if (indexing && crawler != null)
                        IndexStore.Save(crawler.SnapshotPartial(), false);
                    else if (entries.Count > 0)
                    {
                        List<FileEntry> snap;
                        lock (entriesGate) { snap = new List<FileEntry>(entries); }
                        IndexStore.Save(snap, indexComplete);
                    }
                }
                catch { }
                UnregisterHotKey(Handle, 1);
                tray.Visible = false;
            };

            // Load saved index first so search works in the first second,
            // then refresh it in the background.
            try
            {
                showSignal = new EventWaitHandle(false,
                    EventResetMode.AutoReset, "RDBSearchShowWindow");
                Thread signalThread = new Thread(delegate()
                {
                    while (!reallyClose)
                    {
                        showSignal.WaitOne();
                        if (reallyClose) break;
                        try
                        {
                            BeginInvoke((MethodInvoker)delegate
                            {
                                ShowWindow();
                            });
                        }
                        catch { break; }
                    }
                });
                signalThread.IsBackground = true;
                signalThread.Start();
            }
            catch { }

            entries = IndexStore.Load(out indexComplete);
            RebuildPathMap();
            // Replay live changes saved in the journal last time.
            List<string> journal = IndexStore.LoadJournal();
            if (journal.Count > 0) ApplyPaths(journal, false);
            SortByName(entries);
            RunSearch();
            // Full crawl only when there is no index yet, or it is a day
            // old. Otherwise the saved index plus live watching is
            // enough, and startup stays instant and light.
            bool freshIndex = indexComplete && entries.Count > 0 &&
                File.Exists(IndexStore.IndexFile) &&
                DateTime.Now - File.GetLastWriteTime(IndexStore.IndexFile) <
                    TimeSpan.FromDays(1);
            if (!freshIndex) StartIndexing();
            StartWatchers();
            formReady = true;
        }

        Button MakeHeaderButton(string text)
        {
            Button b = new Button();
            b.Text = text;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderColor = Hairline;
            b.FlatAppearance.MouseOverBackColor = AccentSoft;
            b.FlatAppearance.MouseDownBackColor = AccentSoft;
            b.BackColor = Color.White;
            b.ForeColor = Ink;
            b.Font = new Font("Segoe UI", 9f);
            b.Width = 78;
            b.Height = 30;
            b.Cursor = Cursors.Hand;
            return b;
        }

        static void StyleMenu(ContextMenuStrip menu)
        {
            menu.Font = new Font("Segoe UI", 10f);
            menu.BackColor = Color.White;
            menu.ForeColor = Ink;
            menu.ShowImageMargin = false;
            menu.Padding = new Padding(4, 6, 4, 6);
        }

        void StyleChips()
        {
            string selected = categoryBox.SelectedItem as string;
            foreach (Button b in chipButtons)
            {
                bool on = (string)b.Tag == selected;
                b.BackColor = Paper;
                b.ForeColor = on ? Ink : Muted;
                b.Font = on ? TabFontBold : TabFont;
                b.Invalidate();
            }
        }

        void PaintTab(object sender, PaintEventArgs e)
        {
            Button b = (Button)sender;
            string selected = categoryBox.SelectedItem as string;
            if ((string)b.Tag != selected) return;
            e.Graphics.DrawLine(AccentPen2, 2, b.Height - 3,
                b.Width - 14, b.Height - 3);
        }

        void PaintSearchPanel(object sender, PaintEventArgs e)
        {
            Panel panel = (Panel)sender;
            e.Graphics.DrawLine(searchBox.Focused ? AccentPen2 : HairlinePen,
                0, panel.Height - 2, panel.Width, panel.Height - 2);
        }

        static GraphicsPath RoundedRect(Rectangle r, int radius)
        {
            GraphicsPath path = new GraphicsPath();
            int d = radius * 2;
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        void LayoutTop(Panel top)
        {
            int w = top.ClientSize.Width;
            titleLabel.Location = new Point(32, 16);
            subtitleLabel.Location = new Point(34, 54);
            menuBtn.Location = new Point(w - 80, 18);
            donationBtn.Location = new Point(w - 212, 18);
            searchPanel.Location = new Point(32, 82);
            searchPanel.Width = Math.Max(300, w - 64);
            searchPanel.Height = 50;
            searchBox.Width = searchPanel.Width - 8;
            searchPanel.Invalidate();

            int x = 30;
            foreach (Button b in chipButtons)
            {
                b.Location = new Point(x, 140);
                x += b.Width + 6;
            }
        }

        void ShowMainMenu()
        {
            if (mainMenu == null)
            {
                mainMenu = new ContextMenuStrip();
                StyleMenu(mainMenu);
                mainMenu.Items.Add("Rescan drives  (F5)", null,
                    delegate { StartIndexing(); });
                mainMenu.Items.Add(new ToolStripSeparator());
                fastMenuItem = new ToolStripMenuItem("Fast mode");
                fastMenuItem.Click += delegate
                {
                    fastModeBox.Checked = !fastModeBox.Checked;
                };
                mainMenu.Items.Add(fastMenuItem);
                previewMenuItem = new ToolStripMenuItem("Preview panel  (Ctrl+P)");
                previewMenuItem.Click += delegate
                {
                    previewBox.Checked = !previewBox.Checked;
                };
                mainMenu.Items.Add(previewMenuItem);
                autoMenuItem = new ToolStripMenuItem("Start with Windows");
                autoMenuItem.Click += delegate
                {
                    startWithWindowsBox.Checked = !startWithWindowsBox.Checked;
                };
                mainMenu.Items.Add(autoMenuItem);
                mainMenu.Items.Add(new ToolStripSeparator());
                mainMenu.Items.Add("Search history", null,
                    delegate { ShowHistoryMenu(); });
                mainMenu.Items.Add("Export results  (Ctrl+E)", null,
                    delegate { ExportResults(); });
                mainMenu.Items.Add(new ToolStripSeparator());
                mainMenu.Items.Add("Uninstall RDB Search", null,
                    delegate { UninstallApp(); });
            }
            fastMenuItem.Checked = fastModeBox.Checked;
            previewMenuItem.Checked = previewBox.Checked;
            autoMenuItem.Checked = startWithWindowsBox.Checked;
            mainMenu.Show(menuBtn, new Point(menuBtn.Width - 220, menuBtn.Height));
        }

        void FormKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Control && e.KeyCode == Keys.F)
            {
                searchBox.Focus();
                searchBox.SelectAll();
                e.SuppressKeyPress = true;
            }
            else if (e.KeyCode == Keys.F5)
            {
                StartIndexing();
                e.SuppressKeyPress = true;
            }
            else if (e.Control && e.KeyCode == Keys.E)
            {
                ExportResults();
                e.SuppressKeyPress = true;
            }
            else if (e.Control && e.KeyCode == Keys.P)
            {
                previewBox.Checked = !previewBox.Checked;
                e.SuppressKeyPress = true;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY)
            {
                if (Visible && Form.ActiveForm == this) Hide();
                else ShowWindow();
            }
            base.WndProc(ref m);
        }

        void ShowWindow()
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
            searchBox.Focus();
            searchBox.SelectAll();
        }

        static void SortByName(List<FileEntry> list)
        {
            list.Sort(delegate(FileEntry a, FileEntry b)
            {
                int cmp = string.Compare(a.LowerName, b.LowerName,
                    StringComparison.Ordinal);
                if (cmp == 0) cmp = string.Compare(a.LowerDir, b.LowerDir,
                    StringComparison.Ordinal);
                return cmp;
            });
        }

        void RebuildPathMap()
        {
            byPath.Clear();
            foreach (FileEntry e in entries) byPath[e.FullPath] = e;
        }

        void StartIndexing()
        {
            if (indexing) return;
            indexing = true;
            crawler = new Crawler();
            crawler.FastMode = fastModeBox.Checked;
            Crawler c = crawler;
            Thread t = new Thread(delegate()
            {
                List<FileEntry> fresh = c.CrawlAll();
                SortByName(fresh);
                lock (entriesGate)
                {
                    entries = fresh;
                    RebuildPathMap();
                }
                try { IndexStore.Save(fresh, true); } catch { }
                indexComplete = true;
                indexing = false;
                recentCache = null;
                try
                {
                    BeginInvoke((MethodInvoker)delegate { RunSearch(); UpdateStatus(); });
                }
                catch { }
            });
            t.IsBackground = true;
            t.Start();
        }

        void StartWatchers()
        {
            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady) continue;
                    if (d.DriveType != DriveType.Fixed &&
                        d.DriveType != DriveType.Removable) continue;
                    FileSystemWatcher w = new FileSystemWatcher(d.RootDirectory.FullName);
                    w.IncludeSubdirectories = true;
                    w.NotifyFilter = NotifyFilters.FileName |
                                     NotifyFilters.DirectoryName |
                                     NotifyFilters.Size |
                                     NotifyFilters.LastWrite;
                    w.Created += WatchEvent;
                    w.Changed += WatchEvent;
                    w.Deleted += WatchEvent;
                    w.Renamed += delegate(object s, RenamedEventArgs ev)
                    {
                        QueueWatch(ev.OldFullPath);
                        QueueWatch(ev.FullPath);
                    };
                    w.EnableRaisingEvents = true;
                    watchers.Add(w);
                }
                catch { }
            }
        }

        void WatchEvent(object s, FileSystemEventArgs ev) { QueueWatch(ev.FullPath); }

        void QueueWatch(string path)
        {
            if (path.StartsWith(IndexStore.AppDir, StringComparison.OrdinalIgnoreCase))
                return;
            string lower = path.ToLowerInvariant();
            if (lower.IndexOf("\\appdata\\local\\temp\\") >= 0 ||
                lower.IndexOf("\\appdata\\local\\packages\\") >= 0 ||
                lower.IndexOf("\\appdata\\local\\google\\") >= 0 ||
                lower.IndexOf("\\appdata\\local\\microsoft\\") >= 0 ||
                lower.IndexOf("\\appdata\\local\\mozilla\\") >= 0 ||
                lower.IndexOf("\\cache\\") >= 0 ||
                lower.IndexOf("\\windows\\logs\\") >= 0 ||
                lower.IndexOf("\\windows\\prefetch\\") >= 0 ||
                lower.IndexOf("\\node_modules\\") >= 0)
                return;
            lock (watchGate)
            {
                if (pendingWatch.Count < 20000 && pendingSet.Add(path))
                    pendingWatch.Enqueue(path);
            }
        }

        void ApplyWatchEvents()
        {
            List<string> paths = new List<string>();
            lock (watchGate)
            {
                while (pendingWatch.Count > 0) paths.Add(pendingWatch.Dequeue());
                pendingSet.Clear();
            }
            if (paths.Count == 0) return;
            if (indexing)
            {
                // Keep the events, apply them after the crawl finishes.
                lock (watchGate)
                {
                    foreach (string p in paths)
                        if (pendingWatch.Count < 20000 && pendingSet.Add(p))
                            pendingWatch.Enqueue(p);
                }
                return;
            }
            if (ApplyPaths(paths, true)) RunSearch();
        }

        // Applies created, changed and deleted paths in one batch.
        // Removals happen in a single pass, updates edit the existing
        // entry in place, so a burst of file activity stays cheap.
        bool ApplyPaths(List<string> paths, bool writeJournal)
        {
            HashSet<string> unique = new HashSet<string>(
                paths, StringComparer.OrdinalIgnoreCase);
            List<string> changedPaths = new List<string>();
            lock (entriesGate)
            {
                HashSet<string> dead = new HashSet<string>(
                    StringComparer.OrdinalIgnoreCase);
                List<string> deadPrefixes = new List<string>();
                foreach (string path in unique)
                {
                    bool exists = File.Exists(path) || Directory.Exists(path);
                    FileEntry old;
                    bool known = byPath.TryGetValue(path, out old);
                    if (!exists)
                    {
                        if (known)
                        {
                            dead.Add(path);
                            if (old.IsDir)
                                deadPrefixes.Add(path.TrimEnd('\\') + "\\");
                            changedPaths.Add(path);
                        }
                    }
                    else
                    {
                        try
                        {
                            FileAttributes attr = File.GetAttributes(path);
                            bool isDir = (attr & FileAttributes.Directory) != 0;
                            long size = isDir ? -1 : new FileInfo(path).Length;
                            FileEntry fresh = IndexStore.MakeEntry(path, size,
                                File.GetLastWriteTime(path), isDir);
                            if (known)
                            {
                                old.Size = fresh.Size;
                                old.Modified = fresh.Modified;
                                old.IsDir = fresh.IsDir;
                                old.Ext = fresh.Ext;
                            }
                            else
                            {
                                entries.Add(fresh);
                                byPath[path] = fresh;
                            }
                            changedPaths.Add(path);
                        }
                        catch { }
                    }
                }
                if (dead.Count > 0)
                {
                    entries.RemoveAll(delegate(FileEntry e)
                    {
                        if (dead.Contains(e.FullPath)) return true;
                        foreach (string prefix in deadPrefixes)
                            if (e.FullPath.StartsWith(prefix,
                                    StringComparison.OrdinalIgnoreCase))
                                return true;
                        return false;
                    });
                    foreach (string path in dead) byPath.Remove(path);
                    if (deadPrefixes.Count > 0) RebuildPathMap();
                }
            }
            if (changedPaths.Count == 0) return false;
            if (writeJournal) IndexStore.AppendJournal(changedPaths);
            return true;
        }

        // During the first crawl, progress is saved in the background
        // every 2 minutes, so a shutdown mid-crawl keeps what was
        // found. Live changes go to the tiny journal instead, and the
        // full index is written on exit. Rewriting the whole index
        // every few seconds was one reason the app felt slow.
        void BackgroundSaveIfNeeded()
        {
            if (!indexing || crawler == null) return;
            if (DateTime.Now - lastBackgroundSave < TimeSpan.FromMinutes(2))
                return;
            lastBackgroundSave = DateTime.Now;
            Crawler c = crawler;
            Thread t = new Thread(delegate()
            {
                try
                {
                    IndexStore.Save(c.SnapshotPartial(), false);
                }
                catch { }
            });
            t.IsBackground = true;
            t.Priority = ThreadPriority.BelowNormal;
            t.Start();
        }

        void RestartSearchTimer()
        {
            searchTimer.Stop();
            searchTimer.Start();
        }

        static string FirstPlainTermOf(List<string> terms)
        {
            foreach (string term in terms)
                if (term.IndexOf(':') < 0 && term.IndexOf('*') < 0 &&
                    term.IndexOf('?') < 0 && term.IndexOf('\\') < 0)
                    return term;
            return "";
        }

        static int Score(FileEntry e, string term, string spaceTerm,
            string dashTerm, string underTerm, DateTime now)
        {
            int score = 0;
            if (term.Length > 0)
            {
                if (e.LowerName.StartsWith(term)) score += 100;
                else if (e.LowerName.IndexOf(spaceTerm,
                             StringComparison.Ordinal) >= 0 ||
                         e.LowerName.IndexOf(dashTerm,
                             StringComparison.Ordinal) >= 0 ||
                         e.LowerName.IndexOf(underTerm,
                             StringComparison.Ordinal) >= 0)
                    score += 60;
                else score += 20;
            }
            string dir = e.LowerDir;
            if (dir.IndexOf("\\desktop") >= 0 ||
                dir.IndexOf("\\documents") >= 0 ||
                dir.IndexOf("\\downloads") >= 0 ||
                dir.IndexOf("\\pictures") >= 0 ||
                dir.IndexOf("\\music") >= 0 ||
                dir.IndexOf("\\videos") >= 0)
                score += 50;
            else if (dir.IndexOf("\\appdata\\") >= 0)
                score -= 100;
            else if (dir.IndexOf("\\windows") >= 0 ||
                     dir.IndexOf("\\program files") >= 0)
                score -= 40;
            else score += 20;
            if (!e.IsDir && e.Ext.Length > 0) score += 5;
            double days = (now - e.Modified).TotalDays;
            if (days < 7) score += 10;
            else if (days < 30) score += 5;
            score -= Math.Min(20, e.FullPath.Length / 12);
            return score;
        }

        void RunSearch()
        {
            int version = ++searchVersion;
            string query = searchBox.Text.Trim();
            string category = categoryBox.SelectedItem as string;
            if (category == null) category = "All";
            List<string> terms = SearchEngine.SplitTerms(query);
            int col = sortColumn;
            bool asc = sortAsc;
            const int MaxShown = 5000;

            Thread t = new Thread(delegate()
            {
                // One search at a time. Stale keystrokes waiting here
                // quit immediately instead of piling up behind.
                lock (searchGate)
                {
                    if (version != searchVersion) return;
                    Stopwatch sw = Stopwatch.StartNew();
                    List<FileEntry> found = new List<FileEntry>();
                    int total;
                    int matches = 0;
                    lock (entriesGate)
                    {
                        total = entries.Count;
                        if (terms.Count == 0 && category == "All" && col == 0)
                        {
                            // Empty search: recent real files first,
                            // like a professional home screen. Cached,
                            // so clearing the box stays instant.
                            matches = total;
                            if (recentCache == null)
                            {
                                List<FileEntry> real = new List<FileEntry>();
                                foreach (FileEntry e in entries)
                                {
                                    if (e.IsDir) continue;
                                    if (e.LowerDir.IndexOf("\\appdata\\") >= 0)
                                        continue;
                                    real.Add(e);
                                }
                                // Sort by tick keys with the fast
                                // intrinsic sort, newest last, then
                                // take the newest page reversed.
                                FileEntry[] arr = real.ToArray();
                                long[] ticks = new long[arr.Length];
                                for (int i = 0; i < arr.Length; i++)
                                    ticks[i] = arr[i].Modified.Ticks;
                                Array.Sort(ticks, arr);
                                int take = Math.Min(MaxShown, arr.Length);
                                List<FileEntry> newest =
                                    new List<FileEntry>(take);
                                for (int i = 0; i < take; i++)
                                    newest.Add(arr[arr.Length - 1 - i]);
                                recentCache = newest;
                            }
                            found.AddRange(recentCache);
                        }
                        else
                        {
                            int seen = 0;
                            bool allCategory = category == "All";
                            // The common case is one plain word. Match
                            // it directly instead of re-checking term
                            // prefixes for every indexed file.
                            string plain = terms.Count == 1 &&
                                FirstPlainTermOf(terms) == terms[0]
                                ? terms[0] : null;
                            int cap = (terms.Count > 0 && col == 0)
                                ? 30000 : MaxShown;
                            foreach (FileEntry e in entries)
                            {
                                if ((++seen & 0xFFFF) == 0 &&
                                    version != searchVersion)
                                    return;
                                if (!allCategory &&
                                    !SearchEngine.InCategory(e, category))
                                    continue;
                                if (plain != null)
                                {
                                    if (e.LowerName.IndexOf(plain,
                                        StringComparison.Ordinal) < 0)
                                        continue;
                                }
                                else if (terms.Count > 0 &&
                                    !SearchEngine.Matches(e, terms)) continue;
                                matches++;
                                if (found.Count < cap) found.Add(e);
                            }
                            if (col == 0 && terms.Count > 0)
                            {
                                // Relevance first: his own folders and
                                // name matches on top, app internals
                                // last. Each score is computed once.
                                // Scoring inside the sort comparer
                                // recomputed it O(n log n) times and
                                // was the main search slowdown.
                                string firstTerm = FirstPlainTermOf(terms);
                                string spaceTerm = " " + firstTerm;
                                string dashTerm = "-" + firstTerm;
                                string underTerm = "_" + firstTerm;
                                DateTime now = DateTime.Now;
                                int count = found.Count;
                                int[] scores = new int[count];
                                int[] order = new int[count];
                                for (int i = 0; i < count; i++)
                                {
                                    scores[i] = Score(found[i], firstTerm,
                                        spaceTerm, dashTerm, underTerm, now);
                                    order[i] = i;
                                }
                                List<FileEntry> ranked = found;
                                Array.Sort(order, delegate(int a, int b)
                                {
                                    int cmp = scores[b].CompareTo(scores[a]);
                                    if (cmp == 0) cmp = string.Compare(
                                        ranked[a].LowerName,
                                        ranked[b].LowerName,
                                        StringComparison.Ordinal);
                                    return cmp;
                                });
                                int take = Math.Min(MaxShown, count);
                                List<FileEntry> top =
                                    new List<FileEntry>(take);
                                for (int i = 0; i < take; i++)
                                    top.Add(ranked[order[i]]);
                                found = top;
                            }
                            else if (col == 0)
                            {
                                if (!asc) found.Reverse();
                            }
                            else
                            {
                                found.Sort(delegate(FileEntry a, FileEntry b)
                                {
                                    int cmp;
                                    if (col == 2) cmp = a.Size.CompareTo(b.Size);
                                    else if (col == 3)
                                        cmp = a.Modified.CompareTo(b.Modified);
                                    else if (col == 1) cmp = string.Compare(
                                        a.LowerDir, b.LowerDir,
                                        StringComparison.Ordinal);
                                    else cmp = string.Compare(a.Ext, b.Ext,
                                        StringComparison.Ordinal);
                                    if (cmp == 0) cmp = string.Compare(
                                        a.LowerName, b.LowerName,
                                        StringComparison.Ordinal);
                                    return asc ? cmp : -cmp;
                                });
                            }
                        }
                    }
                    sw.Stop();
                    long ms = sw.ElapsedMilliseconds;
                    int shown = found.Count;
                    int matchCount = matches;
                    string shownTerm = FirstPlainTermOf(terms);
                    bool recentShown = terms.Count == 0 &&
                        category == "All" && col == 0;
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            if (version != searchVersion) return;
                            results = found;
                            highlightTerm = shownTerm;
                            hoverIndex = -1;
                            list.VirtualListSize = results.Count;
                            list.Invalidate();
                            string head = recentShown
                                ? "Recent files"
                                : matchCount == 0
                                    ? "No results"
                                    : matchCount > shown
                                        ? string.Format(
                                            "First {0:N0} of {1:N0} results",
                                            shown, matchCount)
                                        : string.Format("{0:N0} results",
                                            matchCount);
                            statusLabel.Text = string.Format(
                                "{0}   ·   {1:N0} items indexed   ·   {2} ms{3}",
                                head, total, ms,
                                indexing
                                    ? "   ·   indexing in background"
                                    : "");
                        });
                    }
                    catch { }
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        void UpdateStatus()
        {
            if (indexProgress != null &&
                indexProgress.Visible != indexing)
                indexProgress.Visible = indexing;
            if (!indexing || crawler == null) return;
            string text = string.Format(
                "Indexing   ·   {0:N0} items found so far   ·   " +
                "search already works, progress saves in the background",
                crawler.Found);
            if (statusLabel.Text != text) statusLabel.Text = text;
        }

        static Bitmap MakeFolderIcon()
        {
            Bitmap bmp = new Bitmap(16, 16);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                using (SolidBrush b = new SolidBrush(Color.FromArgb(250, 199, 68)))
                {
                    g.FillRectangle(b, 1, 3, 6, 3);
                    g.FillRectangle(b, 1, 5, 14, 9);
                }
                using (Pen pen = new Pen(Color.FromArgb(196, 145, 20)))
                    g.DrawRectangle(pen, 1, 5, 13, 8);
            }
            return bmp;
        }

        static Bitmap MakeFileIcon()
        {
            Bitmap bmp = new Bitmap(16, 16);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                g.FillRectangle(Brushes.White, 3, 1, 10, 14);
                using (Pen pen = new Pen(Color.FromArgb(21, 101, 192)))
                {
                    g.DrawRectangle(pen, 3, 1, 9, 13);
                    g.DrawLine(pen, 5, 6, 11, 6);
                    g.DrawLine(pen, 5, 9, 11, 9);
                    g.DrawLine(pen, 5, 12, 9, 12);
                }
            }
            return bmp;
        }

        // Real Windows Explorer icons, cached per file type.
        // One lookup per extension, never per file, so search
        // stays instant and rows look like the PC itself.
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct ShFileInfo
        {
            public IntPtr hIcon;
            public int iIcon;
            public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
            public string szTypeName;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SHGetFileInfo(string path, uint attributes,
            ref ShFileInfo info, uint size, uint flags);

        [DllImport("user32.dll")]
        static extern bool DestroyIcon(IntPtr icon);

        int ShellIcon(string key, string samplePath, uint attributes)
        {
            int index;
            if (iconCache.TryGetValue(key, out index)) return index;
            index = key == "folder" ? 0 : 1;
            try
            {
                ShFileInfo info = new ShFileInfo();
                // SHGFI_ICON | SHGFI_SMALLICON | SHGFI_USEFILEATTRIBUTES
                IntPtr result = SHGetFileInfo(samplePath, attributes,
                    ref info, (uint)Marshal.SizeOf(info),
                    0x000000100 | 0x000000001 | 0x000000010);
                if (result != IntPtr.Zero && info.hIcon != IntPtr.Zero)
                {
                    using (Icon icon = Icon.FromHandle(info.hIcon))
                    using (Bitmap bmp = icon.ToBitmap())
                    {
                        images.Images.Add(new Bitmap(bmp));
                        index = images.Images.Count - 1;
                    }
                    DestroyIcon(info.hIcon);
                }
            }
            catch { }
            iconCache[key] = index;
            return index;
        }

        static string FriendlyFolder(string dir)
        {
            string shown = dir;
            if (HomePath.Length > 0 && dir.StartsWith(HomePath,
                StringComparison.OrdinalIgnoreCase))
                shown = "Home" + dir.Substring(HomePath.Length);
            return shown.Replace("\\", "  ›  ");
        }

        static string FriendlyType(FileEntry e)
        {
            if (e.IsDir) return "Folder";
            switch (e.Ext)
            {
                case "pdf": return "PDF Document";
                case "doc": case "docx": return "Word Document";
                case "xls": case "xlsx": case "csv": return "Excel Worksheet";
                case "ppt": case "pptx": return "PowerPoint";
                case "jpg": case "jpeg": case "png": case "gif":
                case "bmp": case "webp": return "Image";
                case "mp4": case "mkv": case "avi": case "mov":
                case "webm": return "Video";
                case "mp3": case "wav": case "flac": case "m4a":
                    return "Audio";
                case "zip": case "rar": case "7z": return "Archive";
                case "exe": case "msi": return "Application";
                case "txt": case "md": case "log": return "Text";
                case "": return "File";
                default: return e.Ext.ToUpperInvariant() + " File";
            }
        }

        int IconIndexFor(FileEntry e)
        {
            if (e.IsDir) return ShellIcon("folder", "folder", 0x10);
            if (e.Ext.Length == 0) return ShellIcon("file", "file", 0x80);
            return ShellIcon("." + e.Ext, "file." + e.Ext, 0x80);
        }

        void BuildPreviewPanel(Panel panel)
        {
            previewPanel = panel;
            panel.Padding = new Padding(16);

            Label heading = new Label();
            heading.Text = "Preview";
            heading.Font = new Font("Georgia", 14f);
            heading.ForeColor = Ink;
            heading.Height = 30;
            panel.Controls.Add(heading);

            previewImage = new PictureBox();
            previewImage.Height = 210;
            previewImage.SizeMode = PictureBoxSizeMode.Zoom;
            previewImage.BackColor = Color.White;
            previewImage.BorderStyle = BorderStyle.None;
            panel.Controls.Add(previewImage);

            previewName = new Label();

            previewName.Font = new Font("Segoe UI", 12f, FontStyle.Bold);
            previewName.ForeColor = Ink;
            previewName.Height = 46;
            previewName.Text = "Select a file";
            panel.Controls.Add(previewName);

            previewMeta = new Label();

            previewMeta.Font = new Font("Segoe UI", 9f);
            previewMeta.ForeColor = Muted;
            previewMeta.Height = 86;
            panel.Controls.Add(previewMeta);

            FlowLayoutPanel actions = new FlowLayoutPanel();
            actions.Height = 40;
            actions.FlowDirection = FlowDirection.LeftToRight;
            Button openBtn = MakeHeaderButton("Open");
            openBtn.Click += delegate { OpenSelected(false); };
            Button folderBtn = MakeHeaderButton("Folder");
            folderBtn.Click += delegate { OpenSelected(true); };
            Button copyBtn = MakeHeaderButton("Copy path");
            copyBtn.Width = 92;
            copyBtn.Click += delegate { CopySelectedPath(); };
            actions.Controls.Add(openBtn);
            actions.Controls.Add(folderBtn);
            actions.Controls.Add(copyBtn);
            panel.Controls.Add(actions);

            previewText = new TextBox();

            previewText.Multiline = true;
            previewText.ReadOnly = true;
            previewText.ScrollBars = ScrollBars.Vertical;
            previewText.Font = new Font("Consolas", 9f);
            previewText.BackColor = Color.White;
            previewText.BorderStyle = BorderStyle.None;
            panel.Controls.Add(previewText);
            panel.Resize += delegate { LayoutPreview(panel); };
            LayoutPreview(panel);
        }


        void LayoutPreview(Panel panel)
        {
            int w = Math.Max(200, panel.ClientSize.Width - 32);
            int h = panel.ClientSize.Height;
            Control heading = panel.Controls[0];
            heading.Location = new Point(16, 12);
            previewImage.Location = new Point(16, 46);
            previewImage.Width = w;
            previewName.Location = new Point(16, 264);
            previewName.Width = w;
            previewMeta.Location = new Point(16, 312);
            previewMeta.Width = w;
            Control actions = panel.Controls[4];
            actions.Location = new Point(16, 402);
            actions.Width = w;
            previewText.Location = new Point(16, 448);
            previewText.Width = w;
            previewText.Height = Math.Max(60, h - 464);
        }

        void RestartPreviewTimer()
        {
            if (previewTimer == null) return;
            previewTimer.Stop();
            previewTimer.Start();
        }

        void UpdatePreview()
        {
            FileEntry e = SelectedEntry();
            if (e == null)
            {
                previewName.Text = "Select a file";
                previewMeta.Text = "";
                previewText.Text = "";
                SetPreviewImage(null);
                return;
            }
            previewName.Text = e.Name;
            previewMeta.Text =
                FriendlyType(e) +
                (e.IsDir ? "" : "   ·   " + SearchEngine.FormatSize(e.Size)) +
                "\r\nModified " +
                e.Modified.ToString("dd MMM yyyy, HH:mm") +
                "\r\n" + FriendlyFolder(e.Dir);
            previewText.Text = "";
            SetPreviewImage(null);
            if (e.IsDir) return;

            string[] imageExts = PreviewImageExts;
            string[] textExts = PreviewTextExts;
            try
            {
                if (Array.IndexOf(imageExts, e.Ext) >= 0 && e.Size < 30000000)
                {
                    using (FileStream fs = new FileStream(e.FullPath,
                        FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (Image img = Image.FromStream(fs))
                        SetPreviewImage(new Bitmap(img));
                }
                else if (Array.IndexOf(textExts, e.Ext) >= 0)
                {
                    using (FileStream fs = new FileStream(e.FullPath,
                        FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        byte[] buffer = new byte[Math.Min(65536, fs.Length)];
                        int read = fs.Read(buffer, 0, buffer.Length);
                        previewText.Text = Encoding.UTF8.GetString(buffer, 0, read);
                    }
                }
            }
            catch { }
        }

        void SetPreviewImage(Image image)
        {
            Image old = previewImage.Image;
            previewImage.Image = image;
            if (old != null) old.Dispose();
        }

        void DrawHeader(object sender, DrawListViewColumnHeaderEventArgs e)
        {
            e.Graphics.FillRectangle(WhiteBrush, e.Bounds);
            e.Graphics.DrawLine(HairlinePen, e.Bounds.Left,
                e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
            string arrow = sortColumn == e.ColumnIndex
                ? (sortAsc ? "  ↑" : "  ↓") : "";
            // Align the label with the row text below it: name text
            // starts after the icon, size is right aligned.
            int inset = e.ColumnIndex == 0 ? 32 : 6;
            Rectangle textBounds = new Rectangle(
                e.Bounds.Left + inset, e.Bounds.Top,
                e.Bounds.Width - inset - 6, e.Bounds.Height);
            TextFormatFlags align = e.ColumnIndex == 2
                ? TextFormatFlags.Right : TextFormatFlags.Left;
            TextRenderer.DrawText(e.Graphics,
                e.Header.Text.ToUpperInvariant() + arrow,
                HeaderFont, textBounds, Muted,
                align | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPadding);
        }

        void DrawRowItem(object sender, DrawListViewItemEventArgs e)
        {
            e.DrawDefault = false;
        }

        void DrawRowSubItem(object sender, DrawListViewSubItemEventArgs e)
        {
            // Pure white rows. Only the row under the cursor is
            // lightly marked, only the selected row is sage.
            bool selected = list.SelectedIndices.Contains(e.ItemIndex);
            bool hover = e.ItemIndex == hoverIndex;
            SolidBrush bg = selected ? SelectedBrush
                : hover ? HoverBrush : WhiteBrush;
            Rectangle cell = e.Bounds;
            if (e.ColumnIndex == 0)
                cell = new Rectangle(e.Bounds.Left, e.Bounds.Top,
                    list.Columns[0].Width, e.Bounds.Height);
            e.Graphics.FillRectangle(bg, cell);
            e.Graphics.DrawLine(RowLinePen, cell.Left, cell.Bottom - 1,
                cell.Right, cell.Bottom - 1);
            if (selected && e.ColumnIndex == 0)
                e.Graphics.FillRectangle(AccentBrush, cell.Left,
                    cell.Top, 3, cell.Height);

            Rectangle textBounds = cell;
            if (e.ColumnIndex == 0)
            {
                int icon = e.Item.ImageIndex;
                if (icon >= 0 && icon < images.Images.Count)
                    e.Graphics.DrawImage(images.Images[icon],
                        cell.Left + 8, cell.Top + 5, 16, 16);
                textBounds = new Rectangle(cell.Left + 32, cell.Top,
                    cell.Width - 36, cell.Height);

                // Highlight the matched part of the name. The term
                // is cached per search, not re-split per cell.
                string term = highlightTerm;
                string text = e.SubItem.Text;
                int at = term.Length == 0 ? -1
                    : text.IndexOf(term, StringComparison.OrdinalIgnoreCase);
                if (at >= 0)
                {
                    Font font = list.Font;
                    string before = text.Substring(0, at);
                    string hit = text.Substring(at, term.Length);
                    string after = text.Substring(at + term.Length);
                    int x = textBounds.Left;
                    x += DrawSegment(e.Graphics, before, font,
                        Ink, x, textBounds);
                    x += DrawSegment(e.Graphics, hit, RowBoldFont, Accent,
                        x, textBounds);
                    DrawSegment(e.Graphics, after, font,
                        Ink, x, textBounds);
                    return;
                }
            }
            TextFormatFlags align = e.ColumnIndex == 2
                ? TextFormatFlags.Right : TextFormatFlags.Left;
            TextRenderer.DrawText(e.Graphics, e.SubItem.Text, list.Font,
                textBounds,
                e.ColumnIndex == 0 ? Ink : Muted,
                align | TextFormatFlags.VerticalCenter |
                TextFormatFlags.EndEllipsis |
                TextFormatFlags.LeftAndRightPadding);
        }

        int DrawSegment(Graphics g, string text, Font font, Color color,
            int x, Rectangle bounds)
        {
            if (text.Length == 0) return 0;
            Size size = TextRenderer.MeasureText(g, text, font,
                new Size(int.MaxValue, bounds.Height),
                TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, text, font,
                new Rectangle(x, bounds.Top, size.Width + 2, bounds.Height),
                color, TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPadding);
            return size.Width;
        }

        string[] SelectedPaths()
        {
            List<string> paths = new List<string>();
            foreach (int i in list.SelectedIndices)
                if (i >= 0 && i < results.Count) paths.Add(results[i].FullPath);
            return paths.ToArray();
        }

        void ExportResults()
        {
            if (results.Count == 0) return;
            using (SaveFileDialog dialog = new SaveFileDialog())
            {
                dialog.Filter = "CSV file (*.csv)|*.csv|Text file (*.txt)|*.txt";
                dialog.FileName = "RDB-Search-results.csv";
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("Name,Folder,Size,Modified,Type,Full Path");
                foreach (FileEntry e in results)
                {
                    sb.AppendLine(string.Join(",", new string[] {
                        Csv(e.Name), Csv(e.Dir),
                        e.IsDir ? "" : e.Size.ToString(),
                        e.Modified.ToString("yyyy-MM-dd HH:mm"),
                        e.IsDir ? "Folder" : e.Ext,
                        Csv(e.FullPath) }));
                }
                File.WriteAllText(dialog.FileName, sb.ToString(), Encoding.UTF8);
                statusLabel.Text = "Exported " + results.Count.ToString("N0") +
                    " results to " + dialog.FileName;
            }
        }

        static string Csv(string value)
        {
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }

        string HistoryFile
        {
            get { return Path.Combine(IndexStore.AppDir, "history.txt"); }
        }

        void SaveHistory(string query)
        {
            query = query.Trim();
            if (query.Length < 2) return;
            try
            {
                List<string> items = LoadHistory();
                items.RemoveAll(delegate(string x)
                {
                    return string.Equals(x, query,
                        StringComparison.OrdinalIgnoreCase);
                });
                items.Insert(0, query);
                if (items.Count > 20) items.RemoveRange(20, items.Count - 20);
                File.WriteAllLines(HistoryFile, items.ToArray(), Encoding.UTF8);
            }
            catch { }
        }

        List<string> LoadHistory()
        {
            List<string> items = new List<string>();
            try
            {
                if (File.Exists(HistoryFile))
                    items.AddRange(File.ReadAllLines(HistoryFile, Encoding.UTF8));
            }
            catch { }
            return items;
        }

        void ShowHistoryMenu()
        {
            ContextMenuStrip menu = new ContextMenuStrip();
            List<string> items = LoadHistory();
            if (items.Count == 0)
                menu.Items.Add("No search history yet").Enabled = false;
            foreach (string item in items)
            {
                string captured = item;
                menu.Items.Add(captured, null, delegate
                {
                    searchBox.Text = captured;
                    searchBox.Focus();
                    RunSearch();
                });
            }
            menu.Show(menuBtn, new Point(menuBtn.Width - 220, menuBtn.Height));
        }

        void RetrieveItem(object sender, RetrieveVirtualItemEventArgs e)
        {
            if (e.ItemIndex < 0 || e.ItemIndex >= results.Count)
            {
                e.Item = new ListViewItem("");
                return;
            }
            FileEntry f = results[e.ItemIndex];
            if (f.ShownFolder == null)
            {
                f.ShownFolder = FriendlyFolder(f.Dir);
                f.ShownSize = f.IsDir ? "" : SearchEngine.FormatSize(f.Size);
                f.ShownDate = f.Modified == DateTime.MinValue
                    ? "" : f.Modified.ToString("dd MMM yyyy, HH:mm");
                f.ShownType = FriendlyType(f);
                f.ShownIcon = IconIndexFor(f);
            }
            ListViewItem item = new ListViewItem(f.Name);
            item.SubItems.Add(f.ShownFolder);
            item.SubItems.Add(f.ShownSize);
            item.SubItems.Add(f.ShownDate);
            item.SubItems.Add(f.ShownType);
            if (f.ShownIcon >= 0) item.ImageIndex = f.ShownIcon;
            e.Item = item;
        }

        void ColumnClicked(object sender, ColumnClickEventArgs e)
        {
            if (sortColumn == e.Column) sortAsc = !sortAsc;
            else { sortColumn = e.Column; sortAsc = true; }
            RunSearch();
        }

        FileEntry SelectedEntry()
        {
            if (list.SelectedIndices.Count == 0) return null;
            int i = list.SelectedIndices[0];
            if (i < 0 || i >= results.Count) return null;
            return results[i];
        }

        void OpenSelected(bool containingFolder)
        {
            FileEntry e = SelectedEntry();
            if (e == null) return;
            try
            {
                if (containingFolder)
                {
                    Process.Start("explorer.exe", "/select,\"" + e.FullPath + "\"");
                }
                else
                {
                    Process.Start(new ProcessStartInfo(e.FullPath)
                        { UseShellExecute = true });
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not open:\n" + e.FullPath + "\n\n" + ex.Message,
                    "RDB Search", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        void CopySelectedPath()
        {
            FileEntry e = SelectedEntry();
            if (e != null) Clipboard.SetText(e.FullPath);
        }

        void SearchBoxKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter)
            {
                SaveHistory(searchBox.Text);
                if (results.Count > 0)
                {
                    list.SelectedIndices.Clear();
                    list.SelectedIndices.Add(0);
                    OpenSelected(e.Control);
                }
                e.SuppressKeyPress = true;
            }
            else if (e.KeyCode == Keys.Down && results.Count > 0)
            {
                list.Focus();
                list.SelectedIndices.Clear();
                list.SelectedIndices.Add(0);
                list.EnsureVisible(0);
                e.SuppressKeyPress = true;
            }
            else if (e.KeyCode == Keys.Escape)
            {
                searchBox.Clear();
                e.SuppressKeyPress = true;
            }
        }

        void ListKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter)
            {
                OpenSelected(e.Control);
                e.SuppressKeyPress = true;
            }
            else if (e.Control && e.Shift && e.KeyCode == Keys.C)
            {
                CopySelectedPath();
                e.SuppressKeyPress = true;
            }
            else if (e.Control && e.KeyCode == Keys.C)
            {
                CopySelectedFiles();
                e.SuppressKeyPress = true;
            }
            else if (e.KeyCode == Keys.F2)
            {
                RenameSelected();
                e.SuppressKeyPress = true;
            }
            else if (e.KeyCode == Keys.Delete)
            {
                DeleteSelectedToRecycleBin();
                e.SuppressKeyPress = true;
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct ShellExecuteInfo
        {
            public int cbSize;
            public uint fMask;
            public IntPtr hwnd;
            public string lpVerb;
            public string lpFile;
            public string lpParameters;
            public string lpDirectory;
            public int nShow;
            public IntPtr hInstApp;
            public IntPtr lpIDList;
            public string lpClass;
            public IntPtr hkeyClass;
            public uint dwHotKey;
            public IntPtr hIcon;
            public IntPtr hProcess;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern bool ShellExecuteEx(ref ShellExecuteInfo info);

        void ShowProperties()
        {
            FileEntry e = SelectedEntry();
            if (e == null) return;
            ShellExecuteInfo info = new ShellExecuteInfo();
            info.cbSize = Marshal.SizeOf(info);
            info.fMask = 0x0000000C; // SEE_MASK_INVOKEIDLIST
            info.hwnd = Handle;
            info.lpVerb = "properties";
            info.lpFile = e.FullPath;
            info.nShow = 5;
            ShellExecuteEx(ref info);
        }

        void CopySelectedFiles()
        {
            string[] paths = SelectedPaths();
            if (paths.Length == 0) return;
            StringCollection files = new StringCollection();
            files.AddRange(paths);
            Clipboard.SetFileDropList(files);
            statusLabel.Text = paths.Length + " file(s) copied. Paste with Ctrl+V.";
        }

        void RenameSelected()
        {
            FileEntry e = SelectedEntry();
            if (e == null) return;
            string newName = PromptText("Rename", "New name:", e.Name);
            if (string.IsNullOrEmpty(newName) || newName == e.Name) return;
            if (newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                MessageBox.Show("That name contains characters Windows does not allow.",
                    "RDB Search", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            try
            {
                string target = Path.Combine(e.Dir, newName);
                if (e.IsDir) Directory.Move(e.FullPath, target);
                else File.Move(e.FullPath, target);
                statusLabel.Text = "Renamed to " + newName;
            }
            catch (Exception ex)
            {
                MessageBox.Show("Rename failed:\n" + ex.Message,
                    "RDB Search", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        string PromptText(string title, string label, string initial)
        {
            using (Form dialog = new Form())
            {
                dialog.Text = title;
                dialog.Width = 420;
                dialog.Height = 160;
                dialog.FormBorderStyle = FormBorderStyle.FixedDialog;
                dialog.StartPosition = FormStartPosition.CenterParent;
                dialog.MaximizeBox = false;
                dialog.MinimizeBox = false;
                Label text = new Label();
                text.Text = label;
                text.Location = new Point(16, 14);
                text.AutoSize = true;
                dialog.Controls.Add(text);
                TextBox input = new TextBox();
                input.Text = initial;
                input.Location = new Point(16, 40);
                input.Width = 372;
                dialog.Controls.Add(input);
                Button ok = new Button();
                ok.Text = "OK";
                ok.DialogResult = DialogResult.OK;
                ok.Location = new Point(228, 80);
                ok.Width = 76;
                dialog.Controls.Add(ok);
                Button cancel = new Button();
                cancel.Text = "Cancel";
                cancel.DialogResult = DialogResult.Cancel;
                cancel.Location = new Point(312, 80);
                cancel.Width = 76;
                dialog.Controls.Add(cancel);
                dialog.AcceptButton = ok;
                dialog.CancelButton = cancel;
                input.SelectAll();
                return dialog.ShowDialog(this) == DialogResult.OK
                    ? input.Text.Trim() : null;
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct ShFileOp
        {
            public IntPtr hwnd;
            public uint wFunc;
            public string pFrom;
            public string pTo;
            public ushort fFlags;
            public bool fAnyOperationsAborted;
            public IntPtr hNameMappings;
            public string lpszProgressTitle;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHFileOperation(ref ShFileOp op);

        void DeleteSelectedToRecycleBin()
        {
            string[] paths = SelectedPaths();
            if (paths.Length == 0) return;
            DialogResult answer = MessageBox.Show(
                "Send " + paths.Length + " item(s) to the Recycle Bin?",
                "RDB Search", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (answer != DialogResult.Yes) return;
            ShFileOp op = new ShFileOp();
            op.hwnd = Handle;
            op.wFunc = 3; // FO_DELETE
            op.pFrom = string.Join("\0", paths) + "\0\0";
            op.fFlags = 0x0040 | 0x0010; // ALLOWUNDO | NOCONFIRMATION
            int result = SHFileOperation(ref op);
            statusLabel.Text = result == 0
                ? "Sent to Recycle Bin."
                : "Delete failed, code " + result;
        }

        void UninstallApp()
        {
            DialogResult answer = MessageBox.Show(
                "Remove RDB Search from this PC?\n\n" +
                "This deletes the app, its saved index and the " +
                "Start with Windows entry. Your own files are not touched.\n" +
                "No administrator permission is needed.",
                "Uninstall RDB Search",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (answer != DialogResult.Yes) return;

            uninstalling = true;
            reallyClose = true;
            if (crawler != null) crawler.Cancelled = true;
            uiTimer.Stop();
            searchTimer.Stop();
            watchTimer.Stop();
            foreach (FileSystemWatcher w in watchers)
            {
                try { w.EnableRaisingEvents = false; w.Dispose(); }
                catch { }
            }
            SetStartWithWindows(false);
            try { Directory.Delete(IndexStore.AppDir, true); } catch { }

            // A running exe cannot delete itself. Hand the last step
            // to the visible Uninstall.bat in this folder, which asks
            // for confirmation on screen. Nothing runs hidden.
            string folder = Path.GetDirectoryName(Application.ExecutablePath);
            string uninstallBat = Path.Combine(folder, "Uninstall.bat");
            try
            {
                if (File.Exists(uninstallBat))
                    Process.Start(new ProcessStartInfo(uninstallBat)
                        { UseShellExecute = true, WorkingDirectory = folder });
                else
                    MessageBox.Show(
                        "Index and settings were removed.\n" +
                        "Now close the app and delete this folder:\n" + folder,
                        "Uninstall RDB Search",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch { }
            tray.Visible = false;
            Close();
        }

        static bool LoadFastMode()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(
                    @"Software\RDBSearch"))
                {
                    object v = k == null ? null : k.GetValue("FastMode");
                    return v == null || Convert.ToInt32(v) != 0;
                }
            }
            catch { return true; }
        }

        static void SaveFastMode(bool on)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(
                    @"Software\RDBSearch"))
                    k.SetValue("FastMode", on ? 1 : 0);
            }
            catch { }
        }

        static bool IsStartWithWindows()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Run"))
                    return k != null && k.GetValue("RDBSearch") != null;
            }
            catch { return false; }
        }

        static void SetStartWithWindows(bool on)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Run"))
                {
                    if (on) k.SetValue("RDBSearch",
                        "\"" + Application.ExecutablePath + "\" /tray");
                    else k.DeleteValue("RDBSearch", false);
                }
            }
            catch { }
        }
    }

    public static class Program
    {
        [STAThread]
        public static void Main(string[] args)
        {
            bool created;
            using (Mutex mutex = new Mutex(true, "RDBSearchSingleInstance", out created))
            {
                if (!created)
                {
                    // Already running: tell that copy to come to the
                    // front, then exit quietly. No dialog.
                    try
                    {
                        using (EventWaitHandle signal =
                            EventWaitHandle.OpenExisting("RDBSearchShowWindow"))
                            signal.Set();
                    }
                    catch { }
                    return;
                }
                bool tray = args.Length > 0 && args[0] == "/tray";
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm(tray));
            }
        }
    }
}
