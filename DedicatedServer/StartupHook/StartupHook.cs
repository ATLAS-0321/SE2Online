using System;
using System.Runtime.InteropServices;

// .NET runs this before the game's Main when the runner sets DOTNET_STARTUP_HOOKS (Windows dedicated server only).
// SE2 creates the named mutex "SpaceEngineers2" at startup with the default DACL. Servers run as services under
// different Windows accounts share session 0's namespace, so the second account got "Access denied" on the first one's
// mutex and exited. Creating the mutex first with an open DACL lets every account open it; the runner passes
// -allowMultiple, so the game carries on when it finds it already exists. A Harmony patch of the
// SingleProgramInstance constructor did not work: VRage.Platform.Windows is ReadyToRun and the call is precompiled.
internal static class StartupHook
{
    private const string Name = "SpaceEngineers2";
    private static IntPtr _mutex;

    public static void Initialize()
    {
        try { CrashReporterGuard.Install(); }
        catch (Exception e) { Console.Error.WriteLine("Y51_SE2Online startup hook: crash reporter guard not installed: " + e.Message); }
        // Preferred: this server never opens the shared name, so a server of another account that still holds it with
        // default permissions (an older SE2 Online build on the same machine) cannot block it.
        try { if (MutexRename.Install()) return; }
        catch (Exception e) { Console.Error.WriteLine("Y51_SE2Online startup hook: mutex rename not installed: " + e.Message); }
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW("D:(A;;GA;;;WD)", 1, out IntPtr descriptor, IntPtr.Zero))
        {
            Fail(Marshal.GetLastWin32Error());
            return;
        }
        var attributes = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor };
        // Kept open for the life of the process so the open DACL outlives any one server.
        _mutex = CreateMutexW(ref attributes, false, Name);
        if (_mutex == IntPtr.Zero) Fail(Marshal.GetLastWin32Error());
        LocalFree(descriptor);
    }

    private static void Fail(int error) => Console.Error.WriteLine(error == 5
        ? $"Y51_SE2Online startup hook: the \"{Name}\" mutex belongs to a server of another Windows account that runs an older version; update and restart that server first."
        : $"Y51_SE2Online startup hook: could not create the \"{Name}\" mutex (Win32 error {error}).");

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr Descriptor;
        public int InheritHandle;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateMutexW(ref SecurityAttributes attributes, bool initialOwner, string name);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, int revision, out IntPtr descriptor, IntPtr size);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}

// The crash reporter's Wine check P/Invokes VRage.Platform.Windows.Native.dll, which imports kernel32!SetThreadDescription
// (Windows 10 1607 / Server 2016 and newer). On older Windows the DLL fails to load (0x8007007F) inside the engine build and
// the server never starts. The check only labels crash reports, so a load failure now means "not a virtual process".
// IsVirtualProcess is reached through ICrashReporter from VRage.Core, so the ReadyToRun inlining that defeated the
// SingleProgramInstance patch does not apply here.
internal static class CrashReporterGuard
{
    private const string Target = "VRage.Platform.Windows";
    private static bool _patched;

    public static void Install()
    {
        string dir = System.IO.Path.GetDirectoryName(typeof(CrashReporterGuard).Assembly.Location);
        System.Runtime.Loader.AssemblyLoadContext.Default.Resolving += (context, name) =>
            name.Name == "0Harmony" && System.IO.File.Exists(System.IO.Path.Combine(dir, "0Harmony.dll")) ? context.LoadFromAssemblyPath(System.IO.Path.Combine(dir, "0Harmony.dll")) : null;
        AppDomain.CurrentDomain.AssemblyLoad += (_, e) => { if (e.LoadedAssembly.GetName().Name == Target) TryPatch(e.LoadedAssembly); };
        foreach (var loaded in AppDomain.CurrentDomain.GetAssemblies())
            if (loaded.GetName().Name == Target) TryPatch(loaded);
    }

    private static void TryPatch(System.Reflection.Assembly assembly)
    {
        if (_patched) return;
        _patched = true;
        try { Patch(assembly); }
        catch (Exception e) { Console.Error.WriteLine("Y51_SE2Online startup hook: crash reporter guard not installed: " + e.Message); }
        try { InputSkip.Patch(assembly); }
        catch (Exception e) { Console.Error.WriteLine("Y51_SE2Online startup hook: input skip not installed: " + e.Message); }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void Patch(System.Reflection.Assembly assembly)
    {
        var type = assembly.GetType("Keen.VRage.Platform.Windows.CrashReporting.CrashReporter", throwOnError: true);
        var method = type.GetMethod("IsVirtualProcess", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            ?? throw new MissingMethodException(type.FullName, "IsVirtualProcess");
        new HarmonyLib.Harmony("y51.se2online.startuphook.crash").Patch(method, finalizer: new HarmonyLib.HarmonyMethod(typeof(CrashReporterGuard), nameof(VirtualFinalizer)));
    }

    private static Exception VirtualFinalizer(Exception __exception, ref bool __result)
    {
        if (__exception is not (DllNotFoundException or EntryPointNotFoundException)) return __exception;
        __result = false;
        Console.Error.WriteLine("Y51_SE2Online startup hook: the game's Wine check could not load its native library on this Windows version (" + __exception.Message + "); continuing without it.");
        return null;
    }
}

// The game opens its single-instance mutex with new Mutex(true, "SpaceEngineers2", out _) from VRage.Platform.Windows. That
// call crosses into System.Private.CoreLib, so ReadyToRun cannot inline it the way it inlined SingleProgramInstance's
// constructor; patching the Mutex constructor gives every server process its own name.
internal static class MutexRename
{
    public static bool Install()
    {
        var ctor = typeof(System.Threading.Mutex).GetConstructor(new[] { typeof(bool), typeof(string), typeof(bool).MakeByRefType() });
        if (ctor == null) return false;
        Patch(ctor);
        return true;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void Patch(System.Reflection.ConstructorInfo ctor)
        => new HarmonyLib.Harmony("y51.se2online.startuphook.mutex").Patch(ctor, prefix: new HarmonyLib.HarmonyMethod(typeof(MutexRename), nameof(RenamePrefix)));

    private static void RenamePrefix(ref string __1)
    {
        if (__1 == "SpaceEngineers2") __1 += ".y51." + Environment.ProcessId;
    }
}

// WinInputEngineComponent.Init creates a DirectInput object, which fails with E_FAIL when the
// process has no interactive desktop (service, non-interactive task, session 0, disconnected
// RDP) and aborts engine creation. A server reads no keyboard or mouse, so this replaces Init
// with the same setup minus DirectInput: the InputApi singleton exists (Update/Destroy assert it)
// but never polls devices, and DestroyInputApi already handles a null DirectInput. Init is called
// from VRage.DCS (EntityAllocator), so ReadyToRun cannot have inlined it.
internal static class InputSkip
{
    private const string Ns = "Keen.VRage.Platform.Windows.";
    private static System.Reflection.FieldInfo _clear = null!, _classes = null!, _windows = null!, _singleton = null!, _pollGuard = null!;
    private static object _pollGuardValue = null!;
    private static System.Reflection.ConstructorInfo _api = null!, _mouse = null!, _keyboard = null!;
    private static Type _callback = null!;
    private static System.Reflection.MethodInfo _onChanged = null!;
    private static object _mouseKey = null!, _keyboardKey = null!;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public static void Patch(System.Reflection.Assembly assembly)
    {
        const System.Reflection.BindingFlags all = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static;
        Type T(string name) => assembly.GetType(Ns + name, throwOnError: true)!;
        System.Reflection.FieldInfo F(Type t, string name) => t.GetField(name, all) ?? throw new MissingFieldException(t.FullName, name);
        var component = T("EngineComponents.WinInputEngineComponent");
        var inputApi = T("Input.InputAPI.InputApi");
        _callback = inputApi.GetNestedType("OnDeviceConnectionChanged", all) ?? throw new TypeLoadException("OnDeviceConnectionChanged");
        _onChanged = component.GetMethod("OnDeviceConnectionChanged", all) ?? throw new MissingMethodException(component.FullName, "OnDeviceConnectionChanged");
        _clear = F(component, "ClearInputOnFocusLost");
        _classes = F(component, "_deviceClasses");
        var genericClass = _classes.FieldType.GetGenericArguments()[0];
        _windows = F(component, "_winWindows");
        _singleton = F(inputApi, "_singleton");
        _pollGuard = inputApi.GetField("_polling", all) ?? F(inputApi, "_lastDevicePoll");
        // 4.1.1.97 checks for an in-flight poll before handling device-change notifications.
        _pollGuardValue = _pollGuard.FieldType == typeof(int) ? (object)1 : long.MaxValue;
        _api = inputApi.GetConstructor(all, new[] { _callback }) ?? throw new MissingMethodException(inputApi.FullName, ".ctor");
        var ctorArgs = new[] { component, _windows.FieldType };
        _mouse = T("Input.MouseDeviceClass").GetConstructor(all, ctorArgs) ?? throw new MissingMethodException("MouseDeviceClass", ".ctor");
        _keyboard = T("Input.KeyboardDeviceClass").GetConstructor(all, ctorArgs) ?? throw new MissingMethodException("KeyboardDeviceClass", ".ctor");
        _mouseKey = Enum.Parse(genericClass, "Mouse");
        _keyboardKey = Enum.Parse(genericClass, "Keyboard");
        var init = component.GetMethod("Init", all, new[] { assembly.GetType(Ns + "EngineComponents.InputObjectBuilder", throwOnError: true)! })
            ?? throw new MissingMethodException(component.FullName, "Init");
        new HarmonyLib.Harmony("y51.se2online.startuphook.input").Patch(init, prefix: new HarmonyLib.HarmonyMethod(typeof(InputSkip), nameof(InitPrefix)));
    }

    private static bool InitPrefix(object __instance, object ob)
    {
        _clear.SetValue(__instance, ob.GetType().GetProperty("ClearInputOnFocusLost")!.GetValue(ob));
        var api = _api.Invoke(new object[] { Delegate.CreateDelegate(_callback, __instance, _onChanged) });
        _pollGuard.SetValue(api, _pollGuardValue);
        _singleton.SetValue(null, api);
        var classes = (System.Collections.IDictionary)_classes.GetValue(__instance)!;
        var windows = _windows.GetValue(__instance);
        classes.Add(_mouseKey, _mouse.Invoke(new[] { __instance, windows }));
        classes.Add(_keyboardKey, _keyboard.Invoke(new[] { __instance, windows }));
        Console.WriteLine("Y51_SE2Online startup hook: keyboard and mouse input skipped (dedicated server).");
        return false;
    }
}
