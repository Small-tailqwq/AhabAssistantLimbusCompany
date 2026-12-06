using System.Runtime.InteropServices;

namespace DesktopClone.Windows.SessionBridge;

/// <summary>对象管理器目录的枚举与临时符号链接。</summary>
internal static class ObjectNamespace
{
    public const int NameCollision = unchecked((int)0xC0000035);
    private const uint DirectoryQuery = 0x0001;
    private const uint SymbolicLinkAllAccess = 0xF0001;
    private const uint CaseInsensitive = 0x40;
    private const int MoreEntries = 0x105;
    private const int BufferSize = 64 * 1024;

    [StructLayout(LayoutKind.Sequential)] private struct UnicodeString { public ushort Length, MaximumLength; public nint Buffer; }
    [StructLayout(LayoutKind.Sequential)] private struct ObjectAttributes { public int Length; public nint RootDirectory, ObjectName; public uint Attributes; public nint SecurityDescriptor, SecurityQualityOfService; }
    [StructLayout(LayoutKind.Sequential)] private struct DirectoryInformation { public UnicodeString Name, TypeName; }

    [DllImport("ntdll.dll")] private static extern int NtOpenDirectoryObject(out nint handle, uint access, in ObjectAttributes attributes);
    [DllImport("ntdll.dll")] private static extern int NtQueryDirectoryObject(nint handle, nint buffer, int length, [MarshalAs(UnmanagedType.U1)] bool single,
        [MarshalAs(UnmanagedType.U1)] bool restart, ref uint context, out uint returned);
    [DllImport("ntdll.dll")] private static extern int NtCreateSymbolicLinkObject(out nint handle, uint access, in ObjectAttributes attributes, in UnicodeString target);
    [DllImport("ntdll.dll")] public static extern int NtClose(nint handle);

    public static string SessionDirectory(int session) => $@"\Sessions\{session}\BaseNamedObjects";

    /// <summary>列出目录下的对象名。</summary>
    public static List<string> List(string directory)
    {
        var names = new List<string>();
        nint handle = 0;
        var status = WithName(directory, (in ObjectAttributes attributes) => NtOpenDirectoryObject(out handle, DirectoryQuery, attributes));
        if (status != 0) throw new InvalidOperationException($"打开对象目录 {directory} 失败：0x{status:X8}");
        var buffer = Marshal.AllocHGlobal(BufferSize);
        try
        {
            uint context = 0;
            var restart = true;
            do
            {
                status = NtQueryDirectoryObject(handle, buffer, BufferSize, false, restart, ref context, out _);
                restart = false;
                if (status != 0 && status != MoreEntries) break;
                for (var entry = buffer; ; entry += Marshal.SizeOf<DirectoryInformation>())
                {
                    var info = Marshal.PtrToStructure<DirectoryInformation>(entry);
                    if (info.Name.Buffer == 0) break;
                    names.Add(Marshal.PtrToStringUni(info.Name.Buffer, info.Name.Length / 2));
                }
            } while (status == MoreEntries);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            NtClose(handle);
        }
        return names;
    }

    /// <summary>在 <paramref name="path"/> 创建指向 <paramref name="target"/> 的临时链接，句柄关闭后链接消失。</summary>
    public static int Link(string path, string target, out nint handle)
    {
        var destination = new UnicodeString
        {
            Length = (ushort)(target.Length * 2), MaximumLength = (ushort)(target.Length * 2 + 2), Buffer = Marshal.StringToHGlobalUni(target)
        };
        try
        {
            nint created = 0;
            var status = WithName(path, (in ObjectAttributes attributes) => NtCreateSymbolicLinkObject(out created, SymbolicLinkAllAccess, attributes, destination));
            handle = created;
            return status;
        }
        finally { Marshal.FreeHGlobal(destination.Buffer); }
    }

    private delegate int AttributesAction(in ObjectAttributes attributes);

    private static int WithName(string path, AttributesAction action)
    {
        var text = Marshal.StringToHGlobalUni(path);
        var name = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        try
        {
            Marshal.StructureToPtr(new UnicodeString { Length = (ushort)(path.Length * 2), MaximumLength = (ushort)(path.Length * 2 + 2), Buffer = text }, name, false);
            return action(new ObjectAttributes { Length = Marshal.SizeOf<ObjectAttributes>(), ObjectName = name, Attributes = CaseInsensitive });
        }
        finally
        {
            Marshal.FreeHGlobal(name);
            Marshal.FreeHGlobal(text);
        }
    }
}
