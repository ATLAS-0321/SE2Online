using System.Collections;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

if (args.Length != 2)
    throw new ArgumentException("Usage: ExitTeardownChecks <Game2 directory> <Y51_SE2Online.dll>");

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

const BindingFlags AnyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
const BindingFlags AnyStat = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

var pluginAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(pluginPath);

// 1. Verify NetSession.Stop joins a still-running thread even after a prior non-blocking Stop(..., 0).
{
    var netSessionType = pluginAsm.GetType("Y51_SE2Online.NetHost.NetSession", true)!;
    var mpOptionsType = pluginAsm.GetType("Y51_SE2Online.Core.MpOptions", true)!;
    var gameLogType = pluginAsm.GetType("Y51_SE2Online.GameLog", true)!;

    // Verify Wine helper resolves cleanly without throwing.
    bool isWine = (bool)netSessionType.GetProperty("IsWine", AnyStat)!.GetValue(null)!;
    Check(!OperatingSystem.IsLinux() || !isWine, "IsWine must be false on native Linux");

    object opts = Activator.CreateInstance(mpOptionsType)!;
    // Configure NeedsSteam = true so the net thread parks inside WaitForSteam() until Stop() sets _steamReady,
    // then hold _steamReady briefly on a custom test thread to prove Stop(timeout > 0) joins after Stop(timeout: 0).
    foreach (var prop in mpOptionsType.GetProperties(AnyInst))
    {
        if (prop.Name == "Host" && prop.CanWrite) prop.SetValue(opts, false);
        if (prop.Name == "Join" && prop.CanWrite) prop.SetValue(opts, false);
    }

    object log = gameLogType.GetField("Instance", AnyStat)!.GetValue(null)!;
    var ctor = netSessionType.GetConstructors(AnyInst).Single();
    object session = ctor.Invoke(new[] { opts, log, "0.18.25-test", "4.1.1.97" });

    var stopMethod = netSessionType.GetMethod("Stop", AnyInst, new[] { typeof(string), typeof(int) })!;
    var stopSignaledField = netSessionType.GetField("_stopSignaled", AnyInst)!;
    var stopReasonField = netSessionType.GetField("_stopReason", AnyInst)!;
    var threadField = netSessionType.GetField("_thread", AnyInst)!;

    // Replace _thread with a controlled background thread that sleeps 180 ms after _stopSignaled flips to 1.
    var gate = new ManualResetEventSlim(false);
    var slowExitThread = new Thread(() =>
    {
        gate.Wait(2000);
        Thread.Sleep(180);
    })
    {
        IsBackground = true,
        Name = "Y51_SE2Online-Net-Test"
    };
    threadField.SetValue(session, slowExitThread);
    slowExitThread.Start();

    // First call: non-blocking Stop(..., 0) signals stop reason once, thread stays alive.
    stopMethod.Invoke(session, new object[] { "async world exit", 0 });
    gate.Set();
    Check((int)stopSignaledField.GetValue(session)! == 1, "_stopSignaled must flip to 1 on first Stop");
    Check((string)stopReasonField.GetValue(session)! == "async world exit", "Initial stop reason must be preserved");
    Check(slowExitThread.IsAlive, "Test net thread should still be alive immediately after Stop(..., 0)");

    // Second call: blocking Stop("game exiting", 3000) during exit teardown MUST wait for the thread to finish.
    var sw = Stopwatch.StartNew();
    stopMethod.Invoke(session, new object[] { "game exiting", 3000 });
    sw.Stop();
    Check(!slowExitThread.IsAlive, "Blocking Stop(..., 3000) must join the net thread even after a prior Stop(..., 0)");
    Check((string)stopReasonField.GetValue(session)! == "async world exit", "First stop reason must remain intact");
    Console.WriteLine($"[PASS] NetSession.Stop joined background net thread in {sw.ElapsedMilliseconds} ms after prior non-blocking Stop.");
}

// 2. Verify VoiceChat.LeaveSession() and VoiceChat.Shutdown() detach FMOD PCM read callbacks, drain queues, and block post-exit frames.
{
    var voiceType = pluginAsm.GetType("Y51_SE2Online.SyncEngine.VoiceChat", true)!;
    var speakerType = voiceType.GetNestedType("Speaker", BindingFlags.NonPublic)!;
    var vec3Type = pluginAsm.GetType("Y51_SE2Online.Sync.Vec3D", true)!;
    var voiceMsgType = pluginAsm.GetType("Y51_SE2Online.Sync.VoiceMessage", true)!;

    var speakersDict = (IDictionary)voiceType.GetField("Speakers", AnyStat)!.GetValue(null)!;
    var bySoundDict = (IDictionary)voiceType.GetField("BySound", AnyStat)!.GetValue(null)!;
    var inbox = voiceType.GetField("Inbox", AnyStat)!.GetValue(null)!;
    var inboxCountProp = inbox.GetType().GetProperty("Count")!;
    var inboxEnqueue = inbox.GetType().GetMethod("Enqueue")!;
    var readMethod = voiceType.GetMethod("Read", AnyStat)!;
    var leaveMethod = voiceType.GetMethod("LeaveSession", AnyStat)!;
    var shutdownMethod = voiceType.GetMethod("Shutdown", AnyStat)!;
    var stoppedField = voiceType.GetField("_stopped", AnyStat)!;
    var talkingProp = voiceType.GetProperty("Talking", AnyStat)!;

    // Stage an active Speaker bound to fake FMOD sound handle 0x1234 with non-zero PCM samples.
    object speaker = Activator.CreateInstance(speakerType, new object[] { 64 })!;
    short[] ring = (short[])speakerType.GetField("Ring", AnyInst)!.GetValue(speaker)!;
    for (int i = 0; i < 16; i++) ring[i] = (short)(1000 + i);
    speakerType.GetField("Count", AnyInst)!.SetValue(speaker, 16);
    speakerType.GetField("Started", AnyInst)!.SetValue(speaker, true);

    var soundField = speakerType.GetField("Sound", AnyInst)!;
    object boxedSound = Activator.CreateInstance(soundField.FieldType)!;
    soundField.FieldType.GetField("handle", AnyInst)!.SetValue(boxedSound, (nint)0x1234);
    soundField.SetValue(speaker, boxedSound);

    speakersDict[(ushort)7] = speaker;
    bySoundDict[(nint)0x1234] = speaker;
    talkingProp.SetValue(null, new[] { "TestSpeaker" });

    object vec = Activator.CreateInstance(vec3Type, new object[] { 1.0, 2.0, 3.0 })!;
    object item = Activator.CreateInstance(typeof(ValueTuple<,,>).MakeGenericType(typeof(ushort), vec3Type, typeof(byte[])),
        new object[] { (ushort)7, vec, new byte[] { 1, 2, 3 } })!;
    inboxEnqueue.Invoke(inbox, new[] { item });

    // Simulate FMOD stream thread reading 8 samples (16 bytes) while active: must receive non-zero PCM samples.
    nint pcmBuf = Marshal.AllocHGlobal(32);
    try
    {
        for (int i = 0; i < 32; i++) Marshal.WriteByte(pcmBuf, i, 0x7F);
        readMethod.Invoke(null, new object[] { (nint)0x1234, pcmBuf, 16u });
        short firstSample = Marshal.ReadInt16(pcmBuf, 0);
        Check(firstSample == 1000, $"Expected active PCM sample 1000 before LeaveSession, got {firstSample}");

        // LeaveSession() (called by MpMenu.WorldExitPrefix) must detach BySound, clear Speakers/Inbox/Talking, and leave _stopped == false.
        leaveMethod.Invoke(null, null);
        Check(speakersDict.Count == 0, "Speakers must be empty after LeaveSession");
        Check(bySoundDict.Count == 0, "BySound callback map must be empty after LeaveSession");
        Check((int)inboxCountProp.GetValue(inbox)! == 0, "Inbox must be drained after LeaveSession");
        Check(((IReadOnlyList<string>)talkingProp.GetValue(null)!).Count == 0, "Talking list must be cleared after LeaveSession");
        Check(!(bool)stoppedField.GetValue(null)!, "LeaveSession must keep VoiceChat available for subsequent worlds");

        // Any trailing FMOD mixer callback after LeaveSession must safely write silence (zeros).
        for (int i = 0; i < 16; i++) Marshal.WriteByte(pcmBuf, i, 0x55);
        readMethod.Invoke(null, new object[] { (nint)0x1234, pcmBuf, 16u });
        for (int i = 0; i < 16; i++)
            Check(Marshal.ReadByte(pcmBuf, i) == 0, $"Expected silence byte 0 at offset {i} after LeaveSession");

        // Shutdown() (called by ApplicationExitPrefix, SteamShutdownPrefix, MpPlugin.Dispose) must permanently stop VoiceChat.
        speakersDict[(ushort)9] = speaker;
        bySoundDict[(nint)0x1234] = speaker;
        inboxEnqueue.Invoke(inbox, new[] { item });
        shutdownMethod.Invoke(null, null);
        Check((bool)stoppedField.GetValue(null)!, "Shutdown must mark VoiceChat permanently stopped");
        Check(speakersDict.Count == 0 && bySoundDict.Count == 0, "Shutdown must clear all remaining speakers and sound handles");
        Check((int)inboxCountProp.GetValue(inbox)! == 0, "Shutdown must drain Inbox");

        // Also verify MpMenu.WorldExitPrefix and MpMenu.ApplicationExitPrefix wire VoiceChat + NetSession teardown end-to-end.
        var mpMenuType = pluginAsm.GetType("Y51_SE2Online.SyncEngine.MpMenu", true)!;
        var worldExitPrefix = mpMenuType.GetMethod("WorldExitPrefix", AnyStat)!;
        var appExitPrefix = mpMenuType.GetMethod("ApplicationExitPrefix", AnyStat)!;

        stoppedField.SetValue(null, false);
        speakersDict[(ushort)11] = speaker;
        bySoundDict[(nint)0x1234] = speaker;
        worldExitPrefix.Invoke(null, null);
        Check(speakersDict.Count == 0 && bySoundDict.Count == 0, "MpMenu.WorldExitPrefix must invoke VoiceChat.LeaveSession");
        Check(!(bool)stoppedField.GetValue(null)!, "MpMenu.WorldExitPrefix must not mark VoiceChat permanently stopped");

        speakersDict[(ushort)12] = speaker;
        bySoundDict[(nint)0x1234] = speaker;
        appExitPrefix.Invoke(null, null);
        Check(speakersDict.Count == 0 && bySoundDict.Count == 0, "MpMenu.ApplicationExitPrefix must invoke VoiceChat.Shutdown");
        Check((bool)stoppedField.GetValue(null)!, "MpMenu.ApplicationExitPrefix must permanently stop VoiceChat");
    }
    finally
    {
        Marshal.FreeHGlobal(pcmBuf);
    }
    Console.WriteLine("[PASS] VoiceChat.LeaveSession, VoiceChat.Shutdown, MpMenu.WorldExitPrefix, and MpMenu.ApplicationExitPrefix verified.");
}

Console.WriteLine("ALL EXIT TEARDOWN CHECKS PASSED");
