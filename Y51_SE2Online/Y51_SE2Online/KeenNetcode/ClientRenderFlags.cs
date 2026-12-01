using System;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;
using Keen.Game2;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.Render.Contracts;
using Keen.VRage.Render.Data;
using Y51_SE2Online.Core;
using Y51_SE2Online.Sync;
using Y51_SE2Online.SyncEngine;

namespace Y51_SE2Online.KeenNetcode;

/// <summary>
/// Resets <see cref="SystemSettings.AllowIncompleteFrames"/> and <see cref="SystemSettings.LimitPerFrameWork"/> on
/// joined network clients once loading finishes. Keen only resets them in
/// <c>InProcessServerWorldTickComponent.BeforeTick</c>, which does not exist on network clients, leaving
/// <c>AllowIncompleteFrames</c> stuck at <c>true</c> and <c>LimitPerFrameWork</c> stuck at <c>false</c> for the entire
/// session.
/// -y51online:renderflags:off disables this fix for A/B testing.
/// </summary>
internal static class ClientRenderFlags
{
	private static readonly bool Off = MpPlugin.LaunchArgs.Contains(MpOptions.Prefix + "renderflags:off");

	private static Session _session;
	private static long _sessionStartMs;
	private static long _ticks;
	private static int _switches;
	private static long _totalStopwatchTicks;
	private static long _maxStopwatchTicks;

	public static void Install(Harmony harmony)
	{
		if (Dedicated.DedicatedRuntime.Headless) return;
		if (Off)
		{
			GameLog.Instance.Info("render flags: disabled by launch option (-y51online:renderflags:off)");
			return;
		}
		harmony.Patch(
			EngineMembers.Method(HookTargets.ClientBeforeTick),
			postfix: new HarmonyMethod(typeof(ClientRenderFlags), nameof(BeforeTickPostfix)));
	}

	internal static void Reset() => LogSummaryAndClear("session reset");

	private static void BeforeTickPostfix(ClientWorldTickComponent __instance)
	{
		long started = 0;
		try
		{
			var app = MpPlugin.App;
			if (app == null)
			{
				GameLog.Instance.WarnOnce("client-render-flags-no-app", "render flags: MpPlugin.App is null in ClientWorldTickComponent.BeforeTick");
				return;
			}
			// Singleplayer and host run InProcessServerWorldTickComponent, which already manages these flags.
			if (app.Server() != null) return;
			if (!__instance.CanTick) return;

			started = Stopwatch.GetTimestamp();

			var session = __instance.Session;
			if (session == null) return;
			var rc = session.TryGet<RenderContracts>();
			if (rc == null) return;

			var renderSettings = rc.GetSettings();
			SystemSettings s = renderSettings.SystemSettings;

			bool syncLoading = __instance.IsSyncLoadingFrame;
			bool joinLoading = ClientWorld.Current != null
				&& ClientWorld.Progress.Stage is >= JoinStage.Receiving and < JoinStage.Playing;
			bool streaming = syncLoading
				|| LoadReadiness.Active
				|| JoinStatusUi.ScreenHeld
				|| joinLoading;

			if (!ReferenceEquals(_session, session))
			{
				if (_session != null) LogSummaryAndClear("new session");
				_session = session;
				_sessionStartMs = MpClock.NowMs();
				GameLog.Instance.Info($"render flags: initial client tick AllowIncompleteFrames={s.AllowIncompleteFrames}, LimitPerFrameWork={s.LimitPerFrameWork} (syncLoading={syncLoading}, loadReadiness={LoadReadiness.Active}, screenHeld={JoinStatusUi.ScreenHeld}, stage={ClientWorld.Progress.Stage})");
			}
			_ticks++;

			bool wantAllowIncomplete = syncLoading;
			bool wantLimitWork = !streaming;

			if (s.AllowIncompleteFrames != wantAllowIncomplete || s.LimitPerFrameWork != wantLimitWork)
			{
				bool prevIncomplete = s.AllowIncompleteFrames;
				bool prevLimit = s.LimitPerFrameWork;
				s.AllowIncompleteFrames = wantAllowIncomplete;
				s.LimitPerFrameWork = wantLimitWork;
				renderSettings.SystemSettings = s;
				_switches++;
				long elapsedMs = MpClock.NowMs() - _sessionStartMs;
				GameLog.Instance.Info($"render flags: AllowIncompleteFrames {prevIncomplete}->{wantAllowIncomplete}, LimitPerFrameWork {prevLimit}->{wantLimitWork} (tick={_ticks}, t=+{elapsedMs}ms, syncLoading={syncLoading}, loadReadiness={LoadReadiness.Active}, screenHeld={JoinStatusUi.ScreenHeld}, stage={ClientWorld.Progress.Stage})");
			}
		}
		catch (Exception ex)
		{
			GameLog.Instance.WarnOnce("client-render-flags", $"render flags: BeforeTick postfix failed ({ex.GetType().Name}: {ex.Message})");
		}
		finally
		{
			if (started != 0)
			{
				long dt = Stopwatch.GetTimestamp() - started;
				_totalStopwatchTicks += dt;
				if (dt > _maxStopwatchTicks) _maxStopwatchTicks = dt;
			}
		}
	}

	private static void LogSummaryAndClear(string reason)
	{
		if (_session != null || _ticks > 0 || _switches > 0)
		{
			double toMs = 1000.0 / Stopwatch.Frequency;
			double totalMs = _totalStopwatchTicks * toMs;
			double maxMs = _maxStopwatchTicks * toMs;
			GameLog.Instance.Info($"render flags: session summary ({reason}): switches={_switches}, ticks={_ticks}, total={totalMs:0.00}ms, max={maxMs:0.000}ms");
		}
		_session = null;
		_sessionStartMs = 0;
		_ticks = 0;
		_switches = 0;
		_totalStopwatchTicks = 0;
		_maxStopwatchTicks = 0;
	}
}
