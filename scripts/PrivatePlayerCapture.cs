// Windows PowerShell 5.1 helper. Open by parent handle so a junction replacement cannot
// redirect a component lookup. No payload is passed via argv, environment, or PowerShell.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

public static class PrivatePlayerCapture
{
    const uint ReadAttributes = 0x80, ReadControl = 0x20000, Sync = 0x100000;
    const uint ShareReadWrite = 3, OpenExisting = 1, CreateNew = 2;
    const uint DirectoryFile = 1, NonDirectoryFile = 0x40, OpenReparsePoint = 0x200000, Synchronous = 0x20;

    [StructLayout(LayoutKind.Sequential)]
    struct UnicodeString { public ushort Length, MaximumLength; public IntPtr Buffer; }
    [StructLayout(LayoutKind.Sequential)]
    struct Attributes
    {
        public int Length;
        public IntPtr RootDirectory, ObjectName;
        public uint Flags;
        public IntPtr SecurityDescriptor, SecurityQualityOfService;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct IoStatus { public IntPtr Status, Information; }
    [StructLayout(LayoutKind.Sequential)]
    struct TagInfo { public uint Attributes, ReparseTag; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("ntdll.dll")]
    static extern int NtCreateFile(out SafeFileHandle handle, uint access, ref Attributes attrs, out IoStatus status,
        IntPtr allocation, uint fileAttributes, uint share, uint disposition, uint options, IntPtr ea, uint eaLength);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out TagInfo info, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, ref int value, uint size);
    [DllImport("advapi32.dll")]
    static extern uint GetSecurityInfo(SafeFileHandle obj, int type, uint securityInformation, out IntPtr owner,
        out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);
    [DllImport("advapi32.dll")]
    static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
    [DllImport("kernel32.dll")]
    static extern IntPtr LocalFree(IntPtr ptr);

    static void VerifyPrivate(SafeFileHandle handle, SecurityIdentifier user)
    {
        IntPtr owner, group, dacl, sacl, descriptor;
        if (GetSecurityInfo(handle, 1, 5, out owner, out group, out dacl, out sacl, out descriptor) != 0)
            throw new UnauthorizedAccessException();
        try
        {
            var bytes = new byte[GetSecurityDescriptorLength(descriptor)];
            Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            var security = new RawSecurityDescriptor(bytes, 0);
            if (!user.Equals(security.Owner) || security.DiscretionaryAcl == null || dacl == IntPtr.Zero)
                throw new UnauthorizedAccessException();
            foreach (GenericAce ace in security.DiscretionaryAcl)
            {
                var rule = ace as CommonAce;
                if (rule == null || rule.IsCallback ||
                    (rule.AceQualifier != AceQualifier.AccessDenied &&
                    (rule.AceQualifier != AceQualifier.AccessAllowed || !user.Equals(rule.SecurityIdentifier))))
                    throw new UnauthorizedAccessException();
            }
        }
        finally { LocalFree(descriptor); }
    }

    static SafeFileHandle OpenChild(SafeFileHandle parent, string name, byte[] security)
    {
        if (name.Length == 0 || name == "." || name == ".." || name.IndexOfAny(new[] { '/', '\\', ':', '\0' }) >= 0)
            throw new IOException();
        var pinnedName = GCHandle.Alloc(name, GCHandleType.Pinned);
        var sd = default(GCHandle);
        var namePtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(UnicodeString)));
        try
        {
            ushort length = checked((ushort)(name.Length * 2));
            var unicode = new UnicodeString { Length = length, MaximumLength = length, Buffer = pinnedName.AddrOfPinnedObject() };
            Marshal.StructureToPtr(unicode, namePtr, false);
            var attrs = new Attributes { Length = Marshal.SizeOf(typeof(Attributes)), RootDirectory = parent.DangerousGetHandle(), ObjectName = namePtr, Flags = 0x40 };
            var create = security != null;
            if (create)
            {
                sd = GCHandle.Alloc(security, GCHandleType.Pinned);
                attrs.SecurityDescriptor = sd.AddrOfPinnedObject();
            }
            SafeFileHandle handle;
            IoStatus io;
            // Directory handles exclude delete sharing. The result handle is exclusive, with DELETE for rollback.
            var status = NtCreateFile(out handle, ReadControl | Sync | ReadAttributes | (create ? 0x10002u : 0x20u),
                ref attrs, out io, IntPtr.Zero, 0x80, create ? 0 : ShareReadWrite, create ? CreateNew : OpenExisting,
                OpenReparsePoint | Synchronous | (create ? NonDirectoryFile : DirectoryFile), IntPtr.Zero, 0);
            GC.KeepAlive(parent);
            if (status < 0) { if (handle != null) handle.Dispose(); throw new IOException(); }
            return handle;
        }
        finally
        {
            if (sd.IsAllocated) sd.Free();
            Marshal.FreeHGlobal(namePtr);
            pinnedName.Free();
        }
    }

    static void VerifyDirectory(SafeFileHandle directory)
    {
        TagInfo tag;
        if (!GetFileInformationByHandleEx(directory, 9, out tag, 8) || (tag.Attributes & 0x410) != 0x10)
            throw new UnauthorizedAccessException();
    }

    static void DeleteOnClose(SafeFileHandle file, bool delete)
    {
        int flag = delete ? 1 : 0;
        if (!SetFileInformationByHandle(file, 4, ref flag, 4)) throw new IOException();
    }

    public static void Run(string directory, string name)
    {
        var user = WindowsIdentity.GetCurrent().User;
        var root = Path.GetPathRoot(directory);
        if (root.Length != 3 || new DriveInfo(root).DriveType != DriveType.Fixed) throw new UnauthorizedAccessException();
        var handles = new List<SafeFileHandle>();
        try
        {
            // OPEN_EXISTING at the OS drive root; all further opens use NtCreateFile relative to a handle.
            var parent = CreateFile(root, ReadAttributes | ReadControl | 0x20, ShareReadWrite, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
            handles.Add(parent);
            if (parent.IsInvalid) throw new IOException();
            VerifyDirectory(parent);
            foreach (var segment in directory.Substring(root.Length).Split(Path.DirectorySeparatorChar))
            {
                parent = OpenChild(parent, segment, null);
                handles.Add(parent);
                VerifyDirectory(parent);
            }
            VerifyPrivate(parent, user);
            var descriptor = new RawSecurityDescriptor("O:" + user.Value + "D:P(A;;FA;;;" + user.Value + ")");
            var security = new byte[descriptor.BinaryLength];
            descriptor.GetBinaryForm(security, 0);
            using (var file = OpenChild(parent, name, security))
            {
                DeleteOnClose(file, true);
                VerifyPrivate(file, user);
                using (var output = new FileStream(file, FileAccess.Write))
                using (var input = new BinaryReader(Console.OpenStandardInput()))
                {
                    Console.WriteLine("READY");
                    Console.Out.Flush();
                    var header = input.ReadBytes(4);
                    if (header.Length != 4) throw new EndOfStreamException();
                    int size = (header[0] << 24) | (header[1] << 16) | (header[2] << 8) | header[3];
                    if (size <= 0 || size > 4194304) throw new IOException();
                    var bytes = input.ReadBytes(size);
                    if (bytes.Length != size || input.BaseStream.ReadByte() != -1) throw new EndOfStreamException();
                    output.Write(bytes, 0, size);
                    output.Flush(true);
                    DeleteOnClose(file, false);
                }
            }
        }
        finally { for (int i = handles.Count - 1; i >= 0; i--) handles[i].Dispose(); }
    }
}
