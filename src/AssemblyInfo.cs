using System.Reflection;

// These become the exe's version resource. Without a FileDescription, Windows (Restart Manager, Task Manager)
// has no name for the hidden --mount tray process, so the installer's "close these applications" list showed a blank row.
[assembly: AssemblyTitle("Linux Partition Browser")]
[assembly: AssemblyDescription("Browse a Linux (ext4) partition from Windows, read-only")]
[assembly: AssemblyProduct("Linux Partition Browser")]
[assembly: AssemblyCompany("Shanmukha Vishnu")]
