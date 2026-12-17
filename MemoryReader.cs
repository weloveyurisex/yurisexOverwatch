using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace yurisex;

public sealed class CVarPointers
{
    public ulong FovPtr;
    public ulong FogPtr;
    public ulong NearZPtr;
    public ulong VmXPtr;
    public ulong VmYPtr;
    public ulong VmZPtr;
    public ulong VmYawPtr;
    public ulong VmPitchPtr;
    public ulong VmRollPtr;
    public float DefaultFov = 103.0f;
    public float DefaultFog = 1.0f;
    public byte DefaultFogByte = 1;
    public float DefaultNearZ = 0.01f;
    public float DefaultVmX, DefaultVmY, DefaultVmZ, DefaultVmYaw, DefaultVmPitch, DefaultVmRoll;
    public string Status = "Not scanned";
}

public sealed class MemoryReader : IDisposable
{
    private const uint PROCESS_VM_READ = 0x0010;
    private const uint PROCESS_VM_WRITE = 0x0020;
    private const uint PROCESS_VM_OPERATION = 0x0008;
    private const uint PROCESS_QUERY_INFORMATION = 0x0400;
    private const uint MEM_COMMIT = 0x1000;
    private const uint PAGE_READWRITE = 0x04;
    private const uint PAGE_EXECUTE_READWRITE = 0x40;

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORY_BASIC_INFORMATION
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public UIntPtr RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, int dwSize, out int lpNumberOfBytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, int dwSize, out int lpNumberOfBytesWritten);

    [DllImport("kernel32.dll")]
    private static extern int VirtualQueryEx(IntPtr hProcess, IntPtr lpAddress, out MEMORY_BASIC_INFORMATION lpBuffer, int dwLength);

    public IntPtr Handle { get; private set; }
    public int Pid { get; private set; }
    public ulong BaseAddress { get; private set; }
    public bool IsValid => Handle != IntPtr.Zero;

    public bool IsProcessAlive()
    {
        if (!IsValid) return false;
        return GetExitCodeProcess(Handle, out uint code) && code == 259; // STILL_ACTIVE
    }

    public bool Attach(string processName = "Overwatch")
    {
        Dispose();
        var procs = Process.GetProcessesByName(processName);
        if (procs.Length == 0) return false;
        var p = procs[0];
        Pid = p.Id;
        try { BaseAddress = (ulong)p.MainModule!.BaseAddress; } catch { BaseAddress = 0; }
        Handle = OpenProcess(PROCESS_VM_READ | PROCESS_VM_WRITE | PROCESS_VM_OPERATION | PROCESS_QUERY_INFORMATION, false, Pid);
        return IsValid;
    }

    public byte[]? ReadBytes(ulong addr, int size)
    {
        if (!IsValid || addr == 0) return null;
        var buf = new byte[size];
        if (ReadProcessMemory(Handle, (IntPtr)addr, buf, size, out int read) && read == size)
            return buf;
        return null;
    }

    public float ReadFloat(ulong addr)
    {
        var b = ReadBytes(addr, 4);
        return b == null ? float.NaN : BitConverter.ToSingle(b, 0);
    }

    public ulong ReadUInt64(ulong addr)
    {
        var b = ReadBytes(addr, 8);
        return b == null ? 0 : BitConverter.ToUInt64(b, 0);
    }

    public byte ReadByte(ulong addr)
    {
        var b = ReadBytes(addr, 1);
        return b == null ? (byte)0 : b[0];
    }

    public bool WriteByte(ulong addr, byte val)
    {
        if (!IsValid || addr == 0) return false;
        return WriteProcessMemory(Handle, (IntPtr)addr, new[] { val }, 1, out int written) && written == 1;
    }

    public bool WriteFloat(ulong addr, float val)
    {
        if (!IsValid || addr == 0) return false;
        var b = BitConverter.GetBytes(val);
        return WriteProcessMemory(Handle, (IntPtr)addr, b, 4, out int written) && written == 4;
    }

    private static bool LooksLikePtr(ulong p) => p > 0x10000UL && p < 0x7FFFFFFFFFFFUL;

    private string TryReadCString(ulong addr, int maxLen = 64)
    {
        if (!LooksLikePtr(addr)) return string.Empty;
        var b = ReadBytes(addr, maxLen);
        if (b == null) return string.Empty;
        int end = Array.IndexOf(b, (byte)0);
        if (end < 2) return string.Empty;
        for (int i = 0; i < end; i++)
            if (b[i] < 0x20 || b[i] > 0x7E) return string.Empty;
        return Encoding.ASCII.GetString(b, 0, end);
    }

    public CVarPointers ResolveCVars()
    {
        var res = new CVarPointers();
        if (!IsValid || BaseAddress == 0) { res.Status = "Not attached"; return res; }

        ulong imgSize = 0x5000000UL;
        var dos = ReadBytes(BaseAddress, 64);
        if (dos != null && BitConverter.ToUInt16(dos, 0) == 0x5A4D)
        {
            uint lfanew = BitConverter.ToUInt32(dos, 60);
            var nt = ReadBytes(BaseAddress + lfanew, 0x60);
            if (nt != null && BitConverter.ToUInt32(nt, 0) == 0x00004550)
            {
                uint sz = BitConverter.ToUInt32(nt, 0x50);
                if (sz > 0) imgSize = sz;
            }
        }

        ulong arrayPtr = 0;
        uint count = 0;
        const int chunkSize = 0x10000;
        for (ulong off = 0x1000; off < imgSize && arrayPtr == 0; off += (ulong)chunkSize)
        {
            int toRead = (int)Math.Min((ulong)chunkSize, imgSize - off);
            var data = ReadBytes(BaseAddress + off, toRead);
            if (data == null) continue;
            for (int i = 0; i + 16 <= toRead; i += 8)
            {
                ulong ptr = BitConverter.ToUInt64(data, i);
                uint cnt = BitConverter.ToUInt32(data, i + 8);
                uint cap = BitConverter.ToUInt32(data, i + 12);
                if (!LooksLikePtr(ptr) || cnt < 200 || cnt > 1000 || cap < cnt || cap > 2000) continue;
                ulong firstCvar = ReadUInt64(ptr);
                if (!LooksLikePtr(firstCvar)) continue;
                if (TryReadCString(ReadUInt64(firstCvar + 0x08)) == "Input.CursorSize")
                {
                    arrayPtr = ptr;
                    count = cnt;
                    break;
                }
            }
        }

        if (arrayPtr == 0 || count == 0) { res.Status = "CvarArray not found"; return res; }
        var ptrBytes = ReadBytes(arrayPtr, (int)count * 8);
        if (ptrBytes == null) { res.Status = "Failed reading CvarArray"; return res; }

        for (int i = 0; i < (int)count; i++)
        {
            ulong entry = BitConverter.ToUInt64(ptrBytes, i * 8);
            if (!LooksLikePtr(entry)) continue;
            string name = TryReadCString(ReadUInt64(entry + 0x08)).ToLowerInvariant();
            ulong valPtr = ReadUInt64(entry + 0x90);
            if (string.IsNullOrEmpty(name) || !LooksLikePtr(valPtr)) continue;

            switch (name)
            {
                case "render.horizontalfov":
                    res.FovPtr = valPtr;
                    float curFov = ReadFloat(valPtr);
                    res.DefaultFov = (!float.IsNaN(curFov) && curFov >= 60f && curFov <= 103.5f) ? curFov : 103.0f;
                    break;
                case "render.fogenabled":
                    res.FogPtr = valPtr;
                    res.DefaultFogByte = 1;
                    res.DefaultFog = 1.0f;
                    break;
                case "camera.firstpersonnearz":
                    res.NearZPtr = valPtr;
                    float curNz = ReadFloat(valPtr);
                    res.DefaultNearZ = (!float.IsNaN(curNz) && curNz > 0f && curNz <= 1.0f) ? curNz : 0.01f;
                    break;
                case "firstperson.offsetx": res.VmXPtr = valPtr; res.DefaultVmX = ReadFloat(valPtr); break;
                case "firstperson.offsety": res.VmYPtr = valPtr; res.DefaultVmY = ReadFloat(valPtr); break;
                case "firstperson.offsetz": res.VmZPtr = valPtr; res.DefaultVmZ = ReadFloat(valPtr); break;
                case "firstperson.offsetyaw": res.VmYawPtr = valPtr; res.DefaultVmYaw = ReadFloat(valPtr); break;
                case "firstperson.offsetpitch": res.VmPitchPtr = valPtr; res.DefaultVmPitch = ReadFloat(valPtr); break;
                case "firstperson.offsetroll": res.VmRollPtr = valPtr; res.DefaultVmRoll = ReadFloat(valPtr); break;
            }
        }
        res.Status = res.FovPtr != 0 ? "CvarArray resolved" : "FOV CVar missing";
        return res;
    }

    public static bool CalcWorldPosFromVP(float[] m, out float wx, out float wy, out float wz)
    {
        wx = wy = wz = 0;
        float a = m[5] * m[11] - m[9] * m[7];
        float b = m[9] * m[3] - m[1] * m[11];
        float c = m[1] * m[7] - m[5] * m[3];
        float z = m[0] * a + m[4] * b + m[8] * c;
        if (MathF.Abs(z) < 0.05f) return false;
        float d = m[8] * m[7] - m[4] * m[11];
        float e = m[0] * m[11] - m[8] * m[3];
        float f = m[4] * m[3] - m[0] * m[7];
        float g = m[4] * m[9] - m[8] * m[5];
        float h = m[8] * m[1] - m[0] * m[9];
        float k = m[0] * m[5] - m[4] * m[1];
        wx = -(a * m[12] + d * m[13] + g * m[15]) / z;
        wy = -(b * m[12] + e * m[13] + h * m[15]) / z;
        wz = -(c * m[12] + f * m[13] + k * m[15]) / z;
        if (!float.IsFinite(wx) || !float.IsFinite(wy) || !float.IsFinite(wz)) return false;
        if (MathF.Abs(wx) > 500f || MathF.Abs(wy) > 500f || MathF.Abs(wz) > 500f) return false;
        return (MathF.Abs(wx) + MathF.Abs(wy) + MathF.Abs(wz)) > 0.5f;
    }

    public static bool CalcWorldPosFromViewMatrix(float[] m, out float wx, out float wy, out float wz)
    {
        wx = -(m[0] * m[12] + m[1] * m[13] + m[2] * m[14]);
        wy = -(m[4] * m[12] + m[5] * m[13] + m[6] * m[14]);
        wz = -(m[8] * m[12] + m[9] * m[13] + m[10] * m[14]);
        if (!float.IsFinite(wx) || !float.IsFinite(wy) || !float.IsFinite(wz)) return false;
        if (MathF.Abs(wx) > 500f || MathF.Abs(wy) > 500f || MathF.Abs(wz) > 500f) return false;
        return (MathF.Abs(wx) + MathF.Abs(wy) + MathF.Abs(wz)) > 0.5f;
    }

    private readonly List<(ulong rva, ulong addKey, ulong xorKey)> _camStubs = new();
    public bool HasCachedCameraStubs => _camStubs.Count > 0;

    public void ClearCachedCameraStubs() => _camStubs.Clear();

    public ulong TryResolveCameraFromCachedStubs(out bool isRawViewMatrix)
    {
        isRawViewMatrix = false;
        if (!IsValid || BaseAddress == 0 || _camStubs.Count == 0) return 0;
        var m = new float[16];
        foreach (var (candRva, addKey, xorKey) in _camStubs)
        {
            ulong enc = ReadUInt64(BaseAddress + candRva);
            if (enc == 0) continue;
            ulong dec = unchecked(enc + addKey) ^ xorKey;
            if (!LooksLikePtr(dec)) continue;

            ulong p1 = ReadUInt64(dec + 0x20);
            if (!LooksLikePtr(p1)) continue;
            ulong p2 = ReadUInt64(p1 + 0x48);
            if (!LooksLikePtr(p2)) continue;

            var projRaw = ReadBytes(p2 + 0xB0, 64);
            var viewRaw = ReadBytes(p2 + 0x140, 64);
            if (projRaw == null || viewRaw == null) continue;

            Buffer.BlockCopy(projRaw, 0, m, 0, 64);
            if (MathF.Abs(m[14] - 0.1f) > 0.05f || MathF.Abs(m[3] - 1.0f) > 0.05f) continue;

            Buffer.BlockCopy(viewRaw, 0, m, 0, 64);
            if (MathF.Abs(m[15] - 1.0f) > 0.01f) continue;
            if (CalcWorldPosFromViewMatrix(m, out _, out _, out _))
            {
                isRawViewMatrix = true;
                return p2 + 0x140;
            }
        }
        return 0;
    }

    public ulong AutoFindViewMatrixFast(out bool isRawViewMatrix)
    {
        isRawViewMatrix = false;
        if (!IsValid || BaseAddress == 0) return 0;

        if (_camStubs.Count > 0)
            return TryResolveCameraFromCachedStubs(out isRawViewMatrix);

        uint textLimit = 0x03000000;
        var dos = ReadBytes(BaseAddress, 64);
        if (dos != null && BitConverter.ToUInt16(dos, 0) == 0x5A4D)
        {
            uint lfanew = BitConverter.ToUInt32(dos, 60);
            var nt = ReadBytes(BaseAddress + lfanew, 0x60);
            if (nt != null && BitConverter.ToUInt32(nt, 0) == 0x00004550)
            {
                uint sz = BitConverter.ToUInt32(nt, 0x50);
                if (sz > 0x10000) textLimit = Math.Min(sz, 0x03200000);
            }
        }

        // Pattern: 48 83 EC 28 48 B8 <xor:8> 48 B9 <add:8> 48 03 0D <disp32:4> 48 33 C8
        var seenRvas = new HashSet<ulong>();
        for (uint off = 0x1000; off < textLimit; off += 0x1000)
        {
            var page = ReadBytes(BaseAddress + off, 0x1000);
            if (page == null) continue;
            for (int i = 0; i + 34 <= page.Length; i++)
            {
                if (page[i] != 0x48 || page[i + 1] != 0x83 || page[i + 2] != 0xEC || page[i + 3] != 0x28 ||
                    page[i + 4] != 0x48 || page[i + 5] != 0xB8 ||
                    page[i + 14] != 0x48 || page[i + 15] != 0xB9 ||
                    page[i + 24] != 0x48 || page[i + 25] != 0x03 || page[i + 26] != 0x0D ||
                    page[i + 31] != 0x48 || page[i + 32] != 0x33 || page[i + 33] != 0xC8)
                    continue;

                ulong xorKey = BitConverter.ToUInt64(page, i + 6);
                ulong addKey = BitConverter.ToUInt64(page, i + 16);
                int disp = BitConverter.ToInt32(page, i + 27);
                long rvaSigned = (long)(off + (uint)i + 31) + disp;
                if (rvaSigned <= 0) continue;
                ulong candRva = (ulong)rvaSigned;
                if (seenRvas.Add(candRva))
                    _camStubs.Add((candRva, addKey, xorKey));
            }
        }

        if (_camStubs.Count > 0)
            return TryResolveCameraFromCachedStubs(out isRawViewMatrix);

        return AutoFindViewProjMatrix();
    }

    public static bool IsOverwatchVPMatrix(float[] m)
    {
        for (int i = 0; i < 16; i++)
            if (!float.IsFinite(m[i]) || MathF.Abs(m[i]) > 50000f) return false;
        int[] rotIdx = { 0, 1, 2, 4, 5, 6, 8, 9, 10 };
        foreach (int idx in rotIdx)
            if (MathF.Abs(m[idx]) > 10f) return false;
        if (MathF.Abs(m[2]) > 1e-4f || MathF.Abs(m[6]) > 1e-4f || MathF.Abs(m[10]) > 1e-4f) return false;
        if (m[14] < 0.09f || m[14] > 0.11f) return false;
        float c0Sq = m[0] * m[0] + m[4] * m[4] + m[8] * m[8];
        float c1Sq = m[1] * m[1] + m[5] * m[5] + m[9] * m[9];
        if (c0Sq < 0.3f || c0Sq > 1.5f || c1Sq < 1.0f || c1Sq > 4.5f) return false;
        if (MathF.Abs(m[5]) < 0.9f) return false;
        float fwdLenSq = m[3] * m[3] + m[7] * m[7] + m[11] * m[11];
        if (MathF.Abs(fwdLenSq - 1.0f) > 0.02f) return false;
        return CalcWorldPosFromVP(m, out _, out _, out _);
    }

    public ulong AutoFindViewProjMatrix()
    {
        if (!IsValid) return 0;
        ulong addr = 0x10000000000UL;
        const ulong maxAddr = 0x7FF000000000UL;
        var m = new float[16];
        var primary = new List<(ulong addr, float[] snapshot)>();
        var secondary = new List<ulong>();
        while (addr < maxAddr && VirtualQueryEx(Handle, (IntPtr)addr, out var mbi, Marshal.SizeOf<MEMORY_BASIC_INFORMATION>()) != 0)
        {
            ulong baseA = (ulong)mbi.BaseAddress;
            ulong regSize = (ulong)mbi.RegionSize;
            if (mbi.State == MEM_COMMIT &&
                (mbi.Protect == PAGE_READWRITE || mbi.Protect == PAGE_EXECUTE_READWRITE) &&
                regSize >= 4096 && regSize <= 32UL * 1024 * 1024)
            {
                var buf = ReadBytes(baseA, (int)regSize);
                if (buf != null)
                {
                    for (int off = 0; off + 64 <= buf.Length; off += 16)
                    {
                        Buffer.BlockCopy(buf, off, m, 0, 64);
                        if (IsOverwatchVPMatrix(m))
                        {
                            float c1Sq = m[1] * m[1] + m[5] * m[5] + m[9] * m[9];
                            if (c1Sq >= 1.80f && c1Sq <= 2.25f && MathF.Abs(m[5]) > 1.0f && MathF.Abs(m[15]) > 0.5f)
                                primary.Add((baseA + (ulong)off, (float[])m.Clone()));
                            else
                                secondary.Add(baseA + (ulong)off);
                        }
                    }
                }
            }
            if (baseA + regSize <= addr) break;
            addr = baseA + regSize;
        }

        if (primary.Count > 1)
        {
            System.Threading.Thread.Sleep(150);
            foreach (var (cand, m1) in primary)
            {
                var raw = ReadBytes(cand, 64);
                if (raw == null) continue;
                Buffer.BlockCopy(raw, 0, m, 0, 64);
                for (int i = 0; i < 16; i++)
                {
                    if (MathF.Abs(m[i] - m1[i]) > 1e-4f)
                        return cand; // Actively updating live camera matrix
                }
            }
        }
        if (primary.Count > 0) return primary[0].addr;
        return secondary.Count > 0 ? secondary[0] : 0;
    }

    public void Dispose()
    {
        _camStubs.Clear();
        if (Handle != IntPtr.Zero) { CloseHandle(Handle); Handle = IntPtr.Zero; }
    }
}
