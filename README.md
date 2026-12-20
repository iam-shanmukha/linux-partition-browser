# Linux Partition Browser

Browse and copy files from your Linux (ext2/ext3/ext4) partition on Windows, or mount it as a
**read-only drive letter**. Made for dual-boot PCs where Linux and Windows share one disk.

It **only ever reads**. It can't change, damage or "repair" your Linux files, and it doesn't touch
your bootloader or partition table, so your dual boot is safe.

## Why another one?

| Approach | Problem |
|---|---|
| `wsl --mount` | Can't attach the disk Windows itself runs from, which is the usual dual-boot setup. |
| Kernel ext4 drivers (e.g. Ext2Fsd) | Run in the Windows kernel: a bug means a blue screen. Writing to ext4 from Windows can corrupt it, especially if Linux is hibernated. |
| **This app** | A user-mode, read-only reader. The worst case is the app closing; Windows and your data are unaffected. |

## Features

- Finds Linux partitions automatically. Explorer-style folder tree and file list, with permissions, owners and symlink targets shown.
- **Copy out** files or whole folders. Existing files are never overwritten, modified dates are kept, names Windows doesn't allow are fixed, and an interrupted copy leaves no half-written files.
- **Open** any file in its Windows app. A temporary copy is opened.
- **Mount as a drive** (`L:` by default) with [WinFsp](https://github.com/winfsp/winfsp). Every program can then open files directly. Dotfiles are hidden, symlinks are followed (loops are skipped) and every name stays reachable.
- **Tray mode**: `LinuxPartitionBrowser.exe --mount L:` mounts the partition and sits in the system tray.
- Handles real-world ext4: extent trees, 64-bit block numbers, `meta_bg`/resized filesystems, `flex_bg`, inline data, `htree` folders, holes and preallocated space. Also reads ext2/ext3 block maps.
- Warns when the journal needs recovery (Linux crashed or is hibernated), because the newest changes may then be missing.

## Install

1. Download **`LinuxPartitionBrowser-Setup-x.y.z.exe`** from [Releases](../../releases/latest).
2. Run it and click **Next → Next → Install → Finish**. On the way you can tick two optional boxes: desktop shortcuts, and mounting the drive automatically at sign-in.
3. Optional, for the drive letter: install [WinFsp](https://github.com/winfsp/winfsp/releases). It's a free, signed component, and setup offers to open its download page if it's missing.

This adds two Start menu entries:

- **Linux Partition Browser** opens the browser window.
- **Mount Linux drive (L)** mounts the partition read-only as `L:` and adds a tray icon. Right-click the icon → *Unmount and exit*.

To uninstall, go to *Settings → Apps → Installed apps → Linux Partition Browser → Uninstall*.

> Windows SmartScreen may show "Windows protected your PC" because the installer isn't code-signed.
> Click **More info → Run anyway**, or build it yourself from source (see below).

<details>
<summary>Portable / scripted install (no wizard)</summary>

Download `LinuxPartitionBrowser-portable-*.zip`, unzip it, and run:

```powershell
.\install.ps1                      # Start menu shortcuts
.\install.ps1 -Letter M -Desktop   # use M:, and add desktop shortcuts
.\install.ps1 -AtLogon             # mount automatically at sign-in, with no UAC prompt
```

You can also just run `LinuxPartitionBrowser.exe` directly without installing anything.
Run `uninstall.ps1` from the install folder to remove it.
</details>

> **Why admin?** Reading a raw partition requires administrator rights on Windows. The disk is still
> opened read-only. That's also why the app installs under Program Files: an elevated program must
> live where ordinary programs can't replace it.

## How safe is "read-only"?

Writes are blocked at four independent layers:

1. The disk is opened with `GENERIC_READ` only, so the handle physically cannot write.
2. The mounted drive's security descriptor grants only read/execute.
3. Any open that requests write or delete access is refused.
4. Every modifying filesystem operation returns `STATUS_MEDIA_WRITE_PROTECTED`, which Windows shows as *"The disk is write-protected"*.

All on-disk structures are bounds-checked. Corrupted metadata produces an error for that one item,
never a crash or garbage data.

## Limitations

- Supports ext2/ext3/ext4 only. **btrfs**, **XFS** and **LUKS-encrypted** partitions are detected and reported, but can't be read.
- fscrypt-encrypted folders (e.g. some encrypted home setups) are shown but can't be read.
- The journal is not replayed. If Linux didn't shut down cleanly, boot Linux and shut it down normally for an exact view.
- Linux permissions aren't enforced on Windows. Anyone using the PC can read the drive while it's mounted.

## Build from source

You need Windows 10/11 and nothing else to build, because it uses the C# compiler that ships with
.NET Framework 4.8. Install WinFsp first, since the drive-letter feature links against its .NET library.

```powershell
.\build.ps1
```

The code is in three files:

| File | What |
|---|---|
| `src/Ext4Reader.cs` | Raw disk access, partition discovery and the read-only ext2/3/4 parser |
| `src/DriveMount.cs` | The WinFsp read-only filesystem (drive letter) |
| `src/MainForm.cs` | The window, copy-out and tray mode |
| `installer/setup.iss` | The setup wizard ([Inno Setup](https://jrsoftware.org/isinfo.php)), built by CI |

You can test without touching a real disk: `LinuxPartitionBrowser.exe path\to\ext4.img`.

## License

MIT. See [LICENSE](LICENSE).
The optional drive-letter feature uses [WinFsp](https://github.com/winfsp/winfsp) (GPLv3 with a
FLOSS exception that permits use from open-source software under OSI-approved licenses such as MIT).
WinFsp isn't bundled; users install it separately.

Not affiliated with the Linux kernel project, WinFsp or Microsoft.
