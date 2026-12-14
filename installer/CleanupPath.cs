using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

public static class TabletDisplayCleanupPath
{
    private const uint ReadAttributes = 0x80, Delete = 0x10000, OpenReparse = 0x00200000, DirectoryAccess = 0x02000000;
    private const uint Directory = 0x10, Reparse = 0x400;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfo
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint Volume, SizeHigh, SizeLow, Links, IdHigh, IdLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security,
        FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfo info);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, ref int disposition, uint size);

    // Keep every ancestor open without FILE_SHARE_DELETE until the operation returns.
    public static bool Check(string path, bool directory, bool remove)
    {
        return Check(path, directory, remove, null);
    }

    public static bool Check(string path, bool directory, bool remove, string expected)
    {
        string full = Path.GetFullPath(path);
        string root = Path.GetPathRoot(full);
        if (root.Length != 3 || root[1] != ':' || !string.Equals(full, path, StringComparison.OrdinalIgnoreCase))
            throw new IOException("TD_CLEANUP_PATH: invalid local path");
        string[] parts = full.Substring(root.Length).Split('\\');
        var handles = new List<SafeFileHandle>();
        try
        {
            string current = root;
            for (int index = 0; index < parts.Length; index++)
            {
                bool leaf = index == parts.Length - 1;
                string part = parts[index];
                if (part.Length == 0 || part == "." || part == ".." || part.IndexOf(':') >= 0 ||
                    part.EndsWith(".") || part.EndsWith(" "))
                    throw new IOException("TD_CLEANUP_PATH: invalid path component");
                current = Path.Combine(current, part);
                bool deleting = leaf && remove;
                uint desiredAccess = ReadAttributes | (deleting ? Delete : 0) | (leaf && expected != null ? 0x80000000u : 0u);
                FileShare share = leaf && expected != null ? FileShare.Read : FileShare.ReadWrite;
                SafeFileHandle handle = null;
                int code = 0;
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    handle = CreateFile(current, desiredAccess, share, IntPtr.Zero, FileMode.Open, OpenReparse | DirectoryAccess, IntPtr.Zero);
                    if (!handle.IsInvalid) break;
                    code = Marshal.GetLastWin32Error();
                    handle.Dispose();
                    handle = null;
                    if (code == 2 || code == 3) return false;
                    if ((code == 32 || code == 33) && attempt < 4)
                    {
                        Thread.Sleep(300);
                        continue;
                    }
                    throw new Win32Exception(code, new Win32Exception(code).Message + " [" + current + "]");
                }
                if (handle == null || handle.IsInvalid)
                    throw new Win32Exception(code, new Win32Exception(code).Message + " [" + current + "]");
                handles.Add(handle);
                FileInfo info;
                if (!GetFileInformationByHandle(handle, out info))
                {
                    int infoCode = Marshal.GetLastWin32Error();
                    throw new Win32Exception(infoCode, new Win32Exception(infoCode).Message + " [" + current + "]");
                }
                if ((leaf && !directory && info.Links != 1) || (info.Attributes & Reparse) != 0 || ((info.Attributes & Directory) != 0) != (!leaf || directory))
                    throw new IOException("TD_CLEANUP_PATH: link or unexpected file type");
            }
            // Verify bytes and mark for deletion on the same locked file object.
            FileStream stream = null;
            if (expected != null)
            {
                stream = new FileStream(handles[handles.Count - 1], FileAccess.Read);
                using (var sha = System.Security.Cryptography.SHA256.Create())
                {
                    string actual = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
                    if (!String.Equals(actual, expected, StringComparison.OrdinalIgnoreCase)) return false;
                }
            }
            if (remove)
            {
                int disposition = 1;
                if (!SetFileInformationByHandle(handles[handles.Count - 1], 4, ref disposition, 4))
                {
                    int delCode = Marshal.GetLastWin32Error();
                    throw new Win32Exception(delCode, new Win32Exception(delCode).Message + " [" + full + "]");
                }
            }
            if (stream != null) stream.Dispose();
            return true;
        }
        finally
        {
            for (int index = handles.Count - 1; index >= 0; index--) handles[index].Dispose();
        }
    }
}
