using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using static System.Windows.Forms.VisualStyles.VisualStyleElement;

namespace file_folder_manger_application
{
    public partial class Form1 : Form
    {
        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, string lParam);

        // ====== Controls names expected from the Designer (rename here if yours differ) ======
        // textBox1 = Path box        textBox2 = Search box      listBox1 = Quick Access
        // ListView2 = files list     rtbLog = log               btnBrowse, btnClearLog
        // btnCreateFile, btnCreateFolder, btnDelete, btnRead, btnWrite, btnCopyMove,
        // btnOpen, btnSearch, btnDriveInfo
        // lblName, lblFullPath, lblExt, lblSize, lblAttr, lblCreated, lblModified
        // lblOperation, progressBar1, lblPercent, lblThread, picSpinner
        // stStatus, stCount, stDisk (ToolStripStatusLabels), stDiskBar (ToolStripProgressBar)
        // folderBrowserDialog1

        // Image indexes inside ListView2.SmallImageList (adjust to your ImageList order)
        const int ICON_FOLDER = 0, ICON_FILE = 1, ICON_IMAGE = 2;

        string curPath;
        int threadCounter;
        int total, created, deleted, opened;

        // Thread synchronization
        readonly object logLock = new object();      // protects the log
        readonly Mutex opsMutex = new Mutex();       // protects the operation counters

        public Form1()
        {
            InitializeComponent();

            SendMessage(textBox2.Handle, 0x1501, 1, "Search files...");

            // ---- ListView header drawing (your previous code) ----
            ListView2.OwnerDraw = true;
            ListView2.DrawColumnHeader += (s, e) =>
            {
                using (var br = new SolidBrush(Color.FromArgb(200, 218, 245)))
                    e.Graphics.FillRectangle(br, e.Bounds);
                e.Graphics.DrawLine(Pens.SteelBlue, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
                e.Graphics.DrawLine(Pens.Gray, e.Bounds.Right - 1, e.Bounds.Top + 4, e.Bounds.Right - 1, e.Bounds.Bottom - 4);
                TextRenderer.DrawText(e.Graphics, e.Header.Text, ListView2.Font,
                    new Rectangle(e.Bounds.X + 6, e.Bounds.Y, e.Bounds.Width - 6, e.Bounds.Height),
                    Color.FromArgb(20, 50, 110), TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
            };
            ListView2.DrawItem += (s, e) => { };
            ListView2.DrawSubItem += (s, e) => { e.DrawDefault = true; };

            // ---- Wire events (no need to double-click the buttons) ----
            btnBrowse.Click += (s, e) =>
            {
                if (folderBrowserDialog1.ShowDialog() == DialogResult.OK) Navigate(folderBrowserDialog1.SelectedPath);
            };
            textBox1.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) Navigate(textBox1.Text); };
            textBox2.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) DoSearch(); };
            ListView1.SelectedIndexChanged += QuickAccessChanged;
            ListView2.SelectedIndexChanged += (s, e) => ShowDetails();
            ListView2.DoubleClick += (s, e) => OpenSelected();

            btnCreateFile.Click += (s, e) => DoCreateFile();
            btnCreateFolder.Click += (s, e) => DoCreateFolder();
            btnDelete.Click += (s, e) => DoDelete();
            btnRead.Click += (s, e) => DoRead();
            btnWrite.Click += (s, e) => DoWrite();
            btnCopyMove.Click += (s, e) => DoCopyMove();
            btnOpen.Click += (s, e) => OpenSelected();
            btnSearch.Click += (s, e) => DoSearch();
            btnDriveInfo.Click += (s, e) => DoDriveInfo();
            btnClearLog.Click += (s, e) => { rtbLog.Clear(); Log("Log cleared", Color.Black); };

            // ---- Start state ----
            ListView2.Items.Clear();
            picSpinner.Visible = false;
            rtbLog.ReadOnly = true;
            Navigate(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
            Log("Application started", Color.Black);
            UpdateStatus();
        }

        private void Form1_Load(object sender, EventArgs e) { }

        // ================= helpers =================
        void UI(Action a)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(a); } catch { }
        }

        void Log(string msg, Color c)
        {
            string line;
            lock (logLock)   // synchronized logging from many threads
            {
                line = "[" + DateTime.Now.ToString("hh:mm:ss tt") + "] [" +
                       (Thread.CurrentThread.Name ?? "UI") + "] " + msg;
            }
            UI(() =>
            {
                rtbLog.SelectionStart = rtbLog.TextLength;
                rtbLog.SelectionColor = c;
                rtbLog.AppendText(line + "\n");
                rtbLog.ScrollToCaret();
            });
        }

        void Bump(string kind)
        {
            opsMutex.WaitOne();   // synchronized operations count
            try
            {
                total++;
                if (kind == "C") created++;
                else if (kind == "D") deleted++;
                else if (kind == "O") opened++;
            }
            finally { opsMutex.ReleaseMutex(); }
            UI(UpdateStatus);
        }

        void UpdateStatus()
        {
            stCount.Text = "Operations Count: " + total + "  Created: " + created +
                           "  Deleted: " + deleted + "  Opened: " + opened;
            try
            {
                var d = new DriveInfo(Path.GetPathRoot(curPath));
                int used = (int)(100.0 * (d.TotalSize - d.AvailableFreeSpace) / d.TotalSize);
                stDiskBar.Value = Math.Max(0, Math.Min(100, used));
                stDisk.Text = "Disk Space: " + used + "% used";
            }
            catch { }
        }

        void SetOp(string text, int pct, string thr)
        {
            UI(() =>
            {
                lblOperation.Text = text;
                progressBar1.Value = Math.Max(0, Math.Min(100, pct));
                lblPercent.Text = pct + "%";
                lblThread.Text = "Running in: " + thr;
                picSpinner.Visible = thr != "-";
                stStatus.Text = thr == "-" ? "Ready..." : "Working...";
            });
        }

        void RunOp(string title, string kind, Action<Action<int>> work)
        {
            var t = new Thread(() =>
            {
                string name = Thread.CurrentThread.Name;
                try
                {
                    Log(title + " ...", Color.Blue);
                    SetOp(title, 0, name);
                    work(p => SetOp(title, p, name));
                    SetOp(title, 100, name);
                    Bump(kind);
                    Log(title + " - completed", Color.DarkGreen);
                }
                catch (Exception ex) { Log("ERROR: " + ex.Message, Color.Red); }
                finally
                {
                    SetOp("Idle..", 0, "-");
                    UI(() => Navigate(curPath));
                }
            });
            t.Name = "Thread-" + Interlocked.Increment(ref threadCounter);
            t.IsBackground = true;
            t.Start();
        }

        static string Fmt(long b)
        {
            string[] u = { "B", "KB", "MB", "GB", "TB" };
            double v = b; int i = 0;
            while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
            return v.ToString("0.#") + " " + u[i];
        }

        static string Prompt(string title, string label, string def, bool multi)
        {
            using (var f = new Form())
            {
                f.Text = title; f.Width = 480; f.Height = multi ? 380 : 170;
                f.StartPosition = FormStartPosition.CenterParent;
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.MaximizeBox = false; f.MinimizeBox = false;
                var l = new Label { Text = label, Left = 10, Top = 10, Width = 440 };
                var t = new System.Windows.Forms.TextBox { Left = 10, Top = 34, Width = 445, Text = def, Multiline = multi, Height = multi ? 240 : 24 };
                var ok = new System.Windows.Forms.Button { Text = "OK", DialogResult = DialogResult.OK, Left = 290, Top = f.Height - 80, Width = 80 };
                var cn = new System.Windows.Forms.Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Left = 375, Top = f.Height - 80, Width = 80 };
                f.Controls.AddRange(new Control[] { l, t, ok, cn });
                f.CancelButton = cn;
                if (!multi) f.AcceptButton = ok;
                return f.ShowDialog() == DialogResult.OK ? t.Text : null;
            }
        }

        FileSystemInfo Sel()
        {
            return ListView2.SelectedItems.Count == 0 ? null : ListView2.SelectedItems[0].Tag as FileSystemInfo;
        }

        // ================= navigation / listing =================
        void QuickAccessChanged(object sender, EventArgs e)
        {
            if (ListView1.SelectedIndices.Count == 0) return;
            string p = null;
            switch (ListView1.SelectedIndices[0])
            {
                case 0: p = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); break;
                case 1: p = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory); break;
                case 2: p = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments); break;
                case 3: p = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures); break;
                case 4: p = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic); break;
                case 5: p = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos); break;
                case 6: p = @"C:\"; break;
            }
            if (p != null) Navigate(p);
        }

        void Navigate(string path)
        {
            if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
            {
                Log("Path not found: " + path, Color.Red);
                return;
            }
            curPath = path;
            textBox1.Text = path;
            FillList(null);
            UpdateStatus();
        }

        void FillList(List<FileSystemInfo> items)
        {
            ListView2.BeginUpdate();
            ListView2.Items.Clear();
            try
            {
                if (items == null)
                {
                    var di = new DirectoryInfo(curPath);
                    items = new List<FileSystemInfo>();
                    items.AddRange(di.GetDirectories().Where(d => (d.Attributes & FileAttributes.Hidden) == 0));
                    items.AddRange(di.GetFiles().Where(f => (f.Attributes & FileAttributes.Hidden) == 0));
                    if (di.Parent != null)
                    {
                        var up = new ListViewItem(new[] { "..", "Parent folder", "", "" });
                        up.ImageIndex = ICON_FOLDER;
                        ListView2.Items.Add(up);
                    }
                }
                foreach (var i in items)
                {
                    bool dir = i is DirectoryInfo;
                    string ext = i.Extension.ToLower();
                    string type = dir ? "File Folder" : (ext == "" ? "File" : ext.TrimStart('.').ToUpper() + " File");
                    string size = dir ? "-" : Fmt(((FileInfo)i).Length);
                    var it = new ListViewItem(new[] { i.Name, type, size, i.LastWriteTime.ToString("MM/dd/yyyy hh:mm tt") });
                    it.Tag = i;
                    bool img = ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".gif" || ext == ".bmp";
                    it.ImageIndex = dir ? ICON_FOLDER : (img ? ICON_IMAGE : ICON_FILE);
                    ListView2.Items.Add(it);
                }
            }
            catch (Exception ex) { Log("ERROR: " + ex.Message, Color.Red); }
            ListView2.EndUpdate();
        }

        void ShowDetails()
        {
            var i = Sel();
            if (i == null) return;
            lblName.Text = i.Name;
            lblFullP.Text = i.FullName;
            lblExt.Text = i is FileInfo ? i.Extension : "Folder";
            lblSize.Text = i is FileInfo ? Fmt(((FileInfo)i).Length) : "-";
            lblAttr.Text = i.Attributes.ToString();
            lblCreated.Text = i.CreationTime.ToString("MM/dd/yyyy hh:mm tt");
            lblModified.Text = i.LastWriteTime.ToString("MM/dd/yyyy hh:mm tt");
        }

        // ================= operations =================
        void DoCreateFile()
        {
            string n = Prompt("Create File", "File name:", "NewFile.txt", false);
            if (string.IsNullOrWhiteSpace(n)) return;
            string p = Path.Combine(curPath, n);
            RunOp("Creating file: " + n, "C", prog => { File.Create(p).Dispose(); prog(100); });
        }

        void DoCreateFolder()
        {
            string n = Prompt("Create Folder", "Folder name:", "New Folder", false);
            if (string.IsNullOrWhiteSpace(n)) return;
            string p = Path.Combine(curPath, n);
            RunOp("Creating folder: " + n, "C", prog => { Directory.CreateDirectory(p); prog(100); });
        }

        void DoDelete()
        {
            var i = Sel();
            if (i == null) { MessageBox.Show("Select a file or folder first."); return; }
            if (MessageBox.Show("Delete '" + i.Name + "'?", "Confirm", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            RunOp("Deleting: " + i.Name, "D", prog =>
            {
                if (i is DirectoryInfo) ((DirectoryInfo)i).Delete(true); else i.Delete();
                prog(100);
            });
        }

        void OpenSelected()
        {
            var i = Sel();
            if (i == null)
            {
                if (ListView2.SelectedItems.Count > 0 && ListView2.SelectedItems[0].Text == "..")
                {
                    var par = Directory.GetParent(curPath);
                    if (par != null) Navigate(par.FullName);
                }
                else MessageBox.Show("Select a file or folder first.");
                return;
            }
            if (i is DirectoryInfo)
            {
                Bump("O");
                Log("Opened folder: " + i.Name, Color.Blue);
                Navigate(i.FullName);
                return;
            }
            RunOp("Opening: " + i.Name, "O", prog =>
            {
                Process.Start(new ProcessStartInfo(i.FullName) { UseShellExecute = true });
                prog(100);
            });
        }

        void DoRead()
        {
            var f = Sel() as FileInfo;
            if (f == null) { MessageBox.Show("Select a file to read."); return; }
            RunOp("Reading: " + f.Name, "R", prog =>
            {
                var sb = new StringBuilder();
                var buf = new char[4096];
                long read = 0;
                using (var sr = new StreamReader(f.FullName))
                {
                    int n;
                    while ((n = sr.Read(buf, 0, buf.Length)) > 0 && sb.Length < 2000000)
                    {
                        sb.Append(buf, 0, n);
                        read += n;
                        prog((int)Math.Min(99, 100 * read / Math.Max(1, f.Length)));
                        Thread.Sleep(2);
                    }
                }
                string text = sb.ToString();
                UI(() => ShowText("Read: " + f.Name, text));
            });
        }

        void ShowText(string title, string text)
        {
            var f = new Form { Text = title, Width = 700, Height = 500, StartPosition = FormStartPosition.CenterParent };
            f.Controls.Add(new System.Windows.Forms.TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Both,
                Text = text,
                Font = new Font("Consolas", 10f),
                BackColor = Color.White
            });
            f.Show(this);
        }

        void DoWrite()
        {
            var f = Sel() as FileInfo;
            if (f == null) { MessageBox.Show("Select a file to write to."); return; }
            string text = Prompt("Write File - " + f.Name, "Text to write:", "", true);
            if (text == null) return;
            var r = MessageBox.Show("Yes = Append to file\nNo = Overwrite file", "Write mode", MessageBoxButtons.YesNoCancel);
            if (r == DialogResult.Cancel) return;
            bool append = r == DialogResult.Yes;
            RunOp("Writing: " + f.Name, "W", prog =>
            {
                using (var sw = new StreamWriter(f.FullName, append))
                {
                    for (int p = 0; p < text.Length; p += 256)
                    {
                        sw.Write(text.Substring(p, Math.Min(256, text.Length - p)));
                        prog((int)(100L * Math.Min(text.Length, p + 256) / Math.Max(1, text.Length)));
                        Thread.Sleep(5);
                    }
                }
            });
        }

        void DoCopyMove()
        {
            var i = Sel();
            if (i == null) { MessageBox.Show("Select a file or folder first."); return; }
            var r = MessageBox.Show("Yes = Copy\nNo = Move", "Copy / Move", MessageBoxButtons.YesNoCancel);
            if (r == DialogResult.Cancel) return;
            bool move = r == DialogResult.No;
            using (var d = new FolderBrowserDialog { Description = "Select destination folder" })
            {
                if (d.ShowDialog() != DialogResult.OK) return;
                string dest = Path.Combine(d.SelectedPath, i.Name);
                RunOp((move ? "Moving " : "Copying ") + i.Name, "M", prog =>
                {
                    long totalBytes = i is FileInfo ? ((FileInfo)i).Length : DirSize((DirectoryInfo)i);
                    long done = 0;
                    Action<long> step = n =>
                    {
                        done += n;
                        prog((int)Math.Min(99, 100 * done / Math.Max(1, totalBytes)));
                    };
                    if (i is FileInfo) CopyFile(i.FullName, dest, step);
                    else CopyDir((DirectoryInfo)i, dest, step);
                    if (move) { if (i is DirectoryInfo) ((DirectoryInfo)i).Delete(true); else i.Delete(); }
                });
            }
        }

        static long DirSize(DirectoryInfo d)
        {
            return d.EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
        }

        static void CopyFile(string src, string dst, Action<long> step)
        {
            var buf = new byte[81920];
            using (var a = new FileStream(src, FileMode.Open, FileAccess.Read))
            using (var b = new FileStream(dst, FileMode.Create, FileAccess.Write))
            {
                int n;
                while ((n = a.Read(buf, 0, buf.Length)) > 0) { b.Write(buf, 0, n); step(n); Thread.Sleep(1); }
            }
        }

        static void CopyDir(DirectoryInfo s, string dst, Action<long> step)
        {
            Directory.CreateDirectory(dst);
            foreach (var f in s.GetFiles()) CopyFile(f.FullName, Path.Combine(dst, f.Name), step);
            foreach (var d in s.GetDirectories()) CopyDir(d, Path.Combine(dst, d.Name), step);
        }

        void DoSearch()
        {
            string q = textBox2.Text.Trim();
            if (q == "")
            {
                q = Prompt("Search Files", "File name contains:", "", false);
                if (string.IsNullOrWhiteSpace(q)) return;
                q = q.Trim();
            }
            string root = curPath;
            var found = new List<FileSystemInfo>();
            var t = new Thread(() =>
            {
                string name = Thread.CurrentThread.Name;
                try
                {
                    Log("Searching '" + q + "' in " + root + " ...", Color.Blue);
                    SetOp("Searching: " + q, 0, name);
                    SearchDir(root, q, found, n => SetOp("Searching: " + q + " (" + n + " found)", Math.Min(95, n * 5), name));
                    Bump("S");
                    Log("Search completed: " + found.Count + " result(s)", Color.DarkGreen);
                    UI(() => FillList(found));
                }
                catch (Exception ex) { Log("ERROR: " + ex.Message, Color.Red); }
                finally { SetOp("Idle..", 0, "-"); }
            });
            t.Name = "Thread-" + Interlocked.Increment(ref threadCounter);
            t.IsBackground = true;
            t.Start();
        }
        void SearchDir(string dir, string q, List<FileSystemInfo> found, Action<int> onFound)
        {
            try
            {
                var di = new DirectoryInfo(dir);
                foreach (var d in di.GetDirectories())
                {
                    if (found.Count >= 500) return;
                    if (d.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) { found.Add(d); onFound(found.Count); }
                    SearchDir(d.FullName, q, found, onFound);
                }
                foreach (var f in di.GetFiles())
                {
                    if (found.Count >= 500) return;
                    if (f.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) { found.Add(f); onFound(found.Count); }
                }
            }
            catch { }
        }
        void DoDriveInfo()
        {
            var sb = new StringBuilder();
            foreach (var d in DriveInfo.GetDrives().Where(x => x.IsReady))
                sb.AppendLine(d.Name + "  [" + d.DriveType + ", " + d.DriveFormat + "]  Label: " + d.VolumeLabel +
                              "\n   Total: " + Fmt(d.TotalSize) + "   Free: " + Fmt(d.AvailableFreeSpace) + "\n");
            Log("Drive info displayed", Color.Black);
            MessageBox.Show(sb.ToString(), "Drive Information");
        }
    }
}
