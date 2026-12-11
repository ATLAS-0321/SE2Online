#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Keen.Game2.Client.RuntimeSystems;
using Keen.VRage.Core;
using Keen.VRage.Core.Platform.CrashReporting;
using Keen.VRage.Core.Platform.Http;
using Keen.VRage.Core.Serialization;
using Keen.VRage.Library.Diagnostics;
using Keen.VRage.Library.Filesystem;
using Keen.VRage.Library.Serialization;
using Keen.VRage.Library.Utils;
using Y51_SE2Online.Core;
using Y51_SE2Online.Dedicated;
using KTask = Keen.VRage.Library.Threading.Task;

namespace Y51_SE2Online;

/// <summary>
/// Redirects SE2 client crash reports away from Keen's Opicka servers to SE2 Online's own crash endpoint
/// (https://analytics.se2.online/api/v1/crash), while guaranteeing that modded crash reports never leak to Keen:
/// - Wraps CrashHandler._platformHttp so any report upload routed through SendFormattedCrashReportAsync is sent to
///   SE2 Online's endpoint (or dropped locally if crash reporting / GDPR activity collection is disabled or offline).
/// - Clears CrashHandler._restartToReport so Windows never spawns a second unmodded SpaceEngineers2.exe uploader process,
///   flushing any in-session crash report directly in-process during RestartToReport instead.
/// - Always cleans Temp/CrashReports/*.vrg-crash and writes .termination-log afterwards so a subsequent vanilla launch
///   never picks up a modded session's crash file or logs a sudden death report to Keen.
/// - Skips DiagnosticReporter.ReportIfNeeded at exit so Harmony's 0Harmony.dll module warning does not trigger a fake crash.
/// </summary>
internal static class CrashReportRedirect
{
	public const string DefaultEndpointUrl = "https://analytics.se2.online/api/v1/crash";
	public const string VersionHeader = "X-SE2Online-Version";
	public const string VersionProcessDataKey = "SE2OnlineVersion";
	public const string RoleProcessDataKey = "SE2OnlineRole";
	public const string LoaderProcessDataKey = "SE2OnlineLoader";

	// Server limits: 64 MB per report, 24 files. Keep 1 part for reportMetadataJson + up to 23 file parts, and cap raw
	// payload bytes at 60 MiB (62,914,560 bytes) so multipart framing stays strictly under both 64 MB and 64 MiB.
	public const int MaxFileParts = 23;
	public const long MaxRawPayloadBytes = 60L * 1024 * 1024;

	private const string UrlArgument = "-y51crashurl:";
	private const string KeenHostSuffix = "keenswh.com";
	private static readonly TimeSpan UploadTimeout = TimeSpan.FromSeconds(15);
	private static readonly Regex LogVersionPattern = new(@"Y51_SE2Online\s+([^\s,;]+)\s+loaded\s+from", RegexOptions.Compiled | RegexOptions.CultureInvariant);

	internal static string? EndpointOverride;

	private static FieldInfo? _platformHttpField;
	private static FieldInfo? _restartToReportField;
	private static FieldInfo? _tempDataPathField;
	private static FieldInfo? _branchNameField;

	private static MethodInfo? _deserializeCrashMethod;
	private static MethodInfo? _createCrashMetaMethod;
	private static MethodInfo? _createTerminationLogMethod;
	private static MethodInfo? _clearTrackedDumpMethod;
	private static MethodInfo? _formattedCreateMethod;
	private static MethodInfo? _serializeFormattedMethod;

	private static FieldInfo? _collectedMainLogField;
	private static FieldInfo? _collectedBranchField;
	private static FieldInfo? _collectedClientBranchField;
	private static FieldInfo? _collectedProcessFilesField;
	private static FieldInfo? _collectedTagsField;

	private static volatile bool _gdprKnown;
	private static volatile bool _gdprAllowed = true;
	private static volatile string? _lastSerializedCrashName;
	private static volatile object? _lastSerializedCrash;
	private static int _installed;
	private static int _collectorsRegistered;
	private static int _flushingInProcess;

	// Own Harmony id so MpPlugin.Dispose unpatching y51.se2online does not re-expose Keen's crash uploader if a later plugin throws during shutdown.
	private static readonly Harmony CrashHarmony = new("y51.se2online.crash");

	public static void Install()
	{
		if (Interlocked.Exchange(ref _installed, 1) != 0) return;
		var harmony = CrashHarmony;
		try
		{
			BindReflection();

			var crashHandlerType = typeof(CrashHandler);
			harmony.Patch(
				AccessTools.Method(crashHandlerType, "Initialize") ?? throw new MissingMethodException(crashHandlerType.FullName, "Initialize"),
				prefix: new HarmonyMethod(typeof(CrashReportRedirect), nameof(InitializePrefix)),
				postfix: new HarmonyMethod(typeof(CrashReportRedirect), nameof(InitializePostfix)));

			if (AccessTools.Method(crashHandlerType, "SerializeCrashData") is { } serializeCrashData)
			{
				harmony.Patch(serializeCrashData, prefix: new HarmonyMethod(typeof(CrashReportRedirect), nameof(SerializeCrashDataPrefix)));
			}

			harmony.Patch(
				AccessTools.Method(crashHandlerType, "RestartToReport") ?? throw new MissingMethodException(crashHandlerType.FullName, "RestartToReport"),
				prefix: new HarmonyMethod(typeof(CrashReportRedirect), nameof(RestartToReportPrefix)));

			harmony.Patch(
				AccessTools.Method(crashHandlerType, "TrySendToOpicka3Async") ?? throw new MissingMethodException(crashHandlerType.FullName, "TrySendToOpicka3Async"),
				prefix: new HarmonyMethod(typeof(CrashReportRedirect), nameof(TrySendPrefix)),
				postfix: new HarmonyMethod(typeof(CrashReportRedirect), nameof(TrySendPostfix)));

			if (AccessTools.Method(typeof(DiagnosticReporter), "ReportIfNeeded") is { } reportIfNeeded)
			{
				harmony.Patch(reportIfNeeded, prefix: new HarmonyMethod(typeof(CrashReportRedirect), nameof(DiagnosticReportPrefix)));
			}

			PatchGdprTracking(harmony);
			SanitizeLiveCrashHandler(Singleton<CrashHandler>.Instance);
			RegisterDataCollectors(Singleton<CrashHandler>.Instance);

			string? target = ResolveEndpointUrl();
			GameLog.Instance.Info(target != null
				? $"crash redirect: client crash reports routed to {target} (Keen Opicka blocked)"
				: "crash redirect: client crash uploads disabled (Keen Opicka blocked)");
		}
		catch (Exception ex)
		{
			GameLog.Instance.Error($"crash redirect: install failed, applying hard block fallback: {ex}");
			TryInstallFallbackHardBlock(harmony);
		}
	}

	private static void BindReflection()
	{
		var ch = typeof(CrashHandler);
		_platformHttpField = AccessTools.Field(ch, "_platformHttp") ?? throw new MissingFieldException(ch.FullName, "_platformHttp");
		_restartToReportField = AccessTools.Field(ch, "_restartToReport") ?? throw new MissingFieldException(ch.FullName, "_restartToReport");
		_tempDataPathField = AccessTools.Field(ch, "_tempDataPath") ?? throw new MissingFieldException(ch.FullName, "_tempDataPath");
		_branchNameField = AccessTools.Field(ch, "_branchName") ?? throw new MissingFieldException(ch.FullName, "_branchName");

		_deserializeCrashMethod = AccessTools.Method(ch, "DeserializeCrash") ?? throw new MissingMethodException(ch.FullName, "DeserializeCrash");
		_createCrashMetaMethod = AccessTools.Method(ch, "CreateCrashMeta") ?? throw new MissingMethodException(ch.FullName, "CreateCrashMeta");
		_createTerminationLogMethod = AccessTools.Method(ch, "CreateTerminationLog") ?? throw new MissingMethodException(ch.FullName, "CreateTerminationLog");
		_clearTrackedDumpMethod = AccessTools.Method(ch, "ClearTrackedDump") ?? throw new MissingMethodException(ch.FullName, "ClearTrackedDump");

		var coreAsm = ch.Assembly;
		var collectedType = coreAsm.GetType("Keen.VRage.Core.Platform.CrashReporting.CollectedCrash", throwOnError: true)!;
		_collectedMainLogField = AccessTools.Field(collectedType, "MainLogName") ?? throw new MissingFieldException(collectedType.FullName, "MainLogName");
		_collectedBranchField = AccessTools.Field(collectedType, "BranchName") ?? throw new MissingFieldException(collectedType.FullName, "BranchName");
		_collectedClientBranchField = AccessTools.Field(collectedType, "ClientBranchName") ?? throw new MissingFieldException(collectedType.FullName, "ClientBranchName");
		_collectedProcessFilesField = AccessTools.Field(collectedType, "ProcessFiles") ?? throw new MissingFieldException(collectedType.FullName, "ProcessFiles");
		_collectedTagsField = AccessTools.Field(collectedType, "Tags") ?? throw new MissingFieldException(collectedType.FullName, "Tags");

		var formattedType = coreAsm.GetType("Keen.VRage.Core.Platform.CrashReporting.FormattedCrashReport", throwOnError: true)!;
		_formattedCreateMethod = AccessTools.Method(formattedType, "Create") ?? throw new MissingMethodException(formattedType.FullName, "Create");

		var genericSerialize = typeof(SerializationHelper)
			.GetMethods(BindingFlags.Public | BindingFlags.Static)
			.FirstOrDefault(m => m.Name == nameof(SerializationHelper.Serialize) && m.IsGenericMethodDefinition && m.GetParameters().Length == 3)
			?? throw new MissingMethodException(typeof(SerializationHelper).FullName, nameof(SerializationHelper.Serialize));
		_serializeFormattedMethod = genericSerialize.MakeGenericMethod(formattedType);
	}

	private static void PatchGdprTracking(Harmony harmony)
	{
		try
		{
			if (AccessTools.PropertySetter(typeof(GdprOptions), nameof(GdprOptions.AllowActivityDataCollection)) is { } setter)
			{
				harmony.Patch(setter, postfix: new HarmonyMethod(typeof(CrashReportRedirect), nameof(GdprSetterPostfix)));
			}
			var serializerType = typeof(GdprOptions).GetNestedType("Serializer", BindingFlags.Public | BindingFlags.NonPublic);
			var deserialize = serializerType?.GetMethods(BindingFlags.Public | BindingFlags.Instance)
				.FirstOrDefault(m => m.Name == "DeserializeMembers" && m.GetParameters().Length == 3 && m.GetParameters()[1].ParameterType == typeof(GdprOptions).MakeByRefType());
			if (deserialize != null)
			{
				harmony.Patch(deserialize, postfix: new HarmonyMethod(typeof(CrashReportRedirect), nameof(GdprDeserializePostfix)));
			}
		}
		catch (Exception ex)
		{
			GameLog.Instance.Warn("crash redirect: GDPR option hook skipped (" + ex.Message + "); disk fallback remains active");
		}
	}

	private static void GdprSetterPostfix(GdprOptions __instance)
	{
		if (__instance == null) return;
		_gdprAllowed = __instance.AllowActivityDataCollection;
		_gdprKnown = true;
	}

	private static void GdprDeserializePostfix(ref GdprOptions? value)
	{
		if (value == null) return;
		_gdprAllowed = value.AllowActivityDataCollection;
		_gdprKnown = true;
	}

	private static void TryInstallFallbackHardBlock(Harmony harmony)
	{
		try
		{
			var ch = typeof(CrashHandler);
			if (AccessTools.Method(ch, "SendReport") is { } sendReport)
				harmony.Patch(sendReport, prefix: new HarmonyMethod(typeof(CrashReportRedirect), nameof(SkipKeenTaskPrefix)));
			if (AccessTools.Method(ch, "SendSuddenDeathReport") is { } sendSudden)
				harmony.Patch(sendSudden, prefix: new HarmonyMethod(typeof(CrashReportRedirect), nameof(SkipKeenTaskPrefix)));
			AccessTools.Field(ch, "_restartToReport")?.SetValue(Singleton<CrashHandler>.Instance, null);
		}
		catch (Exception)
		{
		}
	}

	private static bool SkipKeenTaskPrefix(ref KTask __result)
	{
		__result = Task.CompletedTask;
		return false;
	}

	private static bool DiagnosticReportPrefix() => false;

	private static void SanitizeLiveCrashHandler(CrashHandler? instance)
	{
		if (instance == null) return;
		_restartToReportField?.SetValue(instance, null);
		if (_platformHttpField?.GetValue(instance) is IPlatformHttp current && current is not Se2OnlineCrashHttp)
		{
			_platformHttpField.SetValue(instance, new Se2OnlineCrashHttp(current));
		}
	}

	private static void RegisterDataCollectors(CrashHandler? instance)
	{
		if (instance == null || Interlocked.Exchange(ref _collectorsRegistered, 1) != 0) return;
		instance.AddDataCollector((Exception _, out string name, out object data) =>
		{
			name = VersionProcessDataKey;
			data = MpPlugin.Version;
		});
		instance.AddDataCollector((Exception _, out string name, out object data) =>
		{
			name = RoleProcessDataKey;
			data = CurrentRole();
		});
		instance.AddDataCollector((Exception _, out string name, out object data) =>
		{
			name = LoaderProcessDataKey;
			data = CurrentLoader();
		});
	}

	private static string CurrentRole()
	{
		if (IsDedicatedProcess()) return "Dedicated";
		var current = MpPlugin.Controller?.Current;
		if (current == null) return "Offline";
		if (current.Host) return "Host";
		if (current.Join) return "Client";
		return "Offline";
	}

	private static string CurrentLoader()
		=> PluginPaths.InMemory || MpPlugin.PulsarDataDir != null ? "Pulsar" : "PluginsArg";

	private static bool IsDedicatedProcess()
		=> DedicatedRuntime.Headless
		   || DedicatedRuntime.Requested
		   || MpPlugin.LaunchArgs.Any(a => a == "-y51headless" || a.StartsWith(DedicatedRuntime.Argument, StringComparison.OrdinalIgnoreCase));

	public static bool IsAllowedTargetUrl(string? url)
	{
		if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
		if (uri.Host.Equals(KeenHostSuffix, StringComparison.OrdinalIgnoreCase)
			|| uri.Host.EndsWith("." + KeenHostSuffix, StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}
		return uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);
	}

	public static string? ResolveEndpointUrl()
	{
		string? candidate = EndpointOverride
			?? MpPlugin.LaunchArgs.FirstOrDefault(a => a.StartsWith(UrlArgument, StringComparison.OrdinalIgnoreCase))?.Substring(UrlArgument.Length);
		if (candidate != null)
		{
			string trimmed = candidate.Trim();
			if (trimmed.Length == 0
				|| trimmed.Equals("off", StringComparison.OrdinalIgnoreCase)
				|| trimmed.Equals("none", StringComparison.OrdinalIgnoreCase)
				|| trimmed.Equals("false", StringComparison.OrdinalIgnoreCase)
				|| trimmed == "0")
			{
				return null;
			}
			if (IsAllowedTargetUrl(trimmed)) return trimmed;
			GameLog.Instance.Warn("crash redirect: rejecting unsafe or Keen endpoint " + trimmed + "; crash uploads disabled");
			return null;
		}
		return IsAllowedTargetUrl(DefaultEndpointUrl) ? DefaultEndpointUrl : null;
	}

	private static bool IsGdprActivityCollectionAllowed()
	{
		if (_gdprKnown) return _gdprAllowed;
		try
		{
			string? appDataRoot = SingletonManager.TryGet<VRageCore>(out var core) ? core.AppDataPath : null;
			if (!string.IsNullOrEmpty(appDataRoot))
			{
				string appData = Path.Combine(appDataRoot, "AppData");
				if (Directory.Exists(appData))
				{
					foreach (string file in Directory.EnumerateFiles(appData, "*GdprOptions*", SearchOption.AllDirectories))
					{
						string text = File.ReadAllText(file);
						if (JsonNode.Parse(text) is JsonObject node)
						{
							JsonNode? allow = node["AllowActivityDataCollection"] ?? node["$Value"]?["AllowActivityDataCollection"];
							if (allow != null)
							{
								bool val = allow.GetValue<bool>();
								_gdprAllowed = val;
								_gdprKnown = true;
								return val;
							}
						}
					}
				}
			}
		}
		catch (Exception)
		{
		}
		return _gdprAllowed;
	}

	private static bool ShouldSendClientReport(CrashHandler instance)
		=> !IsDedicatedProcess() && instance.IsProcessingCrashReports() && IsGdprActivityCollectionAllowed();

	private static void InitializePrefix(ref IPlatformHttp http, ref Action? restartToReport)
	{
		if (http is not Se2OnlineCrashHttp)
		{
			http = new Se2OnlineCrashHttp(http);
		}
		restartToReport = null;
	}

	private static void InitializePostfix(CrashHandler __instance)
	{
		SanitizeLiveCrashHandler(__instance);
		RegisterDataCollectors(__instance);
	}

	private static void SerializeCrashDataPrefix(string name, object __1)
	{
		_lastSerializedCrashName = name;
		_lastSerializedCrash = __1;
	}

	private static void TrySendPrefix(CrashHandler __instance)
	{
		SanitizeLiveCrashHandler(__instance);
	}

	private static void TrySendPostfix(CrashHandler __instance, string crashName)
	{
		CleanupCrashArtifacts(__instance, crashName, writeTerminationMarker: false);
	}

	private static void RestartToReportPrefix(CrashHandler __instance)
	{
		_restartToReportField?.SetValue(__instance, null);
		if (Interlocked.Exchange(ref _flushingInProcess, 1) != 0) return;
		try
		{
			FlushPendingCrashInProcess(__instance);
		}
		catch (Exception ex)
		{
			try { Log.Default?.WriteLine("[Y51] crash redirect: in-process flush failed: " + (ex.InnerException ?? ex)); }
			catch (Exception) { }
		}
		finally
		{
			_lastSerializedCrash = null;
			_lastSerializedCrashName = null;
			CleanupCrashArtifacts(__instance, specificCrashName: null, writeTerminationMarker: true);
			try { Log.Default?.Flush(); } catch (Exception) { }
			Interlocked.Exchange(ref _flushingInProcess, 0);
		}
	}

	private static void FlushPendingCrashInProcess(CrashHandler instance)
	{
		object? rawCrash = _lastSerializedCrash;
		string? crashLabel = _lastSerializedCrashName;
		string? crashDir = GetCrashReportsDir(instance);
		string? newestVrgCrash = (!string.IsNullOrEmpty(crashDir) && Directory.Exists(crashDir))
			? Directory.EnumerateFiles(crashDir, "*.vrg-crash", SearchOption.TopDirectoryOnly)
				.Select(p => new FileInfo(p))
				.OrderByDescending(f => f.LastWriteTimeUtc)
				.FirstOrDefault()?.FullName
			: null;

		if (rawCrash == null && newestVrgCrash == null) return;
		if (!ShouldSendClientReport(instance)) return;

		string? endpoint = ResolveEndpointUrl();
		if (endpoint == null) return;

		if (rawCrash == null && newestVrgCrash != null)
		{
			crashLabel = Path.GetFileNameWithoutExtension(newestVrgCrash);
			using var fs = new FileStream(newestVrgCrash, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			rawCrash = _deserializeCrashMethod!.Invoke(instance, new object[] { fs });
		}
		if (rawCrash == null) return;
		crashLabel ??= newestVrgCrash != null ? Path.GetFileNameWithoutExtension(newestVrgCrash) : "CrashReport";

		string mainLogName = (_collectedMainLogField!.GetValue(rawCrash) as string) ?? string.Empty;
		string? logsDir = GetLogsDir(instance);
		if (string.IsNullOrEmpty(mainLogName) || string.IsNullOrEmpty(logsDir)) return;

		string mainLogPath = Path.Combine(logsDir, mainLogName);
		if (!File.Exists(mainLogPath)) return;

		string mainLogText = ReadTextShared(mainLogPath);
		DateTime? creationUtc = File.GetCreationTimeUtc(mainLogPath);

		object reportMeta = _createCrashMetaMethod!.Invoke(instance, new[] { rawCrash, (object)mainLogText })!;
		string branchName = (_collectedBranchField!.GetValue(rawCrash) as string) ?? string.Empty;
		if (string.IsNullOrEmpty(branchName))
		{
			branchName = (_branchNameField?.GetValue(instance) as string) ?? "default";
		}
		string? clientBranch = _collectedClientBranchField!.GetValue(rawCrash) as string;
		var tags = _collectedTagsField!.GetValue(rawCrash) as List<string>;

		object formatted = _formattedCreateMethod!.Invoke(null, new object?[] { reportMeta, branchName, clientBranch, creationUtc, tags })!;
		string jsonBody = SerializeFormattedToJson(formatted);

		var logs = new List<Tuple<string, string>>();
		var additionalFiles = new List<Tuple<string, byte[]>>();

		if (_collectedProcessFilesField!.GetValue(rawCrash) is List<string> processFiles)
		{
			foreach (string file in processFiles)
			{
				TryAppendFileByPath(file, additionalFiles);
			}
		}

		string? tempDir = GetTempDir(instance);
		if (!string.IsNullOrEmpty(tempDir) && SingletonManager.TryGet<LogManager>(out var logMgr))
		{
			string logId = logMgr.TryGetStringWithoutAppName(mainLogName);
			if (!string.IsNullOrEmpty(logId))
			{
				TryAppendFileByPath(Path.Combine(tempDir, "DirectXGPUCrashDumps", logId + ".dxdmp"), additionalFiles);
				TryAppendFileByPath(Path.Combine(tempDir, "NVidiaGPUCrashDumps", logId + ".nv-gpudmp"), additionalFiles);
			}
		}

		CollectLogsFromDisk(logsDir, mainLogName, logs, additionalFiles);

		string additionalSummary = string.Join("\n", additionalFiles.Select(f => $"{f.Item1} - Size: {f.Item2.Length}"));
		string enrichedMainLog = mainLogText + "\n Additional Files included in the report: \n " + additionalSummary;
		logs.Add(new Tuple<string, string>(mainLogName, enrichedMainLog));

		var (status, responseBody) = SendMultipartReportAsync(endpoint, jsonBody, logs, additionalFiles).GetAwaiter().GetResult();
		Log.Default?.WriteLine((int)status == 200
			? $"[Y51] crash redirect: report {crashLabel} sent to {endpoint} (HTTP 200)."
			: $"[Y51] crash redirect: report {crashLabel} not accepted by {endpoint} (HTTP {(int)status}: {responseBody ?? "no response"}).");
	}

	private static string SerializeFormattedToJson(object formattedReport)
	{
		using var ms = new MemoryStream();
		var ctx = RawJsonValueHelper.CreateAnalyticsSerializationContext(ms);
		_serializeFormattedMethod!.Invoke(null, new[] { ctx, formattedReport, (object)SerializerFormat.Json });
		ms.Seek(0, SeekOrigin.Begin);
		using var reader = new StreamReader(ms, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);
		return reader.ReadToEnd();
	}

	private static void CollectLogsFromDisk(string logsDir, string mainLogName, List<Tuple<string, string>> siblingLogs, List<Tuple<string, byte[]>> otherLogs)
	{
		if (!Directory.Exists(logsDir)) return;
		string familyPrefix = Path.GetFileNameWithoutExtension(mainLogName);
		long accumulatedBytes = 0;

		var logFiles = Directory.EnumerateFiles(logsDir, "*.log", SearchOption.TopDirectoryOnly)
			.Select(p => new FileInfo(p))
			.OrderByDescending(f => f.LastWriteTimeUtc)
			.ToList();

		foreach (var info in logFiles)
		{
			if (string.Equals(info.Name, mainLogName, StringComparison.OrdinalIgnoreCase)) continue;
			if (!string.IsNullOrEmpty(familyPrefix) && info.Name.Contains(familyPrefix, StringComparison.OrdinalIgnoreCase))
			{
				try
				{
					siblingLogs.Add(new Tuple<string, string>(info.Name, ReadTextShared(info.FullName)));
				}
				catch (Exception)
				{
				}
			}
			else if (accumulatedBytes + info.Length <= MaxRawPayloadBytes)
			{
				if (TryReadBytesShared(info.FullName, out byte[]? data) && data != null)
				{
					accumulatedBytes += data.Length;
					otherLogs.Add(new Tuple<string, byte[]>(info.Name, data));
				}
			}
		}
	}

	private static void TryAppendFileByPath(string? path, List<Tuple<string, byte[]>> target)
	{
		if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
		string name = Path.GetFileName(path);
		if (target.Any(t => string.Equals(t.Item1, name, StringComparison.OrdinalIgnoreCase))) return;
		if (TryReadBytesShared(path, out byte[]? bytes) && bytes != null)
		{
			target.Add(new Tuple<string, byte[]>(name, bytes));
		}
	}

	private static string ReadTextShared(string path)
	{
		using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
		using var sr = new StreamReader(fs, Encoding.UTF8);
		return sr.ReadToEnd();
	}

	private static bool TryReadBytesShared(string path, out byte[]? bytes)
	{
		bytes = null;
		try
		{
			using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			if (fs.Length > MaxRawPayloadBytes) return false;
			byte[] buf = new byte[fs.Length];
			int offset = 0;
			while (offset < buf.Length)
			{
				int read = fs.Read(buf, offset, buf.Length - offset);
				if (read <= 0) break;
				offset += read;
			}
			if (offset != buf.Length) Array.Resize(ref buf, offset);
			bytes = buf;
			return true;
		}
		catch (Exception)
		{
			return false;
		}
	}

	private static string? GetTempDir(CrashHandler instance)
	{
		string? temp = _tempDataPathField?.GetValue(instance) as string;
		if (!string.IsNullOrEmpty(temp)) return temp;
		return SingletonManager.TryGet<VRageCore>(out var core) && !string.IsNullOrEmpty(core.AppDataPath)
			? Path.Combine(core.AppDataPath, "Temp")
			: null;
	}

	private static string? GetCrashReportsDir(CrashHandler instance)
		=> GetTempDir(instance) is { } temp ? Path.Combine(temp, "CrashReports") : null;

	private static string? GetLogsDir(CrashHandler instance)
		=> GetTempDir(instance) is { } temp ? Path.Combine(temp, "Logs") : null;

	private static void CleanupCrashArtifacts(CrashHandler instance, string? specificCrashName, bool writeTerminationMarker)
	{
		try
		{
			string? crashDir = GetCrashReportsDir(instance);
			if (!string.IsNullOrEmpty(crashDir) && Directory.Exists(crashDir))
			{
				if (!string.IsNullOrEmpty(specificCrashName))
				{
					string target = specificCrashName.EndsWith(".vrg-crash", StringComparison.OrdinalIgnoreCase)
						? specificCrashName
						: specificCrashName + ".vrg-crash";
					string full = Path.Combine(crashDir, Path.GetFileName(target));
					if (File.Exists(full)) File.Delete(full);
				}
				else
				{
					foreach (string file in Directory.EnumerateFiles(crashDir, "*.vrg-crash", SearchOption.TopDirectoryOnly))
					{
						try { File.Delete(file); } catch (Exception) { }
					}
				}
			}
		}
		catch (Exception)
		{
		}

		if (writeTerminationMarker)
		{
			try { _createTerminationLogMethod?.Invoke(instance, null); } catch (Exception) { }
			try { _clearTrackedDumpMethod?.Invoke(instance, null); } catch (Exception) { }
		}
	}

	internal static async Task<(HttpStatusCode Status, string? Body)> SendMultipartReportAsync(
		string endpointUrl,
		string jsonBody,
		List<Tuple<string, string>>? logs,
		List<Tuple<string, byte[]>>? additionalFiles,
		CancellationToken externalToken = default)
	{
		if (!IsAllowedTargetUrl(endpointUrl))
		{
			return (HttpStatusCode.Forbidden, "Blocked disallowed crash endpoint URL");
		}

		logs ??= new List<Tuple<string, string>>();
		additionalFiles ??= new List<Tuple<string, byte[]>>();

		string detectedVersion = DetectReportPluginVersion(jsonBody, logs);
		string finalJson = EnsureProcessDataMetadata(jsonBody, detectedVersion);
		byte[] jsonBytes = Encoding.UTF8.GetBytes(finalJson);

		long remainingBytes = MaxRawPayloadBytes - jsonBytes.Length;
		int remainingFiles = MaxFileParts;

		var selectedMain = new List<(string Name, byte[] Data)>();
		foreach (var log in logs)
		{
			if (remainingFiles <= 0) break;
			string name = string.IsNullOrWhiteSpace(log.Item1) ? "SpaceEngineers2.log" : Path.GetFileName(log.Item1);
			byte[] bytes = Encoding.UTF8.GetBytes(log.Item2 ?? string.Empty);
			if (bytes.Length > remainingBytes)
			{
				if (selectedMain.Count == 0 && remainingBytes > 4096)
				{
					bytes = TruncateMiddleUtf8(bytes, (int)remainingBytes);
				}
				else
				{
					continue;
				}
			}
			selectedMain.Add((name, bytes));
			remainingBytes -= bytes.Length;
			remainingFiles--;
		}

		// Prioritize non-log attachments (.dmp, windows_event_log.txt) first, then newest extra logs, within the 24-file / 64-MB limits.
		var orderedAdditional = additionalFiles
			.Where(f => f != null && f.Item2 != null)
			.OrderBy(f => f.Item1 != null && f.Item1.EndsWith(".log", StringComparison.OrdinalIgnoreCase) ? 1 : 0);

		var selectedAdditional = new List<(string Name, byte[] Data)>();
		foreach (var file in orderedAdditional)
		{
			if (remainingFiles <= 0) break;
			byte[] data = file.Item2;
			if (data.Length > remainingBytes) continue;
			string name = string.IsNullOrWhiteSpace(file.Item1) ? "attachment.bin" : Path.GetFileName(file.Item1);
			selectedAdditional.Add((name, data));
			remainingBytes -= data.Length;
			remainingFiles--;
		}

		using var cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
		cts.CancelAfter(UploadTimeout);

		try
		{
			string boundary = "----SE2OnlineCrashBoundary" + Guid.NewGuid().ToString("N");
			using var handler = new HttpClientHandler { AllowAutoRedirect = false };
			using var client = new HttpClient(handler) { Timeout = UploadTimeout };
			using var form = new MultipartFormDataContent(boundary);
			form.Headers.Remove("Content-Type");
			form.Headers.TryAddWithoutValidation("Content-Type", "multipart/form-data; boundary=" + boundary);

			var jsonContent = new StringContent(finalJson, Encoding.UTF8, "application/json");
			jsonContent.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
			{
				Name = "\"reportMetadataJson\""
			};
			form.Add(jsonContent);

			foreach (var (name, data) in selectedMain)
			{
				var part = new ByteArrayContent(data);
				part.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
				part.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
				{
					Name = "\"mainFiles\"",
					FileName = "\"" + SanitizeDispositionToken(name) + "\""
				};
				form.Add(part);
			}

			foreach (var (name, data) in selectedAdditional)
			{
				var part = new ByteArrayContent(data);
				part.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
				part.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
				{
					Name = "\"additionalFiles\"",
					FileName = "\"" + SanitizeDispositionToken(name) + "\""
				};
				form.Add(part);
			}

			using var request = new HttpRequestMessage(HttpMethod.Post, endpointUrl) { Content = form };
			request.Headers.TryAddWithoutValidation(VersionHeader, detectedVersion);
			request.Headers.UserAgent.ParseAdd("Y51_SE2Online/" + MpPlugin.Version);

			using var response = await client.SendAsync(request, cts.Token).ConfigureAwait(false);
			string body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
			return (response.StatusCode, body);
		}
		catch (Exception ex)
		{
			return (HttpStatusCode.ServiceUnavailable, ex.GetType().Name + ": " + ex.Message);
		}
	}

	private static string SanitizeDispositionToken(string value)
		=> value.Replace("\"", "_").Replace("\r", "").Replace("\n", "");

	private static byte[] TruncateMiddleUtf8(byte[] source, int budgetBytes)
	{
		byte[] marker = Encoding.UTF8.GetBytes("\n... [truncated by SE2 Online to fit 64 MB crash report limit] ...\n");
		int keep = Math.Max(0, budgetBytes - marker.Length);
		int head = keep / 4;
		int tail = keep - head;
		byte[] result = new byte[head + marker.Length + tail];
		Buffer.BlockCopy(source, 0, result, 0, head);
		Buffer.BlockCopy(marker, 0, result, head, marker.Length);
		Buffer.BlockCopy(source, source.Length - tail, result, head + marker.Length, tail);
		return result;
	}

	private static string DetectReportPluginVersion(string jsonBody, List<Tuple<string, string>> logs)
	{
		try
		{
			if (JsonNode.Parse(jsonBody) is JsonObject root
				&& root["ProcessData"] is JsonObject pd
				&& pd[VersionProcessDataKey] is JsonValue v
				&& v.TryGetValue<string>(out string? existing)
				&& !string.IsNullOrWhiteSpace(existing))
			{
				return existing;
			}
		}
		catch (Exception)
		{
		}

		foreach (var log in logs)
		{
			if (string.IsNullOrEmpty(log?.Item2)) continue;
			var match = LogVersionPattern.Match(log.Item2);
			if (match.Success && !string.IsNullOrWhiteSpace(match.Groups[1].Value))
			{
				return match.Groups[1].Value;
			}
		}
		return MpPlugin.Version;
	}

	private static bool ReportBelongsToSe2Online(string jsonBody, List<Tuple<string, string>>? logs)
	{
		if (!string.IsNullOrEmpty(jsonBody) && jsonBody.Contains(VersionProcessDataKey, StringComparison.Ordinal))
		{
			return true;
		}
		if (logs != null)
		{
			foreach (var log in logs)
			{
				if (!string.IsNullOrEmpty(log?.Item2) && log.Item2.Contains("Y51_SE2Online", StringComparison.Ordinal))
				{
					return true;
				}
			}
		}
		return false;
	}

	private static string EnsureProcessDataMetadata(string jsonBody, string pluginVersion)
	{
		try
		{
			if (JsonNode.Parse(jsonBody) is JsonObject root)
			{
				if (root["ProcessData"] is not JsonObject processData)
				{
					processData = new JsonObject();
					root["ProcessData"] = processData;
				}
				if (processData[VersionProcessDataKey] == null)
				{
					processData[VersionProcessDataKey] = pluginVersion;
				}
				if (processData[RoleProcessDataKey] == null)
				{
					processData[RoleProcessDataKey] = CurrentRole();
				}
				if (processData[LoaderProcessDataKey] == null)
				{
					processData[LoaderProcessDataKey] = CurrentLoader();
				}
				return root.ToJsonString();
			}
		}
		catch (Exception)
		{
		}
		return jsonBody;
	}

	private sealed class Se2OnlineCrashHttp : IPlatformHttp
	{
		private readonly IPlatformHttp _inner;

		public Se2OnlineCrashHttp(IPlatformHttp inner)
		{
			_inner = inner;
		}

		public Keen.VRage.Library.Threading.Task<(HttpStatusCode, string?)> SendRequestAsync(string url, IPlatformHttp.Data[] parameters, IPlatformHttp.Method method, object taskLifetime)
		{
			if (!IsAllowedNonKeenUrl(url))
			{
				return KTask.FromResult<(HttpStatusCode, string?)>((HttpStatusCode.Forbidden, "Blocked Keen crash endpoint"));
			}
			return _inner.SendRequestAsync(url, parameters, method, taskLifetime);
		}

		public Keen.VRage.Library.Threading.Task<HttpStatusCode> DownloadAsync(string url, FileHandleWritable file, IPlatformHttp.ProgressDelegate? progressCallback, object taskLifetime)
			=> _inner.DownloadAsync(url, file, progressCallback, taskLifetime);

		public Keen.VRage.Library.Threading.Task<(HttpStatusCode, string?)> SendFormattedCrashReportAsync(
			string url,
			string jsonBody,
			List<Tuple<string, string>> logs,
			List<Tuple<string, byte[]>> additionalFiles,
			IPlatformHttp.Method method,
			object taskLifetime)
		{
			return ForwardOrDropAsync(jsonBody, logs, additionalFiles);
		}

		private static bool IsAllowedNonKeenUrl(string? url)
			=> string.IsNullOrEmpty(url) || !url.Contains("crashlogs", StringComparison.OrdinalIgnoreCase);

		private static async Task<(HttpStatusCode, string?)> ForwardOrDropAsync(
			string jsonBody,
			List<Tuple<string, string>>? logs,
			List<Tuple<string, byte[]>>? additionalFiles)
		{
			var crashHandler = Singleton<CrashHandler>.Instance;
			if (!ShouldSendClientReport(crashHandler))
			{
				return (HttpStatusCode.OK, "Crash reporting disabled for this session");
			}

			// A sudden-death report from an earlier unmodded vanilla session should neither go to Keen from a modded process
			// nor pollute SE2 Online's crash tracker; return OK so CrashHandler marks it handled.
			if (!ReportBelongsToSe2Online(jsonBody, logs))
			{
				GameLog.Instance.Info("crash redirect: skipping pending report from an unmodded session");
				return (HttpStatusCode.OK, "Skipped unmodded report");
			}

			string? endpoint = ResolveEndpointUrl();
			if (endpoint == null)
			{
				return (HttpStatusCode.OK, "SE2 Online crash endpoint disabled");
			}

			return await SendMultipartReportAsync(endpoint, jsonBody, logs, additionalFiles).ConfigureAwait(false);
		}
	}
}
