// FileBasket - a portable, offline tool for copying/moving files from many folders at once.
// It contains no internet or networking code, changes no Windows settings, and has no auto-update.
// The only Windows API call is SetProcessDPIAware (sharp text on high-DPI screens).
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("FileBasket")]
[assembly: System.Reflection.AssemblyProduct("FileBasket")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]

namespace FileBasket
{
    public enum ConflictMode { Skip, Overwrite, OverwriteIfNewer, KeepBoth }

    // ------------------------------------------------------------------ job settings

    public class Job
    {
        public List<string> Items = new List<string>();
        public List<string> Destinations = new List<string>();
        public bool Move = false;
        public ConflictMode Conflict = ConflictMode.Skip;
        public bool KeepStructure = true;
        public bool IncludeSubfolders = true;
        public string Include = "*";
        public string Exclude = "";
        public string ExcludeFolders = "";
        public long MinSizeKB = 0;
        public long MaxSizeKB = 0;
        public bool UseAfter = false;
        public DateTime After = DateTime.Today;
        public bool UseBefore = false;
        public DateTime Before = DateTime.Today;
        public bool SkipHidden = true;
        public bool Verify = false;

        const string DateFmt = "yyyy-MM-dd";
        static readonly string[] ConflictNames = { "skip", "overwrite", "newer", "keepboth" };

        public void Save(string path)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# FileBasket job file (plain text, safe to edit)");
            foreach (string item in Items) sb.AppendLine("item=" + item);
            foreach (string dest in Destinations) sb.AppendLine("destination=" + dest);
            sb.AppendLine("mode=" + (Move ? "move" : "copy"));
            sb.AppendLine("conflict=" + ConflictNames[(int)Conflict]);
            sb.AppendLine("keepstructure=" + Bool(KeepStructure));
            sb.AppendLine("subfolders=" + Bool(IncludeSubfolders));
            sb.AppendLine("include=" + Include);
            sb.AppendLine("exclude=" + Exclude);
            sb.AppendLine("excludefolders=" + ExcludeFolders);
            sb.AppendLine("minsizekb=" + MinSizeKB);
            sb.AppendLine("maxsizekb=" + MaxSizeKB);
            sb.AppendLine("modifiedafter=" + (UseAfter ? After.ToString(DateFmt, CultureInfo.InvariantCulture) : ""));
            sb.AppendLine("modifiedbefore=" + (UseBefore ? Before.ToString(DateFmt, CultureInfo.InvariantCulture) : ""));
            sb.AppendLine("skiphidden=" + Bool(SkipHidden));
            sb.AppendLine("verify=" + Bool(Verify));
            File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
        }

        public static Job Load(string path)
        {
            var job = new Job();
            foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                int eq = line.IndexOf('=');
                if (eq < 0) continue;
                string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                string val = line.Substring(eq + 1).Trim();
                DateTime d;
                switch (key)
                {
                    case "item": if (val.Length > 0) job.Items.Add(val); break;
                    case "destination": if (val.Length > 0) job.Destinations.Add(val); break;
                    case "mode": job.Move = val.Equals("move", StringComparison.OrdinalIgnoreCase); break;
                    case "conflict":
                        int idx = Array.IndexOf(ConflictNames, val.ToLowerInvariant());
                        job.Conflict = idx < 0 ? ConflictMode.Skip : (ConflictMode)idx;
                        break;
                    case "keepstructure": job.KeepStructure = ParseBool(val); break;
                    case "subfolders": job.IncludeSubfolders = ParseBool(val); break;
                    case "include": job.Include = val; break;
                    case "exclude": job.Exclude = val; break;
                    case "excludefolders": job.ExcludeFolders = val; break;
                    case "minsizekb": job.MinSizeKB = ParseLong(val); break;
                    case "maxsizekb": job.MaxSizeKB = ParseLong(val); break;
                    case "modifiedafter":
                        job.UseAfter = DateTime.TryParseExact(val, DateFmt, CultureInfo.InvariantCulture, DateTimeStyles.None, out d);
                        if (job.UseAfter) job.After = d;
                        break;
                    case "modifiedbefore":
                        job.UseBefore = DateTime.TryParseExact(val, DateFmt, CultureInfo.InvariantCulture, DateTimeStyles.None, out d);
                        if (job.UseBefore) job.Before = d;
                        break;
                    case "skiphidden": job.SkipHidden = ParseBool(val); break;
                    case "verify": job.Verify = ParseBool(val); break;
                }
            }
            return job;
        }

        static string Bool(bool b) { return b ? "true" : "false"; }
        static bool ParseBool(string s) { return s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1" || s.Equals("yes", StringComparison.OrdinalIgnoreCase); }
        static long ParseLong(string s) { long n; return long.TryParse(s, out n) && n > 0 ? n : 0; }
    }

    // ------------------------------------------------------------------ copy engine

    public class PlanEntry
    {
        public string Source;
        public string RelativeTarget; // path inside each destination folder
        public long Size;
    }

    public class RunResult
    {
        public int Done, Skipped, Failed;
        public long Bytes;
        public bool Cancelled;
    }

    public static class Engine
    {
        public static List<PlanEntry> BuildPlan(Job job, Action<string> log, Func<bool> cancelled)
        {
            if (job.Destinations.Count == 0) throw new InvalidOperationException("Add at least one destination folder.");
            var destPrefixes = new List<string>();
            foreach (string d in job.Destinations) destPrefixes.Add(WithSlash(Path.GetFullPath(d)));
            Regex[] include = ParsePatterns(job.Include, true);
            Regex[] exclude = ParsePatterns(job.Exclude, true);
            Regex[] excludeFolders = ParsePatterns(job.ExcludeFolders, false);
            var plan = new List<PlanEntry>();

            foreach (string item in job.Items)
            {
                if (cancelled()) break;
                string full;
                try { full = Path.GetFullPath(item); }
                catch (Exception ex) { log("Invalid path skipped: " + item + " (" + ex.Message + ")"); continue; }

                if (File.Exists(full))
                {
                    var fi = new FileInfo(full);
                    if (Passes(fi, job, include, exclude))
                        plan.Add(new PlanEntry { Source = fi.FullName, RelativeTarget = fi.Name, Size = fi.Length });
                }
                else if (Directory.Exists(full))
                {
                    string relative = job.KeepStructure ? FolderLabel(full) : "";
                    Walk(new DirectoryInfo(full), relative, job, include, exclude, excludeFolders, destPrefixes, plan, log, cancelled);
                }
                else
                {
                    log("Not found, skipped: " + item);
                }
            }
            return plan;
        }

        static void Walk(DirectoryInfo dir, string relativeDir, Job job, Regex[] include, Regex[] exclude, Regex[] excludeFolders,
                         List<string> destPrefixes, List<PlanEntry> plan, Action<string> log, Func<bool> cancelled)
        {
            if (cancelled()) return;
            string dirPrefix = WithSlash(dir.FullName);
            foreach (string destPrefix in destPrefixes)
            {
                if (dirPrefix.StartsWith(destPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    log("Skipped a destination folder so it is not copied into itself: " + dir.FullName);
                    return;
                }
            }

            FileInfo[] files;
            try { files = dir.GetFiles(); }
            catch (Exception ex) { log("Cannot read folder " + dir.FullName + ": " + ex.Message); return; }

            foreach (FileInfo fi in files)
            {
                if (Passes(fi, job, include, exclude))
                    plan.Add(new PlanEntry { Source = fi.FullName, RelativeTarget = Path.Combine(relativeDir, fi.Name), Size = fi.Length });
            }

            if (!job.IncludeSubfolders) return;

            DirectoryInfo[] subs;
            try { subs = dir.GetDirectories(); }
            catch (Exception ex) { log("Cannot read subfolders of " + dir.FullName + ": " + ex.Message); return; }

            foreach (DirectoryInfo sub in subs)
            {
                if ((sub.Attributes & FileAttributes.ReparsePoint) != 0) continue; // avoid junction loops
                if (job.SkipHidden && (sub.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                if (AnyMatch(excludeFolders, sub.Name)) continue;
                string subRelative = job.KeepStructure ? Path.Combine(relativeDir, sub.Name) : relativeDir;
                Walk(sub, subRelative, job, include, exclude, excludeFolders, destPrefixes, plan, log, cancelled);
            }
        }

        static bool Passes(FileInfo fi, Job job, Regex[] include, Regex[] exclude)
        {
            if (job.SkipHidden && (fi.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) return false;
            if (include.Length > 0 && !AnyMatch(include, fi.Name)) return false;
            if (AnyMatch(exclude, fi.Name)) return false;
            if (job.MinSizeKB > 0 && fi.Length < job.MinSizeKB * 1024) return false;
            if (job.MaxSizeKB > 0 && fi.Length > job.MaxSizeKB * 1024) return false;
            DateTime modified = fi.LastWriteTime.Date;
            if (job.UseAfter && modified < job.After.Date) return false;
            if (job.UseBefore && modified > job.Before.Date) return false;
            return true;
        }

        public static string TargetPath(string destination, PlanEntry e)
        {
            return Path.Combine(Path.GetFullPath(destination), e.RelativeTarget);
        }

        public static string Describe(PlanEntry e, string target, Job job)
        {
            if (string.Equals(e.Source, target, StringComparison.OrdinalIgnoreCase)) return "Same file - skip";
            if (!File.Exists(target)) return job.Move ? "Move" : "Copy";
            switch (job.Conflict)
            {
                case ConflictMode.Overwrite: return "Exists - replace";
                case ConflictMode.OverwriteIfNewer:
                    return File.GetLastWriteTimeUtc(e.Source) > File.GetLastWriteTimeUtc(target)
                        ? "Exists - replace (newer)" : "Exists - skip (not newer)";
                case ConflictMode.KeepBoth: return "Exists - keep both";
                default: return "Exists - skip";
            }
        }

        public static RunResult Run(Job job, List<PlanEntry> plan, Action<int, string> progress, Action<string> log, Func<bool> cancelled)
        {
            var result = new RunResult();
            // With one destination a move happens directly; with several, each destination gets a copy
            // and the original is deleted only once every copy succeeded.
            bool directMove = job.Move && job.Destinations.Count == 1;
            for (int i = 0; i < plan.Count; i++)
            {
                if (cancelled()) { result.Cancelled = true; log("Cancelled by user."); break; }
                PlanEntry e = plan[i];
                progress(i, e.Source);
                if (!File.Exists(e.Source))
                {
                    log("Source disappeared (skipped): " + e.Source);
                    result.Skipped += job.Destinations.Count;
                    continue;
                }

                bool writtenEverywhere = true;
                foreach (string dest in job.Destinations)
                {
                    string target = TargetPath(dest, e);
                    try
                    {
                        if (CopyOne(job, e.Source, target, directMove, log)) { result.Done++; result.Bytes += e.Size; }
                        else { result.Skipped++; writtenEverywhere = false; }
                    }
                    catch (Exception ex)
                    {
                        result.Failed++;
                        writtenEverywhere = false;
                        log("FAILED  " + e.Source + "  ->  " + target + "  (" + ex.Message + ")");
                    }
                }

                if (job.Move && !directMove)
                {
                    if (!writtenEverywhere)
                    {
                        log("Original kept (not written to every destination): " + e.Source);
                        continue;
                    }
                    try
                    {
                        File.SetAttributes(e.Source, FileAttributes.Normal);
                        File.Delete(e.Source);
                        log("Removed original " + e.Source);
                    }
                    catch (Exception ex)
                    {
                        result.Failed++;
                        log("FAILED to remove original " + e.Source + "  (" + ex.Message + ")");
                    }
                }
            }
            progress(plan.Count, "");
            return result;
        }

        static bool CopyOne(Job job, string source, string target, bool moveFile, Action<string> log)
        {
            if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase)) { log("Same file (skipped): " + source); return false; }

            bool exists = File.Exists(target);
            if (exists)
            {
                switch (job.Conflict)
                {
                    case ConflictMode.Skip:
                        log("Exists (skipped): " + target);
                        return false;
                    case ConflictMode.OverwriteIfNewer:
                        if (File.GetLastWriteTimeUtc(source) <= File.GetLastWriteTimeUtc(target))
                        {
                            log("Not newer (skipped): " + target);
                            return false;
                        }
                        break;
                    case ConflictMode.KeepBoth:
                        target = UniqueName(target);
                        exists = false;
                        break;
                }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target));
            if (exists) File.SetAttributes(target, FileAttributes.Normal); // allow replacing read-only/hidden files

            bool sameDrive = string.Equals(Path.GetPathRoot(source), Path.GetPathRoot(target), StringComparison.OrdinalIgnoreCase);
            if (moveFile && !job.Verify && !exists && sameDrive)
            {
                File.Move(source, target); // instant rename on the same drive
                log("Moved   " + source + "  ->  " + target);
                return true;
            }

            File.Copy(source, target, true);
            if (job.Verify && !SameContent(source, target))
                throw new IOException("verification failed: the copy does not match the original");
            if (moveFile)
            {
                File.SetAttributes(source, FileAttributes.Normal);
                File.Delete(source); // only after a successful copy
            }
            log((moveFile ? "Moved   " : "Copied  ") + source + "  ->  " + target);
            return true;
        }

        static bool SameContent(string a, string b)
        {
            if (new FileInfo(a).Length != new FileInfo(b).Length) return false;
            using (SHA256 sha = SHA256.Create())
            {
                byte[] ha, hb;
                using (FileStream fa = File.OpenRead(a)) ha = sha.ComputeHash(fa);
                using (FileStream fb = File.OpenRead(b)) hb = sha.ComputeHash(fb);
                for (int i = 0; i < ha.Length; i++) if (ha[i] != hb[i]) return false;
                return true;
            }
        }

        static string UniqueName(string path)
        {
            string dir = Path.GetDirectoryName(path);
            string name = Path.GetFileNameWithoutExtension(path);
            string ext = Path.GetExtension(path);
            for (int n = 2; ; n++)
            {
                string candidate = Path.Combine(dir, name + " (" + n + ")" + ext);
                if (!File.Exists(candidate)) return candidate;
            }
        }

        static Regex[] ParsePatterns(string text, bool filePatterns)
        {
            var list = new List<Regex>();
            foreach (string part in (text ?? "").Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string p = part.Trim();
                if (p.Length == 0) continue;
                if (filePatterns && p.StartsWith(".") && p.IndexOfAny(new[] { '*', '?' }) < 0) p = "*" + p; // ".pdf" means "*.pdf"
                string rx = "^" + Regex.Escape(p).Replace("\\*", ".*").Replace("\\?", ".") + "$";
                list.Add(new Regex(rx, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
            }
            return list.ToArray();
        }

        static bool AnyMatch(Regex[] patterns, string name)
        {
            foreach (Regex r in patterns) if (r.IsMatch(name)) return true;
            return false;
        }

        static string FolderLabel(string fullPath)
        {
            string name = Path.GetFileName(fullPath.TrimEnd('\\', '/'));
            return string.IsNullOrEmpty(name) ? "Drive " + fullPath.Substring(0, 1).ToUpperInvariant() : name;
        }

        static string WithSlash(string p) { return p.EndsWith("\\") ? p : p + "\\"; }

        public static string FormatSize(long bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double v = bytes;
            int u = 0;
            while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
            return (u == 0 ? v.ToString("0") : v.ToString("0.0")) + " " + units[u];
        }

        public static string Summary(RunResult r, Job job)
        {
            return (r.Cancelled ? "Stopped. " : "Finished. ") + r.Done + " file(s) " + (job.Move ? "moved" : "copied") +
                   " (" + FormatSize(r.Bytes) + "), " + r.Skipped + " skipped, " + r.Failed + " failed.";
        }
    }

    // ------------------------------------------------------------------ multi-folder picker

    // The Explorer-style folder dialog (Windows Vista and later) lets you Ctrl/Shift-click several folders.
    // WinForms' FolderBrowserDialog only allows one, so the Windows dialog is used directly.
    static class FolderPicker
    {
        const uint FOS_PICKFOLDERS = 0x20, FOS_FORCEFILESYSTEM = 0x40, FOS_ALLOWMULTISELECT = 0x200, FOS_PATHMUSTEXIST = 0x800;
        const uint SIGDN_FILESYSPATH = 0x80058000;

        // Returns the chosen folders (empty if cancelled), or null if the dialog is unavailable.
        public static List<string> PickFolders(IWin32Window owner, string title)
        {
            IFileOpenDialog dialog;
            try { dialog = (IFileOpenDialog)new FileOpenDialogCom(); }
            catch { return null; }

            var folders = new List<string>();
            try
            {
                uint options;
                dialog.GetOptions(out options);
                dialog.SetOptions(options | FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM | FOS_ALLOWMULTISELECT | FOS_PATHMUSTEXIST);
                dialog.SetTitle(title);
                dialog.SetOkButtonLabel("Add");
                if (dialog.Show(owner == null ? IntPtr.Zero : owner.Handle) != 0) return folders; // cancelled

                IShellItemArray items;
                dialog.GetResults(out items);
                uint count;
                items.GetCount(out count);
                for (uint i = 0; i < count; i++)
                {
                    IShellItem item;
                    items.GetItemAt(i, out item);
                    IntPtr text;
                    item.GetDisplayName(SIGDN_FILESYSPATH, out text);
                    try { folders.Add(Marshal.PtrToStringUni(text)); }
                    finally { Marshal.FreeCoTaskMem(text); }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(dialog);
            }
            return folders;
        }

        [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
        class FileOpenDialogCom { }

        [ComImport, Guid("d57c7288-d4ad-4768-be02-9d969532d960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IFileOpenDialog
        {
            [PreserveSig] int Show(IntPtr hwndOwner);
            void SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);
            void SetFileTypeIndex(uint iFileType);
            void GetFileTypeIndex(out uint piFileType);
            void Advise(IntPtr pfde, out uint pdwCookie);
            void Unadvise(uint dwCookie);
            void SetOptions(uint fos);
            void GetOptions(out uint pfos);
            void SetDefaultFolder(IShellItem psi);
            void SetFolder(IShellItem psi);
            void GetFolder(out IShellItem ppsi);
            void GetCurrentSelection(out IShellItem ppsi);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetFileName(out IntPtr pszName);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
            void GetResult(out IShellItem ppsi);
            void AddPlace(IShellItem psi, int fdap);
            void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
            void Close(int hr);
            void SetClientGuid(ref Guid guid);
            void ClearClientData();
            void SetFilter(IntPtr pFilter);
            void GetResults(out IShellItemArray ppenum);
            void GetSelectedItems(out IShellItemArray ppsai);
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem
        {
            void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
            void GetParent(out IShellItem ppsi);
            void GetDisplayName(uint sigdnName, out IntPtr ppszName);
            void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
            void Compare(IShellItem psi, uint hint, out int piOrder);
        }

        [ComImport, Guid("b63ea76d-1f85-456f-a19c-48159efa858b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItemArray
        {
            void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppvOut);
            void GetPropertyStore(int flags, ref Guid riid, out IntPtr ppv);
            void GetPropertyDescriptionList(IntPtr keyType, ref Guid riid, out IntPtr ppv);
            void GetAttributes(int dwAttribFlags, uint sfgaoMask, out uint psfgaoAttribs);
            void GetCount(out uint pdwNumItems);
            void GetItemAt(uint dwIndex, out IShellItem ppsi);
            void EnumItems(out IntPtr ppenumShellItems);
        }
    }

    // ------------------------------------------------------------------ window

    class WorkArgs
    {
        public Job Job;
        public bool Execute;
    }

    public class MainForm : Form
    {
        const int PreviewLimit = 50000;

        readonly float scale;
        GroupBox grpBasket;
        ListView basket, preview;
        TextBox txtInclude, txtExclude, txtExcludeFolders, txtLog;
        ListBox lstDest;
        NumericUpDown numMin, numMax;
        CheckBox chkAfter, chkBefore, chkSubfolders, chkSkipHidden, chkStructure, chkVerify;
        DateTimePicker dtAfter, dtBefore;
        ComboBox cboMode, cboConflict;
        Button btnAddFiles, btnAddFolder, btnRemove, btnClear, btnAddDest, btnRemoveDest, btnLoad, btnSave, btnPreview, btnStart, btnCancel;
        ProgressBar progress;
        ToolStripStatusLabel lblStatus;
        TabControl tabs;
        bool closeWhenDone;

        readonly BackgroundWorker worker = new BackgroundWorker();
        readonly ToolTip tips = new ToolTip();
        readonly Queue<string> pendingLog = new Queue<string>();
        readonly Timer logTimer = new Timer();

        int S(int v) { return (int)Math.Round(v * scale); }

        public MainForm()
        {
            using (Graphics g = CreateGraphics()) scale = g.DpiX / 96f;
            Text = "FileBasket - offline copy tool";
            Font = SystemFonts.MessageBoxFont;
            Rectangle screen = Screen.PrimaryScreen.WorkingArea;
            Size = new Size(Math.Min(S(1000), screen.Width * 9 / 10), Math.Min(S(800), screen.Height * 9 / 10));
            MinimumSize = new Size(Math.Min(S(760), screen.Width), Math.Min(S(560), screen.Height));
            StartPosition = FormStartPosition.CenterScreen;

            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new Padding(S(6)) };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            root.Controls.Add(BuildBasket(), 0, 0);
            root.Controls.Add(BuildFilters(), 0, 1);
            root.Controls.Add(BuildOptions(), 0, 2);
            root.Controls.Add(BuildActions(), 0, 3);
            root.Controls.Add(BuildTabs(), 0, 4);

            var strip = new StatusStrip();
            lblStatus = new ToolStripStatusLabel("Ready. Add files or folders, add one or more destination folders, then click Preview or Start.")
            {
                Spring = true,
                TextAlign = ContentAlignment.MiddleLeft
            };
            strip.Items.Add(lblStatus);

            Controls.Add(root);
            Controls.Add(strip);

            worker.WorkerReportsProgress = true;
            worker.WorkerSupportsCancellation = true;
            worker.DoWork += Worker_DoWork;
            worker.ProgressChanged += Worker_ProgressChanged;
            worker.RunWorkerCompleted += Worker_Completed;

            logTimer.Interval = 250;
            logTimer.Tick += delegate { FlushLog(); };
            logTimer.Start();

            FormClosing += MainForm_FormClosing;
            SetBusy(false);
        }

        // ---- layout

        Control BuildBasket()
        {
            grpBasket = new GroupBox { Text = "1. What to copy", Dock = DockStyle.Fill, Padding = new Padding(S(6)) };
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            basket = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, AllowDrop = true };
            basket.Columns.Add("Path   (tip: drag files and folders from Explorer into this list)", S(600));
            basket.Columns.Add("Type", S(80));
            basket.DragEnter += (s, e) => { e.Effect = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; };
            basket.DragDrop += (s, e) =>
            {
                var paths = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (paths != null) AddItems(paths);
            };
            basket.KeyDown += (s, e) => { if (e.KeyCode == Keys.Delete) RemoveSelected(); };
            basket.Resize += (s, e) => { basket.Columns[0].Width = Math.Max(S(200), basket.ClientSize.Width - basket.Columns[1].Width - 4); };

            btnAddFiles = Btn("Add files...", (s, e) => AddFilesDialog());
            btnAddFolder = Btn("Add folders...", (s, e) => AddFolderDialog());
            tips.SetToolTip(btnAddFolder, "Hold Ctrl (or Shift) to pick several folders at once.");
            btnRemove = Btn("Remove", (s, e) => RemoveSelected());
            btnClear = Btn("Clear all", (s, e) => { basket.Items.Clear(); UpdateBasketTitle(); });
            var buttons = new TableLayoutPanel
            {
                ColumnCount = 2, RowCount = 2, Dock = DockStyle.Top,
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink
            };
            buttons.Controls.Add(btnAddFiles, 0, 0);
            buttons.Controls.Add(btnAddFolder, 1, 0);
            buttons.Controls.Add(btnRemove, 0, 1);
            buttons.Controls.Add(btnClear, 1, 1);

            layout.Controls.Add(basket, 0, 0);
            layout.Controls.Add(buttons, 1, 0);
            grpBasket.Controls.Add(layout);
            return grpBasket;
        }

        Control BuildFilters()
        {
            GroupBox grp = AutoGroup("2. Filters (optional)");
            TableLayoutPanel t = Grid(4);
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));

            txtInclude = Txt("*");
            txtExclude = Txt("");
            txtExcludeFolders = Txt("");
            tips.SetToolTip(txtInclude, "Only copy files matching these names. Separate with ;   e.g.  *.docx;*.pdf;report*");
            tips.SetToolTip(txtExclude, "Never copy files matching these names. e.g.  *.tmp;~$*");
            tips.SetToolTip(txtExcludeFolders, "Skip folders with these names. e.g.  .git;node_modules;Temp");

            numMin = Num();
            numMax = Num();
            chkAfter = Chk("Modified on or after", false);
            chkBefore = Chk("Modified on or before", false);
            dtAfter = Date();
            dtBefore = Date();
            chkAfter.CheckedChanged += (s, e) => dtAfter.Enabled = chkAfter.Checked;
            chkBefore.CheckedChanged += (s, e) => dtBefore.Enabled = chkBefore.Checked;
            chkSubfolders = Chk("Include subfolders", true);
            chkSkipHidden = Chk("Skip hidden and system files", true);
            Label hint = L("Patterns: separate with ;   e.g.  *.docx;*.pdf");
            hint.ForeColor = SystemColors.GrayText;

            Add(t, L("Include files:"), 0, 0, 1);
            Add(t, txtInclude, 1, 0, 1);
            Add(t, L("Exclude files:"), 2, 0, 1);
            Add(t, txtExclude, 3, 0, 1);
            Add(t, L("Exclude folders:"), 0, 1, 1);
            Add(t, txtExcludeFolders, 1, 1, 1);
            Add(t, L("Size (KB):"), 2, 1, 1);
            Add(t, Flow(numMin, L("to"), numMax, L("(0 = no limit)")), 3, 1, 1);
            Add(t, Flow(chkAfter, dtAfter), 0, 2, 2);
            Add(t, Flow(chkBefore, dtBefore), 2, 2, 2);
            Add(t, Flow(chkSubfolders, chkSkipHidden, hint), 0, 3, 4);

            grp.Controls.Add(t);
            return grp;
        }

        Control BuildOptions()
        {
            GroupBox grp = AutoGroup("3. Where to, and how");
            TableLayoutPanel t = Grid(3);
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            lstDest = new ListBox
            {
                Anchor = AnchorStyles.Left | AnchorStyles.Right, Height = S(78), IntegralHeight = false,
                HorizontalScrollbar = true, SelectionMode = SelectionMode.MultiExtended, AllowDrop = true
            };
            lstDest.DragEnter += (s, e) => { e.Effect = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; };
            lstDest.DragDrop += (s, e) =>
            {
                var paths = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (paths == null) return;
                var folders = new List<string>();
                foreach (string p in paths) if (Directory.Exists(p)) folders.Add(p);
                AddDestinations(folders);
            };
            lstDest.KeyDown += (s, e) => { if (e.KeyCode == Keys.Delete) RemoveSelectedDestinations(); };
            tips.SetToolTip(lstDest, "Every file is copied into each of these folders. Drag folders here or use Add folder.");
            btnAddDest = Btn("Add folders...", (s, e) => AddDestinationDialog());
            tips.SetToolTip(btnAddDest, "Hold Ctrl (or Shift) to pick several folders at once.");
            btnRemoveDest = Btn("Remove", (s, e) => RemoveSelectedDestinations());
            var destButtons = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0)
            };
            destButtons.Controls.AddRange(new Control[] { btnAddDest, btnRemoveDest });
            cboMode = Combo("Copy", "Move (removes originals after copying)");
            cboConflict = Combo("Skip it", "Replace it", "Replace only if mine is newer", "Keep both (rename the new copy)");
            chkStructure = Chk("Keep folder structure", true);
            chkVerify = Chk("Verify every copy (SHA-256, slower)", false);
            tips.SetToolTip(chkStructure, "On: folders are recreated at the destination.\nOff: all files land directly in the destination folder.");

            Label destLabel = L("Destination folders:");
            destLabel.Anchor = AnchorStyles.Left | AnchorStyles.Top;
            destLabel.Margin = new Padding(3, S(4), 3, 3);
            Add(t, destLabel, 0, 0, 1);
            Add(t, lstDest, 1, 0, 1);
            Add(t, destButtons, 2, 0, 1);
            Add(t, Flow(L("Action:"), cboMode, L("    If a file already exists:"), cboConflict), 0, 1, 3);
            Add(t, Flow(chkStructure, chkVerify), 0, 2, 3);

            grp.Controls.Add(t);
            return grp;
        }

        Control BuildActions()
        {
            var t = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = new Padding(0, S(4), 0, S(2))
            };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            btnLoad = Btn("Open job...", (s, e) => OpenJobDialog());
            btnSave = Btn("Save job...", (s, e) => SaveJobDialog());
            btnPreview = Btn("Preview", (s, e) => StartWork(false));
            btnStart = Btn("Start", (s, e) => StartWork(true));
            btnCancel = Btn("Cancel", (s, e) => { worker.CancelAsync(); lblStatus.Text = "Stopping after the current file..."; });
            btnStart.Font = new Font(Font, FontStyle.Bold);
            tips.SetToolTip(btnSave, "Save these settings to a .fbjob file so you can reuse or schedule them.");
            tips.SetToolTip(btnPreview, "Show what would happen without copying anything.");

            var spacer = new Panel { Width = S(16), Height = 1 };
            progress = new ProgressBar { Anchor = AnchorStyles.Left | AnchorStyles.Right, Height = S(22), Margin = new Padding(S(10), 0, S(4), 0) };

            Add(t, Flow(btnLoad, btnSave, spacer, btnPreview, btnStart, btnCancel), 0, 0, 1);
            Add(t, progress, 1, 0, 1);
            return t;
        }

        Control BuildTabs()
        {
            tabs = new TabControl { Dock = DockStyle.Fill };

            var tabPreview = new TabPage("Preview");
            preview = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true };
            preview.Columns.Add("Action", S(170));
            preview.Columns.Add("From", S(340));
            preview.Columns.Add("To", S(340));
            preview.Columns.Add("Size", S(80), HorizontalAlignment.Right);
            tabPreview.Controls.Add(preview);

            var tabLog = new TabPage("Log");
            txtLog = new TextBox
            {
                Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both,
                WordWrap = false, BackColor = SystemColors.Window, Font = new Font("Consolas", 9f)
            };
            var logBar = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
            logBar.Controls.Add(Btn("Save log...", (s, e) => SaveLogDialog()));
            logBar.Controls.Add(Btn("Clear log", (s, e) => txtLog.Clear()));
            tabLog.Controls.Add(txtLog);
            tabLog.Controls.Add(logBar);

            tabs.TabPages.Add(tabPreview);
            tabs.TabPages.Add(tabLog);
            return tabs;
        }

        // ---- small control factories

        GroupBox AutoGroup(string text)
        {
            return new GroupBox
            {
                Text = text, Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding(S(6), S(4), S(6), S(4))
            };
        }

        static TableLayoutPanel Grid(int columns)
        {
            return new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = columns, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
        }

        static void Add(TableLayoutPanel t, Control c, int col, int row, int span)
        {
            t.Controls.Add(c, col, row);
            if (span > 1) t.SetColumnSpan(c, span);
        }

        Button Btn(string text, EventHandler click)
        {
            var b = new Button { Text = text, AutoSize = true, MinimumSize = new Size(S(100), S(28)), Padding = new Padding(S(4), 0, S(4), 0) };
            b.Click += click;
            return b;
        }

        static Label L(string text) { return new Label { Text = text, AutoSize = true, Anchor = AnchorStyles.Left }; }

        static TextBox Txt(string value) { return new TextBox { Text = value, Anchor = AnchorStyles.Left | AnchorStyles.Right }; }

        static CheckBox Chk(string text, bool isChecked)
        {
            return new CheckBox { Text = text, Checked = isChecked, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 3, 12, 3) };
        }

        NumericUpDown Num()
        {
            return new NumericUpDown { Minimum = 0, Maximum = 1000000000, Width = S(100), ThousandsSeparator = true, Anchor = AnchorStyles.Left };
        }

        DateTimePicker Date()
        {
            return new DateTimePicker { Format = DateTimePickerFormat.Short, Width = S(130), Enabled = false, Anchor = AnchorStyles.Left, Margin = new Padding(0, 3, S(20), 3) };
        }

        ComboBox Combo(params string[] items)
        {
            var c = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Anchor = AnchorStyles.Left };
            int width = 0;
            foreach (string item in items)
            {
                c.Items.Add(item);
                width = Math.Max(width, TextRenderer.MeasureText(item, Font).Width);
            }
            c.Width = width + S(30);
            c.SelectedIndex = 0;
            return c;
        }

        static FlowLayoutPanel Flow(params Control[] controls)
        {
            var f = new FlowLayoutPanel
            {
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false,
                Margin = new Padding(0), Anchor = AnchorStyles.Left
            };
            f.Controls.AddRange(controls);
            return f;
        }

        // ---- basket

        void AddFilesDialog()
        {
            using (var d = new OpenFileDialog { Multiselect = true, Title = "Add files to copy" })
                if (d.ShowDialog(this) == DialogResult.OK) AddItems(d.FileNames);
        }

        void AddFolderDialog()
        {
            List<string> picked = FolderPicker.PickFolders(this, "Add folders to copy (hold Ctrl to pick several)");
            if (picked != null) { AddItems(picked); return; }
            using (var d = new FolderBrowserDialog { Description = "Add a folder to copy", ShowNewFolderButton = false })
                if (d.ShowDialog(this) == DialogResult.OK) AddItems(new[] { d.SelectedPath });
        }

        void AddDestinationDialog()
        {
            List<string> picked = FolderPicker.PickFolders(this, "Add destination folders (hold Ctrl to pick several)");
            if (picked != null) { AddDestinations(picked); return; }
            using (var d = new FolderBrowserDialog { Description = "Add a folder the files should be copied to", ShowNewFolderButton = true })
                if (d.ShowDialog(this) == DialogResult.OK) AddDestinations(new[] { d.SelectedPath });
        }

        void AddDestinations(IEnumerable<string> folders)
        {
            foreach (string f in folders)
            {
                if (string.IsNullOrWhiteSpace(f)) continue;
                bool duplicate = false;
                foreach (object existing in lstDest.Items)
                    if (string.Equals((string)existing, f, StringComparison.OrdinalIgnoreCase)) duplicate = true;
                if (!duplicate) lstDest.Items.Add(f);
            }
        }

        void RemoveSelectedDestinations()
        {
            var selected = new List<object>();
            foreach (object o in lstDest.SelectedItems) selected.Add(o);
            foreach (object o in selected) lstDest.Items.Remove(o);
        }

        void AddItems(IEnumerable<string> paths)
        {
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ListViewItem it in basket.Items) existing.Add(it.Text);
            basket.BeginUpdate();
            foreach (string p in paths)
            {
                if (string.IsNullOrWhiteSpace(p) || !existing.Add(p)) continue;
                string kind = Directory.Exists(p) ? "Folder" : File.Exists(p) ? "File" : "Missing";
                basket.Items.Add(new ListViewItem(new[] { p, kind }));
            }
            basket.EndUpdate();
            UpdateBasketTitle();
        }

        void RemoveSelected()
        {
            var selected = new List<ListViewItem>();
            foreach (ListViewItem it in basket.SelectedItems) selected.Add(it);
            foreach (ListViewItem it in selected) it.Remove();
            UpdateBasketTitle();
        }

        void UpdateBasketTitle()
        {
            int n = basket.Items.Count;
            grpBasket.Text = n == 0 ? "1. What to copy" : "1. What to copy (" + n + " item" + (n == 1 ? "" : "s") + ")";
        }

        // ---- job <-> screen

        Job GetJob()
        {
            var j = new Job();
            foreach (ListViewItem it in basket.Items) j.Items.Add(it.Text);
            foreach (object d in lstDest.Items) j.Destinations.Add((string)d);
            j.Move = cboMode.SelectedIndex == 1;
            j.Conflict = (ConflictMode)cboConflict.SelectedIndex;
            j.KeepStructure = chkStructure.Checked;
            j.IncludeSubfolders = chkSubfolders.Checked;
            j.Include = txtInclude.Text.Trim();
            j.Exclude = txtExclude.Text.Trim();
            j.ExcludeFolders = txtExcludeFolders.Text.Trim();
            j.MinSizeKB = (long)numMin.Value;
            j.MaxSizeKB = (long)numMax.Value;
            j.UseAfter = chkAfter.Checked;
            j.After = dtAfter.Value.Date;
            j.UseBefore = chkBefore.Checked;
            j.Before = dtBefore.Value.Date;
            j.SkipHidden = chkSkipHidden.Checked;
            j.Verify = chkVerify.Checked;
            return j;
        }

        void ApplyJob(Job j)
        {
            basket.Items.Clear();
            AddItems(j.Items);
            lstDest.Items.Clear();
            AddDestinations(j.Destinations);
            cboMode.SelectedIndex = j.Move ? 1 : 0;
            cboConflict.SelectedIndex = (int)j.Conflict;
            chkStructure.Checked = j.KeepStructure;
            chkSubfolders.Checked = j.IncludeSubfolders;
            txtInclude.Text = j.Include;
            txtExclude.Text = j.Exclude;
            txtExcludeFolders.Text = j.ExcludeFolders;
            numMin.Value = Math.Min(numMin.Maximum, j.MinSizeKB);
            numMax.Value = Math.Min(numMax.Maximum, j.MaxSizeKB);
            chkAfter.Checked = j.UseAfter;
            dtAfter.Value = j.After;
            chkBefore.Checked = j.UseBefore;
            dtBefore.Value = j.Before;
            chkSkipHidden.Checked = j.SkipHidden;
            chkVerify.Checked = j.Verify;
        }

        public void LoadJobFile(string path)
        {
            try
            {
                ApplyJob(Job.Load(path));
                lblStatus.Text = "Opened job: " + path;
            }
            catch (Exception ex)
            {
                Warn("Could not open the job file:\n" + ex.Message);
            }
        }

        void OpenJobDialog()
        {
            using (var d = new OpenFileDialog { Filter = "FileBasket job (*.fbjob)|*.fbjob|All files (*.*)|*.*", Title = "Open job" })
                if (d.ShowDialog(this) == DialogResult.OK) LoadJobFile(d.FileName);
        }

        void SaveJobDialog()
        {
            using (var d = new SaveFileDialog { Filter = "FileBasket job (*.fbjob)|*.fbjob", DefaultExt = "fbjob", Title = "Save job" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    GetJob().Save(d.FileName);
                    lblStatus.Text = "Saved job: " + d.FileName;
                }
                catch (Exception ex)
                {
                    Warn("Could not save the job:\n" + ex.Message);
                }
            }
        }

        void SaveLogDialog()
        {
            FlushLog();
            using (var d = new SaveFileDialog { Filter = "Text file (*.txt)|*.txt", DefaultExt = "txt", FileName = "FileBasket log.txt" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try { File.WriteAllText(d.FileName, txtLog.Text, Encoding.UTF8); }
                catch (Exception ex) { Warn("Could not save the log:\n" + ex.Message); }
            }
        }

        // ---- running

        void StartWork(bool execute)
        {
            if (worker.IsBusy) return;
            Job job = GetJob();
            if (job.Items.Count == 0) { Warn("Add some files or folders first."); return; }
            if (job.Destinations.Count == 0) { Warn("Add at least one destination folder."); return; }
            if (execute && job.Move &&
                MessageBox.Show(this, "Move mode deletes each original file after it is copied successfully" +
                                (job.Destinations.Count > 1 ? " to every destination folder" : "") + ".\n\nContinue?",
                                "FileBasket", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                return;

            SetBusy(true);
            progress.Value = 0;
            tabs.SelectedIndex = execute ? 1 : 0;
            if (!execute) preview.Items.Clear();
            lblStatus.Text = "Scanning files...";
            worker.RunWorkerAsync(new WorkArgs { Job = job, Execute = execute });
        }

        void Worker_DoWork(object sender, DoWorkEventArgs e)
        {
            var args = (WorkArgs)e.Argument;
            Func<bool> cancelled = () => worker.CancellationPending;
            List<PlanEntry> plan = Engine.BuildPlan(args.Job, Log, cancelled);

            if (!args.Execute)
            {
                var rows = new List<ListViewItem>();
                foreach (PlanEntry p in plan)
                {
                    if (rows.Count >= PreviewLimit) break;
                    foreach (string dest in args.Job.Destinations)
                    {
                        string target = Engine.TargetPath(dest, p);
                        rows.Add(new ListViewItem(new[] { Engine.Describe(p, target, args.Job), p.Source, target, Engine.FormatSize(p.Size) }));
                    }
                }
                long total = 0;
                foreach (PlanEntry p in plan) total += p.Size;
                e.Result = new object[] { rows, plan.Count, total, args.Job.Destinations.Count };
                return;
            }

            Log("=== " + (args.Job.Move ? "Move" : "Copy") + " started: " + plan.Count + " file(s) to " +
                args.Job.Destinations.Count + " destination folder(s) ===");
            int lastTick = 0;
            RunResult result = Engine.Run(args.Job, plan, (i, file) =>
            {
                int now = Environment.TickCount;
                if (i < plan.Count && now - lastTick < 100) return; // don't flood the window with updates
                lastTick = now;
                int pct = plan.Count == 0 ? 100 : (int)(i * 100L / plan.Count);
                string text = i < plan.Count ? "Working " + (i + 1) + " of " + plan.Count + ":  " + Path.GetFileName(file) : "Finishing...";
                worker.ReportProgress(pct, text);
            }, Log, cancelled);
            Log(Engine.Summary(result, args.Job));
            e.Result = new object[] { result, args.Job };
        }

        void Worker_ProgressChanged(object sender, ProgressChangedEventArgs e)
        {
            progress.Value = Math.Max(0, Math.Min(100, e.ProgressPercentage));
            var text = e.UserState as string;
            if (text != null) lblStatus.Text = text;
        }

        void Worker_Completed(object sender, RunWorkerCompletedEventArgs e)
        {
            SetBusy(false);
            FlushLog();
            if (closeWhenDone) { Close(); return; }

            if (e.Error != null)
            {
                lblStatus.Text = "Error: " + e.Error.Message;
                Warn(e.Error.Message);
                return;
            }

            var data = (object[])e.Result;
            var rows = data[0] as List<ListViewItem>;
            if (rows != null)
            {
                int count = (int)data[1];
                int destCount = (int)data[3];
                preview.BeginUpdate();
                preview.Items.AddRange(rows.ToArray());
                preview.EndUpdate();
                lblStatus.Text = "Preview: " + count + " file(s), " + Engine.FormatSize((long)data[2]) +
                                 (destCount > 1 ? ", to each of " + destCount + " folders" : "") + ". Nothing has been copied yet." +
                                 (count * destCount > PreviewLimit ? "  (showing the first " + PreviewLimit + " rows)" : "");
                return;
            }

            var result = (RunResult)data[0];
            string summary = Engine.Summary(result, (Job)data[1]);
            progress.Value = result.Cancelled ? progress.Value : 100;
            lblStatus.Text = summary;
            if (result.Failed > 0)
                MessageBox.Show(this, summary + "\n\nSee the Log tab for details about the failed files.", "FileBasket",
                                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        void SetBusy(bool busy)
        {
            foreach (Control c in new Control[] { btnAddFiles, btnAddFolder, btnRemove, btnClear, btnAddDest, btnRemoveDest, btnLoad, btnSave, btnPreview, btnStart })
                c.Enabled = !busy;
            btnCancel.Enabled = busy;
            basket.AllowDrop = !busy;
            lstDest.AllowDrop = !busy;
        }

        void Log(string line)
        {
            lock (pendingLog) pendingLog.Enqueue(DateTime.Now.ToString("HH:mm:ss") + "  " + line);
        }

        void FlushLog()
        {
            var sb = new StringBuilder();
            lock (pendingLog)
            {
                while (pendingLog.Count > 0) sb.AppendLine(pendingLog.Dequeue());
            }
            if (sb.Length > 0) txtLog.AppendText(sb.ToString());
        }

        void Warn(string message)
        {
            MessageBox.Show(this, message, "FileBasket", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        void MainForm_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (!worker.IsBusy) return;
            e.Cancel = true;
            if (MessageBox.Show(this, "A job is still running. Stop it after the current file and close?", "FileBasket",
                                MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            {
                closeWhenDone = true;
                worker.CancelAsync();
            }
        }
    }

    // ------------------------------------------------------------------ entry point

    static class Program
    {
        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [STAThread]
        static int Main(string[] args)
        {
            // Unattended mode for Windows Task Scheduler:  FileBasket.exe /run "my job.fbjob" [/log "log.txt"]
            if (args.Length >= 2 && args[0].Equals("/run", StringComparison.OrdinalIgnoreCase))
                return RunUnattended(args);

            try { SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            var form = new MainForm();
            if (args.Length == 1 && File.Exists(args[0])) form.LoadJobFile(args[0]); // opened by double-clicking a .fbjob
            Application.Run(form);
            return 0;
        }

        static int RunUnattended(string[] args)
        {
            string jobPath = args[1];
            string logPath = jobPath + ".log";
            for (int i = 2; i < args.Length - 1; i++)
                if (args[i].Equals("/log", StringComparison.OrdinalIgnoreCase)) logPath = args[i + 1];

            try
            {
                using (var writer = new StreamWriter(logPath, true, Encoding.UTF8))
                {
                    Action<string> log = s => writer.WriteLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + s);
                    Job job = Job.Load(jobPath);
                    log("=== Unattended run of " + jobPath + " ===");
                    List<PlanEntry> plan = Engine.BuildPlan(job, log, () => false);
                    RunResult result = Engine.Run(job, plan, (i, f) => { }, log, () => false);
                    log(Engine.Summary(result, job));
                    return result.Failed > 0 ? 1 : 0;
                }
            }
            catch (Exception ex)
            {
                try { File.AppendAllText(logPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  ERROR: " + ex.Message + Environment.NewLine); }
                catch { }
                return 2;
            }
        }
    }
}
