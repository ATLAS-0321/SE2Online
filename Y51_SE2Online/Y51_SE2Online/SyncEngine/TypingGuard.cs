using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Input;
using HarmonyLib;
using Keen.VRage.Input;
using Y51_SE2Online.Core;

namespace Y51_SE2Online.SyncEngine;

/// <summary>
/// While any text box has keyboard focus (chat, admin panel, a terminal rename), other plugins' hotkeys stay quiet.
/// Plugins poll the keyboard in <see cref="InputDeviceManager.OnBeforeProcessInput"/>, so typing an N in chat toggled
/// Night Vision. For that frame only the game's and SE2 Online's own handlers run.
/// </summary>
internal static class TypingGuard
{
	private static volatile TextBox? _focused;
	private static readonly HashSet<string> Logged = new();

	internal static bool Typing => _focused != null;

	internal static void Install(Harmony harmony)
	{
		InputElement.GotFocusEvent.AddClassHandler<TextBox>((box, _) => _focused = box);
		InputElement.LostFocusEvent.AddClassHandler<TextBox>((box, _) => { if (ReferenceEquals(_focused, box)) _focused = null; });
		harmony.Patch(AccessTools.Method(typeof(InputDeviceManager), nameof(InputDeviceManager.ProcessInput)),
			prefix: new HarmonyMethod(typeof(TypingGuard), nameof(Prefix)), finalizer: new HarmonyMethod(typeof(TypingGuard), nameof(Finalizer)));
	}

	private static bool Trusted(Assembly? assembly)
	{
		if (assembly == null || assembly == typeof(TypingGuard).Assembly) return true;
		string name = assembly.GetName().Name ?? "";
		return name.StartsWith("VRage", StringComparison.Ordinal) || name.StartsWith("Game2", StringComparison.Ordinal) || name.StartsWith("Keen", StringComparison.Ordinal);
	}

	// shortcut: a plugin that subscribes or unsubscribes during the held frame is reverted by the restore, rare enough to ignore.
	private static void Prefix(ref Action<InputDeviceManager>? ___OnBeforeProcessInput, out Action<InputDeviceManager>? __state)
	{
		__state = null;
		if (_focused == null || ___OnBeforeProcessInput is not { } all) return;
		Action<InputDeviceManager>? kept = null;
		foreach (var handler in all.GetInvocationList())
		{
			var assembly = handler.Method.DeclaringType?.Assembly;
			if (Trusted(assembly)) kept += (Action<InputDeviceManager>)handler;
			else if (Logged.Add(assembly!.GetName().Name ?? "?")) GameLog.Instance.Info($"typing guard: {assembly.GetName().Name}'s hotkeys wait while a text box has focus");
		}
		__state = all;
		___OnBeforeProcessInput = kept;
	}

	private static void Finalizer(ref Action<InputDeviceManager>? ___OnBeforeProcessInput, Action<InputDeviceManager>? __state)
	{
		if (__state != null) ___OnBeforeProcessInput = __state;
	}
}
