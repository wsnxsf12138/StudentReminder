using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace StudentReminder.LocalDb.Common;

/// <summary>Win32 process-memory primitives with executable/owner verification and safe handles.</summary>
public sealed class SafeProcessMemory : IDisposable
{
    private const int ProcessQueryLimitedInformation = 0x1000;
    private const int ProcessVmRead = 0x0010;
    private const uint MemCommit = 0x1000;
    private const uint PageGuard = 0x100;
    private const uint PageNoAccess = 0x01;
    private const long MaxScanAddress = 0x7FFF_FFFF_FFFF;
    private const long MaxRegionBytes = 500 * 1024 * 1024;
    private const int TokenQuery = 0x0008;
    private const int TokenUser = 1;

    private static readonly HashSet<uint> ReadableBaseProtections = [0x02, 0x04, 0x08, 0x10, 0x20, 0x40, 0x80];

    private sealed class SafeProcessHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private SafeProcessHandle() : base(ownsHandle: true) { }
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public ulong BaseAddress;
        public ulong AllocationBase;
        public uint AllocationProtect;
        private uint _pad1;
        public ulong RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
        private uint _pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SidAndAttributes
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(int access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(SafeProcessHandle process, ulong baseAddress, byte[] buffer, IntPtr size, out IntPtr bytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualQueryEx(SafeProcessHandle process, ulong address, ref MemoryBasicInformation info, IntPtr length);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, char[] exeName, ref uint size);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, int access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int tokenClass, IntPtr info, int length, out int needed);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private readonly SafeProcessHandle _handle;

    private SafeProcessMemory(SafeProcessHandle handle) => _handle = handle;

    public static SafeProcessMemory? Open(int pid, string? expectedExecutableFileName = null)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation | ProcessVmRead, false, pid);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }

        if (!MatchesCurrentUser(handle) ||
            (expectedExecutableFileName is not null && !MatchesExecutableName(handle, expectedExecutableFileName)))
        {
            handle.Dispose();
            return null;
        }

        return new SafeProcessMemory(handle);
    }

    private static bool MatchesExecutableName(SafeProcessHandle handle, string expectedExecutableFileName)
    {
        var buffer = new char[1024];
        var size = (uint)buffer.Length;
        if (!QueryFullProcessImageName(handle, 0, buffer, ref size) || size == 0) return false;
        var fullPath = new string(buffer, 0, (int)size);
        var fileName = Path.GetFileName(fullPath);
        return string.Equals(fileName, expectedExecutableFileName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesCurrentUser(SafeProcessHandle handle)
    {
        using var current = WindowsIdentity.GetCurrent();
        if (current.User is not { } currentSid) return false;
        if (!OpenProcessToken(handle, TokenQuery, out var token)) return false;
        try
        {
            GetTokenInformation(token, TokenUser, IntPtr.Zero, 0, out var needed);
            if (needed <= 0) return false;
            var mem = Marshal.AllocHGlobal(needed);
            try
            {
                if (!GetTokenInformation(token, TokenUser, mem, needed, out _)) return false;
                var user = Marshal.PtrToStructure<SidAndAttributes>(mem);
                var targetSid = new SecurityIdentifier(user.Sid);
                return targetSid.Equals(currentSid);
            }
            finally
            {
                Marshal.FreeHGlobal(mem);
            }
        }
        finally
        {
            CloseHandle(token);
        }
    }

    public byte[]? Read(ulong address, int size)
    {
        if (size <= 0 || _handle.IsInvalid || _handle.IsClosed) return null;
        var buffer = new byte[size];
        if (!ReadProcessMemory(_handle, address, buffer, (IntPtr)size, out var read) || read.ToInt64() <= 0)
            return null;
        return read.ToInt64() == size ? buffer : buffer[..read.ToInt32()];
    }

    public IEnumerable<(ulong Base, byte[] Data)> ReadChunks(int chunkSize = 2 * 1024 * 1024, int overlap = 0)
    {
        foreach (var (regionBase, regionSize) in Regions())
        {
            long offset = 0;
            byte[] tail = [];
            ulong tailBase = regionBase;
            while (offset < (long)regionSize)
            {
                var current = (int)Math.Min(chunkSize, (long)regionSize - offset);
                var chunk = Read(regionBase + (ulong)offset, current);
                if (chunk is null || chunk.Length == 0)
                {
                    tail = [];
                    offset += current;
                    tailBase = regionBase + (ulong)offset;
                    continue;
                }

                var dataBase = tail.Length > 0 ? tailBase : regionBase + (ulong)offset;
                var data = tail.Length > 0 ? [.. tail, .. chunk] : chunk;
                yield return (dataBase, data);

                if (overlap > 0 && chunk.Length == current)
                {
                    tail = data[^Math.Min(overlap, data.Length)..];
                    tailBase = dataBase + (ulong)(data.Length - tail.Length);
                }
                else
                {
                    tail = [];
                    tailBase = regionBase + (ulong)(offset + current);
                }
                offset += current;
            }
        }
    }

    private IEnumerable<(ulong Base, ulong Size)> Regions()
    {
        ulong address = 0;
        var info = new MemoryBasicInformation();
        while (address < (ulong)MaxScanAddress)
        {
            var result = VirtualQueryEx(_handle, address, ref info, (IntPtr)Marshal.SizeOf<MemoryBasicInformation>());
            if (result == IntPtr.Zero) yield break;
            var baseProtect = info.Protect & 0xFF;
            if (info.State == MemCommit &&
                (info.Protect & PageGuard) == 0 &&
                baseProtect != PageNoAccess &&
                ReadableBaseProtections.Contains(baseProtect) &&
                info.RegionSize is > 0 and < (ulong)MaxRegionBytes)
            {
                yield return (info.BaseAddress, info.RegionSize);
            }
            var next = info.BaseAddress + info.RegionSize;
            if (next <= address) yield break;
            address = next;
        }
    }

    public void Dispose() => _handle.Dispose();
}

public sealed class ScopedDebugPrivilege : IDisposable
{
    private const int TokenAdjustPrivileges = 0x0020;
    private const int TokenQuery = 0x0008;
    private const uint SePrivilegeEnabled = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LuidAndAttributes
    {
        public Luid Luid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        public uint PrivilegeCount;
        public LuidAndAttributes Privileges;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, int access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValue(string? systemName, string name, ref Luid luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll,
        ref TokenPrivileges newState, int bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private readonly bool _enabled;

    private ScopedDebugPrivilege(bool enabled) => _enabled = enabled;

    public static ScopedDebugPrivilege Acquire() => new(SetPrivilege(true));

    private static bool SetPrivilege(bool enable)
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out var token)) return false;
        try
        {
            var luid = new Luid();
            if (!LookupPrivilegeValue(null, "SeDebugPrivilege", ref luid)) return false;
            var privileges = new TokenPrivileges
            {
                PrivilegeCount = 1,
                Privileges = new LuidAndAttributes { Luid = luid, Attributes = enable ? SePrivilegeEnabled : 0 }
            };
            return AdjustTokenPrivileges(token, false, ref privileges, 0, IntPtr.Zero, IntPtr.Zero)
                && Marshal.GetLastWin32Error() == 0;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    public void Dispose()
    {
        if (_enabled) SetPrivilege(false);
    }
}
