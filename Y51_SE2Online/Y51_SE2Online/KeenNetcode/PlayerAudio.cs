using System;
using System.Collections.Concurrent;
using System.Threading;
using HarmonyLib;
using Keen.Game2.Client.GameSystems.PlayerControl;
using Keen.Game2.Client.WorldObjects.Character.Effects;
using Keen.Game2.Client.WorldObjects.CubeBlocks.Cockpit;
using Keen.Game2.Client.WorldObjects.CubeBlocks.Effects;
using Keen.Game2.Simulation.WorldObjects.Characters;
using Keen.VRage.Audio.Components;
using Keen.VRage.Audio.EngineComponents;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.GameSystems.Audio;
using Keen.VRage.DCS.Components;
using Y51_SE2Online.Core;
using Y51_SE2Online.SyncEngine;

namespace Y51_SE2Online.KeenNetcode;

/// <summary>
/// 2.4's AudioGate fixes for sounds SE2 4.0 still plays for the wrong player:
/// - a cockpit starts its interior sound for whoever sits in it, so every player heard every other pilot's cockpit as
///   their own;
/// - a landing gear plays its lock sound as a 2D sound, heard at full volume from anywhere; it now plays at the block;
/// - another character's mag boot and crouch sounds played on this player's head; they now play at that character;
/// - another player's ship started its pilot's "thrusters out of environment" loop on this player's head.
/// </summary>
internal static class PlayerAudio
{
	public static void Install(Harmony harmony)
	{
		harmony.Patch(AccessTools.Method(typeof(CockpitAudioComponent), "PossessPilot"), prefix: new HarmonyMethod(typeof(PlayerAudio), nameof(CockpitPilotPrefix)));
		harmony.Patch(AccessTools.Method(typeof(CockpitAudioComponent), "UnpossessPilot"), prefix: new HarmonyMethod(typeof(PlayerAudio), nameof(CockpitReadyPrefix)));
		harmony.Patch(AccessTools.Method(typeof(MagneticBlockEffectsComponent), "PlayLockAudio"), prefix: new HarmonyMethod(typeof(PlayerAudio), nameof(MagneticLockPrefix)));
		foreach (string handler in new[] { "OnCharacterPhysicsStateChanged", "OnMagneticBootStateChanged", "OnCrouchingUpdate" })
			harmony.Patch(AccessTools.Method(typeof(CharacterMovementEffectsComponent), handler), prefix: new HarmonyMethod(typeof(PlayerAudio), nameof(CharacterSoundsPrefix)),
				finalizer: new HarmonyMethod(typeof(PlayerAudio), nameof(CharacterSoundsFinalizer)));
		harmony.Patch(AccessTools.Method(typeof(AudioEngineComponent), nameof(AudioEngineComponent.Play), new[] { typeof(AudioEvent), typeof(float), typeof(bool) }),
			prefix: new HarmonyMethod(typeof(PlayerAudio), nameof(GlobalPlayPrefix)));
		Type thrust = AccessTools.TypeByName("Keen.Game2.Client.WorldObjects.Shared.Movement.Effects.GridThrustEffectsComponent");
		_pilotedHere = AccessTools.FieldRefAccess<bool>(thrust, "_isPossessedByPlayer");
		harmony.Patch(AccessTools.Method(thrust, "WarnOutOfEnvironment"), prefix: new HarmonyMethod(typeof(PlayerAudio), nameof(ThrustWarningPrefix)));
	}

	/// <summary>A character owned by someone other than this game's player (another player or an NPC).</summary>
	private static bool IsOtherCharacter(Entity? character)
	{
		if (character == null || character.TryGet<CharacterLifeComponent>() == null || MpPlugin.App?.ClientSession() is not { } session) return false;
		var players = session.SessionComponents.TryGet<ClientPlayersSessionComponent>();
		return players != null && TeamPermissions.OwnerOf(character) != (long)players.LocalPlayerIdentity;
	}

	// A pilot set in the same batch that creates the cockpit arrives before the cockpit is in the scene, where SE2 4.0
	// creates its interior sound: the game's handler then threw and the crash handler closed the game (a co-op host's own
	// game, which applies the server's signals in process, without the network path's guards).
	private static bool CockpitPilotPrefix(CockpitAudioComponent __instance, Entity pilot) => __instance._snapshot != null && (!AdminAccess.InSession || !IsOtherCharacter(pilot));

	private static bool CockpitReadyPrefix(CockpitAudioComponent __instance) => __instance._snapshot != null;

	private static bool MagneticLockPrefix(MagneticBlockEffectsComponent __instance, string state)
	{
		if (!AdminAccess.InSession) return true;
		if (__instance._definition.OnLockStateChangedAudioEvent is not { } audioEvent) return false;
		var sound = __instance._audio.CreateAudioEventInstance3D(audioEvent);
		if (sound.TryGetParameterFromString(__instance._definition.LockStateToggleParameter, out var parameter)) sound.SetParameter(parameter, state);
		sound.UpdatePosition(__instance.Entity.Data.GetWorldTransform().Position);
		sound.Play();
		sound.Dispose();
		return false;
	}

	// CharacterMovementEffectsComponent plays mag boots off/on/proximity (zero gravity) and crouch down/up through the
	// global player (AudioManager.Play: an FMOD instance with no position), for every character: another player's played on
	// this player's head at full volume. They now play at that character through its SpatialAudioComponent, like its
	// footsteps (same events, so the same buses and volume settings). Played from the main thread (Tick): the crouch
	// handler runs in a job.
	[ThreadStatic] private static SpatialAudioComponent _placeAt;

	private static readonly ConcurrentQueue<(SpatialAudioComponent At, AudioEvent Sound, float Volume)> Placed = new();

	public static long OtherCharacterSounds;

	// Runs in the crouch job too: never throws there (the game's own sound then plays as before).
	private static void CharacterSoundsPrefix(CharacterMovementEffectsComponent __instance)
	{
		try { _placeAt = AdminAccess.InSession && IsOtherCharacter(__instance.Entity) ? __instance._audioComponent : null; }
		catch { _placeAt = null; }
	}

	private static Exception CharacterSoundsFinalizer(Exception __exception)
	{
		_placeAt = null;
		return __exception;
	}

	private static bool GlobalPlayPrefix(AudioEvent audioEvent, float volume)
	{
		if (_placeAt is not { } at) return true;
		Placed.Enqueue((at, audioEvent, volume));
		return false;
	}

	internal static void Tick()
	{
		while (Placed.TryDequeue(out var sound))
		{
			// One sound failing (its character going away meanwhile) must not stop the rest of MpMenu.Tick.
			try
			{
				if (EngineCodec.IsDead(sound.At.Entity)) continue;
				sound.At.PlayOneShot(sound.Sound, sound.Volume);
				if (Interlocked.Increment(ref OtherCharacterSounds) == 1)
					GameLog.Instance.Info($"player audio: another character's {sound.Sound} plays at that character, not on this player");
			}
			catch (Exception ex) { GameLog.Instance.WarnOnce("player-audio-place", $"player audio: could not place another character's sound ({ex.GetType().Name}: {ex.Message})"); }
		}
	}

	// GridThrustEffectsComponent.WarnOutOfEnvironment starts the pilot's "thrusters out of environment" warning: a looping
	// event made without a position (on the listener) and stopped only when the grid leaves the scene. Online every
	// player's game gets every grid's thrust classes (for the flames), so another player's ship started it on this player's
	// head until that ship left. Only this game's own pilot gets it; every ship's engine and thruster sounds stay where
	// they are.
	private static AccessTools.FieldRef<object, bool> _pilotedHere;

	private static int _warningsSkipped;

	private static bool ThrustWarningPrefix(object __instance)
	{
		if (!AdminAccess.InSession || _pilotedHere!(__instance)) return true;
		if (Interlocked.Increment(ref _warningsSkipped) == 1)
			GameLog.Instance.Info("player audio: another player's ship's thruster warning is left to its pilot");
		return false;
	}
}
