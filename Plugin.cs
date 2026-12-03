using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using Comfort.Common;
using EFT;
using EFT.Animations;
using EFT.Interactive;
using EFT.CameraControl;
using SPT.Reflection.Patching;
using UnityEngine;

namespace NoMoreInertia
{
    [BepInPlugin("com.meowcat.nomoreinertia", "No More Inertia", "1.0.1")]
    public class Plugin : BaseUnityPlugin
    {
        internal static ManualLogSource Log;
        internal sealed class ConfigurationManagerAttributes { public bool? IsAdvanced; }
        public static ConfigEntry<bool> RemoveInertia;
        public static ConfigEntry<bool> SnappyLean;
        public static ConfigEntry<bool> NoAimingSlowdown;
        public static ConfigEntry<bool> NoBushSlowdown;
        public static ConfigEntry<bool> RemoveCameraRoll;
        public static ConfigEntry<float> DirectionTurnSpeed;
        public static ConfigEntry<float> WalkIntensity;
        public static ConfigEntry<bool> DebugTelemetry;
        public static ConfigEntry<float> SprintDirectionLerp;

        private readonly List<ModulePatch> _patches = new();

        private void Awake()
        {
            Log = Logger;

            RemoveInertia = Config.Bind("1. Movement", "Remove Inertia", true,
                "Removes movement inertia, acceleration lag, and strafe turnaround sluggishness (turning off mid-session requires a game restart to fully restore vanilla curves).");

            SnappyLean = Config.Bind("1. Movement", "Snappy Lean (Legacy Tilt)", true,
                "Uses Tarkov's pre-inertia LegacySmoothTilt for instant, crisp Q/E leaning.");

            NoAimingSlowdown = Config.Bind("1. Movement", "No Aiming Slowdown", true,
                "Prevents ADS from slowing down your movement speed.");

            NoBushSlowdown = Config.Bind("1. Movement", "No Bush Slowdown", true,
                "Prevents bushes from slowing you down while preserving water slowdown.");

            RemoveCameraRoll = Config.Bind("2. Camera", "Remove Camera Roll Tilt", true,
                "Disables head/camera horizon roll during sharp turns (reduces motion sickness). Takes effect on weapon init/equip.");

            DirectionTurnSpeed = Config.Bind("1. Movement", "Direction Turn Speed", 60f,
                new ConfigDescription("Controls MinDirectionBlendTime (higher = snappier reversals, lower = smoother glide). 30-50 is the arcade sweet spot; 100 = instant.",
                new AcceptableValueRange<float>(5f, 100f)));

            WalkIntensity = Config.Bind("2. Camera", "Walk Bob Intensity", 0.0f,
                new ConfigDescription("Scales footstep and sprint-stop camera/weapon bobbing (0 = completely flat arcade glide, 0.1 = subtle, 1.0 = vanilla).",
                new AcceptableValueRange<float>(0f, 1f)));
            
            DebugTelemetry = Config.Bind("3. Debug", "Enable Movement Telemetry", false,
                "Logs frame-by-frame movement, camera delta, and state transition telemetry on start, stop, and direction reversals.");
            
            SprintDirectionLerp = Config.Bind("1. Movement", "Sprint Direction Lerp", 15f,
                new ConfigDescription(
                "Controls how smoothly sprint direction blends when changing directions or panning while sprinting (lower = smoother sprint turns, 60 = match walk).",
                new AcceptableValueRange<float>(5f, 60f),
                new ConfigurationManagerAttributes { IsAdvanced = true }));

            EnablePatch(new LocalPlayerMovementPatch());
            EnablePatch(new MoveRotationPatch());
            EnablePatch(new AnimatorDeltaRotationPatch());
            EnablePatch(new InertiaGetterPatch());
            EnablePatch(new SnappyLeanPatch());
            EnablePatch(new AimingSlowdownPatch());
            EnablePatch(new BushSlowdownPatch());
            EnablePatch(new CameraRollPatch());
            EnablePatch(new DeltaRotationPatch());
            EnablePatch(new FlattenBodyRollPatch());

            Logger.LogInfo("No More Inertia 1.0.1 loaded.");
        }

        private void EnablePatch(ModulePatch patch)
        {
            patch.Enable();
            _patches.Add(patch);
        }

        private void OnDestroy()
        {
            foreach (var patch in _patches)
            {
                patch.Disable();
            }
            _patches.Clear();
            LocalPlayerMovementPatch.Reset();
        }
    }

    /// <summary>
    /// Configures GlobalConfiguration.Inertia and EFTHardSettings per player instance, zeroes local player's
    /// side/diagonal/sprint-brake inertia every frame, and provides crisp takeoff/stop transitions (AI bots untouched).
    /// </summary>
    internal class LocalPlayerMovementPatch : ModulePatch
    {
        private static int _appliedPlayerId;
        internal static void Reset() => _appliedPlayerId = 0;

        private static int _logFrames;
        private static float _logCooldown;
        private static bool _wasMoving;
        private static Vector2 _prevMoveDir;
        private static Vector3 _prevBodyPos;
        private static Vector3 _prevCamPos;
        private static float _prevYaw;
        private static float _prevBodyYaw;

        protected override MethodBase GetTargetMethod() =>
            typeof(MovementContext).GetMethod(nameof(MovementContext.ManualUpdate), BindingFlags.Public | BindingFlags.Instance);

        [PatchPostfix]
        private static void Postfix(MovementContext __instance, Player ____player)
        {
            if (____player == null || !____player.IsYourPlayer)
                return;

            if (Plugin.RemoveInertia.Value)
            {
                if (_appliedPlayerId != ____player.GetInstanceID() && EFTHardSettings.Instance != null && Singleton<GlobalConfiguration>.Instantiated)
                {
                    var s = EFTHardSettings.Instance;
                    s.CHARACTER_SPEED_CHANGING_SPEED = 1000f;
                    s.DIRECTION_LERP_SPEED = Plugin.DirectionTurnSpeed.Value;
                    s.IdleStateMotionPreservation = 0f;
                    s.InertiaInputMaxSpeed = 1000f;
                    s.sprintSpeedInertiaCurve = AnimationCurve.Constant(0f, 10f, 1f);
                    s.PoseInertiaOverFallDistance = AnimationCurve.Constant(0f, 10f, 0f);
                    s.PoseInertiaDamp = AnimationCurve.Constant(0f, 10f, 0f);

                    var inertia = Singleton<GlobalConfiguration>.Instance.Inertia;
                    inertia.MoveTimeRange = Vector2.zero;
                    inertia.DiagonalStayTimeRange = Vector2.zero;
                    inertia.MaxTimeWithoutInput = new Vector2(0.06f, 0.06f);
                    inertia.SuddenChangesSmoothness = 1000f;

                    _appliedPlayerId = ____player.GetInstanceID();
                }

                if (Singleton<GlobalConfiguration>.Instantiated)
                {
                    Singleton<GlobalConfiguration>.Instance.Inertia.MinDirectionBlendTime =
                        1f / Mathf.Max(5f, Plugin.DirectionTurnSpeed.Value);
                }

                var phys = ____player.Physical;
                if (phys != null)
                {
                    phys.Inertia = 0f;
                    phys.MoveSideInertia = 0f;
                    phys.MoveDiagonalInertia = 0f;
                }

                if (EFTHardSettings.Instance != null)
                {
                    EFTHardSettings.Instance.DIRECTION_LERP_SPEED =
                        (phys != null && phys.Sprinting) ? Plugin.SprintDirectionLerp.Value : Plugin.DirectionTurnSpeed.Value;
                }

                __instance.WalkInertia = 0f;
                __instance.SprintBrakeInertia = 0f;
                __instance.TiltInertia = 0f;

                if (phys != null && !phys.Sprinting)
                {
                    Vector2 inputDir = __instance.CurrentState is MovePlayerState moveState
                        ? moveState.Direction
                        : __instance.MovementDirection;
                    bool hasMoveInput = inputDir.sqrMagnitude > 0.01f;

                    if (hasMoveInput)
                    {
                        __instance.SmoothedCharacterMovementSpeed = __instance.ClampedSpeed;
                        if (__instance.MovementDirection.sqrMagnitude > 0.01f)
                        {
                            float turnBlend = 1f - Mathf.Exp(-Plugin.DirectionTurnSpeed.Value * Time.deltaTime);
                            __instance.MovementDirection = Vector2.Lerp(__instance.MovementDirection, inputDir, turnBlend);
                        }
                        else
                        {
                            __instance.MovementDirection = inputDir;
                        }
                    }
                    else
                    {
                        float smoothFactor = __instance.CurrentState is IdlePlayerState ? 25f : 15f;
                        __instance.SmoothedCharacterMovementSpeed = Mathf.MoveTowards(
                            __instance.SmoothedCharacterMovementSpeed, 0f, Time.deltaTime * smoothFactor);
                    }
                }

                var pwa = ____player.ProceduralWeaponAnimation;
                if (pwa != null && pwa.Walk != null)
                {
                    pwa.Walk.Intensity = Plugin.WalkIntensity.Value;
                }

                if (Plugin.DebugTelemetry.Value)
                {
                    var bodyTf = __instance.PlayerTransform;
                    var camTf = Camera.main != null ? Camera.main.transform : null;
                    Vector3 bodyPos = bodyTf != null ? bodyTf.position : Vector3.zero;
                    Vector3 camPos = camTf != null ? camTf.position : Vector3.zero;
                    float bodyYaw = bodyTf != null ? bodyTf.eulerAngles.y : 0f;
                    float yaw = __instance.Yaw;

                    Vector2 rawDir = __instance.CurrentState is MovePlayerState ms ? ms.Direction : __instance.MovementDirection;
                    bool isMoving = rawDir.sqrMagnitude > 0.01f || (phys != null && phys.Sprinting);
                    bool reversed = isMoving && _wasMoving && _prevMoveDir.sqrMagnitude > 0.01f &&
                                    Vector2.Dot(rawDir.normalized, _prevMoveDir.normalized) < -0.5f;

                    if (_logCooldown > 0f) _logCooldown -= Time.deltaTime;

                    if (_logFrames == 0 && _logCooldown <= 0f && (isMoving != _wasMoving || reversed))
                    {
                        _logFrames = 45;
                        _logCooldown = 1.5f;
                        string reason = reversed ? "REVERSE" : (isMoving ? "START" : "STOP");
                        Plugin.Log.LogWarning($"=== TELEMETRY ({reason}) ===");
                    }

                    if (_logFrames > 0)
                    {
                        _logFrames--;
                        float dBodyMm = new Vector2(bodyPos.x - _prevBodyPos.x, bodyPos.z - _prevBodyPos.z).magnitude * 1000f;
                        float dCamMm = new Vector2(camPos.x - _prevCamPos.x, camPos.z - _prevCamPos.z).magnitude * 1000f;
                        float dYaw = Mathf.DeltaAngle(_prevYaw, yaw);
                        float dBodyYaw = Mathf.DeltaAngle(_prevBodyYaw, bodyYaw);

                        Plugin.Log.LogWarning(
                            $"f={Time.frameCount} dt={Time.deltaTime * 1000f:F1}ms st={__instance.CurrentState?.Name} " +
                            $"spd={__instance.SmoothedCharacterMovementSpeed:F2}/{__instance.ClampedSpeed:F2} " +
                            $"raw=({rawDir.x:F1},{rawDir.y:F1}) mov=({__instance.MovementDirection.x:F2},{__instance.MovementDirection.y:F2}) " +
                            $"dBody={dBodyMm:F1}mm dCam={dCamMm:F1}mm dYaw={dYaw:F2} dBYaw={dBodyYaw:F2}");
                    }

                    _wasMoving = isMoving;
                    _prevMoveDir = rawDir;
                    _prevBodyPos = bodyPos;
                    _prevCamPos = camPos;
                    _prevYaw = yaw;
                    _prevBodyYaw = bodyYaw;
                }
            }
        }
    }

    /// <summary>
    /// Smoothly converges MovePlayerState/SprintPlayerState yaw to MovementContext.Yaw for the local player,
    /// absorbing idle twist without 1-frame yaw snaps or variable speed surges (AI bots untouched).
    /// </summary>
    internal class MoveRotationPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() =>
            typeof(MovePlayerState).GetMethod(nameof(MovePlayerState.UpdateRotation), BindingFlags.Public | BindingFlags.Instance);

        [PatchPrefix]
        private static bool Prefix(MovePlayerState __instance, float deltaTime)
        {
            if (!Plugin.RemoveCameraRoll.Value || __instance.MovementContext == null || __instance.MovementContext.IsAI)
                return true;

            __instance.UpdateRotationSpeed(deltaTime);
            float t = 1f - Mathf.Exp(-35f * deltaTime);
            __instance._smoothedYawRotation = Mathf.LerpAngle(__instance._smoothedYawRotation, __instance.MovementContext.Yaw, t);
            __instance.MovementContext.ApplyRotation(Quaternion.AngleAxis(__instance._smoothedYawRotation, Vector3.up));
            return false;
        }
    }

    /// <summary>
    /// Forces MovementContext.AnimatorDeltaRotation getter to return Quaternion.identity for the local player
    /// so Animator diagonal/turn-step clips never inject rotation jitter (AI bots untouched).
    /// </summary>
    internal class AnimatorDeltaRotationPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() =>
            typeof(MovementContext).GetProperty(nameof(MovementContext.AnimatorDeltaRotation), BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod();

        [PatchPostfix]
        private static void Postfix(MovementContext __instance, ref Quaternion __result)
        {
            if (Plugin.RemoveCameraRoll.Value && !__instance.IsAI)
            {
                __result = Quaternion.identity;
            }
        }
    }

    /// <summary>
    /// Forces MovementContext.Inertia getter to return 0f for the local player (AI bots untouched).
    /// </summary>
    internal class InertiaGetterPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() =>
            typeof(MovementContext).GetProperty(nameof(MovementContext.Inertia), BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod();

        [PatchPostfix]
        private static void Postfix(MovementContext __instance, ref float __result)
        {
            if (Plugin.RemoveInertia.Value && !__instance.IsAI)
            {
                __result = 0f;
            }
        }
    }

    /// <summary>
    /// Replaces InertiaSmoothTilt with LegacySmoothTilt for snappy, pre-inertia Q/E leaning on the local player.
    /// </summary>
    internal class SnappyLeanPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() =>
            typeof(MovementContext).GetMethod(nameof(MovementContext.InertiaSmoothTilt), BindingFlags.Public | BindingFlags.Instance);

        [PatchPrefix]
        private static bool Prefix(MovementContext __instance, float smoothDiff, float deltaTime)
        {
            if (!Plugin.SnappyLean.Value || __instance.IsAI)
                return true;

            __instance.LegacySmoothTilt(smoothDiff, deltaTime);
            return false;
        }
    }

    /// <summary>
    /// Prevents ADS from applying movement speed slowdown to the local player.
    /// </summary>
    internal class AimingSlowdownPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() =>
            typeof(MovementContext).GetMethod(nameof(MovementContext.SetAimingSlowdown), BindingFlags.Public | BindingFlags.Instance);

        [PatchPrefix]
        private static bool Prefix(MovementContext __instance, bool isAiming)
        {
            if (!Plugin.NoAimingSlowdown.Value || __instance.IsAI)
                return true;

            if (isAiming)
                return false;

            return true;
        }
    }

    /// <summary>
    /// Ignores bush speed penalties on the local player while preserving water slowdowns.
    /// </summary>
    internal class BushSlowdownPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() =>
            typeof(MovementContext).GetMethod(nameof(MovementContext.OnEnterObstacle), BindingFlags.Public | BindingFlags.Instance);

        [PatchPrefix]
        private static bool Prefix(MovementContext __instance, ObstacleCollider obstacle)
        {
            if (!Plugin.NoBushSlowdown.Value || __instance.IsAI || obstacle == null)
                return true;

            if (obstacle.HasSwampSpeedLimit)
                return false;

            return true;
        }
    }

    /// <summary>
    /// Removes head/camera roll tilt and strafe-reversal motion sway on the local player's weapon/camera rig.
    /// </summary>
    internal class CameraRollPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() =>
            typeof(ProceduralWeaponAnimation).GetMethod(nameof(ProceduralWeaponAnimation.InitTransforms), BindingFlags.Public | BindingFlags.Instance);

        [PatchPostfix]
        private static void Postfix(ProceduralWeaponAnimation __instance)
        {
            var localPlayer = Singleton<GameWorld>.Instance?.MainPlayer;
            if (localPlayer == null || localPlayer.ProceduralWeaponAnimation != __instance)
                return;

            if (Plugin.RemoveCameraRoll.Value)
            {
                __instance.HandsContainer.CameraRotation.InputIntensity = 0f;
            }

            if (Plugin.RemoveInertia.Value)
            {
                if (__instance.MotionReact != null)
                    __instance.MotionReact.Intensity = 0f;
            }
        }
    }

    /// <summary>
    /// Zeroes Animator delta-rotation kicks for the local player so sprint-stop and
    /// direction-reversal turns are smooth without pelvis turn-step jolts (AI bots untouched).
    /// </summary>
    internal class DeltaRotationPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() =>
            typeof(MovementContext).GetMethod(nameof(MovementContext.PlayerAnimatorSetDeltaRotation), BindingFlags.Public | BindingFlags.Instance);

        [PatchPrefix]
        private static void Prefix(MovementContext __instance, ref float movementContextPitch)
        {
            if (!Plugin.RemoveCameraRoll.Value || __instance.IsAI)
                return;

            movementContextPitch = 0f;
        }
    }


    /// <summary>
    /// Strips micro-pitch/roll jitter from AnimatorDeltaRotation and smooths state-transition yaw steps
    /// during local player turns so stopping while turning has zero camera jolt (AI bots untouched).
    /// </summary>
    internal class FlattenBodyRollPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() =>
            typeof(MovementContext).GetMethod(nameof(MovementContext.ApplyRotation), BindingFlags.Public | BindingFlags.Instance);

        [PatchPrefix]
        private static void Prefix(MovementContext __instance, ref Quaternion rotation)
        {
            if (!Plugin.RemoveCameraRoll.Value || __instance.IsAI)
                return;

            Vector3 euler = rotation.eulerAngles;
            rotation = Quaternion.Euler(0f, euler.y, 0f);
        }
    }
}
