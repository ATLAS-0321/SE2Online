using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

if (args.Length != 2)
    throw new ArgumentException("Usage: LinuxCharacterVtableChecks <Game2Playtest directory> <Y51_SE2Online.dll>");

string gameDir = Path.GetFullPath(args[0]);
string pluginPath = Path.GetFullPath(args[1]);
string pluginDir = Path.GetDirectoryName(pluginPath)!;

AssemblyLoadContext.Default.Resolving += (_, name) =>
{
    string p1 = Path.Combine(gameDir, name.Name + ".dll");
    if (File.Exists(p1)) return AssemblyLoadContext.Default.LoadFromAssemblyPath(p1);
    string p2 = Path.Combine(pluginDir, name.Name + ".dll");
    if (File.Exists(p2)) return AssemblyLoadContext.Default.LoadFromAssemblyPath(p2);
    return null;
};

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException("CHECK FAILED: " + message);
}

const BindingFlags AnyStat = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
const BindingFlags AnyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

var physicsAsm = Assembly.Load("VRage.Physics");
var harmonyAsm = Assembly.Load("0Harmony");
var pluginAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(pluginPath);

Type? fixType = pluginAsm.GetType("Y51_SE2Online.KeenNetcode.LinuxCharacterVtableFix", throwOnError: true);
Check(fixType != null, "LinuxCharacterVtableFix type exists");

Type? harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony", throwOnError: true)!;
object harmony = Activator.CreateInstance(harmonyType, "qa.linux.character.vtable")!;

MethodInfo installMethod = fixType!.GetMethod("Install", AnyStat)!;
installMethod.Invoke(null, new[] { harmony });

Type vrCharType = physicsAsm.GetType("Keen.VRage.Physics.Havok.VrCharacterController", throwOnError: true)!;
MethodInfo? readBodyInfo = vrCharType.GetMethod("ReadBodyInfo", AnyInst);
MethodInfo? getBodyInfo = vrCharType.GetMethod("GetBodyInfo", AnyInst);
Check(readBodyInfo != null, "VrCharacterController.ReadBodyInfo found");
Check(getBodyInfo != null, "VrCharacterController.GetBodyInfo found");

if (OperatingSystem.IsLinux())
{
    MethodInfo getPatchInfo = harmonyAsm.GetType("HarmonyLib.Harmony", true)!.GetMethod("GetPatchInfo", AnyStat)!;
    object? readPatches = getPatchInfo.Invoke(null, new object[] { readBodyInfo! });
    object? getPatches = getPatchInfo.Invoke(null, new object[] { getBodyInfo! });
    Check(readPatches != null, "ReadBodyInfo patched on Linux");
    Check(getPatches != null, "GetBodyInfo patched on Linux");
}

// 1. Map VRage.Physics.Native.dll sections at their virtual RVAs and verify PE export resolution.
string nativeDllPath = Path.Combine(gameDir, "VRage.Physics.Native.dll");
byte[] rawPe = File.ReadAllBytes(nativeDllPath);
int peOff = BinaryPrimitives.ReadInt32LittleEndian(rawPe.AsSpan(0x3C, 4));
Check(BinaryPrimitives.ReadUInt32LittleEndian(rawPe.AsSpan(peOff, 4)) == 0x4550, "Valid PE header");
ushort numSections = BinaryPrimitives.ReadUInt16LittleEndian(rawPe.AsSpan(peOff + 6, 2));
ushort optHeaderSize = BinaryPrimitives.ReadUInt16LittleEndian(rawPe.AsSpan(peOff + 20, 2));
uint sizeOfImage = BinaryPrimitives.ReadUInt32LittleEndian(rawPe.AsSpan(peOff + 0x50, 4));
uint sizeOfHeaders = BinaryPrimitives.ReadUInt32LittleEndian(rawPe.AsSpan(peOff + 0x54, 4));

unsafe
{
    byte* mapped = (byte*)NativeMemory.AllocZeroed(sizeOfImage);
    try
    {
        rawPe.AsSpan(0, (int)Math.Min(sizeOfHeaders, (uint)rawPe.Length)).CopyTo(new Span<byte>(mapped, (int)sizeOfImage));
        int secBase = peOff + 24 + optHeaderSize;
        for (int i = 0; i < numSections; i++)
        {
            int s = secBase + i * 40;
            uint virtualSize = BinaryPrimitives.ReadUInt32LittleEndian(rawPe.AsSpan(s + 8, 4));
            uint virtualAddr = BinaryPrimitives.ReadUInt32LittleEndian(rawPe.AsSpan(s + 12, 4));
            uint rawSize = BinaryPrimitives.ReadUInt32LittleEndian(rawPe.AsSpan(s + 16, 4));
            uint rawPtr = BinaryPrimitives.ReadUInt32LittleEndian(rawPe.AsSpan(s + 20, 4));
            uint copyLen = Math.Min(rawSize, virtualSize == 0 ? rawSize : Math.Max(virtualSize, rawSize));
            if (rawPtr + copyLen <= rawPe.Length && virtualAddr + copyLen <= sizeOfImage)
            {
                rawPe.AsSpan((int)rawPtr, (int)copyLen).CopyTo(new Span<byte>(mapped + virtualAddr, (int)(sizeOfImage - virtualAddr)));
            }
        }

        MethodInfo tryResolve = fixType.GetMethod("TryResolveExportRva", AnyStat)!;
        object?[] argsValid = { Pointer.Box(mapped, typeof(byte*)), sizeOfImage, "??_7vrRigidBodyCharacterController@@6B@", 0u };
        bool ok = (bool)tryResolve.Invoke(null, argsValid)!;
        uint resolvedRva = (uint)argsValid[3]!;
        Check(ok && resolvedRva != 0 && resolvedRva < sizeOfImage, $"Resolved vrRigidBodyCharacterController vtable RVA 0x{resolvedRva:X}");
        Console.WriteLine($"Resolved ??_7vrRigidBodyCharacterController@@6B@ -> +0x{resolvedRva:X}");

        object?[] argsUnknown = { Pointer.Box(mapped, typeof(byte*)), sizeOfImage, "??_7DoesNotExist@@6B@", 0u };
        Check(!(bool)tryResolve.Invoke(null, argsUnknown)!, "Unknown export cleanly returns false");

        object?[] argsTruncated = { Pointer.Box(mapped, typeof(byte*)), 0x100u, "??_7vrRigidBodyCharacterController@@6B@", 0u };
        Check(!(bool)tryResolve.Invoke(null, argsTruncated)!, "Truncated buffer cleanly returns false");
    }
    finally
    {
        NativeMemory.Free(mapped);
    }

    // 2. Verify SwapVtablePrefix + RestoreVtableFinalizer swap and restore (including when already native or null).
    MethodInfo swapPrefix = fixType.GetMethod("SwapVtablePrefix", AnyStat)!;
    MethodInfo restoreFinalizer = fixType.GetMethod("RestoreVtableFinalizer", AnyStat)!;

    nint fakeInstance = (nint)NativeMemory.AllocZeroed(352);
    try
    {
        nint linuxBridgeVt = unchecked((nint)0x700011112222L);
        nint windowsNativeVt = unchecked((nint)0x180804EC0L);
        *(nint*)fakeInstance = linuxBridgeVt;

        object?[] swapArgs = { fakeInstance, windowsNativeVt, (nint)0 };
        swapPrefix.Invoke(null, swapArgs);
        nint savedState = (nint)swapArgs[2]!;
        Check(savedState == linuxBridgeVt, "Prefix captured Linux bridge vtable in __state");
        Check(*(nint*)fakeInstance == windowsNativeVt, "Prefix swapped vtable pointer to Windows PE native vtable");

        // Idempotent if already pointing at native vtable.
        object?[] swapAgainArgs = { fakeInstance, windowsNativeVt, (nint)123 };
        swapPrefix.Invoke(null, swapAgainArgs);
        Check((nint)swapAgainArgs[2]! == 0, "Prefix does not overwrite state when already pointing to native vtable");

        // Finalizer restores Linux bridge vtable even after simulated throw path.
        restoreFinalizer.Invoke(null, new object[] { fakeInstance, savedState });
        Check(*(nint*)fakeInstance == linuxBridgeVt, "Finalizer restored original Linux bridge vtable");
    }
    finally
    {
        NativeMemory.Free((void*)fakeInstance);
    }
}

Console.WriteLine("ALL LINUX CHARACTER VTABLE CHECKS PASSED.");
