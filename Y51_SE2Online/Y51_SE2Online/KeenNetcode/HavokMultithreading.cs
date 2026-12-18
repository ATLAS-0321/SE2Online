using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Physics.Havok;
using Keen.VRage.Physics.Havok.WorldManager;
using Y51_SE2Online.Core;
using Y51_SE2Online.Dedicated;
using Y51_SE2Online.SyncEngine;

namespace Y51_SE2Online.KeenNetcode;

/// <summary>
/// Enables Havok's built-in <c>hknpMultithreadedSimulation</c> in <c>VRage.Physics.Native.dll</c> after verifying exact
/// binary signatures and guarding Keen's custom <c>hknpModifier</c> and <c>hkSignalSlot</c> callbacks in RAM. If any
/// native byte or vtable differs after a game update, nothing is patched and physics stays on Keen's single-threaded path.
/// </summary>
internal static unsafe class HavokMultithreading
{
    // Verified against Space Engineers 2 build 4.2.0.1565 (VRage.Physics.Native.dll, ImageBase 0x180000000); every patched function is instruction-identical to 4.2.0.1563, only addresses moved.
    private const int MinVerifiedImageSize = 0x980000;

    private const int RvaAllocateWorldContext = 0x0BBD8D; // +8 is C6 45 88 00 -> mov byte ptr [rbp-0x78], 0 (m_simulationType)
    private const int RvaAllocateWorldSimTypeByte = 0x0BBD98;
    private const int RvaHkSignalSlotCall = 0x0201A0; // 48 8B C1 48 8B 49 10 48 FF 60 18 -> mov rax, rcx; mov rcx, [rcx+0x10]; jmp [rax+0x18]
    private const int RvaStepCollide = 0x0BEDC0;
    private const int RvaStepSolve = 0x0BEE70;
    private const int RvaTaskQueueCtor = 0x1478B0;
    private const int RvaWorldStepCollide = 0x298D70;
    private const int RvaWorldStepSolve = 0x2996B0;

    private const int RvaHkGlobalAllocPtr = 0x95DA20;
    private const int RvaHkGlobalTagPtr = 0x95DA30;
    private const int RvaTaskQueueTypeTag = 0x6C7568;
    private const int RvaDefaultTaskQueueVtable = 0x6D88F0;
    private const int RvaTaskQueueSubVtable = 0x6D8920;
    private const int RvaMtSimulationVtable = 0x7480B8;

    private const int RvaTaskQueueClose = 0x148BD0; // hkTaskQueue vtable slot 11 (+0x58)
    private const int RvaTaskQueueReset = 0x1495A0; // hkTaskQueue vtable slot 12 (+0x60)
    private const int RvaTaskQueueJoin = 0x149260;  // hkTaskQueue vtable slot 14 (+0x70)

    // Custom Keen hknpModifier vtables & slot targets in VRage.Physics.Native.dll.
    private const int RvaVtBreakHandler = 0x80C600;
    private const int RvaBreakSlot7 = 0x0A91F0;
    private const int RvaBreakSlot9 = 0x0AB830;
    private const int RvaBreakSlot12 = 0x0A94C0;
    private const int RvaBreakSlot13 = 0x0A9510;
    private const int RvaBreakSlot14 = 0x0A9560;
    private const int RvaBreakSlot22 = 0x0A9780;

    private const int RvaVtContactCollector = 0x806228;
    private const int RvaContactSlot7 = 0x0B0EE0;
    private const int RvaContactSlot9 = 0x0B10A0;

    private const int RvaVtCharacterModifier = 0x80C708;
    private const int RvaCharSlot7 = 0x0AF260;
    private const int RvaCharSlot12 = 0x0AFBD0;
    private const int RvaCharSlot13 = 0x0AFBF0;
    private const int RvaCharSlot14 = 0x0AFC10;
    private const int RvaCharSlot22 = 0x0B0050;

    private const int RvaVtRestitutionModifier = 0x80D3C8;
    private const int RvaRestSlot7 = 0x0AF040;
    private const int RvaRestSlot12 = 0x398F40;
    private const int RvaRestSlot13 = 0x398F10;

    // Remaining three Keen custom modifiers (verified read-only lookup + per-body/per-manifold output only; no lock needed).
    private const int RvaVtGravityModifier = 0x80C7D0;
    private const int RvaGravitySlot20 = 0x0B1570;

    private const int RvaVtMassChangerModifier = 0x8062F0;
    private const int RvaMassChangerSlot8 = 0x0B2320;

    private const int RvaVtManifoldInertiaModifier = 0x806160;
    private const int RvaManifoldInertiaSlot8 = 0x0B2030;

    // Custom Keen hkSignalSlot vtables in .rdata (slot 3 = RvaHkSignalSlotCall jumps via [slot+0x18] = slot 4).
    // Patching slot 3 in .rdata leaves heap [slot+0x18] untouched so hkSignal::unsubscribe matches cleanly.
    private const int RvaVtSigBodies = 0x80D068;
    private const int RvaSigBodiesSlot4 = 0x0C14B0;

    private const int RvaVtSigMotion = 0x80D1A8;
    private const int RvaSigMotionSlot4 = 0x0C1490;

    private const int RvaVtSigChar = 0x80C6C8;
    private const int RvaSigCharSlot4 = 0x0B0590;

    private const int RvaVtSigContact = 0x80D2A8;
    private const int RvaSigContactSlot4 = 0x0C1410;

    private const int RvaVtSigBreakEvent2 = 0x80C540;
    private const int RvaSigBreakEvent2Slot4 = 0x0AC1F0;

    private const int RvaVtSigBreakPreStep = 0x80C5C0;
    private const int RvaSigBreakPreStepSlot4 = 0x0AC1D0;

    private const int RvaVtSigBreakPostStep = 0x80C580;
    private const int RvaSigBreakPostStepSlot4 = 0x0AC1B0;

    private const int WorldSimulationContextOffset = 0xBE0;
    private const int TaskQueueSubObjectOffset = 0x18;
    private const ulong TaskQueueAllocBytes = 0x390;

    private const uint PageReadWrite = 0x04;
    private const uint PageExecuteReadWrite = 0x40;

    private static readonly byte[] SigAllocateWorld =
    {
        0x89, 0x4C, 0x24, 0x58, 0x89, 0x4C, 0x24, 0x5C,
        0xC6, 0x45, 0x88, 0x00, 0x41, 0x8B, 0x86, 0x2C
    };

    private static readonly byte[] SigStepCollide =
    {
        0x48, 0x89, 0x5C, 0x24, 0x18, 0x57, 0x48, 0x83,
        0xEC, 0x40, 0x48, 0x8B, 0x05, 0x9F, 0xEB, 0x87,
        0x00, 0x48, 0x33, 0xC4, 0x48, 0x89, 0x44, 0x24,
        0x38, 0x48, 0x8B, 0xD9, 0xC7, 0x44, 0x24, 0x2C
    };

    private static readonly byte[] SigStepSolve =
    {
        0x48, 0x89, 0x5C, 0x24, 0x10, 0x57, 0x48, 0x83,
        0xEC, 0x30, 0x48, 0x8B, 0x05, 0xEF, 0xEA, 0x87,
        0x00, 0x48, 0x33, 0xC4, 0x48, 0x89, 0x44, 0x24,
        0x28, 0x48, 0x8B, 0xF9, 0x48, 0xC7, 0x44, 0x24
    };

    private static readonly byte[] SigTaskQueueCtor =
    {
        0x4C, 0x8B, 0xDC, 0x57, 0x41, 0x55, 0x41, 0x57,
        0x48, 0x83, 0xEC, 0x60, 0x45, 0x33, 0xED, 0x48,
        0xC7, 0x41, 0x10, 0x01, 0x00, 0x00, 0x00, 0x4C
    };

    private static readonly byte[] SigWorldStepCollide =
    {
        0x48, 0x89, 0x5C, 0x24, 0x08, 0x4C, 0x89, 0x44,
        0x24, 0x18, 0x55, 0x56, 0x57, 0x41, 0x54, 0x41,
        0x55, 0x41, 0x56, 0x41
    };

    private static readonly byte[] SigWorldStepSolve =
    {
        0x48, 0x89, 0x5C, 0x24, 0x20, 0x48, 0x89, 0x54,
        0x24, 0x10, 0x55, 0x56, 0x57, 0x41, 0x54, 0x41,
        0x55, 0x41, 0x56, 0x41
    };

    // Entry signature check for HkBreakHandlerModifier slots 12/13.
    private static readonly byte[] SigBreakSolverSetup =
    {
        0x4C, 0x8B, 0x44, 0x24, 0x30, 0x4D, 0x85, 0xC0,
        0x74, 0x3B, 0x41, 0xF6, 0x40, 0x19, 0x20, 0x74
    };

    private static readonly byte[] SigHkSignalSlotCall =
    {
        0x48, 0x8B, 0xC1, 0x48, 0x8B, 0x49, 0x10, 0x48, 0xFF, 0x60, 0x18
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint DwLength;
        public uint DwMemoryLoad;
        public ulong UllTotalPhys;
        public ulong UllAvailPhys;
        public ulong UllTotalPageFile;
        public ulong UllAvailPageFile;
        public ulong UllTotalVirtual;
        public ulong UllAvailVirtual;
        public ulong UllAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential, Size = 24)]
    private struct HkDefaultTaskQueueCinfo
    {
        public int WaitingMode; // 0 = BlockingThreadContext (OS semaphore)
        public int SpinCount;   // 0 = block directly on WaitForSingleObject(INFINITE) without polling WaitForSingleObject(0)
        public int MaxThreads;  // 64
        public int Pad;
        public ulong Reserved;
    }

    [StructLayout(LayoutKind.Sequential, Size = 16)]
    private struct HknpStepInput
    {
        public float DeltaTime;      // +0x00
        public int Pad0;             // +0x04
        public int MaxNumThreads;    // +0x08 -> resizes hknpWorld thread contexts (+0x1110)
        public int NumCollideTasks;  // +0x0C -> narrowphase/broadphase task split count
    }

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint GetModuleHandleWin(string lpModuleName);

    [DllImport("kernel32.dll", EntryPoint = "VirtualProtect", SetLastError = true)]
    private static extern bool VirtualProtectWin(nint lpAddress, nuint dwSize, uint flNewProtect, out uint lpflOldProtect);

    [DllImport("kernel32.dll", EntryPoint = "FlushInstructionCache", SetLastError = true)]
    private static extern bool FlushInstructionCacheWin(nint hProcess, nint lpBaseAddress, nuint dwSize);

    [DllImport("kernel32.dll", EntryPoint = "GetCurrentProcess")]
    private static extern nint GetCurrentProcessWin();

    [DllImport("kernel32.dll", EntryPoint = "GlobalMemoryStatusEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusExWin(ref MemoryStatusEx lpBuffer);

    // Linux: LinuxCompat's PE loader maps the unmodified Windows DLL, so RVAs, bytes and vtables match Windows. Only the
    // calling convention differs: Microsoft x64 inside the DLL, System V for .NET on Linux, bridged by the thunks below.
    [DllImport("libc", EntryPoint = "mprotect", SetLastError = true)]
    private static extern int Mprotect(nint addr, nuint len, int prot);

    [DllImport("libc", EntryPoint = "mmap", SetLastError = true)]
    private static extern nint Mmap(nint addr, nuint length, int prot, int flags, int fd, nint offset);

    private static nint GetModuleHandleW(string name) => OperatingSystem.IsLinux() ? FindMappedPe(name) : GetModuleHandleWin(name);

    private static bool VirtualProtect(nint address, nuint size, uint protect, out uint old)
    {
        if (!OperatingSystem.IsLinux()) return VirtualProtectWin(address, size, protect, out old);
        // The PE loader maps the whole image RWX and never narrows it, so restoring "old" also means RWX.
        old = protect;
        long page = Environment.SystemPageSize, start = (long)address & -page;
        return Mprotect((nint)start, (nuint)((long)address + (long)size - start), 7) == 0;
    }

    private static bool FlushInstructionCache(nint process, nint address, nuint size) => OperatingSystem.IsLinux() || FlushInstructionCacheWin(process, address, size);

    private static nint GetCurrentProcess() => OperatingSystem.IsLinux() ? -1 : GetCurrentProcessWin();

    /// <summary>The PE loader maps images anonymously and RWX, so the DLL is found by its export name in rwx mappings.</summary>
    private static nint FindMappedPe(string name)
    {
        foreach (string line in System.IO.File.ReadLines("/proc/self/maps"))
        {
            string[] f = line.Split(' ', 3);
            if (f.Length < 2 || !f[1].StartsWith("rwx", StringComparison.Ordinal)) continue;
            int dash = f[0].IndexOf('-');
            long start = Convert.ToInt64(f[0][..dash], 16), end = Convert.ToInt64(f[0][(dash + 1)..], 16);
            for (long page = start; page + 0x1000 <= end; page += 0x1000)
            {
                byte* b = (byte*)page;
                if (*(ushort*)b != 0x5A4D) continue;
                int pe = *(int*)(b + 0x3C);
                if (pe < 0x40 || pe > 0x800 || *(uint*)(b + pe) != 0x4550) continue;
                uint size = *(uint*)(b + pe + 0x50), exports = *(uint*)(b + pe + 24 + 112);
                if (page + size > end || exports == 0 || exports + 40 > size) continue;
                uint nameRva = *(uint*)(b + exports + 12);
                if (nameRva == 0 || nameRva + name.Length >= size) continue;
                if (string.Equals(Marshal.PtrToStringAnsi((nint)(b + nameRva)), name, StringComparison.OrdinalIgnoreCase)) return (nint)page;
            }
        }
        return 0;
    }

    private static readonly Dictionary<(nint, bool), nint> s_thunks = new();
    private static nint s_thunkPage;
    private static int s_thunkUsed;

    /// <summary>A pointer .NET can call for a function inside the DLL (up to 8 integer arguments).</summary>
    private static nint ToDll(nint target) => OperatingSystem.IsLinux() ? Thunk(target, false) : target;

    /// <summary>A pointer the DLL can call for an UnmanagedCallersOnly method (up to 8 integer arguments; a float
    /// second argument moves from xmm1 to xmm0).</summary>
    private static nint FromDll(nint target) => OperatingSystem.IsLinux() ? Thunk(target, true) : target;

    private static nint Thunk(nint target, bool fromDll)
    {
        lock (s_thunks)
        {
            if (s_thunks.TryGetValue((target, fromDll), out nint known)) return known;
            byte[] code = fromDll ? MsToSysV(target) : SysVToMs(target);
            if (s_thunkPage == 0 || s_thunkUsed + code.Length > 0x2000)
            {
                // shortcut: thunk pages are never freed; cached by target, so about 24 thunks per process in total.
                nint page = Mmap(0, 0x2000, 7, 0x22, -1, 0);
                if (page == -1) throw new InvalidOperationException("mmap for the ABI thunks failed (errno " + Marshal.GetLastPInvokeError() + ")");
                s_thunkPage = page;
                s_thunkUsed = 0;
            }
            nint thunk = s_thunkPage + s_thunkUsed;
            code.CopyTo(new Span<byte>((void*)thunk, code.Length));
            s_thunkUsed += (code.Length + 15) & ~15;
            s_thunks[(target, fromDll)] = thunk;
            return thunk;
        }
    }

    private static byte[] SysVToMs(nint target)
    {
        var c = new List<byte>
        {
            0x55, 0x48, 0x89, 0xE5,                         // push rbp; mov rbp, rsp
            0x48, 0x83, 0xEC, 0x40,                         // sub rsp, 0x40 (shadow space + arguments 5-8)
            0x4C, 0x89, 0x44, 0x24, 0x20,                   // mov [rsp+0x20], r8
            0x4C, 0x89, 0x4C, 0x24, 0x28,                   // mov [rsp+0x28], r9
            0x48, 0x8B, 0x45, 0x10, 0x48, 0x89, 0x44, 0x24, 0x30, // [rsp+0x30] = argument 7
            0x48, 0x8B, 0x45, 0x18, 0x48, 0x89, 0x44, 0x24, 0x38, // [rsp+0x38] = argument 8
            0x49, 0x89, 0xC9,                               // mov r9, rcx
            0x49, 0x89, 0xD0,                               // mov r8, rdx
            0x48, 0x89, 0xF2,                               // mov rdx, rsi
            0x48, 0x89, 0xF9,                               // mov rcx, rdi
            0x48, 0xB8                                      // mov rax, target
        };
        c.AddRange(BitConverter.GetBytes((long)target));
        c.AddRange(new byte[] { 0xFF, 0xD0, 0xC9, 0xC3 }); // call rax; leave; ret
        return c.ToArray();
    }

    private static byte[] MsToSysV(nint target)
    {
        // rdi, rsi and xmm6-15 survive a Microsoft x64 call but not a System V one, so they are saved here.
        var c = new List<byte> { 0x55, 0x48, 0x89, 0xE5, 0x57, 0x56, 0x48, 0x81, 0xEC, 0xB0, 0x00, 0x00, 0x00 };
        void Xmm(byte op, int i)
        {
            c.Add(0xF3);
            if (i >= 2) c.Add(0x44);
            c.AddRange(new byte[] { 0x0F, op, (byte)(0x84 | (((6 + i) & 7) << 3)), 0x24 });
            c.AddRange(BitConverter.GetBytes(0x10 + 16 * i));
        }
        for (int i = 0; i < 10; i++) Xmm(0x7F, i);         // movdqu [rsp+0x10+16i], xmm(6+i)
        c.AddRange(new byte[]
        {
            0x48, 0x8B, 0x45, 0x40, 0x48, 0x89, 0x04, 0x24,       // [rsp] = argument 7
            0x48, 0x8B, 0x45, 0x48, 0x48, 0x89, 0x44, 0x24, 0x08, // [rsp+8] = argument 8
            0x48, 0x89, 0xCF,                               // mov rdi, rcx
            0x48, 0x89, 0xD6,                               // mov rsi, rdx
            0x4C, 0x89, 0xC2,                               // mov rdx, r8
            0x4C, 0x89, 0xC9,                               // mov rcx, r9
            0x4C, 0x8B, 0x45, 0x30,                         // mov r8, argument 5
            0x4C, 0x8B, 0x4D, 0x38,                         // mov r9, argument 6
            0x0F, 0x28, 0xC1,                               // movaps xmm0, xmm1
            0x48, 0xB8
        });
        c.AddRange(BitConverter.GetBytes((long)target));
        c.AddRange(new byte[] { 0xFF, 0xD0 });             // call rax
        for (int i = 0; i < 10; i++) Xmm(0x6F, i);         // movdqu xmm(6+i), [rsp+0x10+16i]
        c.AddRange(new byte[] { 0x48, 0x81, 0xC4, 0xB0, 0x00, 0x00, 0x00, 0x5E, 0x5F, 0x5D, 0xC3 });
        return c.ToArray();
    }

    private static readonly object LifecycleLock = new();
    private static readonly object StepQueueLock = new();
    private static readonly object WorldAllocateLock = new();
    private static readonly object ContactCallbackLock = new();
    private static readonly HashSet<SessionComponent> s_activeServerSessions = new(ReferenceEqualityComparer.Instance);

    private static nint s_baseAddr;
    private static nint s_mtSimulationVtable;
    private static nint s_taskQueueObj;
    private static nint s_hkTaskQueue;
    private static bool s_verifiedAndPatched;
    private static bool s_configuredEnabled = true;
    private static int s_configuredThreads;
    private static bool s_forceClientMt;
    private static bool s_explicitEnableOverride;
    private static string s_lastMemoryCapReason = "";
    private static volatile bool s_enabled;

    private static byte[] s_savedStepCollideBytes;
    private static byte[] s_savedStepSolveBytes;

    // Native function pointers resolved after signature verification.
    private static delegate* unmanaged[Cdecl]<nint, HkDefaultTaskQueueCinfo*, nint> s_taskQueueCtor;
    private static delegate* unmanaged[Cdecl]<nint, void> s_taskQueueClose;
    private static delegate* unmanaged[Cdecl]<nint, void> s_taskQueueReset;
    private static delegate* unmanaged[Cdecl]<nint, void> s_taskQueueJoin;
    private static delegate* unmanaged[Cdecl]<nint, HknpStepInput*, nint, void> s_worldStepCollide;
    private static delegate* unmanaged[Cdecl]<nint, nint, void> s_worldStepSolve;

    // Original modifier and signal virtual method pointers for slots that mutate shared state across threads.
    private static delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, void> s_origBreakSlot7;
    private static delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, nint, nint, void> s_origBreakSlot9;
    private static delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, nint, nint, void> s_origBreakSlot12;
    private static delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, nint, void> s_origBreakSlot13;
    private static delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, nint, void> s_origBreakSlot14;
    private static delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, void> s_origBreakSlot22;

    private static delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, void> s_origContactSlot7;
    private static delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, nint, nint, void> s_origContactSlot9;

    private static delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, void> s_origCharSlot7;
    private static delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, nint, nint, void> s_origCharSlot12;
    private static delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, nint, void> s_origCharSlot13;
    private static delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, void> s_origCharSlot14;
    private static delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, void> s_origCharSlot22;

    private static delegate* unmanaged[Cdecl]<nint, nint, nint, nint, void> s_origSigCall;

    // Re-entrant thread-ID spinlocks guarding Keen's custom modifiers and hkSignal callbacks.
    private static int s_breakLockOwner;
    private static int s_contactLockOwner;
    private static int s_charLockOwner;
    private static int s_sessionSignalLockOwner;
    private static int s_motionDestroyedLockOwner;

    // Persistent Havok worker pool (workers sit directly inside hkDefaultTaskQueue::join).
    private static Thread[] s_workers = Array.Empty<Thread>();
    private static int s_workerCount;

    public static bool Active => s_verifiedAndPatched && s_enabled;
    public static int TotalThreads => s_verifiedAndPatched && s_enabled ? 1 + s_workerCount : 1;

    public static void Install(Harmony harmony)
    {
        MethodInfo engineInit = AccessTools.Method(typeof(HavokPhysicsEngineComponent), "Init", new[] { typeof(HavokPhysicsEngineComponentObjectBuilder) })
            ?? throw new MissingMethodException(nameof(HavokPhysicsEngineComponent), "Init");
        MethodInfo engineDestroy = AccessTools.Method(typeof(HavokPhysicsEngineComponent), "Destroy")
            ?? throw new MissingMethodException(nameof(HavokPhysicsEngineComponent), "Destroy");

        harmony.Patch(engineInit, postfix: new HarmonyMethod(typeof(HavokMultithreading), nameof(OnHavokEngineInitPostfix)));
        harmony.Patch(engineDestroy, prefix: new HarmonyMethod(typeof(HavokMultithreading), nameof(OnHavokEngineDestroyPrefix)));

        if (AccessTools.Method(typeof(HavokSessionComponent), "Init", new[] { typeof(HavokSessionObjectBuilder) }) is { } sessionInit)
        {
            harmony.Patch(
                sessionInit,
                prefix: new HarmonyMethod(typeof(HavokMultithreading), nameof(OnHavokSessionInitPrefix)));
        }

        if (AccessTools.Method(typeof(HavokSessionComponent), "Destruct") is { } sessionDestruct)
        {
            harmony.Patch(
                sessionDestruct,
                postfix: new HarmonyMethod(typeof(HavokMultithreading), nameof(OnHavokSessionDestructPostfix)));
        }

        if (AccessTools.Method(typeof(HavokSessionComponent), "OnContact") is { } onContact)
        {
            harmony.Patch(
                onContact,
                prefix: new HarmonyMethod(typeof(HavokMultithreading), nameof(OnContactPrefix)),
                finalizer: new HarmonyMethod(typeof(HavokMultithreading), nameof(OnContactFinalizer)));
        }

        MethodInfo allocateWorld = AccessTools.Method(typeof(HavokWorldHelper), "AllocateWorld")
            ?? throw new MissingMethodException(nameof(HavokWorldHelper), "AllocateWorld");
        harmony.Patch(
            allocateWorld,
            prefix: new HarmonyMethod(typeof(HavokMultithreading), nameof(OnAllocateWorldPrefix)),
            finalizer: new HarmonyMethod(typeof(HavokMultithreading), nameof(OnAllocateWorldFinalizer)));

        MethodInfo releaseWorld = AccessTools.Method(typeof(HavokWorldHelper), "ReleaseWorld")
            ?? throw new MissingMethodException(nameof(HavokWorldHelper), "ReleaseWorld");
        harmony.Patch(
            releaseWorld,
            prefix: new HarmonyMethod(typeof(HavokMultithreading), nameof(OnReleaseWorldPrefix)),
            finalizer: new HarmonyMethod(typeof(HavokMultithreading), nameof(OnReleaseWorldFinalizer)));
    }

    private static bool IsServerPhysicsSession(SessionComponent component)
        => DedicatedRuntime.Headless || string.Equals(component?.Entity?.Scene?.DebugName, "Server", StringComparison.Ordinal);

    // Acyclic lock order: WorldAllocateLock -> HavokWorldHelper._worldLifetimeLock.
    private static void OnAllocateWorldPrefix(HavokSessionComponent session, ref bool __state)
    {
        if (!s_verifiedAndPatched || s_baseAddr == 0)
        {
            __state = false;
            return;
        }

        Monitor.Enter(WorldAllocateLock, ref __state);
        if (!s_verifiedAndPatched || s_baseAddr == 0)
        {
            return;
        }

        bool wantMtWorld = s_enabled && (IsServerPhysicsSession(session) || s_forceClientMt);
        SetAllocateWorldMultithreaded(wantMtWorld);
    }

    private static void OnAllocateWorldFinalizer(bool __state)
    {
        if (!__state) return;
        try
        {
            SetAllocateWorldMultithreaded(false);
        }
        finally
        {
            Monitor.Exit(WorldAllocateLock);
        }
    }

    // Acyclic lock order: StepQueueLock -> HavokWorldHelper._worldLifetimeLock.
    // Serializes world teardown against MT StepCollide/StepSolve and worker pool stop/reset.
    private static void OnReleaseWorldPrefix(ref bool __state)
    {
        if (!s_verifiedAndPatched)
        {
            __state = false;
            return;
        }

        Monitor.Enter(StepQueueLock, ref __state);
    }

    private static void OnReleaseWorldFinalizer(bool __state)
    {
        if (__state) Monitor.Exit(StepQueueLock);
    }

    private static void OnHavokSessionInitPrefix(SessionComponent __instance)
    {
        bool isServer = IsServerPhysicsSession(__instance);
        lock (LifecycleLock)
        {
            if (isServer)
            {
                s_activeServerSessions.Add(__instance);
                if (s_verifiedAndPatched && s_baseAddr != 0)
                {
                    RefreshEffectiveStateLocked(initialLog: false);
                }
            }
            else if (s_verifiedAndPatched && s_baseAddr != 0)
            {
                // RvaAllocateWorldSimTypeByte stays 0 at rest; OnAllocateWorldPrefix keeps client presentation worlds single-threaded.
                if (s_activeServerSessions.Count == 0 && s_configuredEnabled && !s_forceClientMt)
                {
                    GameLog.Instance.Info("havok-mt: joined multiplayer client session; keeping client physics single-threaded for maximum FPS (multithreading runs on host/server)");
                }
            }
        }
    }

    private static void OnHavokSessionDestructPostfix(SessionComponent __instance)
    {
        lock (LifecycleLock)
        {
            if (s_activeServerSessions.Remove(__instance) && s_verifiedAndPatched && s_baseAddr != 0)
            {
                RefreshEffectiveStateLocked(initialLog: false);
            }
        }
    }

    // StepWorlds runs exclusively in the [PhysicsUpdate.OnStep] DCS phase while ClearContacts ([OnClearContacts])
    // and OnUpdateBodyFlags ([OnUpdateFlags]) execute in separate sequential phases, so no other DCS job accesses
    // ContactImpulseData during StepCollide/StepSolve. ContactCallbackLock therefore serializes all concurrent writes
    // coming from Havok worker threads cleanly.
    private static void OnContactPrefix(ref bool __state)
    {
        if (!s_verifiedAndPatched) return;
        Monitor.Enter(ContactCallbackLock, ref __state);
    }

    private static void OnContactFinalizer(bool __state)
    {
        if (__state) Monitor.Exit(ContactCallbackLock);
    }

    /// <summary>Updates Havok multithreading live for active and future server/host worlds when settings are saved in the UI.</summary>
    public static void ApplySettings(bool enabled, int configuredThreads)
    {
        bool forceClient = false;
        ResolveOverrides(ref enabled, ref configuredThreads, ref forceClient, out bool explicitEnableOverride);
        lock (LifecycleLock)
        {
            s_configuredEnabled = enabled;
            s_configuredThreads = configuredThreads;
            s_forceClientMt = forceClient;
            s_explicitEnableOverride = explicitEnableOverride;
            if (!s_verifiedAndPatched || s_baseAddr == 0)
            {
                return;
            }
            RefreshEffectiveStateLocked(initialLog: false);
        }
    }

    private static void RefreshEffectiveStateLocked(bool initialLog)
    {
        s_activeServerSessions.RemoveWhere(static c => c == null || c.Entity == null || c.Entity.Scene == null);
        bool hasServerRole = DedicatedRuntime.Headless || s_activeServerSessions.Count > 0;
        bool shouldRunMt = s_configuredEnabled && (hasServerRole || s_forceClientMt);

        string memoryCapReason = "";
        int desiredTotal = 1;
        if (shouldRunMt)
        {
            (ulong totalPhysBytes, ulong availCommitBytes) = QuerySystemMemory();
            desiredTotal = ResolveTotalThreads(
                s_configuredThreads,
                Environment.ProcessorCount,
                totalPhysBytes,
                availCommitBytes,
                DedicatedRuntime.Headless,
                s_explicitEnableOverride,
                out memoryCapReason);
        }

        int desiredWorkers = Math.Max(0, desiredTotal - 1);
        bool wantMt = shouldRunMt && desiredWorkers > 0;

        if (wantMt)
        {
            if (desiredWorkers != Volatile.Read(ref s_workerCount))
            {
                EnsureWorkerPool(desiredWorkers);
            }
        }
        else
        {
            lock (StepQueueLock)
            {
                StopWorkerPoolCore(reopenQueue: true);
            }
        }

        // Keep HkSession::AllocateWorld single-threaded at rest; OnAllocateWorldPrefix enables MT per server world.
        lock (WorldAllocateLock)
        {
            SetAllocateWorldMultithreaded(false);
        }

        bool changed = s_enabled != wantMt;
        s_enabled = wantMt;

        if (!string.IsNullOrEmpty(memoryCapReason)
            && (initialLog || !string.Equals(memoryCapReason, s_lastMemoryCapReason, StringComparison.Ordinal)))
        {
            GameLog.Instance.Info($"havok-mt: {memoryCapReason}");
        }
        s_lastMemoryCapReason = memoryCapReason;

        if (initialLog)
        {
            if (wantMt)
            {
                GameLog.Instance.Info($"havok-mt: enabled across {1 + Volatile.Read(ref s_workerCount)} threads (1 main + {Volatile.Read(ref s_workerCount)} workers); VRage.Physics.Native.dll verified, 13 modifier slots + 7 signal slots guarded");
            }
            else if (s_configuredEnabled && !string.IsNullOrEmpty(memoryCapReason))
            {
                GameLog.Instance.Info("havok-mt: VRage.Physics.Native.dll verified, 13 modifier slots + 7 signal slots guarded; single-threaded physics active due to memory limit");
            }
            else if (s_configuredEnabled)
            {
                GameLog.Instance.Info("havok-mt: ready (VRage.Physics.Native.dll verified, 13 modifier slots + 7 signal slots guarded; activates automatically when hosting or in singleplayer)");
            }
            else
            {
                GameLog.Instance.Info("havok-mt: ready but disabled by settings (0 workers running; turn on in Multiplayer > Settings to enable)");
            }
        }
        else if (changed)
        {
            GameLog.Instance.Info(wantMt
                ? $"havok-mt: active ({1 + Volatile.Read(ref s_workerCount)} threads: 1 main + {Volatile.Read(ref s_workerCount)} workers)"
                : "havok-mt: idle (worker pool stopped, single-threaded physics active)");
        }
    }

    private static void OnHavokEngineInitPostfix()
    {
        lock (LifecycleLock)
        {
            if (s_verifiedAndPatched) return;
            try
            {
                InitializeNative();
            }
            catch (Exception ex)
            {
                GameLog.Instance.Warn($"havok-mt: initialization failed, keeping single-threaded Havok physics ({ex.GetType().Name}: {ex.Message})");
            }
        }
    }

    private static void OnHavokEngineDestroyPrefix()
    {
        lock (LifecycleLock)
        {
            if (!s_verifiedAndPatched) return;
            try
            {
                ShutdownNative();
            }
            catch (Exception ex)
            {
                GameLog.Instance.Warn($"havok-mt: cleanup warning ({ex.GetType().Name}: {ex.Message})");
            }
        }
    }

    private static void InitializeNative()
    {
        nint baseAddr = GetModuleHandleW("VRage.Physics.Native.dll");
        if (baseAddr == 0)
        {
            GameLog.Instance.Warn("havok-mt: VRage.Physics.Native.dll is not loaded; keeping single-threaded Havok physics");
            return;
        }

        if (!VerifyModuleAndSignatures(baseAddr, out string mismatchReason))
        {
            GameLog.Instance.Warn($"havok-mt: VRage.Physics.Native.dll differs from verified layout ({mismatchReason}); falling back to single-threaded physics");
            return;
        }

        bool enabled = true;
        int configuredThreads = 0;
        bool forceClient = false;
        ReadConfiguredSettings(out enabled, out configuredThreads);
        ResolveOverrides(ref enabled, ref configuredThreads, ref forceClient, out bool explicitEnableOverride);

        s_configuredEnabled = enabled;
        s_configuredThreads = configuredThreads;
        s_forceClientMt = forceClient;
        s_explicitEnableOverride = explicitEnableOverride;

        if (Environment.ProcessorCount <= 1)
        {
            GameLog.Instance.Info("havok-mt: single logical CPU detected; keeping single-threaded Havok physics");
            return;
        }

        if (!ProbeAllocateWorldPatchable(baseAddr))
        {
            GameLog.Instance.Warn("havok-mt: VirtualProtect failed on HkSession::AllocateWorld; keeping single-threaded physics");
            return;
        }

        // 1. Allocate and construct hkDefaultTaskQueue via Havok's own allocator.
        var hkAlloc = (delegate* unmanaged[Cdecl]<int, ulong*, int, nint>)ToDll(*(nint*)(baseAddr + RvaHkGlobalAllocPtr));
        nint hkTagTarget = *(nint*)(baseAddr + RvaHkGlobalTagPtr);
        var hkTag = (delegate* unmanaged[Cdecl]<nint, nint, void>)(hkTagTarget == 0 ? 0 : ToDll(hkTagTarget));
        var taskQueueCtor = (delegate* unmanaged[Cdecl]<nint, HkDefaultTaskQueueCinfo*, nint>)ToDll(baseAddr + RvaTaskQueueCtor);

        ulong allocSize = TaskQueueAllocBytes;
        nint queueObj = hkAlloc(0, &allocSize, 0);
        if (queueObj == 0)
        {
            GameLog.Instance.Warn("havok-mt: Havok allocator returned null for hkDefaultTaskQueue; keeping single-threaded physics");
            return;
        }

        if (hkTag != null)
        {
            hkTag(queueObj, baseAddr + RvaTaskQueueTypeTag);
        }

        var cinfo = new HkDefaultTaskQueueCinfo
        {
            WaitingMode = 0, // BlockingThreadContext
            SpinCount = 0,   // Avoid Havok's WaitForSingleObject(0) spin-loop overhead (especially under Wine/Proton)
            MaxThreads = 64,
            Pad = 0,
            Reserved = 0
        };

        nint constructed = taskQueueCtor(queueObj, &cinfo);
        nint hkTaskQueue = constructed + TaskQueueSubObjectOffset;
        if (*(nint*)constructed != baseAddr + RvaDefaultTaskQueueVtable || *(nint*)hkTaskQueue != baseAddr + RvaTaskQueueSubVtable)
        {
            VrMainSystem.HkRemoveReference(constructed);
            GameLog.Instance.Warn("havok-mt: hkDefaultTaskQueue vtable check failed; keeping single-threaded physics");
            return;
        }

        s_baseAddr = baseAddr;
        s_mtSimulationVtable = baseAddr + RvaMtSimulationVtable;
        s_taskQueueObj = constructed;
        s_hkTaskQueue = hkTaskQueue;

        s_taskQueueCtor = taskQueueCtor;
        s_taskQueueClose = (delegate* unmanaged[Cdecl]<nint, void>)ToDll(baseAddr + RvaTaskQueueClose);
        s_taskQueueReset = (delegate* unmanaged[Cdecl]<nint, void>)ToDll(baseAddr + RvaTaskQueueReset);
        s_taskQueueJoin = (delegate* unmanaged[Cdecl]<nint, void>)ToDll(baseAddr + RvaTaskQueueJoin);
        s_worldStepCollide = (delegate* unmanaged[Cdecl]<nint, HknpStepInput*, nint, void>)ToDll(baseAddr + RvaWorldStepCollide);
        s_worldStepSolve = (delegate* unmanaged[Cdecl]<nint, nint, void>)ToDll(baseAddr + RvaWorldStepSolve);

        // 2. Guard Keen custom hknpModifier and hkSignalSlot virtual methods that mutate shared state across threads.
        if (!InstallModifierGuards(baseAddr, out string guardError))
        {
            VrMainSystem.HkRemoveReference(s_taskQueueObj);
            s_taskQueueObj = 0;
            s_hkTaskQueue = 0;
            s_baseAddr = 0;
            GameLog.Instance.Warn($"havok-mt: could not install modifier guards ({guardError}); keeping single-threaded physics");
            return;
        }

        // 3. Install StepCollide & StepSolve detours (per-world simulation context check: single-threaded worlds stay vanilla).
        s_savedStepCollideBytes = ReadBytes(baseAddr + RvaStepCollide, 14);
        s_savedStepSolveBytes = ReadBytes(baseAddr + RvaStepSolve, 14);

        nint collideDetourPtr = FromDll((nint)(delegate* unmanaged[Cdecl]<nint, float, void>)&StepCollideDetour);
        nint solveDetourPtr = FromDll((nint)(delegate* unmanaged[Cdecl]<nint, float, void>)&StepSolveDetour);

        if (!WriteAbsoluteJump(baseAddr + RvaStepCollide, collideDetourPtr))
        {
            RestoreModifierGuards(baseAddr);
            VrMainSystem.HkRemoveReference(s_taskQueueObj);
            s_taskQueueObj = 0;
            s_hkTaskQueue = 0;
            s_baseAddr = 0;
            GameLog.Instance.Warn("havok-mt: VirtualProtect failed on HkSession::StepCollide; keeping single-threaded physics");
            return;
        }

        if (!WriteAbsoluteJump(baseAddr + RvaStepSolve, solveDetourPtr))
        {
            WriteBytesExecutable(baseAddr + RvaStepCollide, s_savedStepCollideBytes);
            RestoreModifierGuards(baseAddr);
            VrMainSystem.HkRemoveReference(s_taskQueueObj);
            s_taskQueueObj = 0;
            s_hkTaskQueue = 0;
            s_baseAddr = 0;
            GameLog.Instance.Warn("havok-mt: VirtualProtect failed on HkSession::StepSolve; keeping single-threaded physics");
            return;
        }

        // 4. Activate worker pool now on dedicated servers (or if a server session is already live), otherwise stay idle until hosting/SP starts.
        s_verifiedAndPatched = true;
        RefreshEffectiveStateLocked(initialLog: true);
    }

    private static void ShutdownNative()
    {
        nint baseAddr = s_baseAddr;
        s_verifiedAndPatched = false;
        s_enabled = false;
        s_lastMemoryCapReason = "";
        s_activeServerSessions.Clear();

        lock (WorldAllocateLock)
        {
            if (baseAddr != 0)
            {
                SetAllocateWorldMultithreaded(false);
            }
        }

        if (baseAddr != 0)
        {
            if (s_savedStepCollideBytes != null) WriteBytesExecutable(baseAddr + RvaStepCollide, s_savedStepCollideBytes);
            if (s_savedStepSolveBytes != null) WriteBytesExecutable(baseAddr + RvaStepSolve, s_savedStepSolveBytes);
        }

        lock (StepQueueLock)
        {
            StopWorkerPoolCore(reopenQueue: false);
        }

        if (baseAddr != 0)
        {
            RestoreModifierGuards(baseAddr);
        }

        if (s_taskQueueObj != 0)
        {
            VrMainSystem.HkRemoveReference(s_taskQueueObj);
            s_taskQueueObj = 0;
            s_hkTaskQueue = 0;
        }

        s_baseAddr = 0;
    }

    private static void ReadConfiguredSettings(out bool enabled, out int configuredThreads)
    {
        if (DedicatedRuntime.Config?.Network is { } dedicatedNet)
        {
            enabled = dedicatedNet.HavokMultithreading;
            configuredThreads = dedicatedNet.HavokThreads;
            return;
        }

        if (!DedicatedRuntime.Headless && MpMenu.Settings is { } uiSettings)
        {
            enabled = uiSettings.HavokMultithreading;
            configuredThreads = uiSettings.HavokThreads;
            return;
        }

        enabled = true;
        configuredThreads = 0;
    }

    private static void ResolveOverrides(ref bool enabled, ref int configuredThreads, ref bool forceClient, out bool explicitEnableOverride)
    {
        explicitEnableOverride = false;
        foreach (string raw in MpPlugin.LaunchArgs ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string arg = raw.Trim().Trim('"');
            if (!arg.StartsWith(MpOptions.Prefix, StringComparison.OrdinalIgnoreCase)) continue;
            string body = arg.Substring(MpOptions.Prefix.Length);
            if (body.Equals("havokmt", StringComparison.OrdinalIgnoreCase) || body.Equals("havokmt:on", StringComparison.OrdinalIgnoreCase))
            {
                enabled = true;
                explicitEnableOverride = true;
            }
            else if (body.Equals("havokmt:client", StringComparison.OrdinalIgnoreCase) || body.Equals("havokmt:all", StringComparison.OrdinalIgnoreCase))
            {
                enabled = true;
                forceClient = true;
                explicitEnableOverride = true;
            }
            else if (body.Equals("nohavokmt", StringComparison.OrdinalIgnoreCase) || body.Equals("havokmt:off", StringComparison.OrdinalIgnoreCase))
            {
                enabled = false;
                forceClient = false;
                explicitEnableOverride = false;
            }
            else if (body.StartsWith("havokthreads:", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(body.Substring("havokthreads:".Length), out int parsed)
                && parsed is >= 0 and <= 32)
            {
                configuredThreads = parsed;
            }
        }
    }

    public static int ResolveTotalThreads(int configuredThreads)
    {
        (ulong totalPhysBytes, ulong availCommitBytes) = QuerySystemMemory();
        return ResolveTotalThreads(
            configuredThreads,
            Environment.ProcessorCount,
            totalPhysBytes,
            availCommitBytes,
            DedicatedRuntime.Headless,
            s_explicitEnableOverride,
            out _);
    }

    internal static int ResolveTotalThreads(
        int configuredThreads,
        int logicalCpus,
        ulong totalPhysicalBytes,
        ulong availableCommitBytes,
        bool isHeadless,
        bool explicitOverride,
        out string memoryCapReason)
    {
        memoryCapReason = "";
        if (configuredThreads == 1) return 1;
        if (configuredThreads >= 2) return Math.Clamp(configuredThreads, 2, 32);

        int autoThreads = logicalCpus <= 1
            ? 1
            : (logicalCpus <= 3 ? 2 : Math.Clamp(logicalCpus / 2, 2, 12));

        if (autoThreads <= 1) return 1;

        if (!explicitOverride && (totalPhysicalBytes > 0 || availableCommitBytes > 0))
        {
            const ulong GiB = 1UL << 30;
            if (!isHeadless)
            {
                if ((totalPhysicalBytes > 0 && totalPhysicalBytes < 14UL * GiB)
                    || (availableCommitBytes > 0 && availableCommitBytes < 4UL * GiB))
                {
                    memoryCapReason = $"disabling Havok multithreading due to low memory ({FormatGiB(totalPhysicalBytes)} RAM, {FormatGiB(availableCommitBytes)} free commit)";
                    return 1;
                }

                if ((totalPhysicalBytes > 0 && totalPhysicalBytes < 20UL * GiB)
                    || (availableCommitBytes > 0 && availableCommitBytes < 8UL * GiB))
                {
                    int capped = Math.Min(autoThreads, 4);
                    if (capped < autoThreads)
                    {
                        memoryCapReason = $"capping Havok threads from {autoThreads} to {capped} due to memory headroom ({FormatGiB(totalPhysicalBytes)} RAM, {FormatGiB(availableCommitBytes)} free commit)";
                    }
                    return capped;
                }
            }
            else if (availableCommitBytes > 0 && availableCommitBytes < 2UL * GiB)
            {
                int capped = Math.Min(autoThreads, 4);
                if (capped < autoThreads)
                {
                    memoryCapReason = $"capping headless Havok threads from {autoThreads} to {capped} due to low free commit ({FormatGiB(availableCommitBytes)})";
                }
                return capped;
            }
        }

        return autoThreads;
    }

    private static string FormatGiB(ulong bytes) => bytes == 0 ? "unknown" : $"{bytes / (double)(1UL << 30):0.0} GiB";

    private static (ulong TotalPhysicalBytes, ulong AvailableCommitBytes) QuerySystemMemory()
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                return QueryLinuxMemInfo();
            }

            if (OperatingSystem.IsWindows())
            {
                var status = new MemoryStatusEx { DwLength = (uint)sizeof(MemoryStatusEx) };
                if (GlobalMemoryStatusExWin(ref status))
                {
                    return (status.UllTotalPhys, status.UllAvailPageFile);
                }
            }
        }
        catch
        {
        }
        return (0, 0);
    }

    private static (ulong TotalPhysicalBytes, ulong AvailableCommitBytes) QueryLinuxMemInfo()
    {
        ulong memTotalKb = 0;
        ulong memAvailableKb = 0;
        ulong commitLimitKb = 0;
        ulong committedAsKb = 0;
        bool hasCommittedAs = false;

        foreach (string line in System.IO.File.ReadLines("/proc/meminfo"))
        {
            if (TryParseMemInfoKb(line, "MemTotal:", out ulong v)) memTotalKb = v;
            else if (TryParseMemInfoKb(line, "MemAvailable:", out v)) memAvailableKb = v;
            else if (TryParseMemInfoKb(line, "CommitLimit:", out v)) commitLimitKb = v;
            else if (TryParseMemInfoKb(line, "Committed_AS:", out v)) { committedAsKb = v; hasCommittedAs = true; }
        }

        ulong totalPhysBytes = memTotalKb * 1024UL;
        ulong commitDeltaBytes = (commitLimitKb > 0 && hasCommittedAs && commitLimitKb > committedAsKb)
            ? (commitLimitKb - committedAsKb) * 1024UL
            : 0UL;
        ulong memAvailBytes = memAvailableKb * 1024UL;
        return (totalPhysBytes, Math.Max(memAvailBytes, commitDeltaBytes));
    }

    private static bool TryParseMemInfoKb(string line, string key, out ulong valueKb)
    {
        valueKb = 0;
        if (!line.StartsWith(key, StringComparison.Ordinal)) return false;
        ReadOnlySpan<char> rest = line.AsSpan(key.Length).TrimStart();
        int end = 0;
        while (end < rest.Length && char.IsDigit(rest[end])) end++;
        return end > 0 && ulong.TryParse(rest[..end], out valueKb);
    }

    private static void EnsureWorkerPool(int desiredWorkers)
    {
        if (desiredWorkers <= 0 || desiredWorkers == Volatile.Read(ref s_workerCount) || s_hkTaskQueue == 0) return;

        lock (StepQueueLock)
        {
            StopWorkerPoolCore(reopenQueue: true);
            nint queue = s_hkTaskQueue;
            s_workers = new Thread[desiredWorkers];
            for (int i = 0; i < desiredWorkers; i++)
            {
                int workerIndex = i;
                var thread = new Thread(() => WorkerLoop(queue))
                {
                    IsBackground = true,
                    Name = $"SE2Online Havok Worker #{workerIndex + 1}",
                    Priority = ThreadPriority.Normal
                };
                s_workers[i] = thread;
                thread.Start();
            }
            Volatile.Write(ref s_workerCount, desiredWorkers);
        }
    }

    private static void StopWorkerPoolCore(bool reopenQueue)
    {
        int count = Volatile.Read(ref s_workerCount);
        if (count <= 0) return;

        nint queue = s_hkTaskQueue;
        if (queue != 0 && s_taskQueueClose != null)
        {
            s_taskQueueClose(queue);
        }

        for (int i = 0; i < count; i++)
        {
            try { s_workers[i]?.Join(3000); }
            catch { }
        }

        s_workers = Array.Empty<Thread>();
        Volatile.Write(ref s_workerCount, 0);

        if (reopenQueue && queue != 0 && s_taskQueueReset != null)
        {
            s_taskQueueReset(queue);
        }
    }

    private static void WorkerLoop(nint queue)
    {
        try
        {
            VrMainSystem.HkSetDenormalFlushing(true);
        }
        catch { }

        if (queue != 0 && s_taskQueueJoin != null)
        {
            // Blocks inside Havok's native BlockingThreadContext semaphore loop until s_taskQueueClose(queue) is called.
            s_taskQueueJoin(queue);
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void StepCollideDetour(nint hkSession, float dt)
    {
        // The world list and each world's simulation context are read under the lock too: ReleaseWorld (which takes it)
        // frees a world and shrinks the list, and a read before the lock stepped a freed world (analytics 990a9a4e4265a135).
        lock (StepQueueLock) StepCollideLocked(hkSession, dt);
    }

    private static void StepCollideLocked(nint hkSession, float dt)
    {
        nint* worlds = *(nint**)hkSession;
        int count = *(int*)(hkSession + 8);
        if (worlds == null || count <= 0) return;

        nint queue = s_hkTaskQueue;
        nint mtVt = s_mtSimulationVtable;

        HknpStepInput stStepInput = new HknpStepInput
        {
            DeltaTime = dt,
            Pad0 = 0,
            MaxNumThreads = 1,
            NumCollideTasks = 1
        };

        for (int i = 0; i < count; i++)
        {
            nint world = worlds[i];
            if (world == 0) continue;

            nint simCtx = *(nint*)(world + WorldSimulationContextOffset);
            if (queue != 0 && simCtx != 0 && *(nint*)simCtx == mtVt)
            {
                lock (StepQueueLock)
                {
                    // Even when live-disabled (s_enabled == false, 0 worker threads joined), an already-MT world
                    // must still pass s_hkTaskQueue: hknpWorld::stepCollide/stepSolve invoke hkTaskGraph::execute
                    // -> hkDefaultTaskQueue::processUntilFinished, where the calling main thread pops and runs all
                    // tasks synchronously itself until graph completion without waiting on worker threads.
                    int mtThreads = s_enabled ? Math.Clamp(1 + Volatile.Read(ref s_workerCount), 1, 32) : 1;
                    HknpStepInput mtStepInput = new HknpStepInput
                    {
                        DeltaTime = dt,
                        Pad0 = 0,
                        MaxNumThreads = mtThreads,
                        NumCollideTasks = mtThreads
                    };
                    s_worldStepCollide(world, &mtStepInput, queue);
                }
            }
            else
            {
                s_worldStepCollide(world, &stStepInput, 0);
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void StepSolveDetour(nint hkSession, float dt)
    {
        lock (StepQueueLock) StepSolveLocked(hkSession, dt);
    }

    private static void StepSolveLocked(nint hkSession, float dt)
    {
        nint* worlds = *(nint**)hkSession;
        int count = *(int*)(hkSession + 8);
        if (worlds == null || count <= 0) return;

        nint queue = s_hkTaskQueue;
        nint mtVt = s_mtSimulationVtable;

        for (int i = 0; i < count; i++)
        {
            nint world = worlds[i];
            if (world == 0) continue;

            nint simCtx = *(nint*)(world + WorldSimulationContextOffset);
            if (queue != 0 && simCtx != 0 && *(nint*)simCtx == mtVt)
            {
                lock (StepQueueLock)
                {
                    s_worldStepSolve(world, queue);
                }
            }
            else
            {
                s_worldStepSolve(world, 0);
            }
        }
    }

    // --- Re-entrant thread-ID spinlock & guarded modifier trampolines ---

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool EnterSpin(ref int ownerTid)
    {
        int tid = Environment.CurrentManagedThreadId;
        if (Volatile.Read(ref ownerTid) == tid) return false;
        var spinner = new SpinWait();
        while (Interlocked.CompareExchange(ref ownerTid, tid, 0) != 0)
        {
            spinner.SpinOnce(-1);
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ExitSpin(ref int ownerTid, bool taken)
    {
        if (taken) Volatile.Write(ref ownerTid, 0);
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void BreakSlot7Guard(nint a1, nint a2, nint a3, nint a4, nint a5, nint a6)
    {
        bool taken = EnterSpin(ref s_breakLockOwner);
        try { s_origBreakSlot7(a1, a2, a3, a4, a5, a6); }
        finally { ExitSpin(ref s_breakLockOwner, taken); }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void BreakSlot9Guard(nint a1, nint a2, nint a3, nint a4, nint a5, nint a6, nint a7, nint a8)
    {
        bool taken = EnterSpin(ref s_breakLockOwner);
        try { s_origBreakSlot9(a1, a2, a3, a4, a5, a6, a7, a8); }
        finally { ExitSpin(ref s_breakLockOwner, taken); }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void BreakSlot12Guard(nint a1, nint a2, nint a3, nint a4, nint a5, nint a6, nint a7, nint a8)
    {
        bool taken = EnterSpin(ref s_breakLockOwner);
        try { s_origBreakSlot12(a1, a2, a3, a4, a5, a6, a7, a8); }
        finally { ExitSpin(ref s_breakLockOwner, taken); }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void BreakSlot13Guard(nint a1, nint a2, nint a3, nint a4, nint a5, nint a6, nint a7)
    {
        bool taken = EnterSpin(ref s_breakLockOwner);
        try { s_origBreakSlot13(a1, a2, a3, a4, a5, a6, a7); }
        finally { ExitSpin(ref s_breakLockOwner, taken); }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void BreakSlot14Guard(nint a1, nint a2, nint a3, nint a4, nint a5, nint a6, nint a7)
    {
        bool taken = EnterSpin(ref s_breakLockOwner);
        try { s_origBreakSlot14(a1, a2, a3, a4, a5, a6, a7); }
        finally { ExitSpin(ref s_breakLockOwner, taken); }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void BreakSlot22Guard(nint a1, nint a2, nint a3, nint a4, nint a5)
    {
        bool taken = EnterSpin(ref s_breakLockOwner);
        try { s_origBreakSlot22(a1, a2, a3, a4, a5); }
        finally { ExitSpin(ref s_breakLockOwner, taken); }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void ContactSlot7Guard(nint a1, nint a2, nint a3, nint a4, nint a5, nint a6)
    {
        bool taken = EnterSpin(ref s_contactLockOwner);
        try { s_origContactSlot7(a1, a2, a3, a4, a5, a6); }
        finally { ExitSpin(ref s_contactLockOwner, taken); }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void ContactSlot9Guard(nint a1, nint a2, nint a3, nint a4, nint a5, nint a6, nint a7, nint a8)
    {
        bool taken = EnterSpin(ref s_contactLockOwner);
        try { s_origContactSlot9(a1, a2, a3, a4, a5, a6, a7, a8); }
        finally { ExitSpin(ref s_contactLockOwner, taken); }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void CharSlot7Guard(nint a1, nint a2, nint a3, nint a4, nint a5, nint a6)
    {
        bool taken = EnterSpin(ref s_charLockOwner);
        try { s_origCharSlot7(a1, a2, a3, a4, a5, a6); }
        finally { ExitSpin(ref s_charLockOwner, taken); }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void CharSlot12Guard(nint a1, nint a2, nint a3, nint a4, nint a5, nint a6, nint a7, nint a8)
    {
        bool taken = EnterSpin(ref s_charLockOwner);
        try { s_origCharSlot12(a1, a2, a3, a4, a5, a6, a7, a8); }
        finally { ExitSpin(ref s_charLockOwner, taken); }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void CharSlot13Guard(nint a1, nint a2, nint a3, nint a4, nint a5, nint a6, nint a7)
    {
        bool taken = EnterSpin(ref s_charLockOwner);
        try { s_origCharSlot13(a1, a2, a3, a4, a5, a6, a7); }
        finally { ExitSpin(ref s_charLockOwner, taken); }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void CharSlot14Guard(nint a1, nint a2, nint a3, nint a4, nint a5, nint a6)
    {
        bool taken = EnterSpin(ref s_charLockOwner);
        try { s_origCharSlot14(a1, a2, a3, a4, a5, a6); }
        finally { ExitSpin(ref s_charLockOwner, taken); }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void CharSlot22Guard(nint a1, nint a2, nint a3, nint a4, nint a5)
    {
        bool taken = EnterSpin(ref s_charLockOwner);
        try { s_origCharSlot22(a1, a2, a3, a4, a5); }
        finally { ExitSpin(ref s_charLockOwner, taken); }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void SigBodiesCallGuard(nint a1, nint a2, nint a3, nint a4)
    {
        bool taken = EnterSpin(ref s_sessionSignalLockOwner);
        try { s_origSigCall(a1, a2, a3, a4); }
        finally { ExitSpin(ref s_sessionSignalLockOwner, taken); }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void SigMotionCallGuard(nint a1, nint a2, nint a3, nint a4)
    {
        bool taken = EnterSpin(ref s_motionDestroyedLockOwner);
        try { s_origSigCall(a1, a2, a3, a4); }
        finally { ExitSpin(ref s_motionDestroyedLockOwner, taken); }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void SigCharCallGuard(nint a1, nint a2, nint a3, nint a4)
    {
        bool taken = EnterSpin(ref s_charLockOwner);
        try { s_origSigCall(a1, a2, a3, a4); }
        finally { ExitSpin(ref s_charLockOwner, taken); }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void SigContactCallGuard(nint a1, nint a2, nint a3, nint a4)
    {
        bool taken = EnterSpin(ref s_contactLockOwner);
        try { s_origSigCall(a1, a2, a3, a4); }
        finally { ExitSpin(ref s_contactLockOwner, taken); }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void SigBreakCallGuard(nint a1, nint a2, nint a3, nint a4)
    {
        bool taken = EnterSpin(ref s_breakLockOwner);
        try { s_origSigCall(a1, a2, a3, a4); }
        finally { ExitSpin(ref s_breakLockOwner, taken); }
    }

    // --- Signature Verification & Memory Patching ---

    internal static bool VerifyModuleAndSignatures(nint baseAddr, out string reason)
    {
        if (*(ushort*)baseAddr != 0x5A4D)
        {
            reason = "invalid DOS header";
            return false;
        }

        int peOffset = *(int*)(baseAddr + 0x3C);
        if (peOffset is < 0x40 or > 0x1000 || *(uint*)(baseAddr + peOffset) != 0x00004550)
        {
            reason = "invalid PE header";
            return false;
        }

        uint sizeOfImage = *(uint*)(baseAddr + peOffset + 0x50);
        if (sizeOfImage < MinVerifiedImageSize)
        {
            reason = $"image size 0x{sizeOfImage:X} < 0x{MinVerifiedImageSize:X}";
            return false;
        }

        if (!MatchesBytes(baseAddr + RvaAllocateWorldContext, SigAllocateWorld))
        {
            reason = "HkSession::AllocateWorld signature mismatch";
            return false;
        }
        if (!MatchesBytes(baseAddr + RvaHkSignalSlotCall, SigHkSignalSlotCall))
        {
            reason = "hkSignalSlot::call signature mismatch";
            return false;
        }
        if (!MatchesBytes(baseAddr + RvaStepCollide, SigStepCollide))
        {
            reason = "HkSession::StepCollide signature mismatch";
            return false;
        }
        if (!MatchesBytes(baseAddr + RvaStepSolve, SigStepSolve))
        {
            reason = "HkSession::StepSolve signature mismatch";
            return false;
        }
        if (!MatchesBytes(baseAddr + RvaTaskQueueCtor, SigTaskQueueCtor))
        {
            reason = "hkDefaultTaskQueue::ctor signature mismatch";
            return false;
        }
        if (!MatchesBytes(baseAddr + RvaWorldStepCollide, SigWorldStepCollide))
        {
            reason = "hknpWorld::stepCollide signature mismatch";
            return false;
        }
        if (!MatchesBytes(baseAddr + RvaWorldStepSolve, SigWorldStepSolve))
        {
            reason = "hknpWorld::stepSolve signature mismatch";
            return false;
        }
        if (!MatchesBytes(baseAddr + RvaBreakSlot12, SigBreakSolverSetup)
            || !MatchesBytes(baseAddr + RvaBreakSlot13, SigBreakSolverSetup))
        {
            reason = "HkBreakHandlerModifier solver setup signature mismatch";
            return false;
        }

        if (*(nint*)(baseAddr + RvaHkGlobalAllocPtr) == 0)
        {
            reason = "Havok global allocator pointer is null";
            return false;
        }

        // Verify hkTaskQueue vtable slots, all 7 Keen modifier vtables, and all 7 Keen hkSignalSlot vtables in .rdata.
        (int VtRva, int Slot, int TargetRva, string Name)[] expectedSlots =
        {
            (RvaTaskQueueSubVtable, 11, RvaTaskQueueClose, "hkTaskQueue::close[11]"),
            (RvaTaskQueueSubVtable, 12, RvaTaskQueueReset, "hkTaskQueue::reset[12]"),
            (RvaTaskQueueSubVtable, 14, RvaTaskQueueJoin, "hkTaskQueue::join[14]"),
            (RvaVtBreakHandler, 7, RvaBreakSlot7, "HkBreakHandlerModifier[7]"),
            (RvaVtBreakHandler, 9, RvaBreakSlot9, "HkBreakHandlerModifier[9]"),
            (RvaVtBreakHandler, 12, RvaBreakSlot12, "HkBreakHandlerModifier[12]"),
            (RvaVtBreakHandler, 13, RvaBreakSlot13, "HkBreakHandlerModifier[13]"),
            (RvaVtBreakHandler, 14, RvaBreakSlot14, "HkBreakHandlerModifier[14]"),
            (RvaVtBreakHandler, 22, RvaBreakSlot22, "HkBreakHandlerModifier[22]"),
            (RvaVtContactCollector, 7, RvaContactSlot7, "HkContactEventCollectorModifier[7]"),
            (RvaVtContactCollector, 9, RvaContactSlot9, "HkContactEventCollectorModifier[9]"),
            (RvaVtCharacterModifier, 7, RvaCharSlot7, "HkCharacterModifier[7]"),
            (RvaVtCharacterModifier, 12, RvaCharSlot12, "HkCharacterModifier[12]"),
            (RvaVtCharacterModifier, 13, RvaCharSlot13, "HkCharacterModifier[13]"),
            (RvaVtCharacterModifier, 14, RvaCharSlot14, "HkCharacterModifier[14]"),
            (RvaVtCharacterModifier, 22, RvaCharSlot22, "HkCharacterModifier[22]"),
            (RvaVtRestitutionModifier, 7, RvaRestSlot7, "HkRestitutionIntegratorModifier[7]"),
            (RvaVtRestitutionModifier, 12, RvaRestSlot12, "HkRestitutionIntegratorModifier[12]"),
            (RvaVtRestitutionModifier, 13, RvaRestSlot13, "HkRestitutionIntegratorModifier[13]"),
            (RvaVtGravityModifier, 20, RvaGravitySlot20, "HkGravityModifier[20]"),
            (RvaVtMassChangerModifier, 8, RvaMassChangerSlot8, "HkMassChangerModifier[8]"),
            (RvaVtManifoldInertiaModifier, 8, RvaManifoldInertiaSlot8, "HkManifoldInertiaModifier[8]"),
            (RvaVtSigBodies, 3, RvaHkSignalSlotCall, "HkSession.BodiesSignal[3]"),
            (RvaVtSigBodies, 4, RvaSigBodiesSlot4, "HkSession.BodiesSignal[4]"),
            (RvaVtSigMotion, 3, RvaHkSignalSlotCall, "HkSession.MotionDestroyedSignal[3]"),
            (RvaVtSigMotion, 4, RvaSigMotionSlot4, "HkSession.MotionDestroyedSignal[4]"),
            (RvaVtSigChar, 3, RvaHkSignalSlotCall, "HkCharacterModifier.Signal[3]"),
            (RvaVtSigChar, 4, RvaSigCharSlot4, "HkCharacterModifier.Signal[4]"),
            (RvaVtSigContact, 3, RvaHkSignalSlotCall, "HkContactEventCollector.Signal[3]"),
            (RvaVtSigContact, 4, RvaSigContactSlot4, "HkContactEventCollector.Signal[4]"),
            (RvaVtSigBreakEvent2, 3, RvaHkSignalSlotCall, "HkBreakHandler.Event2Signal[3]"),
            (RvaVtSigBreakEvent2, 4, RvaSigBreakEvent2Slot4, "HkBreakHandler.Event2Signal[4]"),
            (RvaVtSigBreakPreStep, 3, RvaHkSignalSlotCall, "HkBreakHandler.PreStepSignal[3]"),
            (RvaVtSigBreakPreStep, 4, RvaSigBreakPreStepSlot4, "HkBreakHandler.PreStepSignal[4]"),
            (RvaVtSigBreakPostStep, 3, RvaHkSignalSlotCall, "HkBreakHandler.PostStepSignal[3]"),
            (RvaVtSigBreakPostStep, 4, RvaSigBreakPostStepSlot4, "HkBreakHandler.PostStepSignal[4]")
        };

        foreach (var check in expectedSlots)
        {
            nint actual = *(nint*)(baseAddr + check.VtRva + check.Slot * 8);
            nint expected = baseAddr + check.TargetRva;
            if (actual != expected)
            {
                reason = $"{check.Name} vtable mismatch (0x{actual - baseAddr:X} != 0x{check.TargetRva:X})";
                return false;
            }
        }

        reason = "";
        return true;
    }

    private static bool InstallModifierGuards(nint baseAddr, out string error)
    {
        s_origBreakSlot7 = (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, void>)ToDll(baseAddr + RvaBreakSlot7);
        s_origBreakSlot9 = (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, nint, nint, void>)ToDll(baseAddr + RvaBreakSlot9);
        s_origBreakSlot12 = (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, nint, nint, void>)ToDll(baseAddr + RvaBreakSlot12);
        s_origBreakSlot13 = (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, nint, void>)ToDll(baseAddr + RvaBreakSlot13);
        s_origBreakSlot14 = (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, nint, void>)ToDll(baseAddr + RvaBreakSlot14);
        s_origBreakSlot22 = (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, void>)ToDll(baseAddr + RvaBreakSlot22);

        s_origContactSlot7 = (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, void>)ToDll(baseAddr + RvaContactSlot7);
        s_origContactSlot9 = (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, nint, nint, void>)ToDll(baseAddr + RvaContactSlot9);

        s_origCharSlot7 = (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, void>)ToDll(baseAddr + RvaCharSlot7);
        s_origCharSlot12 = (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, nint, nint, void>)ToDll(baseAddr + RvaCharSlot12);
        s_origCharSlot13 = (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, nint, void>)ToDll(baseAddr + RvaCharSlot13);
        s_origCharSlot14 = (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, void>)ToDll(baseAddr + RvaCharSlot14);
        s_origCharSlot22 = (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, void>)ToDll(baseAddr + RvaCharSlot22);

        s_origSigCall = (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, void>)ToDll(baseAddr + RvaHkSignalSlotCall);

        // Restitution[7,12,13], Gravity[20], MassChanger[8], and ManifoldInertia[8] are verified lock-free
        // in VRage.Physics.Native.dll (read-only lookups + per-body/per-manifold/thread-local output only).
        nint sigBreakGuard = FromDll((nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, void>)&SigBreakCallGuard);
        (nint SlotAddr, nint Replacement, string Name)[] patches =
        {
            (baseAddr + RvaVtBreakHandler + 7 * 8, FromDll((nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, void>)&BreakSlot7Guard), "Break[7]"),
            (baseAddr + RvaVtBreakHandler + 9 * 8, FromDll((nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, nint, nint, void>)&BreakSlot9Guard), "Break[9]"),
            (baseAddr + RvaVtBreakHandler + 12 * 8, FromDll((nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, nint, nint, void>)&BreakSlot12Guard), "Break[12]"),
            (baseAddr + RvaVtBreakHandler + 13 * 8, FromDll((nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, nint, void>)&BreakSlot13Guard), "Break[13]"),
            (baseAddr + RvaVtBreakHandler + 14 * 8, FromDll((nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, nint, void>)&BreakSlot14Guard), "Break[14]"),
            (baseAddr + RvaVtBreakHandler + 22 * 8, FromDll((nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, void>)&BreakSlot22Guard), "Break[22]"),

            (baseAddr + RvaVtContactCollector + 7 * 8, FromDll((nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, void>)&ContactSlot7Guard), "Contact[7]"),
            (baseAddr + RvaVtContactCollector + 9 * 8, FromDll((nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, nint, nint, void>)&ContactSlot9Guard), "Contact[9]"),

            (baseAddr + RvaVtCharacterModifier + 7 * 8, FromDll((nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, void>)&CharSlot7Guard), "Character[7]"),
            (baseAddr + RvaVtCharacterModifier + 12 * 8, FromDll((nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, nint, nint, void>)&CharSlot12Guard), "Character[12]"),
            (baseAddr + RvaVtCharacterModifier + 13 * 8, FromDll((nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, nint, void>)&CharSlot13Guard), "Character[13]"),
            (baseAddr + RvaVtCharacterModifier + 14 * 8, FromDll((nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, void>)&CharSlot14Guard), "Character[14]"),
            (baseAddr + RvaVtCharacterModifier + 22 * 8, FromDll((nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, void>)&CharSlot22Guard), "Character[22]"),

            (baseAddr + RvaVtSigBodies + 3 * 8, FromDll((nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, void>)&SigBodiesCallGuard), "SigBodies[3]"),
            (baseAddr + RvaVtSigMotion + 3 * 8, FromDll((nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, void>)&SigMotionCallGuard), "SigMotion[3]"),
            (baseAddr + RvaVtSigChar + 3 * 8, FromDll((nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, void>)&SigCharCallGuard), "SigChar[3]"),
            (baseAddr + RvaVtSigContact + 3 * 8, FromDll((nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, void>)&SigContactCallGuard), "SigContact[3]"),
            (baseAddr + RvaVtSigBreakEvent2 + 3 * 8, sigBreakGuard, "SigBreakEvent2[3]"),
            (baseAddr + RvaVtSigBreakPreStep + 3 * 8, sigBreakGuard, "SigBreakPreStep[3]"),
            (baseAddr + RvaVtSigBreakPostStep + 3 * 8, sigBreakGuard, "SigBreakPostStep[3]")
        };

        for (int i = 0; i < patches.Length; i++)
        {
            if (!WritePointerReadOnlyData(patches[i].SlotAddr, patches[i].Replacement))
            {
                RestoreModifierGuards(baseAddr);
                error = $"VirtualProtect failed on {patches[i].Name}";
                return false;
            }
        }

        error = "";
        return true;
    }

    private static void RestoreModifierGuards(nint baseAddr)
    {
        // The vtables get the DLL's own slot targets back, never a Linux thunk.
        if (s_origBreakSlot7 != null) RestoreVtableSlot(baseAddr + RvaVtBreakHandler + 7 * 8, baseAddr + RvaBreakSlot7);
        if (s_origBreakSlot9 != null) RestoreVtableSlot(baseAddr + RvaVtBreakHandler + 9 * 8, baseAddr + RvaBreakSlot9);
        if (s_origBreakSlot12 != null) RestoreVtableSlot(baseAddr + RvaVtBreakHandler + 12 * 8, baseAddr + RvaBreakSlot12);
        if (s_origBreakSlot13 != null) RestoreVtableSlot(baseAddr + RvaVtBreakHandler + 13 * 8, baseAddr + RvaBreakSlot13);
        if (s_origBreakSlot14 != null) RestoreVtableSlot(baseAddr + RvaVtBreakHandler + 14 * 8, baseAddr + RvaBreakSlot14);
        if (s_origBreakSlot22 != null) RestoreVtableSlot(baseAddr + RvaVtBreakHandler + 22 * 8, baseAddr + RvaBreakSlot22);

        if (s_origContactSlot7 != null) RestoreVtableSlot(baseAddr + RvaVtContactCollector + 7 * 8, baseAddr + RvaContactSlot7);
        if (s_origContactSlot9 != null) RestoreVtableSlot(baseAddr + RvaVtContactCollector + 9 * 8, baseAddr + RvaContactSlot9);

        if (s_origCharSlot7 != null) RestoreVtableSlot(baseAddr + RvaVtCharacterModifier + 7 * 8, baseAddr + RvaCharSlot7);
        if (s_origCharSlot12 != null) RestoreVtableSlot(baseAddr + RvaVtCharacterModifier + 12 * 8, baseAddr + RvaCharSlot12);
        if (s_origCharSlot13 != null) RestoreVtableSlot(baseAddr + RvaVtCharacterModifier + 13 * 8, baseAddr + RvaCharSlot13);
        if (s_origCharSlot14 != null) RestoreVtableSlot(baseAddr + RvaVtCharacterModifier + 14 * 8, baseAddr + RvaCharSlot14);
        if (s_origCharSlot22 != null) RestoreVtableSlot(baseAddr + RvaVtCharacterModifier + 22 * 8, baseAddr + RvaCharSlot22);

        if (s_origSigCall != null)
        {
            nint origSigTarget = baseAddr + RvaHkSignalSlotCall;
            RestoreVtableSlot(baseAddr + RvaVtSigBodies + 3 * 8, origSigTarget);
            RestoreVtableSlot(baseAddr + RvaVtSigMotion + 3 * 8, origSigTarget);
            RestoreVtableSlot(baseAddr + RvaVtSigChar + 3 * 8, origSigTarget);
            RestoreVtableSlot(baseAddr + RvaVtSigContact + 3 * 8, origSigTarget);
            RestoreVtableSlot(baseAddr + RvaVtSigBreakEvent2 + 3 * 8, origSigTarget);
            RestoreVtableSlot(baseAddr + RvaVtSigBreakPreStep + 3 * 8, origSigTarget);
            RestoreVtableSlot(baseAddr + RvaVtSigBreakPostStep + 3 * 8, origSigTarget);
        }
    }

    private static void RestoreVtableSlot(nint slotAddr, nint originalTarget)
    {
        if (*(nint*)slotAddr != originalTarget)
        {
            WritePointerReadOnlyData(slotAddr, originalTarget);
        }
    }

    private static bool ProbeAllocateWorldPatchable(nint baseAddr)
    {
        nint patchAddr = baseAddr + RvaAllocateWorldSimTypeByte;
        if (!VirtualProtect(patchAddr, 1, PageExecuteReadWrite, out uint oldProtect))
            return false;

        VirtualProtect(patchAddr, 1, oldProtect, out _);
        return true;
    }

    private static bool SetAllocateWorldMultithreaded(bool multithreaded)
    {
        if (s_baseAddr == 0) return false;
        nint patchAddr = s_baseAddr + RvaAllocateWorldSimTypeByte;
        byte desired = multithreaded ? (byte)1 : (byte)0;
        if (*(byte*)patchAddr == desired) return true;

        if (!VirtualProtect(patchAddr, 1, PageExecuteReadWrite, out uint oldProtect))
            return false;

        *(byte*)patchAddr = desired;
        FlushInstructionCache(GetCurrentProcess(), patchAddr, 1);
        VirtualProtect(patchAddr, 1, oldProtect, out _);
        return true;
    }

    private static bool WriteAbsoluteJump(nint address, nint destination)
    {
        Span<byte> jmp = stackalloc byte[14];
        jmp[0] = 0xFF;
        jmp[1] = 0x25;
        jmp[2] = 0x00;
        jmp[3] = 0x00;
        jmp[4] = 0x00;
        jmp[5] = 0x00;
        *(long*)(Unsafe.AsPointer(ref jmp[6])) = destination;
        return WriteBytesExecutable(address, jmp);
    }

    private static bool WriteBytesExecutable(nint address, ReadOnlySpan<byte> bytes)
    {
        if (!VirtualProtect(address, (nuint)bytes.Length, PageExecuteReadWrite, out uint oldProtect))
            return false;

        bytes.CopyTo(new Span<byte>((void*)address, bytes.Length));
        FlushInstructionCache(GetCurrentProcess(), address, (nuint)bytes.Length);
        VirtualProtect(address, (nuint)bytes.Length, oldProtect, out _);
        return true;
    }

    private static bool WritePointerReadOnlyData(nint address, nint value)
    {
        if (!VirtualProtect(address, (nuint)sizeof(nint), PageReadWrite, out uint oldProtect))
            return false;

        *(nint*)address = value;
        VirtualProtect(address, (nuint)sizeof(nint), oldProtect, out _);
        return true;
    }

    private static byte[] ReadBytes(nint address, int count)
    {
        byte[] result = new byte[count];
        new ReadOnlySpan<byte>((void*)address, count).CopyTo(result);
        return result;
    }

    private static bool MatchesBytes(nint address, byte[] expected)
    {
        byte* ptr = (byte*)address;
        for (int i = 0; i < expected.Length; i++)
        {
            if (ptr[i] != expected[i]) return false;
        }
        return true;
    }
}
