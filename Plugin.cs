using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using Comfort.Common;
using EFT;
using EFT.Animations;
using EFT.Interactive;
using SPT.Reflection.Patching;

namespace NoMoreInertia
{
    [BepInPlugin("com.codec.nomoreinertia", "No More Inertia", "1.0.0")]
    public class Plugin : BaseUnityPlugin
    {
        public static ConfigEntry<bool> RemoveInertia;
        public static ConfigEntry<bool> SnappyLean;
        public static ConfigEntry<bool> NoAimingSlowdown;
        public static ConfigEntry<bool> NoBushSlowdown;
        public static ConfigEntry<bool> RemoveCameraRoll;

        private void Awake()
        {
            RemoveInertia = Config.Bind("1. Movement", "Remove Inertia", true,
                "Removes inertia acceleration/deceleration lag and speed smoothing for instant WASD / directional reversals while keeping modern 4.1 sprint, vaulting, and doors intact.");

            SnappyLean = Config.Bind("1. Movement", "Snappy Lean (Legacy Tilt)", true,
                "Uses Tarkov's pre-inertia LegacySmoothTilt for instant, crisp Q/E leaning.");

            NoAimingSlowdown = Config.Bind("1. Movement", "No Aiming Slowdown", true,
                "Prevents ADS from slowing down your movement speed.");

            NoBushSlowdown = Config.Bind("1. Movement", "No Bush Slowdown", true,
                "Prevents bushes from slowing you down while preserving water slowdown.");

            RemoveCameraRoll = Config.Bind("2. Camera", "Remove Camera Roll Tilt", true,
                "Disables head/camera horizon roll during sharp turns (reduces motion sickness). Takes effect on weapon init/equip.");

            new LocalPlayerMovementPatch().Enable();
            new InertiaGetterPatch().Enable();
            new SnappyLeanPatch().Enable();
            new AimingSlowdownPatch().Enable();
            new BushSlowdownPatch().Enable();
            new CameraRollPatch().Enable();

            Logger.LogInfo("No More Inertia 1.0.0 loaded.");
        }
    }

    /// <summary>
    /// Zeroes out local player's MovementContext.Inertia and snaps SmoothedCharacterMovementSpeed
    /// to ClampedSpeed every frame (AI bots untouched).
    /// </summary>
    internal class LocalPlayerMovementPatch : ModulePatch
    {
        private static bool _appliedHardSettings;

        protected override MethodBase GetTargetMethod() =>
            typeof(MovementContext).GetMethod(nameof(MovementContext.ManualUpdate), BindingFlags.Public | BindingFlags.Instance);

        [PatchPostfix]
        private static void Postfix(MovementContext __instance, Player ____player)
        {
            if (__instance.IsAI || ____player == null)
                return;

            if (Plugin.RemoveInertia.Value)
            {
                if (!_appliedHardSettings && EFTHardSettings.Instance != null)
                {
                    EFTHardSettings.Instance.CHARACTER_SPEED_CHANGING_SPEED = 100f;
                    EFTHardSettings.Instance.DIRECTION_LERP_SPEED = 100f;
                    EFTHardSettings.Instance.IdleStateMotionPreservation = 0f;
                    _appliedHardSettings = true;
                }

                if (!____player.Physical.Sprinting)
                {
                    __instance.SmoothedCharacterMovementSpeed = __instance.ClampedSpeed;
                }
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
        private static bool Prefix(MovementContext __instance, float slowdown)
        {
            if (!Plugin.NoAimingSlowdown.Value || __instance.IsAI)
                return true;

            if (slowdown > 0f)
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
    /// Removes head/camera roll tilt on sharp turns for the local player's weapon/camera rig.
    /// </summary>
    internal class CameraRollPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() =>
            typeof(ProceduralWeaponAnimation).GetMethod(nameof(ProceduralWeaponAnimation.InitTransforms), BindingFlags.Public | BindingFlags.Instance);

        [PatchPostfix]
        private static void Postfix(ProceduralWeaponAnimation __instance)
        {
            if (!Plugin.RemoveCameraRoll.Value)
                return;

            var localPlayer = Singleton<GameWorld>.Instance?.MainPlayer;
            if (localPlayer != null && localPlayer.ProceduralWeaponAnimation == __instance)
            {
                __instance.HandsContainer.CameraRotation.InputIntensity = 0f;
            }
        }
    }
}
