using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace LinuxPartitionBrowser
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            try
            {
                AppContext.SetSwitch("Switch.System.IO.UseLegacyPathHandling", false);
                AppContext.SetSwitch("Switch.System.IO.BlockLongPaths", false);
            }
            catch { }
            WinFspLoader.Register();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // Usage:  LinuxPartitionBrowser.exe                 open the browser
            //         LinuxPartitionBrowser.exe --mount [L:]    mount the Linux partition as a drive and sit in the tray
            //         LinuxPartitionBrowser.exe <image file>    browse an ext2/3/4 disk image
            string image = null, autoMount = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].Equals("--mount", StringComparison.OrdinalIgnoreCase) || args[i].Equals("/mount", StringComparison.OrdinalIgnoreCase))
                {
                    autoMount = "L:";
                    if (i + 1 < args.Length && args[i + 1].Length >= 1 && char.IsLetter(args[i + 1][0]) && args[i + 1].TrimEnd(':').Length == 1)
                        autoMount = char.ToUpperInvariant(args[++i][0]) + ":";
                }
                else image = args[i];
            }

            if (autoMount != null)
            {
                bool first;
                using (var m = new Mutex(true, @"Global\LinuxPartitionBrowser.Mount", out first))
                {
                    if (!first)
                    {
                        // Already mounted by another instance: just show the drive.
                        try { Process.Start("explorer.exe", autoMount + "\\"); } catch { }
                        return;
                    }
                    Application.Run(new MainForm(null, autoMount));
                }
                return;
            }
            Application.Run(new MainForm(image, null));
        }
    }

    class ItemTag
    {
        public DirEntry Entry;
        public Inode Node;      // null if the inode could not be read
        public string Path;
        public string Error;
    }

    class TreeTag
    {
        public uint Ino;
        public string Path;
        public bool Loaded;
    }

    class MainForm : Form
    {
        readonly ComboBox volumeBox = new ComboBox();
        readonly Button openBtn = new Button(), rescanBtn = new Button(), backBtn = new Button(), upBtn = new Button(),
                        copyBtn = new Button(), imageBtn = new Button(), mountBtn = new Button();
        readonly ComboBox letterBox = new ComboBox();
        DriveMount mount;
        readonly TextBox pathBox = new TextBox();
        readonly TreeView tree = new TreeView();
        readonly ListView list = new ListView();
        readonly ToolStripStatusLabel statusLabel = new ToolStripStatusLabel();
        readonly ToolStripStatusLabel fsLabel = new ToolStripStatusLabel();
        readonly ToolStripProgressBar progress = new ToolStripProgressBar();
        readonly ImageList images = new ImageList();
        readonly Dictionary<string, int> iconIndex = new Dictionary<string, int>();

        RawDevice dev;
        Ext4 fs;
        uint curIno;
        string curPath = "/";
        readonly Stack<KeyValuePair<uint, string>> history = new Stack<KeyValuePair<uint, string>>();
        bool suppressTreeNav;
        int sortColumn;
        bool sortDesc;

        BackgroundWorker worker;
        volatile bool cancelCopy;
        readonly string startupImage;
        readonly string autoMountLetter;
        NotifyIcon tray;
        bool reallyExit;

        public MainForm(string image, string autoMount)
        {
            startupImage = image;
            autoMountLetter = autoMount;
            Text = "Linux Partition Browser (read-only)";
            Width = 1200; Height = 760;
            StartPosition = FormStartPosition.CenterScreen;
            Font = SystemFonts.MessageBoxFont;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            images.ColorDepth = ColorDepth.Depth32Bit;
            images.ImageSize = new Size(16, 16);

            // ---- top bar ----
            var top = new TableLayoutPanel { Dock = DockStyle.Top, Height = 72, ColumnCount = 6, RowCount = 2, Padding = new Padding(6, 6, 6, 2) };
            for (int i = 0; i < 6; i++) top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            top.ColumnStyles[1] = new ColumnStyle(SizeType.Percent, 100);
            top.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
            top.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));

            var volLabel = new Label { Text = "Partition:", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 8, 4, 0) };
            volumeBox.DropDownStyle = ComboBoxStyle.DropDownList;
            volumeBox.Dock = DockStyle.Fill;
            Btn(openBtn, "Open");
            Btn(rescanBtn, "Rescan");
            Btn(imageBtn, "Open image file…");
            top.Controls.Add(volLabel, 0, 0);
            top.Controls.Add(volumeBox, 1, 0);
            top.Controls.Add(openBtn, 2, 0);
            top.Controls.Add(rescanBtn, 3, 0);
            top.Controls.Add(imageBtn, 4, 0);

            var navPanel = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0), WrapContents = false };
            Btn(backBtn, "← Back");
            Btn(upBtn, "↑ Up");
            navPanel.Controls.Add(backBtn);
            navPanel.Controls.Add(upBtn);
            pathBox.Dock = DockStyle.Fill;
            pathBox.Margin = new Padding(3, 5, 3, 3);
            Btn(copyBtn, "Copy selected to Windows…");
            letterBox.DropDownStyle = ComboBoxStyle.DropDownList;
            letterBox.Width = 60;
            letterBox.Margin = new Padding(3, 5, 3, 3);
            Btn(mountBtn, "Mount as drive (read-only)");
            top.Controls.Add(navPanel, 0, 1);
            top.Controls.Add(pathBox, 1, 1);
            top.Controls.Add(copyBtn, 2, 1);
            top.Controls.Add(letterBox, 3, 1);
            top.Controls.Add(mountBtn, 4, 1);
            FillLetters();

            // ---- tree + list ----
            var split = new SplitContainer { Dock = DockStyle.Fill, SplitterDistance = 300 };
            tree.Dock = DockStyle.Fill;
            tree.ImageList = images;
            tree.HideSelection = false;
            tree.BeforeExpand += Tree_BeforeExpand;
            tree.AfterSelect += Tree_AfterSelect;
            split.Panel1.Controls.Add(tree);

            list.Dock = DockStyle.Fill;
            list.View = View.Details;
            list.FullRowSelect = true;
            list.SmallImageList = images;
            list.Columns.Add("Name", 340);
            list.Columns.Add("Size", 100, HorizontalAlignment.Right);
            list.Columns.Add("Modified", 150);
            list.Columns.Add("Type", 110);
            list.Columns.Add("Permissions", 100);
            list.Columns.Add("Owner (uid:gid)", 110);
            list.DoubleClick += (s, e) => OpenSelected();
            list.KeyDown += List_KeyDown;
            list.ColumnClick += List_ColumnClick;
            var menu = new ContextMenuStrip();
            menu.Items.Add("Open", null, (s, e) => OpenSelected());
            menu.Items.Add("Copy to Windows…", null, (s, e) => StartCopy());
            menu.Items.Add("Properties", null, (s, e) => ShowProperties());
            list.ContextMenuStrip = menu;
            split.Panel2.Controls.Add(list);

            var status = new StatusStrip();
            statusLabel.Spring = true;
            statusLabel.TextAlign = ContentAlignment.MiddleLeft;
            progress.Visible = false;
            progress.Width = 200;
            status.Items.Add(statusLabel);
            status.Items.Add(progress);
            status.Items.Add(fsLabel);

            Controls.Add(split);
            Controls.Add(top);
            Controls.Add(status);

            openBtn.Click += (s, e) => OpenSelectedVolume();
            rescanBtn.Click += (s, e) => ScanVolumes();
            imageBtn.Click += (s, e) => OpenImage();
            backBtn.Click += (s, e) => GoBack();
            upBtn.Click += (s, e) => GoUp();
            copyBtn.Click += (s, e) => { if (worker != null) cancelCopy = true; else StartCopy(); };
            pathBox.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; GoToTypedPath(); } };
            volumeBox.SelectedIndexChanged += (s, e) =>
            {
                var v = volumeBox.SelectedItem as VolumeInfo;
                openBtn.Enabled = v != null && v.CanOpen;
            };
            Shown += (s, e) =>
            {
                if (autoMountLetter != null) return; // --mount mode starts hidden; see OnShownOnce
                if (startupImage != null) OpenVolume(new VolumeInfo { Device = startupImage, Disk = -1, Offset = 0, FsType = "ext" });
                else ScanVolumes();
            };
            mountBtn.Click += (s, e) => ToggleMount();
            FormClosing += (s, e) =>
            {
                // In tray mode the window's X just hides the browser; the drive stays mounted.
                if (tray != null && mount != null && !reallyExit && e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    Hide();
                    return;
                }
                cancelCopy = true;
                if (mount != null) { mount.Dispose(); mount = null; }
                if (tray != null) { tray.Visible = false; tray.Dispose(); tray = null; }
            };
            UpdateNavButtons();
        }

        static void Btn(Button b, string text)
        {
            b.Text = text;
            b.AutoSize = true;
            b.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            b.Padding = new Padding(6, 0, 6, 0);
            b.Height = 28;
        }

        void SetStatus(string s) { statusLabel.Text = s; }

        void ShowError(string what, Exception ex)
        {
            SetStatus(what + ": " + ex.Message);
            MessageBox.Show(this, what + "\n\n" + ex.Message, "Linux Partition Browser", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        // ================= volumes =================

        void ScanVolumes()
        {
            Cursor = Cursors.WaitCursor;
            try
            {
                string err;
                List<VolumeInfo> vols = VolumeScanner.Scan(out err);
                volumeBox.Items.Clear();
                foreach (var v in vols) volumeBox.Items.Add(v);
                if (err != null) { SetStatus(err); return; }
                if (vols.Count == 0) { SetStatus("No Linux partitions found. You can still open a disk image file."); return; }
                int pick = vols.FindIndex(v => v.CanOpen);
                volumeBox.SelectedIndex = pick >= 0 ? pick : 0;
                if (pick >= 0 && vols.FindAll(v => v.CanOpen).Count == 1) OpenSelectedVolume();
                else SetStatus("Found " + vols.Count + " Linux partition(s). Pick one and click Open.");
            }
            catch (Exception ex) { ShowError("Scanning disks failed", ex); }
            finally { Cursor = Cursors.Default; }
        }

        void OpenSelectedVolume()
        {
            var v = volumeBox.SelectedItem as VolumeInfo;
            if (v == null) return;
            if (!v.CanOpen)
            {
                string why = v.FsType.StartsWith("LUKS") ? "This partition is encrypted with LUKS. Windows cannot decrypt it; boot Linux to access it."
                           : v.FsType == "swap" ? "This is a swap partition; it contains no files."
                           : "This app reads ext2/ext3/ext4. This partition is " + v.FsType + ", which is not supported.";
                MessageBox.Show(this, why, "Can't open partition", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            OpenVolume(v);
        }

        void OpenImage()
        {
            using (var d = new OpenFileDialog { Title = "Open ext2/3/4 disk image", Filter = "Disk images (*.img;*.raw;*.ext4;*.bin)|*.img;*.raw;*.ext4;*.bin|All files|*.*" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                OpenVolume(new VolumeInfo { Device = d.FileName, Disk = -1, Offset = 0, FsType = "ext" });
            }
        }

        // ================= drive letter =================

        void FillLetters()
        {
            var used = new HashSet<char>();
            foreach (var d in DriveInfo.GetDrives()) used.Add(char.ToUpperInvariant(d.Name[0]));
            letterBox.Items.Clear();
            for (char c = 'Z'; c >= 'D'; c--) if (!used.Contains(c)) letterBox.Items.Add(c + ":");
            int l = letterBox.Items.IndexOf("L:");
            if (letterBox.Items.Count > 0) letterBox.SelectedIndex = l >= 0 ? l : 0;
        }

        /// <summary>--mount: mount the (single) Linux partition and go to the system tray.</summary>
        void AutoMount()
        {
            if (fs == null) return; // no partition opened (none, several, or an error): leave the window up
            int idx = letterBox.Items.IndexOf(autoMountLetter);
            if (idx < 0)
            {
                SetStatus(autoMountLetter + " is already in use. Pick another letter and click Mount.");
                return;
            }
            letterBox.SelectedIndex = idx;
            ToggleMount();
            if (mount == null) return;

            var menu = new ContextMenuStrip();
            menu.Items.Add("Open " + mount.Letter, null, (s, e) => OpenDrive());
            menu.Items.Add("Show browser", null, (s, e) => { Show(); WindowState = FormWindowState.Normal; Activate(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Unmount and exit", null, (s, e) => { reallyExit = true; Close(); });
            tray = new NotifyIcon
            {
                Icon = Icon ?? SystemIcons.Application,
                Text = "Linux drive " + mount.Letter + " (read-only)",
                ContextMenuStrip = menu,
                Visible = true
            };
            tray.DoubleClick += (s, e) => OpenDrive();
            tray.ShowBalloonTip(4000, "Linux drive " + mount.Letter + " is ready",
                "Read-only. Right-click this icon to unmount.", ToolTipIcon.Info);
            Hide();
        }

        void OpenDrive()
        {
            if (mount == null) return;
            try { Process.Start("explorer.exe", mount.Letter + "\\"); } catch { }
        }

        protected override void SetVisibleCore(bool value)
        {
            // Start hidden in --mount mode so the window doesn't flash; it is shown if mounting fails.
            if (autoMountLetter != null && !IsHandleCreated) { CreateHandle(); value = false; OnShownOnce(); }
            base.SetVisibleCore(value);
        }

        bool shownOnce;
        void OnShownOnce()
        {
            if (shownOnce) return;
            shownOnce = true;
            BeginInvoke(new Action(() =>
            {
                ScanVolumes();
                AutoMount();
                if (mount == null) { Show(); Activate(); } // something went wrong: show the window with the reason
            }));
        }

        void ToggleMount()
        {
            if (mount != null)
            {
                string was = mount.Letter;
                mount.Dispose();
                mount = null;
                SetStatus("Unmounted " + was + ".");
                FillLetters();
                UpdateNavButtons();
                return;
            }
            if (fs == null || letterBox.SelectedItem == null) return;
            if (!WinFspLoader.IsInstalled)
            {
                MessageBox.Show(this, "Mounting as a drive needs WinFsp (free, from github.com/winfsp/winfsp/releases).\n\nThe browser keeps working without it.",
                    "WinFsp not installed", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string letter = (string)letterBox.SelectedItem;
            Cursor = Cursors.WaitCursor;
            try
            {
                mount = new DriveMount(fs, letter);
                SetStatus("Mounted at " + letter + " (read-only). The drive stays available while this window is open; closing it unmounts.");
                try { Process.Start("explorer.exe", letter + "\\"); } catch { }
            }
            catch (Exception ex) { mount = null; ShowError("Could not mount the drive", ex); }
            finally { Cursor = Cursors.Default; UpdateNavButtons(); }
        }

        void OpenVolume(VolumeInfo v)
        {
            if (worker != null) { MessageBox.Show(this, "Wait for the current copy to finish first."); return; }
            if (mount != null) { MessageBox.Show(this, "Unmount " + mount.Letter + " first."); return; }
            Cursor = Cursors.WaitCursor;
            try
            {
                if (dev != null) { dev.Dispose(); dev = null; fs = null; }
                dev = new RawDevice(v.Device);
                fs = new Ext4(dev, v.Offset);
                fsLabel.Text = fs.Describe();
                history.Clear();
                BuildTree();
                Navigate(Ext4.RootInode, "/", false);
                if (fs.NeedsRecovery)
                    MessageBox.Show(this,
                        "This filesystem was not cleanly shut down (Linux crashed, lost power, or is hibernated).\n\n" +
                        "Its journal holds changes that haven't been written yet, so the newest files or edits may be missing or out of date here. " +
                        "Nothing is damaged; for an exact view, boot Linux and shut it down normally.",
                        "Journal needs recovery", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                if (dev != null) { dev.Dispose(); dev = null; }
                fs = null;
                tree.Nodes.Clear(); list.Items.Clear();
                fsLabel.Text = "";
                ShowError("Could not open the partition", ex);
            }
            finally { Cursor = Cursors.Default; UpdateNavButtons(); }
        }

        // ================= icons =================

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SHFILEINFO
        {
            public IntPtr hIcon; public int iIcon; public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
        }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SHGetFileInfo(string path, uint attr, ref SHFILEINFO psfi, uint cb, uint flags);
        [DllImport("user32.dll")]
        static extern bool DestroyIcon(IntPtr h);

        int IconFor(bool dir, string name)
        {
            string ext = dir ? "<dir>" : Path.GetExtension(SafeExt(name)).ToLowerInvariant();
            int idx;
            if (iconIndex.TryGetValue(ext, out idx)) return idx;
            var info = new SHFILEINFO();
            IntPtr r = SHGetFileInfo(dir ? "folder" : "file" + ext, dir ? 0x10u : 0x80u, ref info, (uint)Marshal.SizeOf(info), 0x100 | 0x1 | 0x10);
            if (r != IntPtr.Zero && info.hIcon != IntPtr.Zero)
            {
                using (var ic = Icon.FromHandle(info.hIcon)) images.Images.Add((Icon)ic.Clone());
                DestroyIcon(info.hIcon);
            }
            else images.Images.Add(new Bitmap(16, 16));
            idx = images.Images.Count - 1;
            iconIndex[ext] = idx;
            return idx;
        }

        static string SafeExt(string name)
        {
            try { return Util.SafeName(name); } catch { return "x"; }
        }

        // ================= tree =================

        void BuildTree()
        {
            tree.Nodes.Clear();
            var root = new TreeNode("/") { Tag = new TreeTag { Ino = Ext4.RootInode, Path = "/" } };
            root.ImageIndex = root.SelectedImageIndex = IconFor(true, "");
            root.Nodes.Add(new TreeNode("…"));
            tree.Nodes.Add(root);
            root.Expand();
        }

        void Tree_BeforeExpand(object sender, TreeViewCancelEventArgs e)
        {
            var tag = e.Node.Tag as TreeTag;
            if (tag == null || tag.Loaded || fs == null) return;
            tag.Loaded = true;
            tree.BeginUpdate();
            try
            {
                e.Node.Nodes.Clear();
                var entries = fs.ListDir(fs.ReadInode(tag.Ino));
                entries.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
                int dirIcon = IconFor(true, "");
                foreach (var en in entries)
                {
                    bool isDir = en.Type == 2;
                    if (en.Type == 0) { try { isDir = fs.ReadInode(en.Inode).IsDir; } catch { } }
                    if (!isDir) continue;
                    var n = new TreeNode(en.Name) { Tag = new TreeTag { Ino = en.Inode, Path = Util.JoinPath(tag.Path, en.Name) } };
                    n.ImageIndex = n.SelectedImageIndex = dirIcon;
                    n.Nodes.Add(new TreeNode("…"));
                    e.Node.Nodes.Add(n);
                }
            }
            catch (Exception ex)
            {
                e.Node.Nodes.Add(new TreeNode("(error: " + ex.Message + ")"));
            }
            finally { tree.EndUpdate(); }
        }

        void Tree_AfterSelect(object sender, TreeViewEventArgs e)
        {
            if (suppressTreeNav) return;
            var tag = e.Node.Tag as TreeTag;
            if (tag != null && tag.Ino != curIno) Navigate(tag.Ino, tag.Path, true);
        }

        // ================= list / navigation =================

        void Navigate(uint ino, string path, bool pushHistory)
        {
            if (fs == null) return;
            Cursor = Cursors.WaitCursor;
            try
            {
                Inode dir = fs.ReadInode(ino);
                List<DirEntry> entries = fs.ListDir(dir);
                var items = new List<ListViewItem>(entries.Count);
                foreach (var en in entries)
                {
                    var tag = new ItemTag { Entry = en, Path = Util.JoinPath(path, en.Name) };
                    try { tag.Node = fs.ReadInode(en.Inode); }
                    catch (Exception ex) { tag.Error = ex.Message; }
                    items.Add(MakeItem(tag));
                }
                if (pushHistory && fs != null) history.Push(new KeyValuePair<uint, string>(curIno, curPath));
                curIno = ino;
                curPath = path;
                list.BeginUpdate();
                list.Items.Clear();
                list.ListViewItemSorter = null;
                list.Items.AddRange(items.ToArray());
                list.ListViewItemSorter = new ItemComparer(sortColumn, sortDesc);
                list.EndUpdate();
                pathBox.Text = path;
                SetStatus(entries.Count + " item(s)");
                SyncTree(path);
            }
            catch (Exception ex) { ShowError("Could not open folder " + path, ex); }
            finally { Cursor = Cursors.Default; UpdateNavButtons(); }
        }

        ListViewItem MakeItem(ItemTag t)
        {
            var it = new ListViewItem(t.Entry.Name) { Tag = t };
            Inode n = t.Node;
            if (n == null)
            {
                it.SubItems.AddRange(new[] { "", "", "(unreadable)", "", "" });
                it.ToolTipText = t.Error;
                it.ImageIndex = IconFor(false, "");
                it.ForeColor = Color.Firebrick;
                return it;
            }
            string type = n.TypeName;
            if (n.IsLink)
            {
                try { type = "→ " + fs.ReadLink(n); } catch { type = "Symlink"; }
                it.ForeColor = Color.SteelBlue;
            }
            if (n.IsEncrypted) { type += " (encrypted)"; it.ForeColor = Color.Gray; }
            it.SubItems.Add(n.IsFile ? Util.FormatSize((long)n.Size) : "");
            it.SubItems.Add(n.MTimeUtc == DateTime.MinValue ? "" : n.MTimeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
            it.SubItems.Add(type);
            it.SubItems.Add(Util.ModeString(n.Mode));
            it.SubItems.Add(n.Uid + ":" + n.Gid);
            it.ImageIndex = IconFor(n.IsDir, n.IsDir ? "" : t.Entry.Name);
            return it;
        }

        void SyncTree(string path)
        {
            if (tree.Nodes.Count == 0) return;
            suppressTreeNav = true;
            try
            {
                TreeNode node = tree.Nodes[0];
                foreach (string part in path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    node.Expand();
                    TreeNode next = null;
                    foreach (TreeNode c in node.Nodes) if (c.Text == part) { next = c; break; }
                    if (next == null) break;
                    node = next;
                }
                tree.SelectedNode = node;
            }
            finally { suppressTreeNav = false; }
        }

        void UpdateNavButtons()
        {
            backBtn.Enabled = fs != null && history.Count > 0;
            upBtn.Enabled = fs != null && curPath != "/";
            copyBtn.Enabled = fs != null;
            pathBox.Enabled = fs != null;
            bool mounted = mount != null;
            mountBtn.Enabled = fs != null;
            mountBtn.Text = mounted ? "Unmount " + mount.Letter : "Mount as drive (read-only)";
            letterBox.Enabled = !mounted;
            openBtn.Enabled = !mounted && volumeBox.SelectedItem is VolumeInfo && ((VolumeInfo)volumeBox.SelectedItem).CanOpen;
            rescanBtn.Enabled = imageBtn.Enabled = !mounted;
        }

        void GoBack()
        {
            if (history.Count == 0) return;
            var h = history.Pop();
            Navigate(h.Key, h.Value, false);
        }

        void GoUp()
        {
            if (fs == null || curPath == "/") return;
            string parent = Util.ParentPath(curPath);
            try { Navigate(fs.Resolve(parent, true), parent, true); }
            catch (Exception ex) { ShowError("Could not go up", ex); }
        }

        void GoToTypedPath()
        {
            if (fs == null) return;
            string p = pathBox.Text.Trim().Replace('\\', '/');
            if (!p.StartsWith("/")) p = Util.JoinPath(curPath, p);
            try
            {
                uint ino = fs.Resolve(p, true);
                if (!fs.ReadInode(ino).IsDir) { SetStatus(p + " is a file, not a folder."); return; }
                Navigate(ino, p.Length > 1 ? p.TrimEnd('/') : p, true);
            }
            catch (Exception ex) { ShowError("Could not open " + p, ex); }
        }

        void List_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter) { e.Handled = true; OpenSelected(); }
            else if (e.KeyCode == Keys.Back) { e.Handled = true; GoUp(); }
            else if (e.Control && e.KeyCode == Keys.A) { foreach (ListViewItem it in list.Items) it.Selected = true; }
            else if (e.Control && e.KeyCode == Keys.C) StartCopy();
        }

        void List_ColumnClick(object sender, ColumnClickEventArgs e)
        {
            if (e.Column == sortColumn) sortDesc = !sortDesc; else { sortColumn = e.Column; sortDesc = false; }
            list.ListViewItemSorter = new ItemComparer(sortColumn, sortDesc);
        }

        class ItemComparer : System.Collections.IComparer
        {
            readonly int col; readonly bool desc;
            public ItemComparer(int col, bool desc) { this.col = col; this.desc = desc; }
            public int Compare(object x, object y)
            {
                var a = (ItemTag)((ListViewItem)x).Tag; var b = (ItemTag)((ListViewItem)y).Tag;
                bool ad = a.Node != null && a.Node.IsDir, bd = b.Node != null && b.Node.IsDir;
                if (ad != bd) return ad ? -1 : 1; // folders first, always
                int r;
                switch (col)
                {
                    case 1: r = (a.Node == null ? 0UL : a.Node.Size).CompareTo(b.Node == null ? 0UL : b.Node.Size); break;
                    case 2: r = (a.Node == null ? DateTime.MinValue : a.Node.MTimeUtc).CompareTo(b.Node == null ? DateTime.MinValue : b.Node.MTimeUtc); break;
                    case 0: r = 0; break;
                    default: r = string.Compare(((ListViewItem)x).SubItems[col].Text, ((ListViewItem)y).SubItems[col].Text, StringComparison.OrdinalIgnoreCase); break;
                }
                if (r == 0) r = string.Compare(a.Entry.Name, b.Entry.Name, StringComparison.OrdinalIgnoreCase);
                if (r == 0) r = string.CompareOrdinal(a.Entry.Name, b.Entry.Name);
                return desc ? -r : r;
            }
        }

        ItemTag FirstSelected()
        {
            return list.SelectedItems.Count > 0 ? (ItemTag)list.SelectedItems[0].Tag : null;
        }

        void OpenSelected()
        {
            ItemTag t = FirstSelected();
            if (t == null || t.Node == null || fs == null) return;
            try
            {
                Inode target = t.Node;
                if (target.IsLink)
                {
                    uint ino = fs.Resolve(t.Path, true);
                    target = fs.ReadInode(ino);
                }
                if (target.IsDir) { Navigate(target.Number, t.Path, true); return; }
                if (!target.IsFile) { SetStatus(t.Entry.Name + " is a " + target.TypeName.ToLower() + "; it has no contents to open."); return; }
                if (target.Size > 2UL << 30 &&
                    MessageBox.Show(this, "This file is " + Util.FormatSize((long)target.Size) + ". Extract it to a temp folder and open it?", "Large file", MessageBoxButtons.YesNo) != DialogResult.Yes)
                    return;
                string dir = Path.Combine(Path.GetTempPath(), "LinuxPartitionBrowser", target.Number.ToString());
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, Util.SafeName(t.Entry.Name));
                Cursor = Cursors.WaitCursor;
                using (var f = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20))
                    fs.CopyData(target, f, null, null);
                Cursor = Cursors.Default;
                File.SetLastWriteTimeUtc(file, target.MTimeUtc == DateTime.MinValue ? DateTime.UtcNow : target.MTimeUtc);
                SetStatus("Opened a temporary copy of " + t.Path + " (edits won't be saved back to Linux).");
                Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
            }
            catch (Win32Exception)
            {
                SetStatus("No Windows app is registered for this file type. Use Copy to Windows instead.");
            }
            catch (Exception ex) { ShowError("Could not open " + t.Path, ex); }
            finally { Cursor = Cursors.Default; }
        }

        void ShowProperties()
        {
            ItemTag t = FirstSelected();
            if (t == null) return;
            var sb = new StringBuilder();
            sb.AppendLine("Path: " + t.Path);
            sb.AppendLine("Inode: " + t.Entry.Inode);
            if (t.Node == null) sb.AppendLine("Error: " + t.Error);
            else
            {
                Inode n = t.Node;
                sb.AppendLine("Type: " + n.TypeName);
                if (n.IsLink) { try { sb.AppendLine("Target: " + fs.ReadLink(n)); } catch { } }
                sb.AppendLine("Size: " + n.Size.ToString("N0") + " bytes");
                sb.AppendLine("Permissions: " + Util.ModeString(n.Mode) + "  (" + Convert.ToString(n.Mode & 0xFFF, 8) + ")");
                sb.AppendLine("Owner uid: " + n.Uid + "   group gid: " + n.Gid);
                sb.AppendLine("Links: " + n.Links);
                sb.AppendLine("Modified: " + n.MTimeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
                if (n.IsEncrypted) sb.AppendLine("Encrypted (fscrypt): yes");
            }
            MessageBox.Show(this, sb.ToString(), "Properties — " + t.Entry.Name);
        }

        // ================= copy out =================

        class CopyStats
        {
            public int Files, Folders;
            public long Bytes;
            public List<string> Skipped = new List<string>();
            public List<string> Errors = new List<string>();
            public string Current;
        }

        void StartCopy()
        {
            if (fs == null || worker != null) return;
            var sel = new List<ItemTag>();
            foreach (ListViewItem it in list.SelectedItems) sel.Add((ItemTag)it.Tag);
            if (sel.Count == 0) { SetStatus("Select files or folders first (Ctrl+A selects everything)."); return; }
            string dest;
            using (var d = new FolderBrowserDialog { Description = "Copy " + sel.Count + " item(s) from " + curPath + " to this Windows folder:", ShowNewFolderButton = true })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                dest = d.SelectedPath;
            }

            var stats = new CopyStats();
            cancelCopy = false;
            worker = new BackgroundWorker { WorkerReportsProgress = true };
            worker.DoWork += (s, e) =>
            {
                foreach (var t in sel)
                {
                    if (cancelCopy) break;
                    if (t.Node == null) { lock (stats) stats.Errors.Add(t.Path + ": " + t.Error); continue; }
                    CopyItem(t.Node, t.Path, t.Entry.Name, dest, stats, 0);
                }
            };
            worker.ProgressChanged += (s, e) =>
            {
                lock (stats) SetStatus("Copying " + stats.Files + " files, " + Util.FormatSize(stats.Bytes) + " — " + stats.Current);
            };
            worker.RunWorkerCompleted += (s, e) =>
            {
                worker = null;
                progress.Visible = false;
                copyBtn.Text = "Copy selected to Windows…";
                UpdateNavButtons();
                if (e.Error != null) stats.Errors.Add(e.Error.Message);
                string summary = (cancelCopy ? "Copy cancelled. " : "Copy finished. ") + stats.Files + " file(s), " + stats.Folders + " folder(s), " + Util.FormatSize(stats.Bytes) + " copied to " + dest + ".";
                SetStatus(summary);
                if (stats.Skipped.Count > 0 || stats.Errors.Count > 0)
                {
                    var sb = new StringBuilder(summary + "\n");
                    if (stats.Errors.Count > 0) { sb.AppendLine("\nErrors (" + stats.Errors.Count + "):"); foreach (var x in stats.Errors.GetRange(0, Math.Min(15, stats.Errors.Count))) sb.AppendLine("  " + x); }
                    if (stats.Skipped.Count > 0) { sb.AppendLine("\nSkipped (" + stats.Skipped.Count + "):"); foreach (var x in stats.Skipped.GetRange(0, Math.Min(15, stats.Skipped.Count))) sb.AppendLine("  " + x); }
                    MessageBox.Show(this, sb.ToString(), "Copy report", MessageBoxButtons.OK, stats.Errors.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
                }
            };
            copyBtn.Text = "Cancel copy";
            openBtn.Enabled = rescanBtn.Enabled = imageBtn.Enabled = false;
            progress.Style = ProgressBarStyle.Marquee;
            progress.Visible = true;
            worker.RunWorkerAsync();
        }

        void CopyItem(Inode n, string linuxPath, string name, string destDir, CopyStats stats, int depth)
        {
            if (cancelCopy) return;
            try
            {
                if (n.IsLink)
                {
                    // Follow links to regular files; never follow links to folders (avoids loops and duplicates).
                    string target = fs.ReadLink(n);
                    Inode t;
                    try { t = fs.ReadInode(fs.Resolve(linuxPath, true)); }
                    catch { lock (stats) stats.Skipped.Add(linuxPath + " (broken symlink → " + target + ")"); return; }
                    if (!t.IsFile) { lock (stats) stats.Skipped.Add(linuxPath + " (symlink to folder → " + target + ")"); return; }
                    n = t;
                }
                if (n.IsEncrypted) { lock (stats) stats.Skipped.Add(linuxPath + " (encrypted)"); return; }
                if (n.IsDir)
                {
                    if (depth > 200) { lock (stats) stats.Skipped.Add(linuxPath + " (too deep)"); return; }
                    string d = Util.LongPath(Util.UniquePath(destDir, Util.SafeName(name)));
                    Directory.CreateDirectory(d);
                    lock (stats) stats.Folders++;
                    foreach (var en in fs.ListDir(n))
                    {
                        if (cancelCopy) return;
                        string childPath = Util.JoinPath(linuxPath, en.Name);
                        Inode c;
                        try { c = fs.ReadInode(en.Inode); }
                        catch (Exception ex) { lock (stats) stats.Errors.Add(childPath + ": " + ex.Message); continue; }
                        CopyItem(c, childPath, en.Name, d, stats, depth + 1);
                    }
                    try { Directory.SetLastWriteTimeUtc(d, n.MTimeUtc); } catch { }
                    return;
                }
                if (!n.IsFile) { lock (stats) stats.Skipped.Add(linuxPath + " (" + n.TypeName.ToLower() + ")"); return; }

                string file = Util.LongPath(Util.UniquePath(destDir, Util.SafeName(name)));
                lock (stats) stats.Current = linuxPath;
                worker.ReportProgress(0);
                long lastReport = Environment.TickCount;
                bool ok = false;
                try
                {
                    using (var f = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20))
                    {
                        fs.CopyData(n, f, () => cancelCopy, b =>
                        {
                            lock (stats) stats.Bytes += b;
                            if (Environment.TickCount - lastReport > 250) { lastReport = Environment.TickCount; worker.ReportProgress(0); }
                        });
                    }
                    ok = true;
                }
                finally
                {
                    if (!ok) { try { File.Delete(file); } catch { } } // never leave a partial file behind
                }
                try { File.SetLastWriteTimeUtc(file, n.MTimeUtc); } catch { }
                lock (stats) stats.Files++;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { lock (stats) stats.Errors.Add(linuxPath + ": " + ex.Message); }
        }
    }
}
