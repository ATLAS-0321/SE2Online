using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json.Nodes;

if (args.Length != 2)
{
	throw new ArgumentException("Usage: CrashReportRedirectChecks <Game2 directory> <Y51_SE2Online.dll>");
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
var clientAsm = Assembly.Load("Game2.Client");
var runtimeAssemblies = new[] { libraryAsm, dcsAsm, coreAsm, clientAsm };
var pluginAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(pluginPath);

var metadataMgrType = libraryAsm.GetType("Keen.VRage.Library.Reflection.MetadataManager", throwOnError: true)!;
var singletonGeneric = libraryAsm.GetType("Keen.VRage.Library.Utils.Singleton`1", throwOnError: true)!;
object GetSingleton(Type t) => singletonGeneric.MakeGenericType(t).GetProperty("Instance")!.GetValue(null)!;

var metadataMgr = GetSingleton(metadataMgrType);
metadataMgrType.GetMethod("PushContext", new[] { typeof(IEnumerable<Assembly>) })!.Invoke(metadataMgr, new object[] { runtimeAssemblies });

const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

var redirectType = pluginAsm.GetType("Y51_SE2Online.CrashReportRedirect", throwOnError: true)!;
var crashHandlerType = coreAsm.GetType("Keen.VRage.Core.Platform.CrashReporting.CrashHandler", throwOnError: true)!;
var crashSetupType = coreAsm.GetType("Keen.VRage.Core.Platform.CrashReporting.CrashReportingSetup", throwOnError: true)!;
var crashOptionsType = coreAsm.GetType("Keen.VRage.Core.Platform.CrashReporting.CrashReportingOptions", throwOnError: true)!;
var platformHttpType = coreAsm.GetType("Keen.VRage.Core.Platform.Http.IPlatformHttp", throwOnError: true)!;
var httpMethodType = platformHttpType.GetNestedType("Method")!;
var diagnosticReporterType = coreAsm.GetType("Keen.VRage.Core.Platform.CrashReporting.DiagnosticReporter", throwOnError: true)!;
var gdprOptionsType = clientAsm.GetType("Keen.Game2.Client.RuntimeSystems.GdprOptions", throwOnError: true)!;
var logManagerType = libraryAsm.GetType("Keen.VRage.Library.Diagnostics.LogManager", throwOnError: true)!;
var logType = libraryAsm.GetType("Keen.VRage.Library.Diagnostics.Log", throwOnError: true)!;

// 1. Verify URL validation & Keen block rules
var isAllowedUrl = redirectType.GetMethod("IsAllowedTargetUrl", All)!;
var resolveUrl = redirectType.GetMethod("ResolveEndpointUrl", All)!;
var endpointOverrideField = redirectType.GetField("EndpointOverride", All)!;

Check((string)redirectType.GetField("DefaultEndpointUrl", All)!.GetValue(null)! == "https://analytics.se2.online/api/v1/crash",
	"DefaultEndpointUrl must point to https://analytics.se2.online/api/v1/crash");
Check(!(bool)isAllowedUrl.Invoke(null, new object?[] { "https://crashlogs-v3-report.keenswh.com/api/Report/PostReport/upload" })!,
	"Keen production crash URL must be blocked");
Check(!(bool)isAllowedUrl.Invoke(null, new object?[] { "https://staging-crashlogs-v3.keenswh.com/api/Report/PostReport/upload" })!,
	"Keen staging crash URL must be blocked");
Check(!(bool)isAllowedUrl.Invoke(null, new object?[] { "http://analytics.se2.online/api/v1/crash" })!,
	"Plain HTTP to external host must be blocked");
Check((bool)isAllowedUrl.Invoke(null, new object?[] { "https://analytics.se2.online/api/v1/crash" })!,
	"HTTPS analytics.se2.online must be allowed");
Check((bool)isAllowedUrl.Invoke(null, new object?[] { "http://127.0.0.1:18999/api/v1/crash" })!,
	"Loopback HTTP must be allowed for local test harness");
Console.WriteLine("[PASS] 1. URL validation & Keen host block rules");

// Start local loopback HTTP receiver
int port;
using (var probe = new TcpListener(IPAddress.Loopback, 0))
{
	probe.Start();
	port = ((IPEndPoint)probe.LocalEndpoint).Port;
}
string loopbackUrl = $"http://127.0.0.1:{port}/api/v1/crash";

var receivedRequests = new ConcurrentQueue<CapturedRequest>();
using var listener = new HttpListener();
listener.Prefixes.Add($"http://127.0.0.1:{port}/");
listener.Start();
using var listenerCts = new CancellationTokenSource();
var acceptLoop = Task.Run(async () =>
{
	while (!listenerCts.IsCancellationRequested)
	{
		HttpListenerContext ctx;
		try { ctx = await listener.GetContextAsync(); }
		catch { break; }

		using var ms = new MemoryStream();
		await ctx.Request.InputStream.CopyToAsync(ms);
		byte[] body = ms.ToArray();
		var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		foreach (string? key in ctx.Request.Headers.AllKeys)
		{
			if (key != null) headers[key] = ctx.Request.Headers[key] ?? string.Empty;
		}
		receivedRequests.Enqueue(new CapturedRequest(
			ctx.Request.HttpMethod,
			ctx.Request.Url?.PathAndQuery ?? string.Empty,
			ctx.Request.ContentType ?? string.Empty,
			headers,
			body));

		byte[] resp = Encoding.UTF8.GetBytes("{\"ok\":true}");
		ctx.Response.StatusCode = 200;
		ctx.Response.ContentType = "application/json";
		await ctx.Response.OutputStream.WriteAsync(resp);
		ctx.Response.Close();
	}
});

string tempRoot = Path.Combine(Path.GetTempPath(), "se2online-crash-redirect-test-" + Guid.NewGuid().ToString("N"));
string tempDir = Path.Combine(tempRoot, "Temp");
string logsDir = Path.Combine(tempDir, "Logs");
string crashDir = Path.Combine(tempDir, "CrashReports");
string dumpsDir = Path.Combine(tempDir, "MiniDumps");
Directory.CreateDirectory(logsDir);
Directory.CreateDirectory(crashDir);
Directory.CreateDirectory(dumpsDir);

try
{
	endpointOverrideField.SetValue(null, loopbackUrl);
	Check((string?)resolveUrl.Invoke(null, null) == loopbackUrl, "EndpointOverride must resolve to loopback listener");

	// Install CrashReportRedirect Harmony patches
	redirectType.GetMethod("Install", All)!.Invoke(null, null);

	var crashHandler = GetSingleton(crashHandlerType);
	crashHandlerType.GetField("_tempDataPath", All)!.SetValue(crashHandler, tempDir);
	crashHandlerType.GetField("_gameID", All)!.SetValue(crashHandler, "SpaceEngineers2");
	crashHandlerType.GetField("_gameVersion", All)!.SetValue(crashHandler, "4.1.1.90");
	crashHandlerType.GetField("_branchName", All)!.SetValue(crashHandler, "default");
	crashHandlerType.GetField("_processCrashReports", All)!.SetValue(crashHandler, true);

	// Build a DispatchProxy spy implementing IPlatformHttp to prove Keen's platform HTTP is never called for crash reports
	var keenSpy = KeenHttpSpy.Create(platformHttpType);
	int restartSpawnerCalls = 0;
	int terminatedExitCode = 0;
	Action restartToReportAction = () => Interlocked.Increment(ref restartSpawnerCalls);
	Action<int> terminationCallback = code => Interlocked.Exchange(ref terminatedExitCode, code);

	// Test InitializePrefix + InitializePostfix indirectly via wrapping and verifying _restartToReport cleared
	object?[] initPrefixArgs = new object?[] { keenSpy.Proxy, restartToReportAction };
	redirectType.GetMethod("InitializePrefix", All)!.Invoke(null, initPrefixArgs);
	Check(initPrefixArgs[0] != null && initPrefixArgs[0]!.GetType().Name == "Se2OnlineCrashHttp",
		"InitializePrefix must wrap IPlatformHttp in Se2OnlineCrashHttp");
	Check(initPrefixArgs[1] == null,
		"InitializePrefix must null out restartToReport so vanilla child process never spawns");

	crashHandlerType.GetField("_platformHttp", All)!.SetValue(crashHandler, initPrefixArgs[0]);
	crashHandlerType.GetField("_restartToReport", All)!.SetValue(crashHandler, restartToReportAction);
	redirectType.GetMethod("InitializePostfix", All)!.Invoke(null, new[] { crashHandler });
	Check(crashHandlerType.GetField("_restartToReport", All)!.GetValue(crashHandler) == null,
		"InitializePostfix must force _restartToReport = null even after EnableCrashReportingOverride");
	crashHandlerType.GetField("_terminationCallback", All)!.SetValue(crashHandler, terminationCallback);
	Console.WriteLine("[PASS] 2. CrashHandler.Initialize prefix/postfix wrapping & RestartToReport suppression");

	// 3. Test real in-session crash serialization + RestartToReport in-process upload + cleanup
	var logMgr = GetSingleton(logManagerType);
	logManagerType.GetMethod("Initialize", new[] { typeof(string), typeof(string), typeof(bool) })!
		.Invoke(logMgr, new object[] { "SpaceEngineers2", "4.1.1.90", false });
	string logId = (string)logManagerType.GetProperty("LogIdentifier")!.GetValue(logMgr)!;

	string mainLogName = $"SpaceEngineers2_{logId}.log";
	string mainLogPath = Path.Combine(logsDir, mainLogName);
	string siblingLogPath = Path.Combine(logsDir, $"SpaceEngineers2_{logId}_Render12.log");
	File.WriteAllText(mainLogPath,
		"2026-12-11 01:35:00.100 - Main Thread ->  Y51_SE2Online 0.18.19 loaded from memory as Y51_SE2Online\n" +
		"2026-12-11 01:35:01.000 - Main Thread ->  [Crash Handler] : [Analytics IDs] : 11111111-2222-3333-4444-555555555555 66666666-7777-8888-9999-aaaaaaaaaaaa\n" +
		"2026-12-11 01:35:05.000 - Main Thread ->  Exception occurred: System.NullReferenceException: Simulated test crash\n");
	File.WriteAllText(siblingLogPath, "Render12 diagnostic log line\n");
	string fakeDumpPath = Path.Combine(dumpsDir, $"CrashReport_{logId}.dmp");
	File.WriteAllBytes(fakeDumpPath, Encoding.ASCII.GetBytes("MDMP_FAKE_MINIDUMP_PAYLOAD"));

	var defaultLogProp = logType.GetProperty("Default", All);
	var defaultLogField = logType.GetField("_default", All) ?? logType.GetField("<Default>k__BackingField", All);
	var virtualLog = logManagerType.GetMethod("CreateVirtualLog", Type.EmptyTypes)!.Invoke(logMgr, null)!;
	logType.GetField("_filepath", All)?.SetValue(virtualLog, mainLogPath);
	logType.GetField("<FileName>k__BackingField", All)?.SetValue(virtualLog, mainLogName);
	if (defaultLogProp?.CanWrite == true) defaultLogProp.SetValue(null, virtualLog);
	else defaultLogField?.SetValue(null, virtualLog);

	// Mark _disposed = true so SerializeCrashData writes directly to CrashReportsPath without needing TempStorageManager
	crashHandlerType.GetField("_disposed", All)!.SetValue(crashHandler, true);

	Exception simulatedEx;
	try { throw new NullReferenceException("Simulated SE2 Online client crash"); }
	catch (Exception caught) { simulatedEx = caught; }

	// Pre-populate CollectedCrash via PreparePreCrash + SerializeCrashData (same methods PrepareCrashFiles calls)
	var prepareCrashData = crashHandlerType.GetMethod("PrepareCrashData", All)!;
	var serializeCrashData = crashHandlerType.GetMethod("SerializeCrashData", All)!;
	object collected = prepareCrashData.Invoke(crashHandler, new object?[] { simulatedEx, Path.GetFileName(fakeDumpPath) })!;
	// Point ProcessFiles at our real fake dump path
	if (collected.GetType().GetField("ProcessFiles", All)?.GetValue(collected) is List<string> procFiles)
	{
		procFiles.Clear();
		procFiles.Add(fakeDumpPath);
	}
	collected.GetType().GetField("MainLogName", All)!.SetValue(collected, mainLogName);
	serializeCrashData.Invoke(crashHandler, new object[] { $"CrashReport_{logId}", collected });

	Check(File.Exists(Path.Combine(crashDir, $"CrashReport_{logId}.vrg-crash")),
		".vrg-crash file must exist before RestartToReport");

	// Invoke real CrashHandler.RestartToReport() (which triggers our Harmony RestartToReportPrefix!)
	crashHandlerType.GetMethod("RestartToReport", All)!.Invoke(crashHandler, null);

	Check(keenSpy.CrashCalls == 0, "Keen IPlatformHttp must receive 0 crash report calls");
	Check(restartSpawnerCalls == 0, "Vanilla RestartToReport process spawner must receive 0 calls");
	Check(terminatedExitCode == -1, "CrashHandler terminationCallback(-1) must run after in-process flush");
	Check(!Directory.EnumerateFiles(crashDir, "*.vrg-crash").Any(),
		"All .vrg-crash files in Temp/CrashReports must be deleted after flush");
	Check(File.Exists(Path.Combine(crashDir, ".termination-log")),
		".termination-log must be written so a later vanilla launch never sends SuddenDeath to Keen");

	string DumpVirtualLog()
	{
		return logType.GetProperty("Stream", All)?.GetValue(virtualLog) is MemoryStream vms
			? Encoding.UTF8.GetString(vms.ToArray())
			: "(no virtual log stream)";
	}

	Check(receivedRequests.TryDequeue(out var req1), "Loopback analytics endpoint must receive the crash POST. Log:\n" + DumpVirtualLog());
	Check(req1!.Method == "POST" && req1.Path == "/api/v1/crash", $"Unexpected HTTP target: {req1.Method} {req1.Path}");
	Check(!req1.ContentType.Contains("boundary=\"", StringComparison.OrdinalIgnoreCase),
		"Multipart Content-Type boundary must be unquoted for RFC 7578 / Cloudflare Workers compatibility");
	string rawReq1Text = Encoding.UTF8.GetString(req1.Body);
	Check(rawReq1Text.Contains("name=\"reportMetadataJson\"", StringComparison.Ordinal)
		&& rawReq1Text.Contains("name=\"mainFiles\"; filename=\"", StringComparison.Ordinal),
		"Multipart Content-Disposition parameters must be double-quoted per RFC 7578");
	Check(req1.Headers.TryGetValue("X-SE2Online-Version", out string? verHeader) && !string.IsNullOrWhiteSpace(verHeader),
		"X-SE2Online-Version header must be set");

	var parts1 = MultipartParser.Parse(req1.ContentType, req1.Body);
	var jsonPart1 = parts1.Single(p => p.Name == "reportMetadataJson");
	var jsonNode1 = JsonNode.Parse(Encoding.UTF8.GetString(jsonPart1.Data))!.AsObject();
	Check(jsonNode1["ReportInfo"]?["GameID"]?.GetValue<string>() == "SpaceEngineers2", "ReportInfo.GameID mismatch");
	Check(jsonNode1["ReportInfo"]?["Exception"]?["StackTrace"]?.GetValue<string>()?.Contains("Simulated SE2 Online client crash") == true,
		"ReportInfo.Exception.StackTrace missing crash message");
	Check(!string.IsNullOrWhiteSpace(jsonNode1["ProcessData"]?["SE2OnlineVersion"]?.GetValue<string>()),
		"ProcessData.SE2OnlineVersion must be populated");
	Check(jsonNode1["ProcessData"]?["SE2OnlineRole"]?.GetValue<string>() == "Offline",
		"ProcessData.SE2OnlineRole must be populated");
	Check(!string.IsNullOrWhiteSpace(jsonNode1["ProcessData"]?["SE2OnlineLoader"]?.GetValue<string>()),
		"ProcessData.SE2OnlineLoader must be populated");

	var mainParts1 = parts1.Where(p => p.Name == "mainFiles").ToList();
	Check(mainParts1.Any(p => p.FileName == mainLogName && Encoding.UTF8.GetString(p.Data).Contains("Additional Files included in the report:")),
		"mainFiles must include main session log with filename");
	Check(mainParts1.Any(p => p.FileName == Path.GetFileName(siblingLogPath)),
		"mainFiles must include sibling Render12 log");
	var addParts1 = parts1.Where(p => p.Name == "additionalFiles").ToList();
	Check(addParts1.Any(p => p.FileName == Path.GetFileName(fakeDumpPath) && Encoding.ASCII.GetString(p.Data) == "MDMP_FAKE_MINIDUMP_PAYLOAD"),
		"additionalFiles must include minidump attachment");
	Console.WriteLine("[PASS] 3. Real .vrg-crash in-process upload, JSON schema, attachments, and Temp/CrashReports cleanup");

	// 4. Test SuddenDeath / IPlatformHttp wrapper (version extraction from previous session log + unmodded vanilla skip)
	object wrappedHttp = crashHandlerType.GetField("_platformHttp", All)!.GetValue(crashHandler)!;
	var sendFormattedMethod = platformHttpType.GetMethod("SendFormattedCrashReportAsync")!;
	object postEnum = Enum.Parse(httpMethodType, "Post");

	string suddenJson = "{\"ReportInfo\":{\"GameID\":\"SpaceEngineers2\",\"ReportType\":\"crash\"},\"ProcessData\":{\"ProcessRunTime\":12000}}";
	var moddedSuddenLogs = new List<Tuple<string, string>>
	{
		new("SpaceEngineers2_261210_120000_000_1234.log", "2026-12-10 12:00:01 - Main Thread ->  Y51_SE2Online 0.18.18 loaded from disk as Y51_SE2Online\nNative crash")
	};
	object keenTaskModded = sendFormattedMethod.Invoke(wrappedHttp, new object?[]
	{
		"https://crashlogs-v3-report.keenswh.com/api/Report/PostReport/upload",
		suddenJson,
		moddedSuddenLogs,
		new List<Tuple<string, byte[]>>(),
		postEnum,
		new object()
	})!;
	WaitKeenTask(keenTaskModded);

	Check(keenSpy.CrashCalls == 0, "Keen IPlatformHttp must never be called during SuddenDeath");
	Check(receivedRequests.TryDequeue(out var reqSudden), "Modded SuddenDeath report must be forwarded to analytics endpoint");
	Check(reqSudden!.Headers["X-SE2Online-Version"] == "0.18.18",
		$"SuddenDeath header must extract crashed session version 0.18.18, got {reqSudden.Headers["X-SE2Online-Version"]}");
	var suddenParts = MultipartParser.Parse(reqSudden.ContentType, reqSudden.Body);
	var suddenDoc = JsonNode.Parse(Encoding.UTF8.GetString(suddenParts.Single(p => p.Name == "reportMetadataJson").Data))!;
	Check(suddenDoc["ProcessData"]?["SE2OnlineVersion"]?.GetValue<string>() == "0.18.18",
		"SuddenDeath ProcessData.SE2OnlineVersion must be injected with 0.18.18");

	// Unmodded previous vanilla session must be skipped (sent neither to Keen nor to analytics.se2.online)
	var unmoddedLogs = new List<Tuple<string, string>>
	{
		new("SpaceEngineers2_261209_100000_000_1111.log", "Pure vanilla Space Engineers 2 session without plugins")
	};
	object keenTaskVanilla = sendFormattedMethod.Invoke(wrappedHttp, new object?[]
	{
		"https://crashlogs-v3-report.keenswh.com/api/Report/PostReport/upload",
		suddenJson,
		unmoddedLogs,
		new List<Tuple<string, byte[]>>(),
		postEnum,
		new object()
	})!;
	WaitKeenTask(keenTaskVanilla);
	Check(keenSpy.CrashCalls == 0 && receivedRequests.IsEmpty,
		"Unmodded vanilla SuddenDeath log must not be sent to Keen or analytics.se2.online");
	Console.WriteLine("[PASS] 4. SuddenDeath redirection, historical version extraction (0.18.18), and vanilla log filtering");

	// 5. Test 24-file limit & dump prioritization
	var manyAdditional = new List<Tuple<string, byte[]>>();
	for (int i = 0; i < 30; i++)
	{
		manyAdditional.Add(new Tuple<string, byte[]>($"old_log_{i:D2}.log", Encoding.UTF8.GetBytes($"old log {i}")));
	}
	manyAdditional.Add(new Tuple<string, byte[]>("priority_crash.dmp", Encoding.ASCII.GetBytes("PRIORITY_DUMP")));

	object keenTaskMany = sendFormattedMethod.Invoke(wrappedHttp, new object?[]
	{
		"https://crashlogs-v3-report.keenswh.com/api/Report/PostReport/upload",
		suddenJson,
		moddedSuddenLogs,
		manyAdditional,
		postEnum,
		new object()
	})!;
	WaitKeenTask(keenTaskMany);
	Check(receivedRequests.TryDequeue(out var reqMany), "Capped report must be received");
	var manyParts = MultipartParser.Parse(reqMany!.ContentType, reqMany.Body);
	int filePartCount = manyParts.Count(p => p.Name is "mainFiles" or "additionalFiles");
	Check(manyParts.Count <= 24 && filePartCount <= 23,
		$"Multipart parts ({manyParts.Count}) and file parts ({filePartCount}) must stay within 24-file limit");
	Check(manyParts.Any(p => p.Name == "additionalFiles" && p.FileName == "priority_crash.dmp"),
		"Non-log .dmp attachment must be prioritized ahead of old .log files when trimming");
	Check(reqMany.Body.Length < 64 * 1000 * 1000, "Total HTTP body must stay strictly below 64 MB");
	Console.WriteLine("[PASS] 5. Server limit enforcement (<= 24 parts, < 64 MB, .dmp prioritized over old logs)");

	// 6. Test GDPR opt-out & unreachable-endpoint fallback
	var gdpr = Activator.CreateInstance(gdprOptionsType)!;
	gdprOptionsType.GetProperty("AllowActivityDataCollection")!.SetValue(gdpr, false);

	serializeCrashData.Invoke(crashHandler, new object[] { $"CrashReport_{logId}", collected });
	crashHandlerType.GetMethod("RestartToReport", All)!.Invoke(crashHandler, null);
	Check(keenSpy.CrashCalls == 0 && receivedRequests.IsEmpty,
		"GDPR AllowActivityDataCollection=false must suppress crash uploads completely");
	Check(!Directory.EnumerateFiles(crashDir, "*.vrg-crash").Any(),
		".vrg-crash must still be cleaned when GDPR opt-out is active");

	gdprOptionsType.GetProperty("AllowActivityDataCollection")!.SetValue(gdpr, true);
	endpointOverrideField.SetValue(null, "http://127.0.0.1:1/api/v1/crash");
	serializeCrashData.Invoke(crashHandler, new object[] { $"CrashReport_{logId}", collected });
	crashHandlerType.GetMethod("RestartToReport", All)!.Invoke(crashHandler, null);
	Check(keenSpy.CrashCalls == 0 && receivedRequests.IsEmpty,
		"Unreachable custom endpoint must fail closed without falling back to Keen");
	Check(!Directory.EnumerateFiles(crashDir, "*.vrg-crash").Any() && File.Exists(Path.Combine(crashDir, ".termination-log")),
		"Unreachable endpoint must still clean .vrg-crash and write .termination-log");
	Console.WriteLine("[PASS] 6. GDPR opt-out and unreachable-endpoint fail-closed fallback");

	// 7. Test DiagnosticReporter.ReportIfNeeded suppression (no fake FirstLogMessageException on 0Harmony warning)
	var diagReporter = GetSingleton(diagnosticReporterType);
	diagnosticReporterType.GetMethod("Activate", All)!.Invoke(diagReporter, null);
	logType.GetMethod("Warning", new[] { typeof(string) })?.Invoke(virtualLog, new object[] { "Blacklisted module detected: 0Harmony.dll" });
	diagnosticReporterType.GetMethod("ReportIfNeeded", All)!.Invoke(diagReporter, null);
	Console.WriteLine("[PASS] 7. DiagnosticReporter.ReportIfNeeded suppressed cleanly without throwing FirstLogMessageException");

	// 8. Test Dedicated Server suppression (client-only redirect; DS never uploads to analytics.se2.online or Keen)
	endpointOverrideField.SetValue(null, loopbackUrl);
	var mpPluginType = pluginAsm.GetType("Y51_SE2Online.MpPlugin", throwOnError: true)!;
	var launchArgsProp = mpPluginType.GetProperty("LaunchArgs", All)!;
	launchArgsProp.SetValue(null, new[] { "-y51headless", "-y51dedicated:server.json" });
	serializeCrashData.Invoke(crashHandler, new object[] { $"CrashReport_{logId}", collected });
	crashHandlerType.GetMethod("RestartToReport", All)!.Invoke(crashHandler, null);
	Check(keenSpy.CrashCalls == 0 && receivedRequests.IsEmpty,
		"Dedicated server process must not upload crash reports to analytics.se2.online or Keen");
	launchArgsProp.SetValue(null, Array.Empty<string>());
	Console.WriteLine("[PASS] 8. Dedicated server process suppressed from client crash uploads");

	Console.WriteLine("ALL CRASH REPORT REDIRECT CHECKS PASSED.");
}
finally
{
	listenerCts.Cancel();
	try { listener.Stop(); } catch { }
	try { Directory.Delete(tempRoot, recursive: true); } catch { }
}

static void WaitKeenTask(object keenTask)
{
	var getAwaiter = keenTask.GetType().GetMethod("GetAwaiter")!;
	var awaiter = getAwaiter.Invoke(keenTask, null)!;
	var isCompleted = awaiter.GetType().GetProperty("IsCompleted")!;
	var sw = System.Diagnostics.Stopwatch.StartNew();
	while (!(bool)isCompleted.GetValue(awaiter)!)
	{
		if (sw.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("Timed out waiting for Keen Task");
		Thread.Sleep(10);
	}
	awaiter.GetType().GetMethod("GetResult")!.Invoke(awaiter, null);
}

internal sealed record CapturedRequest(string Method, string Path, string ContentType, Dictionary<string, string> Headers, byte[] Body);
internal sealed record MultipartPart(string Name, string? FileName, byte[] Data);

internal static class MultipartParser
{
	public static List<MultipartPart> Parse(string contentType, byte[] body)
	{
		string? boundary = contentType.Split(';')
			.Select(s => s.Trim())
			.FirstOrDefault(s => s.StartsWith("boundary=", StringComparison.OrdinalIgnoreCase))
			?.Substring("boundary=".Length)
			.Trim('"');
		if (string.IsNullOrEmpty(boundary)) throw new InvalidOperationException("Missing multipart boundary in " + contentType);

		byte[] delimiter = Encoding.ASCII.GetBytes("--" + boundary);
		var indices = new List<int>();
		for (int i = 0; i <= body.Length - delimiter.Length; i++)
		{
			bool match = true;
			for (int j = 0; j < delimiter.Length; j++)
			{
				if (body[i + j] != delimiter[j]) { match = false; break; }
			}
			if (match) indices.Add(i);
		}

		var parts = new List<MultipartPart>();
		byte[] headerSep = Encoding.ASCII.GetBytes("\r\n\r\n");
		for (int k = 0; k + 1 < indices.Count; k++)
		{
			int partStart = indices[k] + delimiter.Length;
			if (partStart + 2 <= body.Length && body[partStart] == '-' && body[partStart + 1] == '-') break;
			if (partStart + 2 <= body.Length && body[partStart] == '\r' && body[partStart + 1] == '\n') partStart += 2;

			int partEnd = indices[k + 1];
			if (partEnd - 2 >= partStart && body[partEnd - 2] == '\r' && body[partEnd - 1] == '\n') partEnd -= 2;

			int sepIdx = -1;
			for (int i = partStart; i <= partEnd - headerSep.Length; i++)
			{
				if (body[i] == '\r' && body[i + 1] == '\n' && body[i + 2] == '\r' && body[i + 3] == '\n')
				{
					sepIdx = i;
					break;
				}
			}
			if (sepIdx < 0) continue;

			string headersText = Encoding.UTF8.GetString(body, partStart, sepIdx - partStart);
			int dataStart = sepIdx + 4;
			byte[] data = new byte[partEnd - dataStart];
			Buffer.BlockCopy(body, dataStart, data, 0, data.Length);

			string name = ExtractDispositionParam(headersText, "name") ?? string.Empty;
			string? fileName = ExtractDispositionParam(headersText, "filename");
			parts.Add(new MultipartPart(name, fileName, data));
		}
		return parts;
	}

	private static string? ExtractDispositionParam(string headers, string key)
	{
		foreach (string line in headers.Split("\r\n"))
		{
			if (!line.StartsWith("Content-Disposition:", StringComparison.OrdinalIgnoreCase)) continue;
			foreach (string token in line.Split(';'))
			{
				string t = token.Trim();
				if (t.StartsWith(key + "=", StringComparison.OrdinalIgnoreCase))
				{
					return t.Substring(key.Length + 1).Trim('"');
				}
			}
		}
		return null;
	}
}

public class KeenHttpSpy : DispatchProxy
{
	public int CrashCalls;
	public object Proxy = null!;
	private Type _interfaceType = null!;

	public static KeenHttpSpy Create(Type platformHttpInterface)
	{
		var create = typeof(DispatchProxy).GetMethods(BindingFlags.Public | BindingFlags.Static)
			.Single(m => m.Name == nameof(DispatchProxy.Create) && m.GetGenericArguments().Length == 2)
			.MakeGenericMethod(platformHttpInterface, typeof(KeenHttpSpy));
		object proxy = create.Invoke(null, null)!;
		var spy = (KeenHttpSpy)proxy;
		spy.Proxy = proxy;
		spy._interfaceType = platformHttpInterface;
		return spy;
	}

	protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
	{
		if (targetMethod?.Name == "SendFormattedCrashReportAsync")
		{
			Interlocked.Increment(ref CrashCalls);
		}
		if (targetMethod?.Name == "SendRequestAsync" && args is { Length: > 0 } && args[0] is string u && u.Contains("keenswh.com", StringComparison.OrdinalIgnoreCase))
		{
			Interlocked.Increment(ref CrashCalls);
		}
		throw new InvalidOperationException("Keen IPlatformHttp should never have been called directly for crash upload: " + targetMethod?.Name);
	}
}
