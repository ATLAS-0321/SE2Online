using System;
using System.Linq;
using HarmonyLib;
using Keen.Game2.Client.GameSystems.CameraSystems.Modes;
using Keen.Game2.Client.WorldObjects.Character;
using Keen.Game2.Simulation.WorldObjects.Characters;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Pilotable;
using Keen.Game2.Simulation.WorldObjects.Movement;
using Keen.Game2.Simulation.WorldObjects.Shared.Movement;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.CoreData;
using Keen.VRage.Library.Mathematics;
using Y51_SE2Online.Core;
using Y51_SE2Online.SyncEngine;

namespace Y51_SE2Online.KeenNetcode;

/// <summary>Local first-person yaw while the Linux compatibility layer keeps character physics server-driven.</summary>
internal static class LocalCameraYaw
{
    private const float MaxPreview = MathF.PI / 4;
    private static readonly object Gate = new();
    private static readonly CameraYawBuffer Pending = new();
    private static Entity? _character;
    private static Quaternion _serverRotation;
    private static bool _reported;

    public static void Install(Harmony harmony)
    {
        if (!OperatingSystem.IsLinux() || MpPlugin.LaunchArgs.Contains(MpOptions.Prefix + "locallook:off"))
            return;

        harmony.Patch(AccessTools.Method(typeof(CharacterMovementControlComponent),
            nameof(CharacterMovementControlComponent.RequestMovementChange)),
            postfix: new HarmonyMethod(typeof(LocalCameraYaw), nameof(InputPostfix)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(FirstPersonCameraComponent), "UpdatePitchRotation"),
            postfix: new HarmonyMethod(typeof(LocalCameraYaw), nameof(CameraPostfix)));
        GameLog.Instance.Info("Local first-person camera yaw is available for server-driven Linux characters.");
    }

    private static bool CanPreview(Entity? character)
    {
        var app = MpPlugin.App;
        if (character == null || !AdminAccess.Joined || app?.ClientSession?.Scene != character.Scene
            || app.ServerSession != null || ReferenceEquals(character, OwnMotion.Driving))
            return false;

        return character.TryGet<CharacterMovementComponent>()?.CurrentMovementState == CharacterMovementState.Ground
            && character.AsInterface<ISeatable>()?.CurrentSeat == null
            && !character.Data.Has<FreeLookActiveTag>();
    }

    private static void InputPostfix(CharacterMovementControlComponent __instance)
    {
        var character = __instance.Entity;
        if (!CanPreview(character) || !character.Data.TryGet<ControlData>(out var control))
            return;

        float yaw = -control.Rotation.Y;
        if (!float.IsFinite(yaw) || yaw == 0)
            return;

        lock (Gate)
        {
            var now = MpClock.NowMs();
            var rotation = character.Data.GetWorldTransform().Orientation;
            if (!ReferenceEquals(_character, character))
            {
                Reset();
                _character = character;
                _serverRotation = rotation;
            }
            Update(rotation, now);
            Pending.Add(now, yaw);
            if (!_reported)
            {
                _reported = true;
                GameLog.Instance.Info("Local camera yaw preview is active for this Linux character.");
            }
        }
    }

    private static void CameraPostfix(FirstPersonCameraComponent __instance, Entity ____topLevelParent)
    {
        lock (Gate)
        {
            var character = ____topLevelParent;
            if (!ReferenceEquals(character, _character) || !CanPreview(character)
                || !character.Data.TryGet<LookOffsetData>(out var look))
            {
                Reset();
                return;
            }

            Update(character.Data.GetWorldTransform().Orientation, MpClock.NowMs());
            float preview = Math.Clamp(Pending.Angle, -MaxPreview, MaxPreview);
            // This is the camera's relative orientation. Never write the character's
            // transform, input packet or Havok state from this preview.
            __instance.Data.GetWritePtr<RelativeTransform>().Orientation =
                Quaternion.CreateFromAxisAngle(Vector3.Up, preview) * look.GetOffsetRotation();
        }
    }

    private static void Update(Quaternion rotation, long now)
    {
        var delta = Quaternion.Inverse(_serverRotation) * rotation;
        _serverRotation = rotation;
        float observed = MathF.IEEERemainder(2f * MathF.Atan2(delta.Y, delta.W), MathF.Tau);
        if (!float.IsFinite(observed) || Math.Abs(observed) > MaxPreview)
        {
            Pending.Clear();
            return;
        }
        Pending.Reconcile(observed, now);
    }

    private static void Reset()
    {
        _character = null;
        Pending.Clear();
        _reported = false;
    }
}
