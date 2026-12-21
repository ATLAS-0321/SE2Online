using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using Keen.VRage.Physics.Havok;

namespace Y51_SE2Online.KeenNetcode;

/// <summary>
/// On Linux dedicated servers, <c>libVRage.Physics.Native.so</c> replaces <c>vrCharacterController</c>'s vtable pointer
/// with System V ABI thunks so managed virtual calls work, and temporarily restores <c>character_original_vtable</c>
/// inside <c>setBodyInfo</c> before calling into the mapped Windows PE <c>VRage.Physics.Native.dll</c>.
/// In Space Engineers 2 4.2.0.1565, <c>vrCharacterController::getBodyInfo</c> also invokes virtual slots 6 and 8
/// (<c>getTransform</c> and <c>getVelocities</c>) using the Microsoft x64 ABI, while the Linux <c>getBodyInfo</c>
/// wrapper does not swap back the native PE vtable, causing an immediate SIGSEGV when any character body is read.
/// This guard swaps the instance's vtable pointer to <c>??_7vrRigidBodyCharacterController@@6B@</c> around managed
/// <c>ReadBodyInfo</c> and <c>GetBodyInfo</c> calls on Linux and restores the previous vtable in a finalizer.
/// </summary>
internal static unsafe class LinuxCharacterVtableFix
{
    internal const string PhysicsNativeDllName = "VRage.Physics.Native.dll";
    internal const string RigidBodyCharacterVtableExport = "??_7vrRigidBodyCharacterController@@6B@";

    private static readonly object ResolveLock = new();
    private static nint s_nativeVtable;
    private static bool s_resolveFailed;

    public static void Install(Harmony harmony)
    {
        if (!OperatingSystem.IsLinux())
            return;

        MethodInfo readBodyInfo = AccessTools.Method(typeof(VrCharacterController), nameof(VrCharacterController.ReadBodyInfo));
        MethodInfo getBodyInfo = AccessTools.Method(typeof(VrCharacterController), nameof(VrCharacterController.GetBodyInfo));
        if (readBodyInfo == null && getBodyInfo == null)
            throw new MissingMethodException(nameof(VrCharacterController), nameof(VrCharacterController.ReadBodyInfo));

        var prefix = new HarmonyMethod(typeof(LinuxCharacterVtableFix), nameof(GetBodyInfoPrefix));
        var finalizer = new HarmonyMethod(typeof(LinuxCharacterVtableFix), nameof(GetBodyInfoFinalizer));

        int patched = 0;
        if (readBodyInfo != null)
        {
            harmony.Patch(readBodyInfo, prefix: prefix, finalizer: finalizer);
            patched++;
        }
        if (getBodyInfo != null)
        {
            harmony.Patch(getBodyInfo, prefix: prefix, finalizer: finalizer);
            patched++;
        }

        GameLog.Instance.Info($"linux character vtable: {patched} getBodyInfo guard(s) installed");
    }

    internal static void SwapVtablePrefix(nint instancePtr, nint nativeVtable, ref nint savedVtable)
    {
        savedVtable = 0;
        if (instancePtr == 0 || nativeVtable == 0)
            return;

        nint currentVtable = *(nint*)instancePtr;
        if (currentVtable == 0 || currentVtable == nativeVtable)
            return;

        savedVtable = currentVtable;
        *(nint*)instancePtr = nativeVtable;
    }

    internal static void RestoreVtableFinalizer(nint instancePtr, nint savedVtable)
    {
        if (savedVtable != 0 && instancePtr != 0)
        {
            *(nint*)instancePtr = savedVtable;
        }
    }

    private static void GetBodyInfoPrefix(VrCharacterController __instance, ref nint __state)
    {
        __state = 0;
        if (__instance == null)
            return;

        nint ptr = __instance.__Instance;
        if (ptr == 0)
            return;

        nint nativeVt = EnsureNativeVtable();
        if (nativeVt == 0)
            return;

        SwapVtablePrefix(ptr, nativeVt, ref __state);
    }

    private static Exception GetBodyInfoFinalizer(Exception __exception, VrCharacterController __instance, nint __state)
    {
        if (__state != 0 && __instance != null)
        {
            RestoreVtableFinalizer(__instance.__Instance, __state);
        }
        return __exception;
    }

    private static nint EnsureNativeVtable()
    {
        nint cached = Volatile.Read(ref s_nativeVtable);
        if (cached != 0)
            return cached;
        if (Volatile.Read(ref s_resolveFailed))
            return 0;

        lock (ResolveLock)
        {
            cached = Volatile.Read(ref s_nativeVtable);
            if (cached != 0)
                return cached;
            if (s_resolveFailed)
                return 0;

            nint peBase = FindMappedPe(PhysicsNativeDllName, out uint imageSize);
            if (peBase == 0)
            {
                s_resolveFailed = true;
                GameLog.Instance.Warn($"linux character vtable: mapped {PhysicsNativeDllName} not found in /proc/self/maps");
                return 0;
            }

            if (!TryResolveExportRva((byte*)peBase, imageSize, RigidBodyCharacterVtableExport, out uint exportRva))
            {
                s_resolveFailed = true;
                GameLog.Instance.Warn($"linux character vtable: export {RigidBodyCharacterVtableExport} not found in {PhysicsNativeDllName}");
                return 0;
            }

            nint resolved = peBase + (nint)exportRva;
            Volatile.Write(ref s_nativeVtable, resolved);
            GameLog.Instance.Info($"linux character vtable: resolved {RigidBodyCharacterVtableExport} at +0x{exportRva:X} (0x{resolved:X})");
            return resolved;
        }
    }

    internal static bool TryResolveExportRva(byte* imageBase, uint imageSize, string exportSymbol, out uint symbolRva)
    {
        symbolRva = 0;
        if (imageBase == null || imageSize < 0x200 || string.IsNullOrEmpty(exportSymbol))
            return false;

        if (*(ushort*)imageBase != 0x5A4D)
            return false;

        int pe = *(int*)(imageBase + 0x3C);
        if (pe < 0x40 || (uint)(pe + 24 + 120) > imageSize || *(uint*)(imageBase + pe) != 0x4550)
            return false;

        ushort magic = *(ushort*)(imageBase + pe + 24);
        if (magic != 0x020B)
            return false;

        uint exportRva = *(uint*)(imageBase + pe + 24 + 112);
        uint exportSize = *(uint*)(imageBase + pe + 24 + 116);
        if (exportRva == 0 || exportSize < 40 || (ulong)exportRva + 40 > imageSize)
            return false;

        byte* exportDir = imageBase + exportRva;
        uint numFunctions = *(uint*)(exportDir + 20);
        uint numNames = *(uint*)(exportDir + 24);
        uint funcsRva = *(uint*)(exportDir + 28);
        uint namesRva = *(uint*)(exportDir + 32);
        uint ordinalsRva = *(uint*)(exportDir + 36);

        if (numFunctions == 0 || numNames == 0)
            return false;
        if ((ulong)funcsRva + (ulong)numFunctions * 4 > imageSize ||
            (ulong)namesRva + (ulong)numNames * 4 > imageSize ||
            (ulong)ordinalsRva + (ulong)numNames * 2 > imageSize)
            return false;

        uint* funcTable = (uint*)(imageBase + funcsRva);
        uint* nameTable = (uint*)(imageBase + namesRva);
        ushort* ordinalTable = (ushort*)(imageBase + ordinalsRva);
        int targetLen = exportSymbol.Length;

        for (uint i = 0; i < numNames; i++)
        {
            uint symNameRva = nameTable[i];
            if (symNameRva == 0 || (ulong)symNameRva + (ulong)targetLen + 1 > imageSize)
                continue;

            byte* symPtr = imageBase + symNameRva;
            if (symPtr[targetLen] != 0)
                continue;

            bool match = true;
            for (int c = 0; c < targetLen; c++)
            {
                if (symPtr[c] != (byte)exportSymbol[c])
                {
                    match = false;
                    break;
                }
            }
            if (!match)
                continue;

            ushort ordinalIndex = ordinalTable[i];
            if (ordinalIndex >= numFunctions)
                return false;

            uint rva = funcTable[ordinalIndex];
            if (rva == 0 || rva >= imageSize)
                return false;

            // Reject forwarded exports pointing inside the export directory itself.
            if (rva >= exportRva && (ulong)rva < (ulong)exportRva + exportSize)
                return false;

            symbolRva = rva;
            return true;
        }

        return false;
    }

    private static nint FindMappedPe(string dllName, out uint mappedSize)
    {
        mappedSize = 0;
        foreach (string line in File.ReadLines("/proc/self/maps"))
        {
            string[] fields = line.Split(' ', 3);
            if (fields.Length < 2 || !fields[1].StartsWith("rwx", StringComparison.Ordinal))
                continue;

            int dash = fields[0].IndexOf('-');
            if (dash <= 0)
                continue;

            long start = Convert.ToInt64(fields[0][..dash], 16);
            long end = Convert.ToInt64(fields[0][(dash + 1)..], 16);
            for (long page = start; page + 0x1000 <= end; page += 0x1000)
            {
                byte* b = (byte*)page;
                if (*(ushort*)b != 0x5A4D)
                    continue;

                int pe = *(int*)(b + 0x3C);
                if (pe < 0x40 || pe > 0x800 || *(uint*)(b + pe) != 0x4550)
                    continue;

                uint size = *(uint*)(b + pe + 0x50);
                uint exports = *(uint*)(b + pe + 24 + 112);
                if (page + size > end || exports == 0 || exports + 40 > size)
                    continue;

                uint nameRva = *(uint*)(b + exports + 12);
                if (nameRva == 0 || nameRva + dllName.Length >= size)
                    continue;

                if (string.Equals(Marshal.PtrToStringAnsi((nint)(b + nameRva)), dllName, StringComparison.OrdinalIgnoreCase))
                {
                    mappedSize = size;
                    return (nint)page;
                }
            }
        }
        return 0;
    }
}
