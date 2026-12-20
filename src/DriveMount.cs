// Exposes the ext4 reader as a read-only Windows drive letter through WinFsp.
// Read-only is enforced four times over:
//   1. the security descriptor grants everyone read/execute only,
//   2. Open() refuses any request for write/delete access,
//   3. every modifying operation returns STATUS_MEDIA_WRITE_PROTECTED,
//   4. the underlying disk handle is opened GENERIC_READ and physically cannot write.
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Fsp;
using Microsoft.Win32;
using FileInfo = Fsp.Interop.FileInfo;
using FspVolumeInfo = Fsp.Interop.VolumeInfo;

namespace LinuxPartitionBrowser
{
    static class WinFspLoader
    {
        public static string InstallDir()
        {
            try
            {
                using (var hk = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32))
                using (var k = hk.OpenSubKey(@"SOFTWARE\WinFsp"))
                {
                    string d = k == null ? null : k.GetValue("InstallDir") as string;
                    return string.IsNullOrEmpty(d) ? null : d;
                }
            }
            catch { return null; }
        }

        public static bool IsInstalled
        {
            get
            {
                string d = InstallDir();
                return d != null && File.Exists(Path.Combine(d, @"bin\winfsp-msil.dll"));
            }
        }

        /// <summary>Loads winfsp-msil.dll from the WinFsp install folder (it is not in the GAC).</summary>
        public static void Register()
        {
            AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
            {
                if (new AssemblyName(e.Name).Name != "winfsp-msil") return null;
                string d = InstallDir();
                if (d == null) return null;
                string p = Path.Combine(d, @"bin\winfsp-msil.dll");
                return File.Exists(p) ? Assembly.LoadFrom(p) : null;
            };
        }
    }

    sealed class DriveMount : IDisposable
    {
        FileSystemHost host;
        public readonly string Letter;

        public DriveMount(Ext4 fs, string letter)
        {
            Letter = letter;
            host = new FileSystemHost(new Ext4FileSystem(fs));
            // "\\.\X:" mounts through the Windows Mount Manager, so the drive is visible to
            // normal (non-admin) programs such as Explorer, not just to this elevated app.
            int st = host.Mount(@"\\.\" + letter, null, false, 0);
            if (st != FileSystemBase.STATUS_SUCCESS)
            {
                host.Dispose();
                host = null;
                throw new IOException("WinFsp could not mount " + letter + " (status 0x" + st.ToString("X8") + "). Is the letter already in use?");
            }
        }

        public void Dispose()
        {
            if (host == null) return;
            try { host.Unmount(); } catch { }
            try { host.Dispose(); } catch { }
            host = null;
        }
    }

    sealed class Ext4FileSystem : FileSystemBase
    {
        readonly Ext4 fs;
        readonly byte[] sd;

        const uint ATTR_READONLY = 0x1, ATTR_HIDDEN = 0x2, ATTR_DIRECTORY = 0x10;
        // FILE_WRITE_DATA/ADD_FILE, FILE_APPEND_DATA/ADD_SUBDIRECTORY, FILE_WRITE_EA, FILE_DELETE_CHILD,
        // FILE_WRITE_ATTRIBUTES, DELETE, WRITE_DAC, WRITE_OWNER
        const uint WriteAccessMask = 0x2 | 0x4 | 0x10 | 0x40 | 0x100 | 0x10000 | 0x40000 | 0x80000;

        class Node
        {
            public string LinuxPath;
            public Inode Inode;           // symlinks already followed
            public uint[] Ancestors;      // inode numbers from / down to this node
            public FileInfo Info;
            public List<Run> Runs;        // files: lazily built extent map
            public List<KeyValuePair<string, FileInfo>> Listing; // folders: lazily built, sorted
        }

        class DirEnum
        {
            public List<KeyValuePair<string, FileInfo>> List;
            public int Index;
        }

        public Ext4FileSystem(Ext4 fs)
        {
            this.fs = fs;
            // Owner BUILTIN\Administrators; Everyone: read+execute; owner rights limited to read-control.
            var raw = new RawSecurityDescriptor("O:BAG:BAD:P(A;;FRFX;;;WD)(A;;RC;;;OW)");
            sd = new byte[raw.BinaryLength];
            raw.GetBinaryForm(sd, 0);
        }

        public override int Init(object Host)
        {
            var h = (FileSystemHost)Host;
            h.SectorSize = 4096;
            h.SectorsPerAllocationUnit = 1;
            h.MaxComponentLength = 255;
            h.FileInfoTimeout = 30000;       // contents never change while Windows runs
            h.CaseSensitiveSearch = true;    // Linux names are case-sensitive (README and readme can coexist)
            h.CasePreservedNames = true;
            h.UnicodeOnDisk = true;
            h.PersistentAcls = true;
            h.PostCleanupWhenModifiedOnly = true;
            h.VolumeCreationTime = (ulong)DateTime.UtcNow.ToFileTimeUtc();
            h.VolumeSerialNumber = fs.Serial;
            h.FileSystemName = "ext4";
            return STATUS_SUCCESS;
        }

        public override int ExceptionHandler(Exception ex)
        {
            if (ex is InvalidDataException) return STATUS_FILE_CORRUPT_ERROR;
            if (ex is UnauthorizedAccessException || ex is NotSupportedException) return STATUS_ACCESS_DENIED;
            if (ex is FileNotFoundException) return STATUS_OBJECT_NAME_NOT_FOUND;
            if (ex is DirectoryNotFoundException) return STATUS_OBJECT_PATH_NOT_FOUND;
            return STATUS_IO_DEVICE_ERROR;
        }

        // ---------- names ----------

        const string Forbidden = "\\:*?\"<>|";

        // Linux allows characters Windows forbids in names. Map them to Unicode private-use characters
        // (the same convention WSL and Cygwin use) so every file stays reachable, and map back on lookup.
        static string ToWin(string n)
        {
            char[] c = n.ToCharArray();
            for (int i = 0; i < c.Length; i++)
                if (c[i] < 32 || Forbidden.IndexOf(c[i]) >= 0) c[i] = (char)(0xF000 + c[i]);
            return new string(c);
        }

        static string ToLinux(string n)
        {
            char[] c = n.ToCharArray();
            for (int i = 0; i < c.Length; i++)
            {
                int o = c[i] - 0xF000;
                if (o >= 0 && o < 128 && (o < 32 || Forbidden.IndexOf((char)o) >= 0)) c[i] = (char)o;
            }
            return new string(c);
        }

        // ---------- lookup ----------

        /// <summary>What a directory entry looks like on the drive, or null if it is hidden from the drive
        /// (broken symlinks, symlink loops, device files, sockets, FIFOs).</summary>
        Inode Effective(string linuxPath, Inode n, IList<uint> ancestors)
        {
            if (n.IsLink)
            {
                Inode t;
                try { t = fs.ReadInode(fs.Resolve(linuxPath, true)); }
                catch { return null; }
                if (t.IsDir && ancestors.Contains(t.Number)) return null; // e.g. ~/.wine/dosdevices/z: -> /
                n = t;
            }
            return n.IsDir || n.IsFile ? n : null;
        }

        Node Lookup(string fileName, out int status)
        {
            string[] parts = fileName.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            Inode cur = fs.ReadInode(Ext4.RootInode);
            var anc = new List<uint> { Ext4.RootInode };
            string path = "/", lastName = "";
            for (int i = 0; i < parts.Length; i++)
            {
                bool last = i == parts.Length - 1;
                if (!cur.IsDir) { status = STATUS_OBJECT_PATH_NOT_FOUND; return null; }
                string name = ToLinux(parts[i]);
                DirEntry e = fs.Lookup(cur, name);
                if (e == null) { status = last ? STATUS_OBJECT_NAME_NOT_FOUND : STATUS_OBJECT_PATH_NOT_FOUND; return null; }
                path = Util.JoinPath(path, name);
                Inode eff = Effective(path, fs.ReadInode(e.Inode), anc);
                if (eff == null) { status = last ? STATUS_OBJECT_NAME_NOT_FOUND : STATUS_OBJECT_PATH_NOT_FOUND; return null; }
                anc.Add(eff.Number);
                cur = eff;
                lastName = name;
            }
            status = STATUS_SUCCESS;
            return new Node { LinuxPath = path, Inode = cur, Ancestors = anc.ToArray(), Info = MakeInfo(cur, lastName) };
        }

        static FileInfo MakeInfo(Inode n, string linuxName)
        {
            var fi = new FileInfo();
            uint attr = n.IsDir ? ATTR_DIRECTORY : ATTR_READONLY;
            if (linuxName.Length > 1 && linuxName[0] == '.' && linuxName != "..") attr |= ATTR_HIDDEN; // Linux dotfiles
            fi.FileAttributes = attr;
            fi.FileSize = n.IsFile ? n.Size : 0;
            fi.AllocationSize = (fi.FileSize + 4095) & ~4095UL;
            ulong t = 0;
            try { if (n.MTimeUtc.Year >= 1601) t = (ulong)n.MTimeUtc.ToFileTimeUtc(); } catch { }
            fi.CreationTime = fi.LastAccessTime = fi.LastWriteTime = fi.ChangeTime = t;
            fi.IndexNumber = n.Number;
            return fi;
        }

        List<KeyValuePair<string, FileInfo>> Listing(Node dir)
        {
            lock (dir)
            {
                if (dir.Listing != null) return dir.Listing;
                var list = new List<KeyValuePair<string, FileInfo>>();
                if (dir.Ancestors.Length > 1)
                {
                    list.Add(new KeyValuePair<string, FileInfo>(".", dir.Info));
                    Inode parent = fs.ReadInode(dir.Ancestors[dir.Ancestors.Length - 2]);
                    list.Add(new KeyValuePair<string, FileInfo>("..", MakeInfo(parent, "..")));
                }
                foreach (DirEntry e in fs.ListDir(dir.Inode))
                {
                    Inode eff;
                    try { eff = Effective(Util.JoinPath(dir.LinuxPath, e.Name), fs.ReadInode(e.Inode), dir.Ancestors); }
                    catch { continue; } // unreadable entry: leave it out rather than fail the whole folder
                    if (eff != null) list.Add(new KeyValuePair<string, FileInfo>(ToWin(e.Name), MakeInfo(eff, e.Name)));
                }
                list.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
                dir.Listing = list;
                return list;
            }
        }

        // ---------- read operations ----------

        public override int GetVolumeInfo(out FspVolumeInfo VolumeInfo)
        {
            VolumeInfo = default(FspVolumeInfo);
            VolumeInfo.TotalSize = fs.BlocksCount * (ulong)fs.BlockSize;
            VolumeInfo.FreeSize = fs.FreeBlocks * (ulong)fs.BlockSize;
            VolumeInfo.SetVolumeLabel(string.IsNullOrEmpty(fs.Label) ? "Linux" : fs.Label);
            return STATUS_SUCCESS;
        }

        public override int GetSecurityByName(string FileName, out uint FileAttributes, ref byte[] SecurityDescriptor)
        {
            FileAttributes = 0;
            int st;
            Node n = Lookup(FileName, out st);
            if (n == null) return st;
            FileAttributes = n.Info.FileAttributes;
            if (SecurityDescriptor != null) SecurityDescriptor = sd;
            return STATUS_SUCCESS;
        }

        public override int Open(string FileName, uint CreateOptions, uint GrantedAccess,
            out object FileNode, out object FileDesc, out FileInfo FileInfo, out string NormalizedName)
        {
            FileNode = null; FileDesc = null; FileInfo = default(FileInfo); NormalizedName = null;
            if ((GrantedAccess & WriteAccessMask) != 0 || (CreateOptions & FILE_DELETE_ON_CLOSE) != 0)
                return STATUS_MEDIA_WRITE_PROTECTED;
            int st;
            Node n = Lookup(FileName, out st);
            if (n == null) return st;
            FileNode = n;
            FileInfo = n.Info;
            return STATUS_SUCCESS;
        }

        public override void Cleanup(object FileNode, object FileDesc, string FileName, uint Flags) { }
        public override void Close(object FileNode, object FileDesc) { }

        public override int Read(object FileNode, object FileDesc, IntPtr Buffer, ulong Offset, uint Length, out uint BytesTransferred)
        {
            BytesTransferred = 0;
            var n = (Node)FileNode;
            if (!n.Inode.IsFile) return STATUS_INVALID_DEVICE_REQUEST;
            if (Offset >= n.Inode.Size) return STATUS_END_OF_FILE;
            List<Run> runs;
            lock (n)
            {
                if (n.Runs == null) n.Runs = fs.GetRuns(n.Inode);
                runs = n.Runs;
            }
            byte[] buf = new byte[Length];
            int got = fs.ReadAt(n.Inode, runs, Offset, buf, (int)Length);
            Marshal.Copy(buf, 0, Buffer, got);
            BytesTransferred = (uint)got;
            return STATUS_SUCCESS;
        }

        public override int GetFileInfo(object FileNode, object FileDesc, out FileInfo FileInfo)
        {
            FileInfo = ((Node)FileNode).Info;
            return STATUS_SUCCESS;
        }

        public override int GetSecurity(object FileNode, object FileDesc, ref byte[] SecurityDescriptor)
        {
            SecurityDescriptor = sd;
            return STATUS_SUCCESS;
        }

        public override bool ReadDirectoryEntry(object FileNode, object FileDesc, string Pattern, string Marker,
            ref object Context, out string FileName, out FileInfo FileInfo)
        {
            var en = Context as DirEnum;
            if (en == null)
            {
                var list = Listing((Node)FileNode);
                int idx = 0;
                if (Marker != null)
                {
                    int lo = 0, hi = list.Count; // first entry after Marker
                    while (lo < hi)
                    {
                        int mid = (lo + hi) / 2;
                        if (string.CompareOrdinal(list[mid].Key, Marker) <= 0) lo = mid + 1; else hi = mid;
                    }
                    idx = lo;
                }
                Context = en = new DirEnum { List = list, Index = idx };
            }
            if (en.Index < en.List.Count)
            {
                var it = en.List[en.Index++];
                FileName = it.Key;
                FileInfo = it.Value;
                return true;
            }
            FileName = null;
            FileInfo = default(FileInfo);
            return false;
        }

        public override int Flush(object FileNode, object FileDesc, out FileInfo FileInfo)
        {
            FileInfo = FileNode == null ? default(FileInfo) : ((Node)FileNode).Info;
            return STATUS_SUCCESS;
        }

        // ---------- everything that would modify the disk is refused ----------

        public override int Create(string FileName, uint CreateOptions, uint GrantedAccess, uint FileAttributes, byte[] SecurityDescriptor,
            ulong AllocationSize, out object FileNode, out object FileDesc, out FileInfo FileInfo, out string NormalizedName)
        {
            FileNode = null; FileDesc = null; FileInfo = default(FileInfo); NormalizedName = null;
            return STATUS_MEDIA_WRITE_PROTECTED;
        }

        public override int Overwrite(object FileNode, object FileDesc, uint FileAttributes, bool ReplaceFileAttributes, ulong AllocationSize, out FileInfo FileInfo)
        {
            FileInfo = default(FileInfo);
            return STATUS_MEDIA_WRITE_PROTECTED;
        }

        public override int Write(object FileNode, object FileDesc, IntPtr Buffer, ulong Offset, uint Length, bool WriteToEndOfFile,
            bool ConstrainedIo, out uint BytesTransferred, out FileInfo FileInfo)
        {
            BytesTransferred = 0; FileInfo = default(FileInfo);
            return STATUS_MEDIA_WRITE_PROTECTED;
        }

        public override int SetBasicInfo(object FileNode, object FileDesc, uint FileAttributes, ulong CreationTime, ulong LastAccessTime,
            ulong LastWriteTime, ulong ChangeTime, out FileInfo FileInfo)
        {
            FileInfo = default(FileInfo);
            return STATUS_MEDIA_WRITE_PROTECTED;
        }

        public override int SetFileSize(object FileNode, object FileDesc, ulong NewSize, bool SetAllocationSize, out FileInfo FileInfo)
        {
            FileInfo = default(FileInfo);
            return STATUS_MEDIA_WRITE_PROTECTED;
        }

        public override int CanDelete(object FileNode, object FileDesc, string FileName) { return STATUS_MEDIA_WRITE_PROTECTED; }
        public override int SetDelete(object FileNode, object FileDesc, string FileName, bool DeleteFile) { return STATUS_MEDIA_WRITE_PROTECTED; }
        public override int Rename(object FileNode, object FileDesc, string FileName, string NewFileName, bool ReplaceIfExists) { return STATUS_MEDIA_WRITE_PROTECTED; }
        public override int SetSecurity(object FileNode, object FileDesc, AccessControlSections Sections, byte[] SecurityDescriptor) { return STATUS_MEDIA_WRITE_PROTECTED; }

        public override int SetVolumeLabel(string VolumeLabel, out FspVolumeInfo VolumeInfo)
        {
            VolumeInfo = default(FspVolumeInfo);
            return STATUS_MEDIA_WRITE_PROTECTED;
        }
    }
}
