using System.Runtime.InteropServices;

namespace TelegramMediaRecovery.Core.Extraction;

/// <summary>Identifies a directory independently of path spelling and volume case sensitivity.</summary>
internal readonly record struct UnixDirectoryIdentity(ulong Device, ulong Inode)
{
    private const int CurrentWorkingDirectory = -100; // AT_FDCWD
    private const uint TypeMask = 0x0001; // STATX_TYPE
    private const uint InodeMask = 0x0100; // STATX_INO
    private const ushort FileTypeBits = 0xF000; // S_IFMT
    private const ushort DirectoryType = 0x4000; // S_IFDIR
    private static readonly Lazy<PathCalls> Paths = new(LoadPathCalls);
    private static readonly Lazy<StatCall> LinuxStat = new(LoadLinuxStat);

    public static UnixDirectoryIdentity Read(string path)
    {
        if (OperatingSystem.IsMacOS()) { return ReadMacDirectory(path); }
        const uint requested = TypeMask | InodeMask;
        if (LinuxStat.Value(CurrentWorkingDirectory, path, 0, requested, out var stat) != 0)
        {
            throw new IOException($"Could not read the directory identity of {path} (errno {Marshal.GetLastPInvokeError()}).");
        }
        if ((stat.Mask & requested) != requested || (stat.Mode & FileTypeBits) != DirectoryType)
        {
            throw new IOException($"No directory identity is available for {path}.");
        }
        return new(((ulong)stat.DeviceMajor << 32) | stat.DeviceMinor, stat.Inode);
    }

    private static UnixDirectoryIdentity ReadMacDirectory(string path)
    {
        // Darwin sys/attr.h and getattrlist(2): device, vnode type and 64-bit file ID, packed on 4-byte boundaries.
        const uint device = 0x00000002, objectType = 0x00000008, fileId = 0x02000000;
        var request = new MacAttributeList { BitmapCount = 5, CommonAttributes = device | objectType | fileId };
        var size = (nuint)Marshal.SizeOf<MacDirectoryAttributes>();
        if (GetAttrList(path, in request, out var attributes, size, 0) != 0)
        {
            throw new IOException($"Could not read the directory identity of {path} (errno {Marshal.GetLastPInvokeError()}).");
        }
        const uint directoryType = 2; // VDIR in sys/vnode.h
        if (attributes.Length != size || attributes.ObjectType != directoryType || attributes.FileId == 0)
        {
            throw new IOException($"No directory identity is available for {path}.");
        }
        return new(attributes.Device, attributes.FileId);
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct MacAttributeList
    {
        [FieldOffset(0)] public ushort BitmapCount;
        [FieldOffset(4)] public uint CommonAttributes;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct MacDirectoryAttributes
    {
        public uint Length;
        public uint Device;
        public uint ObjectType;
        public ulong FileId;
    }

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "getattrlist", SetLastError = true)]
    private static extern int GetAttrList([MarshalAs(UnmanagedType.LPUTF8Str)] string path, in MacAttributeList request,
        out MacDirectoryAttributes attributes, nuint size, nuint options);

    public static string Resolve(string path)
    {
        var native = Paths.Value;
        var resolved = native.RealPath(path, IntPtr.Zero);
        if (resolved == IntPtr.Zero)
        {
            throw new IOException($"Could not resolve the directory {path} (errno {Marshal.GetLastPInvokeError()}).");
        }
        try { return Marshal.PtrToStringUTF8(resolved)!; }
        finally { native.Free(resolved); }
    }

    private static PathCalls LoadPathCalls()
    {
        // Resolve against the libc already loaded by the process, including on musl systems.
        var handle = NativeLibrary.GetMainProgramHandle();
        var realPath = Marshal.GetDelegateForFunctionPointer<RealPathCall>(NativeLibrary.GetExport(handle, "realpath"));
        var free = Marshal.GetDelegateForFunctionPointer<FreeCall>(NativeLibrary.GetExport(handle, "free"));
        return new(realPath, free);
    }

    private static StatCall LoadLinuxStat()
    {
        var handle = NativeLibrary.GetMainProgramHandle();
        return NativeLibrary.TryGetExport(handle, "statx", out var symbol)
            ? Marshal.GetDelegateForFunctionPointer<StatCall>(symbol) : LoadStatSyscall(handle);
    }

    private static StatCall LoadStatSyscall(IntPtr handle)
    {
        // Some C libraries use statx internally without exporting it. Linux syscall numbers
        // come from arch/x86/entry/syscalls/syscall_64.tbl, arch/arm/tools/syscall.tbl and asm-generic/unistd.h.
        var number = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => 332,
            Architecture.Arm => 397,
            Architecture.Arm64 => 291,
            _ => throw new PlatformNotSupportedException("No statx entry point is available on this Linux architecture."),
        };
        var syscall = Marshal.GetDelegateForFunctionPointer<Syscall>(NativeLibrary.GetExport(handle, "syscall"));
        return (int directoryFd, string path, int flags, uint mask, out StatxBuffer stat) =>
            (int)syscall(number, directoryFd, path, flags, mask, out stat, 0);
    }

    // Linux UAPI include/uapi/linux/stat.h, struct statx. Unused fields still occupy the native buffer.
    [StructLayout(LayoutKind.Explicit, Size = 0x100)]
    private struct StatxBuffer
    {
        [FieldOffset(0x00)] public uint Mask;
        [FieldOffset(0x1C)] public ushort Mode;
        [FieldOffset(0x20)] public ulong Inode;
        [FieldOffset(0x88)] public uint DeviceMajor;
        [FieldOffset(0x8C)] public uint DeviceMinor;
    }

    private sealed record PathCalls(RealPathCall RealPath, FreeCall Free);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
    private delegate int StatCall(int directoryFd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags,
        uint mask, out StatxBuffer stat);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
    private delegate nint Syscall(nint number, nint directoryFd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        nint flags, nuint mask, out StatxBuffer stat, nint unused);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
    private delegate IntPtr RealPathCall([MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr resolvedPath);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void FreeCall(IntPtr pointer);
}
