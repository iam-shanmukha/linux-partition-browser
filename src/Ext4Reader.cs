// Read-only ext2/ext3/ext4 reader working directly on a raw disk or image file.
// Nothing in this file ever opens the device for writing.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LinuxPartitionBrowser
{
    static class Native
    {
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool ReadFile(SafeFileHandle h, byte[] buf, int n, out int read, IntPtr ovl);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetFilePointerEx(SafeFileHandle h, long dist, out long newPos, uint method);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool DeviceIoControl(SafeFileHandle h, uint code, IntPtr inBuf, int inSize, byte[] outBuf, int outSize, out int returned, IntPtr ovl);

        public const uint GENERIC_READ = 0x80000000, FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3;
        public const uint IOCTL_DISK_GET_DRIVE_LAYOUT_EX = 0x00070050;
    }

    /// <summary>Read-only access to a physical drive or image file with sector-aligned reads.</summary>
    sealed class RawDevice : IDisposable
    {
        const int Align = 4096;
        readonly SafeFileHandle h;
        readonly object sync = new object();
        public readonly string Path;

        public RawDevice(string path)
        {
            Path = path;
            // GENERIC_READ only: the handle cannot be used to write.
            h = Native.CreateFile(path, Native.GENERIC_READ, Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE,
                                  IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
            if (h.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                if (err == 5) throw new UnauthorizedAccessException("Access denied opening " + path + ". Run the app as Administrator.");
                throw new Win32Exception(err, "Cannot open " + path);
            }
        }

        public SafeFileHandle Handle { get { return h; } }

        public void Read(long offset, byte[] dest, int destOff, int count)
        {
            if (count <= 0) return;
            lock (sync)
            {
                long start = offset & ~(long)(Align - 1);
                long end = (offset + count + Align - 1) & ~(long)(Align - 1);
                int len = checked((int)(end - start));
                bool direct = start == offset && len == count && destOff == 0 && dest.Length >= len;
                byte[] tmp = direct ? dest : new byte[len];
                long np;
                if (!Native.SetFilePointerEx(h, start, out np, 0))
                    throw new IOException("Seek failed at byte " + start, new Win32Exception(Marshal.GetLastWin32Error()));
                int got;
                if (!Native.ReadFile(h, tmp, len, out got, IntPtr.Zero))
                    throw new IOException("Read failed at byte " + start, new Win32Exception(Marshal.GetLastWin32Error()));
                if (got < len) Array.Clear(tmp, got, len - got); // past end of an image file
                if (!direct) Buffer.BlockCopy(tmp, (int)(offset - start), dest, destOff, count);
            }
        }

        public byte[] Read(long offset, int count)
        {
            byte[] b = new byte[count];
            Read(offset, b, 0, count);
            return b;
        }

        public void Dispose() { h.Dispose(); }
    }

    class VolumeInfo
    {
        public string Device;
        public int Disk, Partition;
        public long Offset, Length;
        public string FsType;     // ext4, ext3, ext2, btrfs, xfs, LUKS, swap, unknown
        public string Label;
        public bool CanOpen { get { return FsType != null && FsType.StartsWith("ext"); } }

        public override string ToString()
        {
            string where = Disk >= 0 ? "Disk " + Disk + " · Partition " + Partition : System.IO.Path.GetFileName(Device);
            string lbl = string.IsNullOrEmpty(Label) ? "" : " \"" + Label + "\"";
            return where + " · " + FsType + lbl + " · " + Util.FormatSize(Length);
        }
    }

    static class VolumeScanner
    {
        static readonly Guid LinuxDataGuid = new Guid("0fc63daf-8483-4772-8e79-3d69d8477de4");

        public static List<VolumeInfo> Scan(out string error)
        {
            var result = new List<VolumeInfo>();
            error = null;
            for (int d = 0; d < 32; d++)
            {
                string path = @"\\.\PhysicalDrive" + d;
                RawDevice dev;
                try { dev = new RawDevice(path); }
                catch (UnauthorizedAccessException ex) { error = ex.Message; break; }
                catch { continue; }
                using (dev)
                {
                    byte[] buf = new byte[65536];
                    int ret;
                    if (!Native.DeviceIoControl(dev.Handle, Native.IOCTL_DISK_GET_DRIVE_LAYOUT_EX, IntPtr.Zero, 0, buf, buf.Length, out ret, IntPtr.Zero))
                        continue;
                    int count = BitConverter.ToInt32(buf, 4);
                    for (int i = 0; i < count && 48 + (i + 1) * 144 <= ret; i++)
                    {
                        int o = 48 + i * 144;
                        int style = BitConverter.ToInt32(buf, o);
                        long off = BitConverter.ToInt64(buf, o + 8);
                        long len = BitConverter.ToInt64(buf, o + 16);
                        int num = BitConverter.ToInt32(buf, o + 24);
                        if (len <= 0 || num <= 0) continue;
                        bool linuxType = false;
                        if (style == 1) // GPT
                        {
                            byte[] g = new byte[16]; Buffer.BlockCopy(buf, o + 32, g, 0, 16);
                            linuxType = new Guid(g) == LinuxDataGuid;
                        }
                        else if (style == 0) linuxType = buf[o + 32] == 0x83;

                        string label;
                        string fs = Probe(dev, off, out label);
                        if (fs == null && !linuxType) continue; // Windows / EFI / empty partitions
                        result.Add(new VolumeInfo { Device = path, Disk = d, Partition = num, Offset = off, Length = len, FsType = fs ?? "unknown", Label = label });
                    }
                }
            }
            return result;
        }

        /// <summary>Returns a Linux filesystem name, or null if it is not a Linux filesystem.</summary>
        public static string Probe(RawDevice dev, long off, out string label)
        {
            label = null;
            byte[] head;
            try { head = dev.Read(off, 8192); } catch { return null; }
            if (head[0] == 'L' && head[1] == 'U' && head[2] == 'K' && head[3] == 'S' && head[4] == 0xBA && head[5] == 0xBE) return "LUKS (encrypted)";
            if (head[0] == 'X' && head[1] == 'F' && head[2] == 'S' && head[3] == 'B') return "xfs";
            if (Encoding.ASCII.GetString(head, 4086, 10) == "SWAPSPACE2") return "swap";
            if (BitConverter.ToUInt16(head, 1024 + 56) == 0xEF53)
            {
                uint compat = BitConverter.ToUInt32(head, 1024 + 92);
                uint incompat = BitConverter.ToUInt32(head, 1024 + 96);
                label = Util.CString(head, 1024 + 120, 16);
                if ((incompat & 0x8) != 0) return null; // external journal device
                if ((incompat & 0x40) != 0 || (incompat & 0x80) != 0) return "ext4";
                if ((compat & 0x4) != 0) return "ext3";
                return "ext2";
            }
            try
            {
                byte[] b = dev.Read(off + 65536, 4096);
                if (Encoding.ASCII.GetString(b, 0x40, 8) == "_BHRfS_M") { label = Util.CString(b, 0x12B, 256); return "btrfs"; }
            }
            catch { }
            return null;
        }
    }

    class Inode
    {
        public uint Number;
        public byte[] Raw;
        public ushort Mode;
        public ulong Size;
        public uint Flags, Uid, Gid, BlocksLo;
        public ushort Links;
        public DateTime MTimeUtc;

        public const uint FL_ENCRYPT = 0x800, FL_INDEX = 0x1000, FL_EXTENTS = 0x80000, FL_INLINE = 0x10000000;

        public int FileType { get { return Mode & 0xF000; } }
        public bool IsDir { get { return FileType == 0x4000; } }
        public bool IsFile { get { return FileType == 0x8000; } }
        public bool IsLink { get { return FileType == 0xA000; } }
        public bool IsEncrypted { get { return (Flags & FL_ENCRYPT) != 0; } }
        public string TypeName
        {
            get
            {
                switch (FileType)
                {
                    case 0x4000: return "Folder";
                    case 0x8000: return "File";
                    case 0xA000: return "Symlink";
                    case 0x2000: return "Char device";
                    case 0x6000: return "Block device";
                    case 0x1000: return "FIFO";
                    case 0xC000: return "Socket";
                    default: return "Unknown";
                }
            }
        }
    }

    class DirEntry
    {
        public string Name;
        public uint Inode;
        public byte Type; // 1 file, 2 dir, 7 symlink, 0 unknown
    }

    struct Run
    {
        public ulong Logical, Physical;
        public uint Length;
        public bool Uninit;
    }

    /// <summary>Read-only ext2/3/4 filesystem.</summary>
    sealed class Ext4
    {
        readonly RawDevice dev;
        readonly long baseOff;
        public readonly int BlockSize;
        readonly uint inodesCount, inodesPerGroup, blocksPerGroup, firstDataBlock, firstMetaBg;
        readonly int inodeSize, descSize;
        readonly uint compat, incompat, roCompat;
        public readonly ulong BlocksCount, FreeBlocks;
        public readonly uint Serial;
        public readonly string Label, LastMounted;
        public readonly bool NeedsRecovery;

        // The filesystem never changes while Windows is running (Linux is not booted), so caching is always valid.
        readonly object cacheLock = new object();
        readonly Dictionary<ulong, byte[]> blockCache = new Dictionary<ulong, byte[]>();
        readonly Dictionary<uint, ulong> tableCache = new Dictionary<uint, ulong>();
        readonly Dictionary<uint, Inode> inodeCache = new Dictionary<uint, Inode>();
        readonly Dictionary<uint, Dictionary<string, DirEntry>> dirCache = new Dictionary<uint, Dictionary<string, DirEntry>>();
        readonly Dictionary<uint, List<DirEntry>> dirListCache = new Dictionary<uint, List<DirEntry>>();
        const int MaxCachedBlocks = 8192, MaxCachedInodes = 100000, MaxCachedDirs = 4096;

        const uint INCOMPAT_COMPRESSION = 0x1, INCOMPAT_FILETYPE = 0x2, INCOMPAT_RECOVER = 0x4, INCOMPAT_JOURNAL_DEV = 0x8,
                   INCOMPAT_META_BG = 0x10, INCOMPAT_64BIT = 0x80;

        public Ext4(RawDevice dev, long partitionOffset)
        {
            this.dev = dev;
            baseOff = partitionOffset;
            byte[] sb = dev.Read(baseOff + 1024, 1024);
            if (Util.U16(sb, 56) != 0xEF53) throw new InvalidDataException("No ext2/3/4 filesystem found on this partition.");
            uint logBs = Util.U32(sb, 24);
            if (logBs > 6) throw new InvalidDataException("Invalid block size in superblock.");
            BlockSize = 1024 << (int)logBs;
            inodesCount = Util.U32(sb, 0);
            firstDataBlock = Util.U32(sb, 20);
            blocksPerGroup = Util.U32(sb, 32);
            inodesPerGroup = Util.U32(sb, 40);
            uint rev = Util.U32(sb, 76);
            inodeSize = rev == 0 ? 128 : Util.U16(sb, 88);
            compat = Util.U32(sb, 92);
            incompat = Util.U32(sb, 96);
            roCompat = Util.U32(sb, 100);
            Label = Util.CString(sb, 120, 16);
            LastMounted = Util.CString(sb, 136, 64);
            firstMetaBg = Util.U32(sb, 260);
            descSize = (incompat & INCOMPAT_64BIT) != 0 ? Math.Max((int)Util.U16(sb, 254), 32) : 32;
            BlocksCount = Util.U32(sb, 4);
            if ((incompat & INCOMPAT_64BIT) != 0) BlocksCount |= (ulong)Util.U32(sb, 336) << 32;
            FreeBlocks = Util.U32(sb, 12);
            if ((incompat & INCOMPAT_64BIT) != 0) FreeBlocks |= (ulong)Util.U32(sb, 0x158) << 32;
            if (FreeBlocks > BlocksCount) FreeBlocks = 0;
            Serial = Util.U32(sb, 0x68); // first 4 bytes of the filesystem UUID
            NeedsRecovery = (incompat & INCOMPAT_RECOVER) != 0;

            if ((incompat & INCOMPAT_JOURNAL_DEV) != 0) throw new InvalidDataException("This partition is an external ext4 journal, not a filesystem.");
            if ((incompat & INCOMPAT_COMPRESSION) != 0) throw new NotSupportedException("ext2 compression is not supported.");
            if (blocksPerGroup == 0 || inodesPerGroup == 0 || inodeSize < 128 || inodeSize > BlockSize || BlockSize % inodeSize != 0)
                throw new InvalidDataException("Superblock looks corrupted (bad geometry).");
        }

        public string Describe()
        {
            string t = (incompat & 0x40) != 0 ? "ext4" : (compat & 0x4) != 0 ? "ext3" : "ext2";
            return t + (string.IsNullOrEmpty(Label) ? "" : " \"" + Label + "\"") + " · " + Util.FormatSize((long)(BlocksCount * (ulong)BlockSize)) +
                   " · " + BlockSize + "-byte blocks · read-only";
        }

        bool HasFileType { get { return (incompat & INCOMPAT_FILETYPE) != 0; } }

        // ---------- block access ----------

        public byte[] ReadBlock(ulong blk)
        {
            if (blk >= BlocksCount) throw new InvalidDataException("Block " + blk + " is outside the filesystem (corrupted metadata).");
            lock (cacheLock)
            {
                byte[] b;
                if (blockCache.TryGetValue(blk, out b)) return b;
            }
            byte[] data = dev.Read(baseOff + (long)blk * BlockSize, BlockSize);
            lock (cacheLock)
            {
                if (blockCache.Count >= MaxCachedBlocks) blockCache.Clear();
                blockCache[blk] = data;
            }
            return data;
        }

        bool HasSuper(ulong g)
        {
            if ((roCompat & 1) == 0) return true; // no sparse_super
            if (g <= 1) return true;
            return IsPow(g, 3) || IsPow(g, 5) || IsPow(g, 7);
        }

        static bool IsPow(ulong n, ulong b)
        {
            ulong p = b;
            while (p < n) p *= b;
            return p == n;
        }

        ulong InodeTable(uint group)
        {
            lock (cacheLock)
            {
                ulong t;
                if (tableCache.TryGetValue(group, out t)) return t;
            }
            uint perBlock = (uint)(BlockSize / descSize);
            ulong descIdx = group / perBlock;
            ulong blk;
            if ((incompat & INCOMPAT_META_BG) != 0 && descIdx >= firstMetaBg)
            {
                ulong firstGroup = descIdx * perBlock;
                blk = firstDataBlock + firstGroup * blocksPerGroup + (HasSuper(firstGroup) ? 1UL : 0UL);
            }
            else blk = firstDataBlock + 1 + descIdx;
            byte[] b = ReadBlock(blk);
            int o = (int)(group % perBlock) * descSize;
            ulong table = Util.U32(b, o + 8);
            if (descSize >= 64 && (incompat & INCOMPAT_64BIT) != 0) table |= (ulong)Util.U32(b, o + 0x28) << 32;
            lock (cacheLock) tableCache[group] = table;
            return table;
        }

        // ---------- inodes ----------

        public Inode ReadInode(uint ino)
        {
            lock (cacheLock)
            {
                Inode c;
                if (inodeCache.TryGetValue(ino, out c)) return c;
            }
            Inode n = LoadInode(ino);
            lock (cacheLock)
            {
                if (inodeCache.Count >= MaxCachedInodes) inodeCache.Clear();
                inodeCache[ino] = n;
            }
            return n;
        }

        Inode LoadInode(uint ino)
        {
            if (ino == 0 || ino > inodesCount) throw new InvalidDataException("Invalid inode number " + ino);
            uint g = (ino - 1) / inodesPerGroup, idx = (ino - 1) % inodesPerGroup;
            ulong byteOff = InodeTable(g) * (ulong)BlockSize + (ulong)idx * (ulong)inodeSize;
            byte[] blk = ReadBlock(byteOff / (ulong)BlockSize);
            int within = (int)(byteOff % (ulong)BlockSize);
            byte[] raw = new byte[inodeSize];
            Buffer.BlockCopy(blk, within, raw, 0, inodeSize);

            var n = new Inode { Number = ino, Raw = raw };
            n.Mode = Util.U16(raw, 0);
            n.Uid = Util.U16(raw, 2) | ((uint)Util.U16(raw, 120) << 16);
            n.Gid = Util.U16(raw, 24) | ((uint)Util.U16(raw, 122) << 16);
            n.Size = Util.U32(raw, 4) | ((ulong)Util.U32(raw, 108) << 32);
            n.Links = Util.U16(raw, 26);
            n.BlocksLo = Util.U32(raw, 28);
            n.Flags = Util.U32(raw, 32);
            long secs = (int)Util.U32(raw, 16);
            if (inodeSize > 128 && Util.U16(raw, 128) >= 12) secs += (long)(Util.U32(raw, 0x88) & 3) << 32;
            try { n.MTimeUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(secs); }
            catch { n.MTimeUtc = DateTime.MinValue; }
            return n;
        }

        // ---------- data mapping ----------

        public List<Run> GetRuns(Inode n)
        {
            var runs = new List<Run>();
            if ((n.Flags & Inode.FL_INLINE) != 0) return runs;
            if ((n.Flags & Inode.FL_EXTENTS) != 0)
                WalkExtents(n.Raw, 40, 60, 0, runs); // i_block holds the 60-byte extent root
            else
            {
                ulong maxBlocks = (n.Size + (ulong)BlockSize - 1) / (ulong)BlockSize;
                ulong logical = 0;
                for (int i = 0; i < 12 && logical < maxBlocks; i++, logical++)
                {
                    uint p = Util.U32(n.Raw, 40 + i * 4);
                    if (p != 0) AddRun(runs, logical, p, 1);
                }
                for (int level = 1; level <= 3 && logical < maxBlocks; level++)
                    Indirect(Util.U32(n.Raw, 40 + (11 + level) * 4), level, ref logical, maxBlocks, runs);
            }
            runs.Sort((a, b) => a.Logical.CompareTo(b.Logical));
            return runs;
        }

        static void AddRun(List<Run> runs, ulong logical, ulong phys, uint len)
        {
            if (runs.Count > 0)
            {
                Run last = runs[runs.Count - 1];
                if (!last.Uninit && last.Logical + last.Length == logical && last.Physical + last.Length == phys && last.Length < 1u << 30)
                {
                    last.Length += len;
                    runs[runs.Count - 1] = last;
                    return;
                }
            }
            runs.Add(new Run { Logical = logical, Physical = phys, Length = len });
        }

        void Indirect(uint blk, int level, ref ulong logical, ulong maxBlocks, List<Run> runs)
        {
            ulong per = (ulong)(BlockSize / 4);
            ulong span = 1;
            for (int i = 0; i < level; i++) span *= per;
            if (blk == 0) { logical += span; return; }
            byte[] b = ReadBlock(blk);
            for (int i = 0; i < (int)per && logical < maxBlocks; i++)
            {
                uint p = Util.U32(b, i * 4);
                if (level == 1) { if (p != 0) AddRun(runs, logical, p, 1); logical++; }
                else Indirect(p, level - 1, ref logical, maxBlocks, runs);
            }
        }

        void WalkExtents(byte[] buf, int off, int len, int depthSeen, List<Run> runs)
        {
            if (Util.U16(buf, off) != 0xF30A) throw new InvalidDataException("Bad extent header (corrupted metadata).");
            int entries = Util.U16(buf, off + 2);
            int depth = Util.U16(buf, off + 6);
            if (depth > 5 || depthSeen > 6) throw new InvalidDataException("Extent tree too deep (corrupted metadata).");
            if (12 + entries * 12 > len) throw new InvalidDataException("Extent header entry count out of range.");
            for (int i = 0; i < entries; i++)
            {
                int e = off + 12 + i * 12;
                if (depth == 0)
                {
                    uint logical = Util.U32(buf, e);
                    uint l = Util.U16(buf, e + 4);
                    bool uninit = l > 32768;
                    if (uninit) l -= 32768;
                    ulong phys = ((ulong)Util.U16(buf, e + 6) << 32) | Util.U32(buf, e + 8);
                    if (l == 0) continue;
                    if (uninit) runs.Add(new Run { Logical = logical, Physical = phys, Length = l, Uninit = true });
                    else AddRun(runs, logical, phys, l);
                }
                else
                {
                    ulong leaf = Util.U32(buf, e + 4) | ((ulong)Util.U16(buf, e + 8) << 32);
                    WalkExtents(ReadBlock(leaf), 0, BlockSize, depthSeen + 1, runs);
                }
            }
        }

        byte[] InlineData(Inode n)
        {
            var ms = new MemoryStream();
            int first = (int)Math.Min(n.Size, 60UL);
            ms.Write(n.Raw, 40, first);
            if (n.Size > 60 && inodeSize > 128)
            {
                int start = 128 + Util.U16(n.Raw, 128);
                if (start + 4 <= n.Raw.Length && Util.U32(n.Raw, start) == 0xEA020000)
                {
                    int entriesStart = start + 4, p = entriesStart;
                    while (p + 16 <= n.Raw.Length)
                    {
                        int nameLen = n.Raw[p], idx = n.Raw[p + 1];
                        if (nameLen == 0 && idx == 0) break;
                        int valOffs = Util.U16(n.Raw, p + 2);
                        int valSize = (int)Util.U32(n.Raw, p + 8);
                        if (p + 16 + nameLen > n.Raw.Length) break;
                        string name = Encoding.ASCII.GetString(n.Raw, p + 16, nameLen);
                        if (idx == 7 && name == "data")
                        {
                            int vs = entriesStart + valOffs;
                            if (vs >= 0 && valSize >= 0 && vs + valSize <= n.Raw.Length) ms.Write(n.Raw, vs, valSize);
                            break;
                        }
                        p += (16 + nameLen + 3) & ~3;
                    }
                }
            }
            return ms.ToArray();
        }

        /// <summary>Streams the file's exact contents (holes and preallocated extents become zeros).</summary>
        public void CopyData(Inode n, Stream output, Func<bool> cancelled, Action<long> onBytes)
        {
            if (n.IsEncrypted) throw new NotSupportedException("File is encrypted with fscrypt and cannot be read.");
            if ((n.Flags & Inode.FL_INLINE) != 0)
            {
                byte[] d = InlineData(n);
                output.Write(d, 0, (int)Math.Min((ulong)d.Length, n.Size));
                if (onBytes != null) onBytes(d.Length);
                return;
            }
            ulong size = n.Size, pos = 0, bs = (ulong)BlockSize;
            const int Chunk = 4 << 20;
            byte[] buf = new byte[Chunk];
            foreach (Run r in GetRuns(n))
            {
                ulong runStart = r.Logical * bs;
                if (runStart >= size) break;
                if (runStart < pos) continue; // overlapping extent (corruption); skip
                WriteZeros(output, runStart - pos, buf, cancelled, onBytes);
                pos = runStart;
                ulong runBytes = Math.Min((ulong)r.Length * bs, size - runStart);
                if (r.Uninit) { WriteZeros(output, runBytes, buf, cancelled, onBytes); pos += runBytes; continue; }
                if (r.Physical + r.Length > BlocksCount) throw new InvalidDataException("File data points outside the filesystem (corrupted metadata).");
                ulong done = 0;
                while (done < runBytes)
                {
                    if (cancelled != null && cancelled()) throw new OperationCanceledException();
                    int want = (int)Math.Min((ulong)Chunk, runBytes - done);
                    int aligned = (want + BlockSize - 1) / BlockSize * BlockSize;
                    if (aligned > buf.Length) aligned = buf.Length;
                    dev.Read(baseOff + (long)(r.Physical * bs + done), buf, 0, aligned);
                    output.Write(buf, 0, want);
                    done += (ulong)want;
                    if (onBytes != null) onBytes(want);
                }
                pos += runBytes;
            }
            if (pos < size) WriteZeros(output, size - pos, buf, cancelled, onBytes);
        }

        static void WriteZeros(Stream s, ulong count, byte[] scratch, Func<bool> cancelled, Action<long> onBytes)
        {
            if (count == 0) return;
            Array.Clear(scratch, 0, scratch.Length);
            while (count > 0)
            {
                if (cancelled != null && cancelled()) throw new OperationCanceledException();
                int n = (int)Math.Min((ulong)scratch.Length, count);
                s.Write(scratch, 0, n);
                count -= (ulong)n;
                if (onBytes != null) onBytes(n);
            }
        }

        /// <summary>Random-access read used by the mounted drive. Returns bytes read (0 at end of file).</summary>
        public int ReadAt(Inode n, List<Run> runs, ulong offset, byte[] buf, int count)
        {
            if (n.IsEncrypted) throw new UnauthorizedAccessException("File is encrypted with fscrypt.");
            if (offset >= n.Size || count <= 0) return 0;
            count = (int)Math.Min((ulong)count, n.Size - offset);
            if ((n.Flags & Inode.FL_INLINE) != 0)
            {
                byte[] d = InlineData(n);
                int avail = offset < (ulong)d.Length ? (int)Math.Min((ulong)count, (ulong)d.Length - offset) : 0;
                Array.Clear(buf, 0, count);
                if (avail > 0) Buffer.BlockCopy(d, (int)offset, buf, 0, avail);
                return count;
            }
            Array.Clear(buf, 0, count); // holes and preallocated ranges read as zeros
            ulong bs = (ulong)BlockSize;
            ulong firstBlock = offset / bs;
            int lo = 0, hi = runs.Count;
            while (lo < hi) // first run that ends after firstBlock
            {
                int mid = (lo + hi) / 2;
                if (runs[mid].Logical + runs[mid].Length <= firstBlock) lo = mid + 1; else hi = mid;
            }
            int done = 0;
            for (int i = lo; i < runs.Count && done < count; )
            {
                Run r = runs[i];
                ulong pos = offset + (ulong)done;
                ulong rs = r.Logical * bs, re = rs + (ulong)r.Length * bs;
                if (rs > pos) { done += (int)Math.Min(rs - pos, (ulong)(count - done)); continue; }
                if (pos >= re) { i++; continue; }
                int take = (int)Math.Min(re - pos, (ulong)(count - done));
                if (!r.Uninit)
                {
                    if (r.Physical + r.Length > BlocksCount) throw new InvalidDataException("File data points outside the filesystem (corrupted metadata).");
                    dev.Read(baseOff + (long)(r.Physical * bs + (pos - rs)), buf, done, take);
                }
                done += take;
                i++;
            }
            return count;
        }

        public byte[] ReadAll(Inode n, ulong limit)
        {
            if (n.Size > limit) throw new InvalidDataException("Object too large to load (" + n.Size + " bytes).");
            var ms = new MemoryStream((int)n.Size);
            CopyData(n, ms, null, null);
            return ms.ToArray();
        }

        // ---------- directories, links, paths ----------

        /// <summary>Directory contents (a fresh copy the caller may modify).</summary>
        public List<DirEntry> ListDir(Inode dir)
        {
            return new List<DirEntry>(CachedList(dir));
        }

        List<DirEntry> CachedList(Inode dir)
        {
            lock (cacheLock)
            {
                List<DirEntry> c;
                if (dirListCache.TryGetValue(dir.Number, out c)) return c;
            }
            List<DirEntry> l = LoadDir(dir);
            lock (cacheLock)
            {
                if (dirListCache.Count >= MaxCachedDirs) { dirListCache.Clear(); dirCache.Clear(); }
                dirListCache[dir.Number] = l;
            }
            return l;
        }

        /// <summary>Finds one name in a directory (exact, case-sensitive like Linux). Null if absent.</summary>
        public DirEntry Lookup(Inode dir, string name)
        {
            Dictionary<string, DirEntry> map;
            lock (cacheLock) dirCache.TryGetValue(dir.Number, out map);
            if (map == null)
            {
                map = new Dictionary<string, DirEntry>(StringComparer.Ordinal);
                foreach (var e in CachedList(dir)) map[e.Name] = e;
                lock (cacheLock) dirCache[dir.Number] = map;
            }
            DirEntry hit;
            return map.TryGetValue(name, out hit) ? hit : null;
        }

        List<DirEntry> LoadDir(Inode dir)
        {
            if (!dir.IsDir) throw new InvalidOperationException("Not a directory.");
            if (dir.IsEncrypted) throw new NotSupportedException("This folder is encrypted with fscrypt and cannot be listed.");
            var list = new List<DirEntry>();
            if ((dir.Flags & Inode.FL_INLINE) != 0)
            {
                byte[] d = InlineData(dir);
                ParseEntries(d, 4, d.Length, list);
                return list;
            }
            byte[] data = ReadAll(dir, 1UL << 30);
            for (int b = 0; b + BlockSize <= data.Length; b += BlockSize)
                ParseEntries(data, b, b + BlockSize, list);
            return list;
        }

        void ParseEntries(byte[] d, int p, int end, List<DirEntry> list)
        {
            while (p + 8 <= end)
            {
                uint ino = Util.U32(d, p);
                int recLen = Util.U16(d, p + 4);
                if (BlockSize == 65536 && (recLen == 0 || recLen == 65535)) recLen = 65536;
                int nameLen = HasFileType ? d[p + 6] : Util.U16(d, p + 6);
                byte type = HasFileType ? d[p + 7] : (byte)0;
                if (recLen < 8 || p + recLen > end) break; // corrupted entry: skip rest of block
                if (ino != 0 && nameLen > 0 && 8 + nameLen <= recLen)
                {
                    string name = Encoding.UTF8.GetString(d, p + 8, nameLen);
                    if (name != "." && name != "..")
                        list.Add(new DirEntry { Name = name, Inode = ino, Type = type });
                }
                p += recLen;
            }
        }

        public string ReadLink(Inode n)
        {
            if (!n.IsLink) throw new InvalidOperationException("Not a symlink.");
            if (n.IsEncrypted) return "(encrypted)";
            byte[] b;
            if ((n.Flags & Inode.FL_INLINE) != 0) b = InlineData(n);
            else if (n.Size < 60) { b = new byte[n.Size]; Buffer.BlockCopy(n.Raw, 40, b, 0, (int)n.Size); }
            else b = ReadAll(n, 65536);
            return Encoding.UTF8.GetString(b, 0, (int)Math.Min((ulong)b.Length, n.Size));
        }

        public const uint RootInode = 2;

        /// <summary>Resolves an absolute Linux path to an inode, following symlinks.</summary>
        public uint Resolve(string path, bool followLast)
        {
            return Resolve(path, followLast, 0);
        }

        uint Resolve(string path, bool followLast, int depth)
        {
            if (depth > 40) throw new IOException("Too many levels of symbolic links.");
            string[] parts = path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            var inodes = new List<uint> { RootInode };
            var names = new List<string>();
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                if (part == ".") continue;
                if (part == "..")
                {
                    if (inodes.Count > 1) { inodes.RemoveAt(inodes.Count - 1); names.RemoveAt(names.Count - 1); }
                    continue;
                }
                Inode cur = ReadInode(inodes[inodes.Count - 1]);
                if (!cur.IsDir) throw new DirectoryNotFoundException("/" + string.Join("/", names) + " is not a folder.");
                DirEntry hit = Lookup(cur, part);
                if (hit == null) throw new FileNotFoundException("Not found: /" + string.Join("/", names) + (names.Count > 0 ? "/" : "") + part);
                Inode child = ReadInode(hit.Inode);
                bool last = i == parts.Length - 1;
                if (child.IsLink && (!last || followLast))
                {
                    string target = ReadLink(child);
                    string baseDir = "/" + string.Join("/", names);
                    string rest = string.Join("/", parts, i + 1, parts.Length - i - 1);
                    string next = (target.StartsWith("/") ? target : baseDir + "/" + target) + (rest.Length > 0 ? "/" + rest : "");
                    return Resolve(next, followLast, depth + 1);
                }
                inodes.Add(hit.Inode);
                names.Add(part);
            }
            return inodes[inodes.Count - 1];
        }
    }

    static class Util
    {
        public static uint U32(byte[] b, int o) { return BitConverter.ToUInt32(b, o); }
        public static ushort U16(byte[] b, int o) { return BitConverter.ToUInt16(b, o); }

        public static string CString(byte[] b, int o, int max)
        {
            int n = 0;
            while (n < max && o + n < b.Length && b[o + n] != 0) n++;
            return Encoding.UTF8.GetString(b, o, n).Trim();
        }

        public static string FormatSize(long bytes)
        {
            string[] u = { "bytes", "KB", "MB", "GB", "TB" };
            double v = bytes; int i = 0;
            while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
            return i == 0 ? bytes + " bytes" : v.ToString(v >= 100 ? "0" : "0.0") + " " + u[i];
        }

        public static string ModeString(ushort mode)
        {
            char t;
            switch (mode & 0xF000)
            {
                case 0x4000: t = 'd'; break;
                case 0xA000: t = 'l'; break;
                case 0x2000: t = 'c'; break;
                case 0x6000: t = 'b'; break;
                case 0x1000: t = 'p'; break;
                case 0xC000: t = 's'; break;
                default: t = '-'; break;
            }
            var sb = new StringBuilder();
            sb.Append(t);
            string rwx = "rwxrwxrwx";
            for (int i = 0; i < 9; i++) sb.Append((mode & (1 << (8 - i))) != 0 ? rwx[i] : '-');
            return sb.ToString();
        }

        public static string JoinPath(string dir, string name)
        {
            return dir.EndsWith("/") ? dir + name : dir + "/" + name;
        }

        public static string ParentPath(string path)
        {
            int i = path.TrimEnd('/').LastIndexOf('/');
            return i <= 0 ? "/" : path.Substring(0, i);
        }

        static readonly HashSet<string> Reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
          "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };

        /// <summary>Makes a Linux file name legal on Windows.</summary>
        public static string SafeName(string n)
        {
            var sb = new StringBuilder();
            foreach (char c in n) sb.Append(c < 32 || "<>:\"/\\|?*".IndexOf(c) >= 0 ? '_' : c);
            string s = sb.ToString().TrimEnd(' ', '.');
            if (s.Length == 0) s = "_";
            if (Reserved.Contains(s.Split('.')[0])) s = "_" + s;
            return s;
        }

        /// <summary>Path that never overwrites anything: adds " (2)", " (3)"... if needed.</summary>
        public static string UniquePath(string dir, string name)
        {
            string p = Path.Combine(dir, name);
            if (!File.Exists(p) && !Directory.Exists(p)) return p;
            string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
            for (int i = 2; ; i++)
            {
                p = Path.Combine(dir, stem + " (" + i + ")" + ext);
                if (!File.Exists(p) && !Directory.Exists(p)) return p;
            }
        }

        public static string LongPath(string p)
        {
            if (p.Length < 240 || p.StartsWith(@"\\?\")) return p;
            return p.StartsWith(@"\\") ? @"\\?\UNC\" + p.Substring(2) : @"\\?\" + p;
        }
    }
}
