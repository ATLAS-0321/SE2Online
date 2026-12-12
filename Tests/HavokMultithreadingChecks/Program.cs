using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

if (args.Length != 2)
{
    throw new ArgumentException("Usage: HavokMultithreadingChecks <Game2 directory> <Y51_SE2Online.dll>");
}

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

var libraryAsm = Assembly.Load("VRage.Library");
var coreAsm = Assembly.Load("VRage.Core");
var dcsAsm = Assembly.Load("VRage.DCS");
var physicsAsm = Assembly.Load("VRage.Physics");
var harmonyAsm = Assembly.Load("0Harmony");
var pluginAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(pluginPath);

const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
var havokMtType = pluginAsm.GetType("Y51_SE2Online.KeenNetcode.HavokMultithreading", throwOnError: true)!;

// 1. Real PE image & signature verification against SE2 VRage.Physics.Native.dll
string nativeDllPath = Path.Combine(gameDir, "VRage.Physics.Native.dll");
Check(File.Exists(nativeDllPath), "VRage.Physics.Native.dll missing at " + nativeDllPath);

byte[] rawNative = File.ReadAllBytes(nativeDllPath);
using var ms = new MemoryStream(rawNative, writable: false);
using var peReader = new PEReader(ms);
PEHeaders peHeaders = peReader.PEHeaders;
PEHeader peHeader = peHeaders.PEHeader!;

byte[] mappedImage = GC.AllocateArray<byte>(peHeader.SizeOfImage, pinned: true);
Buffer.BlockCopy(rawNative, 0, mappedImage, 0, Math.Min(peHeader.SizeOfHeaders, rawNative.Length));
foreach (SectionHeader sec in peHeaders.SectionHeaders)
{
    if (sec.PointerToRawData <= 0 || sec.SizeOfRawData <= 0) continue;
    int copyLen = Math.Min(sec.SizeOfRawData, Math.Min(rawNative.Length - sec.PointerToRawData, mappedImage.Length - sec.VirtualAddress));
    if (copyLen > 0)
    {
        Buffer.BlockCopy(rawNative, sec.PointerToRawData, mappedImage, sec.VirtualAddress, copyLen);
    }
}

nint baseAddr = Marshal.UnsafeAddrOfPinnedArrayElement(mappedImage, 0);
unsafe
{
    long relocDelta = (long)(ulong)baseAddr - (long)peHeader.ImageBase;
    DirectoryEntry relocDir = peHeader.BaseRelocationTableDirectory;
    Check(relocDir.RelativeVirtualAddress != 0 && relocDir.Size > 0, "Expected .reloc directory in VRage.Physics.Native.dll");

    int offset = relocDir.RelativeVirtualAddress;
    int end = offset + relocDir.Size;
    while (offset + 8 <= end)
    {
        uint pageRva = *(uint*)(baseAddr + offset);
        uint blockSize = *(uint*)(baseAddr + offset + 4);
        if (blockSize < 8) break;
        int entryCount = (int)(blockSize - 8) / 2;
        for (int i = 0; i < entryCount; i++)
        {
            ushort entry = *(ushort*)(baseAddr + offset + 8 + i * 2);
            int relocType = entry >> 12;
            int pageOffset = entry & 0xFFF;
            if (relocType == 10) // IMAGE_REL_BASED_DIR64
            {
                *(long*)(baseAddr + (int)pageRva + pageOffset) += relocDelta;
            }
            else if (relocType == 3) // IMAGE_REL_BASED_HIGHLOW
            {
                *(int*)(baseAddr + (int)pageRva + pageOffset) += (int)relocDelta;
            }
        }
        offset += (int)blockSize;
    }
}

var verifyMethod = havokMtType.GetMethod("VerifyModuleAndSignatures", All)!;
bool InvokeVerify(out string reason)
{
    object?[] verifyArgs = { baseAddr, null };
    bool ok = (bool)verifyMethod.Invoke(null, verifyArgs)!;
    reason = (string)(verifyArgs[1] ?? "");
    return ok;
}

// Before runtime init, RvaHkGlobalAllocPtr (0x957B20) in .data is 0 on disk -> must fail with null allocator reason
Check(!InvokeVerify(out string preInitReason) && preInitReason.Contains("allocator", StringComparison.OrdinalIgnoreCase),
    "Expected null allocator check before runtime init, got: " + preInitReason);

const int RvaHkGlobalAllocPtr = 0x957B20;
const int RvaHkSignalSlotCall = 0x0204C0;
const int RvaVtSigBodies = 0x807D20;
const int RvaVtBreakHandler = 0x808210;
const int RvaAllocateWorldSimTypeByte = 0x0AF898;

unsafe
{
    *(nint*)(baseAddr + RvaHkGlobalAllocPtr) = 1;
}

Check(InvokeVerify(out string verifiedReason) && verifiedReason == "",
    "VerifyModuleAndSignatures failed on real VRage.Physics.Native.dll: " + verifiedReason);
Console.WriteLine("[PASS] 1a. VerifyModuleAndSignatures succeeded on relocated VRage.Physics.Native.dll");

unsafe
{
    byte* sigBytePtr = (byte*)(baseAddr + RvaHkSignalSlotCall);
    byte savedByte = *sigBytePtr;
    *sigBytePtr = (byte)(savedByte ^ 0xFF);
    Check(!InvokeVerify(out string badSigReason) && badSigReason.Contains("hkSignalSlot::call", StringComparison.Ordinal),
        "Expected hkSignalSlot::call mismatch, got: " + badSigReason);
    *sigBytePtr = savedByte;

    nint* sigBodiesSlot3 = (nint*)(baseAddr + RvaVtSigBodies + 3 * 8);
    nint savedBodies = *sigBodiesSlot3;
    *sigBodiesSlot3 = 0;
    Check(!InvokeVerify(out string badBodiesReason) && badBodiesReason.Contains("BodiesSignal[3]", StringComparison.Ordinal),
        "Expected BodiesSignal[3] mismatch, got: " + badBodiesReason);
    *sigBodiesSlot3 = savedBodies;

    nint* breakSlot14 = (nint*)(baseAddr + RvaVtBreakHandler + 14 * 8);
    nint savedBreak14 = *breakSlot14;
    *breakSlot14 = 0;
    Check(!InvokeVerify(out string badBreakReason) && badBreakReason.Contains("HkBreakHandlerModifier[14]", StringComparison.Ordinal),
        "Expected HkBreakHandlerModifier[14] mismatch, got: " + badBreakReason);
    *breakSlot14 = savedBreak14;

    byte* allocBytePtr = (byte*)(baseAddr + RvaAllocateWorldSimTypeByte);
    byte savedAllocByte = *allocBytePtr;
    *allocBytePtr = 1;
    Check(!InvokeVerify(out string badAllocReason) && badAllocReason.Contains("AllocateWorld", StringComparison.Ordinal),
        "Expected AllocateWorld mismatch, got: " + badAllocReason);
    *allocBytePtr = savedAllocByte;
}

Check(InvokeVerify(out string restoredReason) && restoredReason == "",
    "VerifyModuleAndSignatures did not recover after restoring mutated bytes: " + restoredReason);
Console.WriteLine("[PASS] 1b. Negative signature and vtable checks rejected all mutations");

// 2. Real Harmony patch installation against VRage.Physics.dll
var harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony", throwOnError: true)!;
const string harmonyId = "se2online.havok.checks";
object harmony = Activator.CreateInstance(harmonyType, harmonyId)!;
var getPatchInfo = harmonyType.GetMethod("GetPatchInfo", BindingFlags.Public | BindingFlags.Static)!;

havokMtType.GetMethod("Install", All)!.Invoke(null, new[] { harmony });
try
{
    var engineType = physicsAsm.GetType("Keen.VRage.Physics.Havok.HavokPhysicsEngineComponent", throwOnError: true)!;
    var sessionType = physicsAsm.GetType("Keen.VRage.Physics.Havok.HavokSessionComponent", throwOnError: true)!;
    var worldHelperType = physicsAsm.GetType("Keen.VRage.Physics.Havok.WorldManager.HavokWorldHelper", throwOnError: true)!;

    void CheckPatch(MethodBase? target, bool expectPrefix, bool expectPostfix, bool expectFinalizer, string label)
    {
        Check(target != null, "Missing target method: " + label);
        object? patches = getPatchInfo.Invoke(null, new object[] { target! });
        Check(patches != null, "No Harmony PatchInfo attached to " + label);
        Type pt = patches!.GetType();
        int CountOwned(string fieldName)
        {
            var items = (System.Collections.IEnumerable)pt.GetField(fieldName)!.GetValue(patches)!;
            int n = 0;
            foreach (object item in items)
            {
                if ((string?)item.GetType().GetField("owner")?.GetValue(item) == harmonyId) n++;
            }
            return n;
        }
        int preCount = CountOwned("Prefixes");
        int postCount = CountOwned("Postfixes");
        int finCount = CountOwned("Finalizers");
        Check((preCount > 0) == expectPrefix, $"{label} Prefix presence mismatch (expected {expectPrefix}, got {preCount})");
        Check((postCount > 0) == expectPostfix, $"{label} Postfix presence mismatch (expected {expectPostfix}, got {postCount})");
        Check((finCount > 0) == expectFinalizer, $"{label} Finalizer presence mismatch (expected {expectFinalizer}, got {finCount})");
    }

    var engineBuilderType = physicsAsm.GetType("Keen.VRage.Physics.Havok.HavokPhysicsEngineComponentObjectBuilder", throwOnError: true)!;
    var sessionBuilderType = physicsAsm.GetType("Keen.VRage.Physics.Havok.HavokSessionObjectBuilder", throwOnError: true)!;

    CheckPatch(engineType.GetMethod("Init", All, null, new[] { engineBuilderType }, null), false, true, false, "HavokPhysicsEngineComponent.Init");
    CheckPatch(engineType.GetMethod("Destroy", All), true, false, false, "HavokPhysicsEngineComponent.Destroy");
    CheckPatch(sessionType.GetMethod("Init", All, null, new[] { sessionBuilderType }, null), true, false, false, "HavokSessionComponent.Init");
    CheckPatch(sessionType.GetMethod("Destruct", All), false, true, false, "HavokSessionComponent.Destruct");
    CheckPatch(sessionType.GetMethod("OnContact", All), true, false, true, "HavokSessionComponent.OnContact");
    CheckPatch(worldHelperType.GetMethod("AllocateWorld", All), true, false, true, "HavokWorldHelper.AllocateWorld");
    CheckPatch(worldHelperType.GetMethod("ReleaseWorld", All), true, false, true, "HavokWorldHelper.ReleaseWorld");
}
finally
{
    harmonyType.GetMethod("UnpatchAll", new[] { typeof(string) })!.Invoke(harmony, new object?[] { harmonyId });
}
Console.WriteLine("[PASS] 2. Harmony Install attached all 7 patches cleanly on real VRage.Physics.dll");

// 3. Unit tests for ResolveTotalThreads low-RAM / low-commit guard
var resolveThreadsMethod = havokMtType.GetMethods(All)
    .Single(m => m.Name == "ResolveTotalThreads" && m.GetParameters().Length == 7);

int InvokeResolveThreads(int configured, int cpus, ulong physGiB, ulong commitGiB, bool headless, bool explicitOverride, out string reason)
{
    object?[] argsArr = { configured, cpus, physGiB << 30, commitGiB << 30, headless, explicitOverride, null };
    int res = (int)resolveThreadsMethod.Invoke(null, argsArr)!;
    reason = (string)(argsArr[6] ?? "");
    return res;
}

Check(InvokeResolveThreads(0, 16, 32, 20, false, false, out string r1) == 8 && r1 == "",
    "32 GiB RAM / 20 GiB commit should allow 8 threads");
Check(InvokeResolveThreads(0, 16, 16, 10, false, false, out string r2) == 4 && r2 != "",
    "16 GiB RAM / 10 GiB commit client should cap to 4 threads with reason");
Check(InvokeResolveThreads(0, 16, 16, 3, false, false, out string r3) == 1 && r3 != "",
    "16 GiB RAM / 3 GiB commit client should disable MT with reason");
Check(InvokeResolveThreads(0, 16, 12, 10, false, false, out string r4) == 1 && r4 != "",
    "12 GiB RAM client should disable MT with reason");
Check(InvokeResolveThreads(0, 16, 16, 3, false, true, out string r5) == 8 && r5 == "",
    "explicitOverride should bypass memory cap");
Check(InvokeResolveThreads(6, 16, 12, 2, false, false, out string r6) == 6 && r6 == "",
    "explicit configuredThreads=6 should bypass auto memory cap");
Check(InvokeResolveThreads(0, 16, 16, 10, true, false, out string r7) == 8 && r7 == "",
    "headless server with 16 GiB RAM / 10 GiB commit should allow 8 threads");
Check(InvokeResolveThreads(0, 16, 16, 1, true, false, out string r8) == 4 && r8 != "",
    "headless server with 1 GiB free commit should cap to 4 threads with reason");
Check(InvokeResolveThreads(0, 6, 16, 10, false, false, out string r9) == 3 && r9 == "",
    "6-CPU 16 GiB client with auto=3 should stay 3 with empty reason");

var resolvePublicMethod = havokMtType.GetMethod("ResolveTotalThreads", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(int) }, null)!;
int hostThreads = (int)resolvePublicMethod.Invoke(null, new object[] { 0 })!;
Check(hostThreads >= 1 && hostThreads <= 12, "Public ResolveTotalThreads(0) returned out-of-range value: " + hostThreads);

Console.WriteLine($"[PASS] 3. ResolveTotalThreads memory guard unit tests passed (10/10; live host auto={hostThreads})");
Console.WriteLine("ALL HAVOK MULTITHREADING CHECKS PASSED.");
