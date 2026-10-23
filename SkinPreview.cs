using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using HooligansBot;
using UnityEngine;

[BepInPlugin("com.axion.skinpreview", "Skin Preview", "1.0.0")]
[Obfuscation(Exclude = true)]
public sealed class SkinPreviewPlugin : BaseUnityPlugin
{
    private const string PluginVersion = "1.0.0";
    private static SkinPreviewPlugin _instance;
    private Harmony _harmony;
    private GameObject _uiObject;
    private bool _licenseFailureHandled;

    internal static ManualLogSource PluginLog { get; private set; }

    [Obfuscation(Exclude = true)]
    private void Awake()
    {
        Logger.LogInfo("[Boot] Awake() started");
        LicenseCheck.WriteBootDiagnostic("SkinPreview", "Awake() started");
        PluginLog = Logger;
        bool licensed = false;
        try
        {
            licensed = LicenseCheck.VerifyOrExit(Logger, PluginVersion);
            LicenseCheck.PumpMainThreadLogs();
        }
        catch (Exception exception)
        {
            Logger.LogError("[License] Startup failed: " + exception);
            LicenseCheck.WriteBootDiagnostic("SkinPreview", "Startup failed: " + exception);
        }
        if (!licensed)
        {
            Logger.LogError(
                "[SkinPreview] [License] Activation could not be completed. Skin Preview is disabled.");
            LicenseCheck.StopMonitoring();
            enabled = false;
            return;
        }

        _instance = this;
        _harmony = new Harmony("com.axion.skinpreview");
        _harmony.PatchAll();

        _uiObject = new GameObject("SkinPreviewUI");
        DontDestroyOnLoad(_uiObject);
        _uiObject.AddComponent<SkinPreviewUI>();

        Logger.LogInfo("[SkinPreview] Harmony patches applied and UI component registered.");
        Logger.LogInfo("Skin Preview loaded.");
    }

    internal static void DisableForLicenseFailure()
    {
        SkinPreviewPlugin plugin = _instance;
        if (plugin == null || plugin._licenseFailureHandled)
            return;

        plugin._licenseFailureHandled = true;
        LicenseCheck.StopMonitoring();
        if (plugin._harmony != null)
        {
            plugin._harmony.UnpatchSelf();
            plugin._harmony = null;
        }

        SkinPreviewPatches.RestoreAllLocalAvatarPreviews();
        if (plugin._uiObject != null)
        {
            plugin._uiObject.SetActive(false);
            UnityEngine.Object.Destroy(plugin._uiObject);
            plugin._uiObject = null;
        }

        plugin.enabled = false;
        plugin.Logger.LogError(
            "[SkinPreview] [License] License verification failed. Skin Preview is disabled.");
    }

    [Obfuscation(Exclude = true)]
    private void OnDestroy()
    {
        LicenseCheck.StopMonitoring();
        if (_harmony != null)
            _harmony.UnpatchSelf();
        if (_instance == this)
            _instance = null;
    }

    [Obfuscation(Exclude = true)]
    private void Update()
    {
        LicenseCheck.PumpMainThreadLogs();
    }
}

public static class PreviewConfig
{
    public static int targetWID = 0;
    public static bool applyToLocalCharacter = true;
    public static string avatarClass = "";
    public static string skin = "Default";
}

internal static class SkinPreviewPatches
{
    private sealed class LocalAvatarPreviewState
    {
        internal woInfo Entity;
        internal Transform OriginalAvatar;
        internal Transform PreviewAvatar;
        internal string PreviewClass;
        internal string PreviewSkin;
        internal Animator OriginalAnimator;
        internal Avatar OriginalAvatarComponent;
        internal SimpleAnimation OriginalSimpleAnimation;
        internal AvatarColorCtrl OriginalColorController;
        internal RgbMaskCtrl OriginalMaskController;
        internal RgbCtrl OriginalRgbController;
        internal Glow OriginalGlow;
        internal SoundCtrl OriginalSoundController;
        internal string OriginalAvatarTag;
        internal string OriginalAvatarName;
        internal int OriginalAvatarLayer;
        internal Renderer[] OriginalRenderers;
        internal bool[] OriginalRendererStates;
        internal int PreviewColorControllerId;
    }

    private static readonly Dictionary<int, string> FailedAvatarPreviewAttempts =
        new Dictionary<int, string>();
    private static bool _applyingPreview;
    private static int _setColorDiagnosticCount;
    private static readonly Dictionary<int, string[]> OriginalSetColorArguments =
        new Dictionary<int, string[]>();
    private static readonly Dictionary<int, LocalAvatarPreviewState> LocalAvatarPreviews =
        new Dictionary<int, LocalAvatarPreviewState>();
    private static readonly Dictionary<string, Texture> BundledSkinTexturesByName =
        new Dictionary<string, Texture>(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, HashSet<string>> BundledSkinIdsByPrefix =
        new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> SearchedBundledTexturePrefixes =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    internal static void SynchronizeLocalAvatarPreview()
    {
        if (!LicenseCheck.IsLicensed)
            return;

        try
        {
            woInfo localEntity = FindLocalEntity();
            if (localEntity == null)
                return;

            if (!PreviewConfig.applyToLocalCharacter ||
                string.IsNullOrEmpty(PreviewConfig.avatarClass))
            {
                RestoreLocalAvatarPreview(localEntity);
                return;
            }

            if (PreviewConfig.targetWID != 0 &&
                PreviewConfig.targetWID != localEntity.WID)
                return;

            ApplyLocalAvatarPreview(localEntity, PreviewConfig.avatarClass);
        }
        catch (Exception exception)
        {
            Warn("Could not synchronize the local avatar preview: " + exception);
        }
    }

    internal static void RestoreAllLocalAvatarPreviews()
    {
        List<woInfo> entities = new List<woInfo>();
        foreach (LocalAvatarPreviewState state in LocalAvatarPreviews.Values)
        {
            if (state.Entity != null)
                entities.Add(state.Entity);
        }

        for (int i = 0; i < entities.Count; i++)
        {
            try
            {
                RestoreLocalAvatarPreview(entities[i]);
            }
            catch (Exception exception)
            {
                Warn("Could not restore an avatar after license verification failed: " + exception);
            }
        }
    }

    internal static void RetryLocalAvatarPreview()
    {
        try
        {
            woInfo localEntity = FindLocalEntity();
            if (localEntity != null)
                FailedAvatarPreviewAttempts.Remove(localEntity.GetInstanceID());
        }
        catch (Exception exception)
        {
            Warn("Could not reset avatar preview failure state: " + exception);
        }
    }

    private static woInfo FindLocalEntity()
    {
        if (Me.WID > 0)
        {
            woInfo registered = Spawner.getWO(Me.WID);
            if (registered != null && IsLocalEntity(registered))
                return registered;
        }

        woInfo[] entities = UnityEngine.Object.FindObjectsOfType<woInfo>();
        for (int i = 0; i < entities.Length; i++)
        {
            if (IsLocalEntity(entities[i]))
                return entities[i];
        }

        return null;
    }

    private static void ApplyLocalAvatarPreview(woInfo entity, string avatarClass)
    {
        if (!LicenseCheck.IsLicensed ||
            entity == null || entity.Avatar == null ||
            !IsLocalEntity(entity) || string.IsNullOrEmpty(avatarClass))
            return;

        int entityId = entity.GetInstanceID();
        string attemptKey = avatarClass + "|" + entity.Avatar.GetInstanceID();
        LocalAvatarPreviewState existing;
        if (LocalAvatarPreviews.TryGetValue(entityId, out existing) &&
            existing.Entity == entity &&
            existing.PreviewAvatar != null &&
            string.Equals(existing.PreviewClass, avatarClass, StringComparison.Ordinal))
        {
            if (!string.Equals(existing.PreviewSkin, PreviewConfig.skin, StringComparison.Ordinal))
                ApplySelectedSkinToPreview(entity, existing);
            return;
        }

        string failedAttempt;
        if (FailedAvatarPreviewAttempts.TryGetValue(entityId, out failedAttempt))
        {
            if (string.Equals(failedAttempt, attemptKey, StringComparison.Ordinal))
                return;
            FailedAvatarPreviewAttempts.Remove(entityId);
        }

        if (existing != null)
            RestoreLocalAvatarPreview(entity);

        GameObject previewObject = null;
        try
        {
            previewObject = AssetsCtrl.Spawn(avatarClass);
            if (previewObject == null)
                throw new InvalidOperationException("The game has no avatar asset named " + avatarClass + ".");

            Transform previewAvatar = previewObject.transform;
            Transform originalAvatar = entity.Avatar;
            previewAvatar.SetParent(entity.transform, false);
            previewAvatar.localPosition = originalAvatar.localPosition;
            previewAvatar.localRotation = originalAvatar.localRotation;
            previewAvatar.localScale = originalAvatar.localScale;
            previewAvatar.name = "Avatar";

            Avatar avatarComponent = previewAvatar.GetComponent<Avatar>();
            Animator animator = previewAvatar.GetComponent<Animator>();
            AvatarColorCtrl colorController =
                previewAvatar.GetComponentInChildren<AvatarColorCtrl>(true);
            CapsuleCollider capsuleCollider = previewAvatar.GetComponent<CapsuleCollider>();
            if (animator == null)
            {
                throw new MissingComponentException(
                    "The selected avatar has no Animator component on its root.");
            }
            if (avatarComponent == null)
                avatarComponent = previewObject.AddComponent<Avatar>();

            RuntimeAnimatorController animatorController =
                entity.Anim == null ? null : entity.Anim.runtimeAnimatorController;
            if (animatorController != null)
                animator.runtimeAnimatorController = animatorController;

            avatarComponent.Init(false);
            RgbMaskCtrl maskController = previewAvatar.GetComponent<RgbMaskCtrl>();
            RgbCtrl rgbController = previewAvatar.GetComponent<RgbCtrl>();
            Glow glow = GetOrAddComponent<Glow>(previewObject);
            SimpleAnimation simpleAnimation = GetOrAddComponent<SimpleAnimation>(previewObject);
            SoundCtrl soundController = GetOrAddComponent<SoundCtrl>(previewObject);

            string[] originalColors;
            string originalSkin1;
            string originalSkin2;
            ReadEntityAppearance(entity, out originalSkin1, out originalSkin2, out originalColors);
            string previewSkin = colorController == null
                ? "<fixed asset>"
                : HasSkinTexture(colorController, PreviewConfig.skin)
                    ? PreviewConfig.skin
                    : originalSkin1;

            _applyingPreview = true;
            try
            {
                if (colorController != null)
                {
                    colorController.SetColor(
                        originalSkin1, originalSkin2,
                        originalColors[0], originalColors[1],
                        originalColors[2], originalColors[3]);
                }

                ApplyEntityProps(entity, avatarComponent);
                ApplyEntityClothing(entity, maskController, rgbController);

                if (colorController != null)
                {
                    colorController.SetColor(
                        previewSkin, originalSkin2,
                        originalColors[0], originalColors[1],
                        originalColors[2], originalColors[3]);
                }

                glow.Init();
                glow.OccluderOnOff(true);
                soundController.StopAll();
            }
            finally
            {
                _applyingPreview = false;
            }

            Renderer[] originalRenderers = originalAvatar.GetComponentsInChildren<Renderer>(true);
            LocalAvatarPreviewState state = new LocalAvatarPreviewState
            {
                Entity = entity,
                OriginalAvatar = originalAvatar,
                PreviewAvatar = previewAvatar,
                PreviewClass = avatarClass,
                PreviewSkin = PreviewConfig.skin,
                OriginalAnimator = entity.Anim,
                OriginalAvatarComponent = entity.AV,
                OriginalSimpleAnimation = entity.SA,
                OriginalColorController = entity.ACC,
                OriginalMaskController = entity.RMC,
                OriginalRgbController = entity.RC,
                OriginalGlow = entity.Glow,
                OriginalSoundController = entity.SC,
                OriginalAvatarTag = originalAvatar.tag,
                OriginalAvatarName = originalAvatar.name,
                OriginalAvatarLayer = originalAvatar.gameObject.layer,
                OriginalRenderers = originalRenderers,
                OriginalRendererStates = GetRendererStates(originalRenderers),
                PreviewColorControllerId = colorController == null
                    ? 0
                    : colorController.GetInstanceID()
            };

            ApplyLayer(previewAvatar, state.OriginalAvatarLayer);
            previewAvatar.tag = state.OriginalAvatarTag;
            previewObject.SetActive(true);
            SetRenderersEnabled(state.OriginalRenderers, false);
            originalAvatar.name = "SkinPreviewOriginalAvatar";
            if (capsuleCollider != null)
                capsuleCollider.enabled = false;

            entity.Avatar = previewAvatar;
            entity.Anim = animator;
            entity.AV = avatarComponent;
            entity.SA = simpleAnimation;
            entity.ACC = colorController;
            entity.RMC = maskController;
            entity.RC = rgbController;
            entity.Glow = glow;
            entity.SC = soundController;

            if (colorController != null)
            {
                OriginalSetColorArguments[colorController.GetInstanceID()] = new string[]
                {
                    originalSkin1, originalSkin2,
                    originalColors[0], originalColors[1],
                    originalColors[2], originalColors[3]
                };
            }
            LocalAvatarPreviews[entityId] = state;
            FailedAvatarPreviewAttempts.Remove(entityId);
            SetLocalCameraTarget(previewAvatar);

            if (SkinPreviewPlugin.PluginLog != null)
            {
                SkinPreviewPlugin.PluginLog.LogInfo(
                    "[SkinPreview] applied render-only avatar=" + avatarClass +
                    " skin=" + previewSkin +
                    " WID=" + entity.WID +
                    " colorController=" + (colorController != null) +
                    " rootPreserved=True");
            }
        }
        catch (Exception exception)
        {
            FailedAvatarPreviewAttempts[entityId] = attemptKey;
            LocalAvatarPreviewState committed;
            if (LocalAvatarPreviews.TryGetValue(entityId, out committed))
            {
                RestoreLocalAvatarPreview(entity);
            }
            else if (previewObject != null)
            {
                previewObject.transform.SetParent(null, true);
                AssetsCtrl.Return(previewObject);
            }
            Warn("Could not apply render-only avatar " + avatarClass + ": " + exception);
        }
    }

    private static void ApplySelectedSkinToPreview(
        woInfo entity,
        LocalAvatarPreviewState state)
    {
        try
        {
            if (!LicenseCheck.IsLicensed)
                return;

            AvatarColorCtrl controller =
                state.PreviewAvatar.GetComponentInChildren<AvatarColorCtrl>(true);
            if (controller == null)
            {
                state.PreviewSkin = PreviewConfig.skin;
                return;
            }

            string[] colors;
            string originalSkin1;
            string originalSkin2;
            ReadEntityAppearance(entity, out originalSkin1, out originalSkin2, out colors);
            bool textureAvailable = HasSkinTexture(controller, PreviewConfig.skin);
            string skinToApply = textureAvailable ? PreviewConfig.skin : originalSkin1;

            _applyingPreview = true;
            try
            {
                controller.SetColor(
                    skinToApply,
                    originalSkin2,
                    colors[0],
                    colors[1],
                    colors[2],
                    colors[3]);
            }
            finally
            {
                _applyingPreview = false;
            }

            state.PreviewSkin = PreviewConfig.skin;
            if (SkinPreviewPlugin.PluginLog != null)
            {
                SkinPreviewPlugin.PluginLog.LogInfo(
                    "[SkinPreview] render-only skin selection=" + PreviewConfig.skin +
                    " WID=" + entity.WID +
                    " class=" + state.PreviewClass +
                    " textureAvailable=" + textureAvailable);
            }
        }
        catch (Exception exception)
        {
            Warn("Could not apply selected skin " + PreviewConfig.skin +
                " to local preview model: " + exception);
        }
    }

    private static T GetOrAddComponent<T>(GameObject gameObject) where T : Component
    {
        T component = gameObject.GetComponent<T>();
        return component == null ? gameObject.AddComponent<T>() : component;
    }

    private static void ReadEntityAppearance(
        woInfo entity,
        out string skin1,
        out string skin2,
        out string[] colors)
    {
        skin1 = entity.ACC == null ? "Default" : entity.ACC.Ciuch1;
        skin2 = entity.ACC == null ? "Default" : entity.ACC.Ciuch2;
        colors = new string[] { "FFFFFF", "FFFFFF", "FFFFFF", "FFFFFF" };

        ArrayList data = entity.D;
        if (data != null && data.Count > 1)
        {
            ArrayList appearance = data[1] as ArrayList;
            if (appearance != null && appearance.Count > 7)
            {
                skin1 = appearance[2] as string ?? skin1;
                skin2 = appearance[3] as string ?? skin2;
                for (int i = 0; i < colors.Length; i++)
                {
                    string color = appearance[i + 4] as string;
                    if (!string.IsNullOrEmpty(color))
                        colors[i] = color;
                }
                return;
            }
        }

        string[] original;
        if (entity.ACC != null &&
            OriginalSetColorArguments.TryGetValue(entity.ACC.GetInstanceID(), out original) &&
            original != null && original.Length == 6)
        {
            skin1 = original[0];
            skin2 = original[1];
            for (int i = 0; i < colors.Length; i++)
                colors[i] = original[i + 2];
        }
    }

    private static void ApplyEntityProps(woInfo entity, Avatar avatar)
    {
        if (entity.D == null || entity.D.Count <= 2)
            return;

        ArrayList appearance = entity.D[1] as ArrayList;
        if (appearance == null || appearance.Count <= 12)
            return;

        avatar.CleanAllProps();
        AddProps(avatar, "Root", appearance[9] as ArrayList);
        AddProps(avatar, "Head", appearance[10] as ArrayList);
        AddProps(avatar, "Hand_R", appearance[11] as ArrayList);
        AddProps(avatar, "Hand_L", appearance[12] as ArrayList);
        if (entity.D[2] is string)
            avatar.setInHand((string)entity.D[2]);
    }

    private static void AddProps(Avatar avatar, string bone, ArrayList props)
    {
        if (props == null)
            return;

        for (int i = 0; i < props.Count; i++)
        {
            string prop = props[i] as string;
            if (!string.IsNullOrEmpty(prop))
                avatar.AddProps(bone, prop);
        }
    }

    private static void ApplyEntityClothing(
        woInfo entity,
        RgbMaskCtrl maskController,
        RgbCtrl rgbController)
    {
        if (entity.D == null || entity.D.Count <= 1)
            return;

        ArrayList appearance = entity.D[1] as ArrayList;
        if (appearance == null || appearance.Count <= 7)
            return;

        if (maskController != null)
        {
            maskController.SetCiuch1((string)appearance[4]);
            maskController.SetCiuch2((string)appearance[5]);
            maskController.SetCiuch3((string)appearance[6]);
            maskController.SetCiuch4((string)appearance[7]);
        }
        if (rgbController != null)
            rgbController.SetCiuchy((string)appearance[4], (string)appearance[5]);
    }

    private static void ApplyLayer(Transform root, int layer)
    {
        Transform[] transforms = root.GetComponentsInChildren<Transform>(true);
        for (int i = 0; i < transforms.Length; i++)
            transforms[i].gameObject.layer = layer;
    }

    private static bool[] GetRendererStates(Renderer[] renderers)
    {
        bool[] states = new bool[renderers.Length];
        for (int i = 0; i < renderers.Length; i++)
            states[i] = renderers[i] != null && renderers[i].enabled;
        return states;
    }

    private static void SetRenderersEnabled(Renderer[] renderers, bool enabled)
    {
        if (renderers == null)
            return;

        for (int i = 0; i < renderers.Length; i++)
        {
            if (renderers[i] != null)
                renderers[i].enabled = enabled;
        }
    }

    private static void RestoreRendererStates(Renderer[] renderers, bool[] states)
    {
        if (renderers == null || states == null)
            return;

        int count = Math.Min(renderers.Length, states.Length);
        for (int i = 0; i < count; i++)
        {
            if (renderers[i] != null)
                renderers[i].enabled = states[i];
        }
    }

    private static void SetLocalCameraTarget(Transform avatar)
    {
        try
        {
            PlayerCamera.SetTarget(avatar);
        }
        catch (Exception exception)
        {
            Warn("Could not update the local camera target: " + exception);
        }
    }

    internal static void RestoreLocalAvatarPreview(woInfo entity)
    {
        if (entity == null)
            return;

        int entityId = entity.GetInstanceID();
        LocalAvatarPreviewState state;
        if (!LocalAvatarPreviews.TryGetValue(entityId, out state) ||
            state.Entity != entity)
            return;

        if (state.PreviewAvatar != null)
        {
            Avatar previewAvatarComponent = state.PreviewAvatar.GetComponent<Avatar>();
            if (previewAvatarComponent != null)
            {
                previewAvatarComponent.CleanAllProps();
                previewAvatarComponent.unsetInHand();
            }
            if (state.PreviewAvatar.gameObject.activeSelf)
                state.PreviewAvatar.gameObject.SetActive(false);
            state.PreviewAvatar.SetParent(null, true);
            AssetsCtrl.Return(state.PreviewAvatar.gameObject);
        }

        if (state.OriginalAvatar != null)
        {
            state.OriginalAvatar.gameObject.SetActive(true);
            state.OriginalAvatar.tag = state.OriginalAvatarTag;
            state.OriginalAvatar.name = state.OriginalAvatarName;
            RestoreRendererStates(state.OriginalRenderers, state.OriginalRendererStates);
        }

        entity.Avatar = state.OriginalAvatar;
        entity.Anim = state.OriginalAnimator;
        entity.AV = state.OriginalAvatarComponent;
        entity.SA = state.OriginalSimpleAnimation;
        entity.ACC = state.OriginalColorController;
        entity.RMC = state.OriginalMaskController;
        entity.RC = state.OriginalRgbController;
        entity.Glow = state.OriginalGlow;
        entity.SC = state.OriginalSoundController;

        if (entity.Avatar != null)
            SetLocalCameraTarget(entity.Avatar);

        OriginalSetColorArguments.Remove(state.PreviewColorControllerId);
        LocalAvatarPreviews.Remove(entityId);

        if (SkinPreviewPlugin.PluginLog != null)
        {
            SkinPreviewPlugin.PluginLog.LogInfo(
                "[SkinPreview] restored original avatar model WID=" + entity.WID);
        }
    }

    internal static bool ShouldPatch(woInfo entity)
    {
        if (!LicenseCheck.IsLicensed ||
            !PreviewConfig.applyToLocalCharacter || entity == null ||
            string.IsNullOrEmpty(PreviewConfig.skin))
            return false;

        return IsLocalEntity(entity) &&
               (PreviewConfig.targetWID == 0 || entity.WID == PreviewConfig.targetWID);
    }

    internal static bool IsLocalEntity(woInfo entity)
    {
        if (entity == null)
            return false;

        return (Me.WID > 0 && entity.WID == Me.WID) ||
               (Me.UID > 0 && entity.UID == Me.UID);
    }

    private static string DisplayValue(string value)
    {
        return string.IsNullOrEmpty(value) ? "<empty>" : value;
    }

    internal static void ApplySkin(
        AvatarColorCtrl controller,
        string skin1,
        string skin2,
        string color1,
        string color2,
        string color3,
        string color4)
    {
        try
        {
            if (!LicenseCheck.IsLicensed || controller == null)
                return;

            woInfo entity = controller.GetComponentInParent<woInfo>();
            if (entity == null || _applyingPreview)
                return;

            bool shouldPatch = ShouldPatch(entity);
            if (_setColorDiagnosticCount < 80 || IsLocalEntity(entity))
            {
                if (SkinPreviewPlugin.PluginLog != null)
                {
                    SkinPreviewPlugin.PluginLog.LogInfo(
                        "[SkinPreview] SetColor postfix WID=" + entity.WID +
                        " UID=" + entity.UID +
                        " Me.WID=" + Me.WID +
                        " Me.UID=" + Me.UID +
                        " local=" + IsLocalEntity(entity) +
                        " shouldPatch=" + shouldPatch +
                        " apply=" + PreviewConfig.applyToLocalCharacter +
                        " selectedClass=" + DisplayValue(PreviewConfig.avatarClass) +
                        " selectedSkin=" + DisplayValue(PreviewConfig.skin) +
                        " inputSkin=" + DisplayValue(skin1) +
                        " pool=" + DisplayValue(entity.PoolName) +
                        " class=" + DisplayValue(entity.Klasa));
                }
                _setColorDiagnosticCount++;
            }

            OriginalSetColorArguments[controller.GetInstanceID()] = new string[]
            {
                skin1, skin2, color1, color2, color3, color4
            };

            if (!shouldPatch || skin1 == PreviewConfig.skin ||
                !HasSkinTexture(controller, PreviewConfig.skin))
                return;

            _applyingPreview = true;
            try
            {
                controller.SetColor(
                    PreviewConfig.skin,
                    skin2,
                    color1,
                    color2,
                    color3,
                    color4);
                if (SkinPreviewPlugin.PluginLog != null)
                {
                    SkinPreviewPlugin.PluginLog.LogInfo(
                        "[SkinPreview] patched WID=" + entity.WID + " Klasa=" + entity.Klasa);
                }
            }
            finally
            {
                _applyingPreview = false;
            }
        }
        catch (Exception exception)
        {
            Warn("SetColor postfix failed: " + exception);
        }
    }

    internal static bool TryForceReapply(woInfo entity)
    {
        if (!ShouldPatch(entity))
            return false;

        if (entity.ACC == null)
        {
            LogReapplySkip(entity, "selected avatar has no AvatarColorCtrl for texture overrides");
            return false;
        }
        if (!HasSkinTexture(entity.ACC, PreviewConfig.skin))
        {
            LogReapplySkip(entity, "selected texture is not present on this character model");
            return false;
        }

        string[] original;
        if (!OriginalSetColorArguments.TryGetValue(entity.ACC.GetInstanceID(), out original) ||
            original == null || original.Length != 6)
        {
            LogReapplySkip(entity, "original SetColor arguments have not been captured");
            return false;
        }

        _applyingPreview = true;
        try
        {
            entity.ACC.SetColor(
                PreviewConfig.skin,
                original[1],
                original[2],
                original[3],
                original[4],
                original[5]);
        }
        finally
        {
            _applyingPreview = false;
        }

        if (SkinPreviewPlugin.PluginLog != null)
        {
            SkinPreviewPlugin.PluginLog.LogInfo(
                "[SkinPreview] applied skin=" + PreviewConfig.skin +
                " to local WID=" + entity.WID +
                " class=" + entity.Klasa);
        }
        return true;
    }

    private static void LogReapplySkip(woInfo entity, string reason)
    {
        if (SkinPreviewPlugin.PluginLog != null)
        {
            SkinPreviewPlugin.PluginLog.LogInfo(
                "[SkinPreview] could not apply skin=" + DisplayValue(PreviewConfig.skin) +
                " WID=" + (entity == null ? 0 : entity.WID) +
                " reason=" + reason);
        }
    }

    private static bool HasSkinTexture(AvatarColorCtrl controller, string skinId)
    {
        if (controller == null || string.IsNullOrEmpty(skinId))
            return false;

        return HasSkinTexture(
                   controller.Textures1,
                   controller.PrefixTextureName1,
                   skinId) ||
               HasSkinTexture(
                   controller.Textures2,
                   controller.PrefixTextureName2,
                   skinId) ||
               TryInjectBundledSkinTexture(controller, skinId);
    }

    internal static bool EnsureSkinTexture(AvatarColorCtrl controller, string skinId)
    {
        return HasSkinTexture(controller, skinId);
    }

    internal static void AddBundledSkinTextureIds(
        AvatarColorCtrl controller,
        HashSet<string> skinIds)
    {
        if (controller == null || skinIds == null)
            return;

        if (controller.MaterialNrColor1 >= 0)
            skinIds.UnionWith(GetBundledSkinIds(controller.PrefixTextureName1));
        if (controller.MaterialNrColor2 >= 0)
            skinIds.UnionWith(GetBundledSkinIds(controller.PrefixTextureName2));
    }

    internal static void ClearBundledSkinTextureCache()
    {
        BundledSkinTexturesByName.Clear();
        BundledSkinIdsByPrefix.Clear();
        SearchedBundledTexturePrefixes.Clear();
    }

    private static HashSet<string> GetBundledSkinIds(string prefix)
    {
        HashSet<string> skinIds;
        if (string.IsNullOrEmpty(prefix))
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (BundledSkinIdsByPrefix.TryGetValue(prefix, out skinIds))
            return skinIds;
        if (!SearchedBundledTexturePrefixes.Add(prefix))
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        skinIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int candidateAssetCount = 0;
        int textureCount = 0;
        List<string> matchingAssetNames = new List<string>();

        try
        {
            FieldInfo assetsField = typeof(AssetsCtrl).GetField(
                "ASSETS",
                BindingFlags.Static | BindingFlags.NonPublic);
            if (ReferenceEquals(assetsField, null))
                throw new MissingFieldException("AssetsCtrl.ASSETS was not found.");

            IDictionary bundles = assetsField.GetValue(null) as IDictionary;
            if (bundles == null)
                throw new InvalidOperationException("The game's loaded asset-bundle table is unavailable.");

            HashSet<int> visitedBundles = new HashSet<int>();
            foreach (DictionaryEntry entry in bundles)
            {
                AssetBundle bundle = entry.Value as AssetBundle;
                if (bundle == null || !visitedBundles.Add(bundle.GetInstanceID()))
                    continue;

                string[] assetNames = bundle.GetAllAssetNames();
                for (int i = 0; i < assetNames.Length; i++)
                {
                    string assetName = assetNames[i];
                    string assetBaseName = GetAssetBaseName(assetName);
                    if (!assetBaseName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        continue;

                    candidateAssetCount++;
                    Texture texture = bundle.LoadAsset<Texture>(assetName);
                    if (texture == null ||
                        !texture.name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        continue;

                    string skinId = texture.name.Substring(prefix.Length);
                    if (string.IsNullOrEmpty(skinId) ||
                        skinId.EndsWith("_RGB", StringComparison.OrdinalIgnoreCase))
                        continue;

                    BundledSkinTexturesByName[texture.name] = texture;
                    if (skinIds.Add(skinId))
                    {
                        textureCount++;
                        if (matchingAssetNames.Count < 12)
                            matchingAssetNames.Add(texture.name + "@" + assetName);
                    }
                }
            }
        }
        catch (Exception exception)
        {
            Warn("Could not scan loaded bundles for texture prefix " + prefix + ": " + exception);
        }

        BundledSkinIdsByPrefix[prefix] = skinIds;
        if (SkinPreviewPlugin.PluginLog != null)
        {
            SkinPreviewPlugin.PluginLog.LogInfo(
                "[SkinPreview] bundled skin prefix scan prefix=" + prefix +
                " assetCandidates=" + candidateAssetCount +
                " textures=" + textureCount +
                " skinIds=" + (skinIds.Count == 0
                    ? "<none>"
                    : string.Join(",", ToSortedArray(skinIds))) +
                " samples=" + (matchingAssetNames.Count == 0
                    ? "<none>"
                    : string.Join(";", matchingAssetNames.ToArray())));
        }
        return skinIds;
    }

    private static string GetAssetBaseName(string assetName)
    {
        if (string.IsNullOrEmpty(assetName))
            return string.Empty;

        int slashIndex = assetName.LastIndexOf('/');
        string baseName = slashIndex >= 0
            ? assetName.Substring(slashIndex + 1)
            : assetName;
        int extensionIndex = baseName.LastIndexOf('.');
        return extensionIndex > 0
            ? baseName.Substring(0, extensionIndex)
            : baseName;
    }

    private static string[] ToSortedArray(HashSet<string> values)
    {
        string[] sorted = new string[values.Count];
        values.CopyTo(sorted);
        Array.Sort(sorted, StringComparer.OrdinalIgnoreCase);
        return sorted;
    }

    private static bool TryInjectBundledSkinTexture(
        AvatarColorCtrl controller,
        string skinId)
    {
        if (controller == null || string.IsNullOrEmpty(skinId))
            return false;

        string tableName;
        string textureName;
        if (controller.MaterialNrColor1 >= 0 &&
            BundledSkinTexturesByName.TryGetValue(
                controller.PrefixTextureName1 + skinId,
                out _))
        {
            tableName = "TEX1";
            textureName = controller.PrefixTextureName1 + skinId;
        }
        else if (controller.MaterialNrColor2 >= 0 &&
                 BundledSkinTexturesByName.TryGetValue(
                     controller.PrefixTextureName2 + skinId,
                     out _))
        {
            tableName = "TEX2";
            textureName = controller.PrefixTextureName2 + skinId;
        }
        else
        {
            return false;
        }

        Texture texture = BundledSkinTexturesByName[textureName];
        try
        {
            MethodInfo init = typeof(AvatarColorCtrl).GetMethod(
                "Init",
                BindingFlags.Instance | BindingFlags.NonPublic);
            if (ReferenceEquals(init, null))
                throw new MissingMethodException("AvatarColorCtrl.Init was not found.");
            init.Invoke(controller, null);

            FieldInfo tableField = typeof(AvatarColorCtrl).GetField(
                tableName,
                BindingFlags.Instance | BindingFlags.NonPublic);
            if (ReferenceEquals(tableField, null))
                throw new MissingFieldException("AvatarColorCtrl." + tableName + " was not found.");

            Hashtable table = tableField.GetValue(controller) as Hashtable;
            if (table == null)
                throw new InvalidOperationException("AvatarColorCtrl." + tableName + " is unavailable.");

            table[textureName] = texture;
            if (SkinPreviewPlugin.PluginLog != null)
                SkinPreviewPlugin.PluginLog.LogInfo(
                    "[SkinPreview] registered bundled skin texture skin=" + skinId +
                    " slot=" + tableName +
                    " texture=" + texture.name);
            return true;
        }
        catch (Exception exception)
        {
            Warn("Could not register bundled skin texture " + skinId + ": " + exception);
            return false;
        }
    }

    private static bool HasSkinTexture(Texture[] textures, string prefix, string skinId)
    {
        if (textures == null || string.IsNullOrEmpty(prefix) ||
            string.IsNullOrEmpty(skinId))
            return false;

        string expectedName = prefix + skinId;
        for (int i = 0; i < textures.Length; i++)
        {
            Texture texture = textures[i];
            if (texture != null && string.Equals(texture.name, expectedName, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    internal static void Warn(string message)
    {
        if (SkinPreviewPlugin.PluginLog != null)
            SkinPreviewPlugin.PluginLog.LogWarning("[SkinPreview] " + message);
    }

    internal static void RestorePreviewBeforePooling(int wid)
    {
        try
        {
            woInfo entity = Spawner.getWO(wid);
            if (entity != null)
            {
                RestoreLocalAvatarPreview(entity);
                FailedAvatarPreviewAttempts.Remove(entity.GetInstanceID());
            }
        }
        catch (Exception exception)
        {
            Warn("Could not restore the local avatar before pooling WID=" + wid + ": " + exception);
        }
    }
}

[Obfuscation(Exclude = true, ApplyToMembers = true)]
[HarmonyPatch(typeof(AvatarColorCtrl), nameof(AvatarColorCtrl.SetColor),
    new Type[] { typeof(string), typeof(string), typeof(string), typeof(string), typeof(string), typeof(string) })]
internal static class AvatarColorCtrlSetColorPatch
{
    [HarmonyPostfix]
    private static void Postfix(
        AvatarColorCtrl __instance,
        string __0,
        string __1,
        string __2,
        string __3,
        string __4,
        string __5)
    {
        try
        {
            SkinPreviewPatches.ApplySkin(__instance, __0, __1, __2, __3, __4, __5);
        }
        catch (Exception exception)
        {
            SkinPreviewPatches.Warn("SetColor postfix failed: " + exception);
        }
    }
}

[Obfuscation(Exclude = true, ApplyToMembers = true)]
[HarmonyPatch(typeof(Spawner), nameof(Spawner.TimeToDie), new Type[] { typeof(int) })]
internal static class SpawnerTimeToDiePatch
{
    [HarmonyPrefix]
    private static void Prefix(int wid)
    {
        SkinPreviewPatches.RestorePreviewBeforePooling(wid);
    }
}

[Obfuscation(Exclude = true)]
public sealed class SkinPreviewUI : MonoBehaviour
{
    private const BindingFlags InstanceFields =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private sealed class AvatarChoice
    {
        internal string Id;
        internal string Label;
        internal Texture2D Icon;
        internal bool IsLocalOnly;
    }

    private bool _visible;
    private string _status = "Open the game's avatar screen to load its catalog.";
    private winAvatar _avatarWindow;
    private AvatarChoice[] _avatars = new AvatarChoice[0];
    private string[] _skins = new string[0];
    private Dictionary<string, List<string>> _catalogSkinsByAvatar =
        new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, HashSet<string>> _avatarTextureSkinCache =
        new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _catalogSkinIds =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private string _lastTextureCatalogSignature;
    private string _lastSelectedSkinCatalogDiagnostic;
    private HashSet<string> _localOnlyAvatarIds =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private string _bundledAvatarBundleSignature;
    private List<AvatarChoice> _cachedBundledAvatarChoices =
        new List<AvatarChoice>();
    private HashSet<string> _localOnlySkinIds =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private Vector2 _avatarScroll;
    private Vector2 _skinScroll;
    private string _skinSearch = "";
    private bool _releaseKeyboardFocus;
    private Rect _windowRect = new Rect(24f, 24f, 390f, 465f);
    private float _nextRefresh;
    private float _nextAvatarSync;
    private string _lastPreviewListSignature = "";

    [Obfuscation(Exclude = true)]
    private void Start()
    {
        if (SkinPreviewPlugin.PluginLog != null)
            SkinPreviewPlugin.PluginLog.LogInfo("[SkinPreview] UI ready; press F6.");
    }

    [Obfuscation(Exclude = true)]
    private void Update()
    {
        if (!LicenseCheck.IsLicensed)
        {
            SkinPreviewPlugin.DisableForLicenseFailure();
            return;
        }

        if (Input.GetKeyDown(KeyCode.F6))
            ToggleWindow();

        if (Time.realtimeSinceStartup >= _nextAvatarSync)
        {
            SkinPreviewPatches.SynchronizeLocalAvatarPreview();
            _nextAvatarSync = Time.realtimeSinceStartup + 0.5f;
        }

        if (_visible && Time.realtimeSinceStartup >= _nextRefresh)
        {
            RefreshCatalog();
            _nextRefresh = Time.realtimeSinceStartup + 1f;
        }
    }

    [Obfuscation(Exclude = true)]
    private void OnGUI()
    {
        if (!LicenseCheck.IsLicensed)
        {
            SkinPreviewPlugin.DisableForLicenseFailure();
            return;
        }

        try
        {
            if (_releaseKeyboardFocus)
            {
                GUI.FocusControl(null);
                GUIUtility.keyboardControl = 0;
                _releaseKeyboardFocus = false;
            }

            if (!_visible)
                return;

            _windowRect = GUI.Window(GetInstanceID(), _windowRect, DrawWindow, "Game Skin Preview");
        }
        catch (Exception exception)
        {
            SkinPreviewPatches.Warn("UI drawing failed: " + exception);
        }
    }

    private void ToggleWindow()
    {
        _visible = !_visible;
        if (!_visible)
            _releaseKeyboardFocus = true;
        if (_visible)
            RefreshCatalog();

        if (SkinPreviewPlugin.PluginLog != null)
            SkinPreviewPlugin.PluginLog.LogInfo(
                "[SkinPreview] F6 toggled window " + (_visible ? "open." : "closed.") +
                " apply=" + PreviewConfig.applyToLocalCharacter +
                " selectedClass=" + (string.IsNullOrEmpty(PreviewConfig.avatarClass)
                    ? "<empty>"
                    : PreviewConfig.avatarClass) +
                " selectedSkin=" + (string.IsNullOrEmpty(PreviewConfig.skin)
                    ? "<empty>"
                    : PreviewConfig.skin));
    }

    private void DrawWindow(int windowId)
    {
        GUI.Label(new Rect(10f, 24f, 285f, 20f), "Avatar changes are local to your screen.");
        if (GUI.Button(new Rect(307f, 23f, 72f, 22f), "Hide (F6)"))
        {
            _visible = false;
            _releaseKeyboardFocus = true;
        }
        GUI.Label(new Rect(10f, 47f, 178f, 20f), "Avatars");
        GUI.Label(new Rect(200f, 47f, 180f, 20f), "Available textures");
        GUI.SetNextControlName("SkinPreviewSearch");
        _skinSearch = GUI.TextField(new Rect(200f, 68f, 180f, 20f), _skinSearch);

        List<AvatarChoice> visibleAvatars = new List<AvatarChoice>();
        for (int i = 0; i < _avatars.Length; i++)
        {
            AvatarChoice avatar = _avatars[i];
            if (MatchesSearch(avatar.Id, _skinSearch) ||
                MatchesSearch(avatar.Label, _skinSearch))
                visibleAvatars.Add(avatar);
        }

        _avatarScroll = GUI.BeginScrollView(
            new Rect(10f, 69f, 178f, 320f),
            _avatarScroll,
            new Rect(0f, 0f, 158f, visibleAvatars.Count * 42f));
        for (int i = 0; i < visibleAvatars.Count; i++)
        {
            AvatarChoice avatar = visibleAvatars[i];
            string avatarLabel = avatar.IsLocalOnly
                ? "[asset] " + avatar.Label
                : avatar.Label;
            string label = string.Equals(avatar.Id, PreviewConfig.avatarClass, StringComparison.Ordinal)
                ? "> " + avatarLabel
                : avatarLabel;
            float rowY = i * 42f;
            if (avatar.Icon != null)
                GUI.DrawTexture(new Rect(0f, rowY, 42f, 40f), avatar.Icon, ScaleMode.ScaleToFit);
            if (GUI.Button(new Rect(44f, rowY, 112f, 40f), label))
                SelectAvatar(avatar.Id);
        }
        GUI.EndScrollView();

        List<string> visibleSkins = new List<string>();
        for (int i = 0; i < _skins.Length; i++)
        {
            if (MatchesSearch(_skins[i], _skinSearch))
                visibleSkins.Add(_skins[i]);
        }

        _skinScroll = GUI.BeginScrollView(
            new Rect(200f, 91f, 180f, 298f),
            _skinScroll,
            new Rect(0f, 0f, 160f, visibleSkins.Count * 29f));
        for (int i = 0; i < visibleSkins.Count; i++)
        {
            string skin = visibleSkins[i];
            string skinLabel = _localOnlySkinIds.Contains(skin)
                ? "[asset] " + skin
                : skin;
            string label = string.Equals(skin, PreviewConfig.skin, StringComparison.Ordinal)
                ? "> " + skinLabel
                : skinLabel;
            if (GUI.Button(new Rect(0f, i * 29f, 158f, 27f), label))
                SelectSkin(skin);
        }
        GUI.EndScrollView();

        bool applyLocally = GUI.Toggle(
            new Rect(10f, 395f, 370f, 22f),
            PreviewConfig.applyToLocalCharacter,
            "Use selected avatar for my local character");
        if (applyLocally != PreviewConfig.applyToLocalCharacter)
        {
            PreviewConfig.applyToLocalCharacter = applyLocally;
            if (SkinPreviewPlugin.PluginLog != null)
                SkinPreviewPlugin.PluginLog.LogInfo(
                    "[SkinPreview] local-character override toggled to " + applyLocally + ".");
            ForceReapply();
        }

        GUI.Label(new Rect(10f, 419f, 370f, 34f), _status);
        GUI.DragWindow(new Rect(0f, 0f, 10000f, 22f));
    }

    private static bool MatchesSearch(string value, string search)
    {
        return string.IsNullOrEmpty(search) ||
            (!string.IsNullOrEmpty(value) &&
             value.IndexOf(search.Trim(), StringComparison.OrdinalIgnoreCase) >= 0);
    }

    private void RefreshCatalog()
    {
        try
        {
            winAvatar[] windows = FindObjectsOfType<winAvatar>();
            winAvatar openWindow = null;
            for (int i = 0; i < windows.Length; i++)
            {
                if (GetAvatarShop(windows[i]) != null)
                {
                    openWindow = windows[i];
                    break;
                }
            }

            if (openWindow == null)
            {
                _avatarWindow = null;
                RefreshCachedSkinList();
                _status = _avatars.Length == 0
                    ? "Open the game's avatar screen once to load its catalog."
                    : "Cached catalog ready. Select skins here while in the map.";
                return;
            }

            _avatarWindow = openWindow;

            string previousClass = PreviewConfig.avatarClass;
            string previousSkin = PreviewConfig.skin;
            Hashtable avatarInfo = GetHashtable(_avatarWindow, "AvatarsInfo");
            List<AvatarChoice> avatarChoices = new List<AvatarChoice>();
            HashSet<string> localOnlyAvatarIds =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _catalogSkinsByAvatar.Clear();
            if (avatarInfo != null)
            {
                foreach (DictionaryEntry entry in avatarInfo)
                {
                    string id = entry.Key as string;
                    ArrayList info = entry.Value as ArrayList;
                    if (string.IsNullOrEmpty(id))
                        continue;

                    string label = id;
                    if (info != null && info.Count > 0 && info[0] is string)
                        label = (string)info[0];
                    ArrayList avatarSkins =
                        info != null && info.Count > 9 ? info[9] as ArrayList : null;
                    _catalogSkinsByAvatar[id] = ReadSkinIds(avatarSkins);
                    avatarChoices.Add(new AvatarChoice
                    {
                        Id = id,
                        Label = label,
                        Icon = AssetsCtrl.get<Texture2D>("avatar", "Avatar" + id)
                    });
                }
            }

            List<AvatarChoice> installedAvatarChoices = GetLocallyInstalledAvatarChoices();
            for (int i = 0; i < installedAvatarChoices.Count; i++)
            {
                AvatarChoice choice = installedAvatarChoices[i];
                string avatarId = choice.Id;
                if (_catalogSkinsByAvatar.ContainsKey(avatarId))
                    continue;

                choice.IsLocalOnly = true;
                avatarChoices.Add(choice);
                localOnlyAvatarIds.Add(avatarId);
                if (!_localOnlyAvatarIds.Contains(avatarId) &&
                    SkinPreviewPlugin.PluginLog != null)
                {
                    SkinPreviewPlugin.PluginLog.LogInfo(
                        "[SkinPreview] added bundled avatar choice class=" + avatarId);
                }
            }
            _localOnlyAvatarIds = localOnlyAvatarIds;

            avatarChoices.Sort(delegate(AvatarChoice first, AvatarChoice second)
            {
                return string.Compare(first.Label, second.Label, StringComparison.OrdinalIgnoreCase);
            });
            _avatars = avatarChoices.ToArray();

            if (!string.IsNullOrEmpty(_avatarWindow.aKlasa))
            {
                if (!_localOnlyAvatarIds.Contains(PreviewConfig.avatarClass))
                {
                    PreviewConfig.avatarClass = _avatarWindow.aKlasa;
                    if (!string.IsNullOrEmpty(_avatarWindow.sCiuch1))
                        PreviewConfig.skin = _avatarWindow.sCiuch1;
                }
            }

            if (SkinPreviewPlugin.PluginLog != null &&
                (!string.Equals(previousClass, PreviewConfig.avatarClass, StringComparison.Ordinal) ||
                 !string.Equals(previousSkin, PreviewConfig.skin, StringComparison.Ordinal)))
            {
                SkinPreviewPlugin.PluginLog.LogInfo(
                    "[SkinPreview] catalog selection synced class=" +
                    (string.IsNullOrEmpty(PreviewConfig.avatarClass) ? "<empty>" : PreviewConfig.avatarClass) +
                    " skin=" +
                    (string.IsNullOrEmpty(PreviewConfig.skin) ? "<empty>" : PreviewConfig.skin));
            }

            ArrayList allSkins = GetArrayList(_avatarWindow, "ALL_SKINS");
            string textureCatalogSignature = BuildTextureCatalogSignature(
                allSkins,
                _catalogSkinsByAvatar);
            if (!string.Equals(
                textureCatalogSignature,
                _lastTextureCatalogSignature,
                StringComparison.Ordinal))
            {
                _avatarTextureSkinCache.Clear();
                SkinPreviewPatches.ClearBundledSkinTextureCache();
                _lastTextureCatalogSignature = textureCatalogSignature;
                if (SkinPreviewPlugin.PluginLog != null)
                    SkinPreviewPlugin.PluginLog.LogInfo(
                        "[SkinPreview] account texture catalog changed; cleared cached avatar texture scans.");
            }
            List<string> selectedCatalogSkins;
            bool selectedIsWindowAvatar = string.Equals(
                PreviewConfig.avatarClass,
                _avatarWindow.aKlasa,
                StringComparison.OrdinalIgnoreCase);
            bool hasAvatarInfoEntry = _catalogSkinsByAvatar.TryGetValue(
                PreviewConfig.avatarClass,
                out selectedCatalogSkins);
            string catalogSource;
            if (selectedIsWindowAvatar)
            {
                selectedCatalogSkins = ReadSkinIds(allSkins);
                catalogSource = "ALL_SKINS";
            }
            else if (hasAvatarInfoEntry)
            {
                catalogSource = "AvatarsInfo";
            }
            else
            {
                selectedCatalogSkins = new List<string>();
                catalogSource = "none";
            }
            _catalogSkinIds = new HashSet<string>(
                selectedCatalogSkins,
                StringComparer.OrdinalIgnoreCase);
            LogSelectedSkinCatalog(
                PreviewConfig.avatarClass,
                _avatarWindow.aKlasa,
                catalogSource,
                selectedCatalogSkins,
                hasAvatarInfoEntry,
                allSkins,
                hasAvatarInfoEntry ? _catalogSkinsByAvatar[PreviewConfig.avatarClass] : null);
            UpdateVisibleSkinList(_catalogSkinIds);
        }
        catch (Exception exception)
        {
            SkinPreviewPatches.Warn("Could not read the game's avatar catalog: " + exception);
            _status = "Could not read the game's avatar catalog; check BepInEx\\LogOutput.log.";
        }
    }

    private List<AvatarChoice> GetLocallyInstalledAvatarChoices()
    {
        try
        {
            FieldInfo assetsField = typeof(AssetsCtrl).GetField(
                "ASSETS",
                BindingFlags.Static | BindingFlags.NonPublic);
            if (ReferenceEquals(assetsField, null))
                throw new MissingFieldException("AssetsCtrl.ASSETS was not found.");

            IDictionary bundles = assetsField.GetValue(null) as IDictionary;
            if (bundles == null)
                throw new InvalidOperationException("The game's loaded asset-bundle table is unavailable.");

            HashSet<int> visitedBundles = new HashSet<int>();
            List<AssetBundle> loadedBundles = new List<AssetBundle>();
            List<string> bundleSignatureParts = new List<string>();
            foreach (DictionaryEntry entry in bundles)
            {
                AssetBundle bundle = entry.Value as AssetBundle;
                if (bundle == null || !visitedBundles.Add(bundle.GetInstanceID()))
                    continue;

                loadedBundles.Add(bundle);
                bundleSignatureParts.Add(
                    (entry.Key == null ? "<null>" : entry.Key.ToString()) +
                    ":" + bundle.GetInstanceID());
            }
            bundleSignatureParts.Sort(StringComparer.OrdinalIgnoreCase);
            string bundleSignature = string.Join("|", bundleSignatureParts.ToArray());
            if (string.Equals(
                bundleSignature,
                _bundledAvatarBundleSignature,
                StringComparison.Ordinal))
                return _cachedBundledAvatarChoices;

            List<AvatarChoice> discovered = new List<AvatarChoice>();
            HashSet<string> seenAvatarIds =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int candidateCount = 0;
            for (int bundleIndex = 0; bundleIndex < loadedBundles.Count; bundleIndex++)
            {
                AssetBundle bundle = loadedBundles[bundleIndex];
                string[] assetNames = bundle.GetAllAssetNames();
                for (int assetIndex = 0; assetIndex < assetNames.Length; assetIndex++)
                {
                    string assetName = assetNames[assetIndex];
                    string assetId = GetAssetFileNameWithoutExtension(assetName);
                    if (string.IsNullOrEmpty(assetId) ||
                        !assetId.StartsWith("Hool", StringComparison.OrdinalIgnoreCase))
                        continue;

                    candidateCount++;
                    GameObject prefab;
                    try
                    {
                        prefab = bundle.LoadAsset<GameObject>(assetName);
                    }
                    catch (Exception exception)
                    {
                        SkinPreviewPatches.Warn(
                            "Could not inspect possible avatar prefab " + assetName + ": " + exception);
                        continue;
                    }

                    if (prefab == null || prefab.GetComponent<Animator>() == null)
                        continue;

                    string avatarId = string.IsNullOrEmpty(prefab.name)
                        ? assetId
                        : prefab.name;
                    if (!avatarId.StartsWith("Hool", StringComparison.OrdinalIgnoreCase) ||
                        !seenAvatarIds.Add(avatarId))
                        continue;

                    discovered.Add(new AvatarChoice
                    {
                        Id = avatarId,
                        Label = avatarId,
                        Icon = AssetsCtrl.get<Texture2D>("avatar", "Avatar" + avatarId)
                    });
                }
            }

            discovered.Sort(delegate(AvatarChoice first, AvatarChoice second)
            {
                return string.Compare(first.Label, second.Label, StringComparison.OrdinalIgnoreCase);
            });
            _bundledAvatarBundleSignature = bundleSignature;
            _cachedBundledAvatarChoices = discovered;
            if (SkinPreviewPlugin.PluginLog != null)
            {
                string[] avatarIds = new string[discovered.Count];
                for (int i = 0; i < discovered.Count; i++)
                    avatarIds[i] = discovered[i].Id;
                SkinPreviewPlugin.PluginLog.LogInfo(
                    "[SkinPreview] local avatar bundle scan bundles=" + loadedBundles.Count +
                    " candidateAssets=" + candidateCount +
                    " avatarPrefabs=" + discovered.Count +
                    " avatars=" + (avatarIds.Length == 0
                        ? "<none>"
                        : string.Join(",", avatarIds)));
            }
            return _cachedBundledAvatarChoices;
        }
        catch (Exception exception)
        {
            SkinPreviewPatches.Warn("Could not discover locally installed avatar prefabs: " + exception);
            return new List<AvatarChoice>();
        }
    }

    private static string GetAssetFileNameWithoutExtension(string assetName)
    {
        if (string.IsNullOrEmpty(assetName))
            return string.Empty;

        int slashIndex = assetName.LastIndexOf('/');
        string fileName = slashIndex < 0
            ? assetName
            : assetName.Substring(slashIndex + 1);
        int extensionIndex = fileName.LastIndexOf('.');
        return extensionIndex > 0
            ? fileName.Substring(0, extensionIndex)
            : fileName;
    }

    private static string BuildTextureCatalogSignature(
        ArrayList allSkins,
        Dictionary<string, List<string>> skinsByAvatar)
    {
        List<string> avatarEntries = new List<string>();
        foreach (KeyValuePair<string, List<string>> entry in skinsByAvatar)
        {
            List<string> skinIds = new List<string>(entry.Value);
            skinIds.Sort(StringComparer.OrdinalIgnoreCase);
            avatarEntries.Add(
                entry.Key + ":" + string.Join(",", skinIds.ToArray()));
        }
        avatarEntries.Sort(StringComparer.OrdinalIgnoreCase);

        List<string> allSkinIds = ReadSkinIds(allSkins);
        allSkinIds.Sort(StringComparer.OrdinalIgnoreCase);
        return string.Join("|", avatarEntries.ToArray()) +
            "||" + string.Join(",", allSkinIds.ToArray());
    }

    private void LogSelectedSkinCatalog(
        string avatarId,
        string windowAvatarId,
        string source,
        List<string> selectedSkins,
        bool hasAvatarInfoEntry,
        ArrayList allSkins,
        List<string> avatarInfoSkins)
    {
        string selectedSkinIds = JoinSorted(selectedSkins);
        string allSkinIds = JoinSorted(ReadSkinIds(allSkins));
        string avatarInfoSkinIds = JoinSorted(avatarInfoSkins);
        string signature = avatarId + "|" + windowAvatarId + "|" + source + "|" +
            selectedSkinIds + "|" + allSkinIds + "|" + avatarInfoSkinIds;
        if (string.Equals(
            signature,
            _lastSelectedSkinCatalogDiagnostic,
            StringComparison.Ordinal))
            return;

        _lastSelectedSkinCatalogDiagnostic = signature;
        if (SkinPreviewPlugin.PluginLog != null)
        {
            SkinPreviewPlugin.PluginLog.LogInfo(
                "[SkinPreview] selected skin catalog avatar=" + DisplayValue(avatarId) +
                " windowAvatar=" + DisplayValue(windowAvatarId) +
                " source=" + source +
                " avatarInfoEntry=" + hasAvatarInfoEntry +
                " selectedCount=" + selectedSkins.Count +
                " selectedSkins=" + DisplayValue(selectedSkinIds) +
                " allSkinsCount=" + (allSkins == null ? 0 : allSkins.Count) +
                " allSkins=" + DisplayValue(allSkinIds) +
                " avatarInfoSkins=" + DisplayValue(avatarInfoSkinIds));
        }
    }

    private static string JoinSorted(List<string> values)
    {
        if (values == null || values.Count == 0)
            return "<none>";

        List<string> sorted = new List<string>(values);
        sorted.Sort(StringComparer.OrdinalIgnoreCase);
        return string.Join(",", sorted.ToArray());
    }

    private static string DisplayValue(string value)
    {
        return string.IsNullOrEmpty(value) ? "<empty>" : value;
    }

    private HashSet<string> GetLocalTextureSkinIds()
    {
        HashSet<string> skinIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AvatarColorCtrl controller = null;
        woInfo[] entities = FindObjectsOfType<woInfo>();
        for (int i = 0; i < entities.Length; i++)
        {
            if (SkinPreviewPatches.IsLocalEntity(entities[i]) &&
                entities[i].ACC != null)
            {
                controller = entities[i].ACC;
                break;
            }
        }

        if (controller == null && _avatarWindow != null)
        {
            Transform playerShop = GetAvatarShop(_avatarWindow);
            if (playerShop != null)
                controller = playerShop.GetComponentInChildren<AvatarColorCtrl>(true);
        }

        AddTextureSkinIds(controller, skinIds);
        skinIds.UnionWith(GetAvatarTextureSkinIds(PreviewConfig.avatarClass));

        return skinIds;
    }

    private static void AddTextureSkinIds(
        AvatarColorCtrl controller,
        HashSet<string> skinIds)
    {
        if (controller == null)
            return;

        AddTextureSkinIds(controller.Textures1, controller.PrefixTextureName1, skinIds);
        AddTextureSkinIds(controller.Textures2, controller.PrefixTextureName2, skinIds);
        SkinPreviewPatches.AddBundledSkinTextureIds(controller, skinIds);
    }

    private static void AddTextureSkinIds(
        Texture[] textures,
        string prefix,
        HashSet<string> skinIds)
    {
        if (textures == null || string.IsNullOrEmpty(prefix))
            return;

        for (int i = 0; i < textures.Length; i++)
        {
            Texture texture = textures[i];
            if (texture == null || string.IsNullOrEmpty(texture.name) ||
                !texture.name.StartsWith(prefix, StringComparison.Ordinal))
                continue;

            string id = texture.name.Substring(prefix.Length);
            if (!string.IsNullOrEmpty(id))
                skinIds.Add(id);
        }
    }

    private HashSet<string> GetAvatarTextureSkinIds(string avatarId)
    {
        if (string.IsNullOrEmpty(avatarId))
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        HashSet<string> cachedSkins;
        if (_avatarTextureSkinCache.TryGetValue(avatarId, out cachedSkins))
            return cachedSkins;

        GameObject avatarObject = null;
        HashSet<string> discoveredSkins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            avatarObject = AssetsCtrl.Spawn(avatarId);
            if (avatarObject == null)
                throw new InvalidOperationException("The game has no avatar asset named " + avatarId + ".");

            avatarObject.SetActive(false);
            AvatarColorCtrl[] controllers =
                avatarObject.GetComponentsInChildren<AvatarColorCtrl>(true);
            for (int i = 0; i < controllers.Length; i++)
                AddTextureSkinIds(controllers[i], discoveredSkins);
            _avatarTextureSkinCache[avatarId] = discoveredSkins;
            string[] skinNames = new string[discoveredSkins.Count];
            discoveredSkins.CopyTo(skinNames);
            Array.Sort(skinNames, StringComparer.OrdinalIgnoreCase);
            if (SkinPreviewPlugin.PluginLog != null)
            {
                SkinPreviewPlugin.PluginLog.LogInfo(
                    "[SkinPreview] installed texture scan avatar=" + avatarId +
                    " colorControllerCount=" + controllers.Length +
                    " slot1Count=" + CountTextureIds(
                        controllers,
                        true) +
                    " slot2Count=" + CountTextureIds(
                        controllers,
                        false) +
                    " count=" + skinNames.Length +
                    " skins=" + (skinNames.Length == 0
                        ? "<none>"
                        : string.Join(",", skinNames)) +
                    " controllers=" + DescribeColorControllers(controllers));
                if (controllers.Length == 0)
                {
                    SkinPreviewPlugin.PluginLog.LogInfo(
                        "[SkinPreview] avatar render diagnostics avatar=" + avatarId +
                        " renderers=" + DescribeAvatarRenderers(avatarObject));
                }
            }
            return discoveredSkins;
        }
        catch (Exception exception)
        {
            SkinPreviewPatches.Warn(
                "Could not inspect installed textures for avatar " + avatarId + ": " + exception);
            _avatarTextureSkinCache[avatarId] = discoveredSkins;
            return discoveredSkins;
        }
        finally
        {
            if (avatarObject != null)
                AssetsCtrl.Return(avatarObject);
        }
    }

    private static int CountTextureIds(Texture[] textures, string prefix)
    {
        if (textures == null || string.IsNullOrEmpty(prefix))
            return 0;

        int count = 0;
        for (int i = 0; i < textures.Length; i++)
        {
            Texture texture = textures[i];
            if (texture != null && !string.IsNullOrEmpty(texture.name) &&
                texture.name.StartsWith(prefix, StringComparison.Ordinal))
                count++;
        }

        return count;
    }

    private static string DescribeColorControllers(AvatarColorCtrl[] controllers)
    {
        if (controllers == null || controllers.Length == 0)
            return "<none>";

        List<string> descriptions = new List<string>();
        for (int i = 0; i < controllers.Length; i++)
        {
            AvatarColorCtrl controller = controllers[i];
            if (controller == null)
                continue;

            descriptions.Add(
                "p1=" + DisplayValue(controller.PrefixTextureName1) +
                ",m1=" + controller.MaterialNrColor1 +
                ",t1=" + DescribeTextureArray(controller.Textures1) +
                ",p2=" + DisplayValue(controller.PrefixTextureName2) +
                ",m2=" + controller.MaterialNrColor2 +
                ",t2=" + DescribeTextureArray(controller.Textures2));
        }
        return string.Join(";", descriptions.ToArray());
    }

    private static string DescribeTextureArray(Texture[] textures)
    {
        if (textures == null)
            return "null";

        List<string> names = new List<string>();
        for (int i = 0; i < textures.Length && i < 12; i++)
        {
            Texture texture = textures[i];
            names.Add(texture == null ? "<null>" : texture.name);
        }
        return "len=" + textures.Length +
            "[" + string.Join(",", names.ToArray()) + "]";
    }

    private static string DescribeAvatarRenderers(GameObject avatarObject)
    {
        Renderer[] renderers = avatarObject.GetComponentsInChildren<Renderer>(true);
        if (renderers.Length == 0)
            return "<none>";

        List<string> descriptions = new List<string>();
        for (int i = 0; i < renderers.Length && i < 12; i++)
        {
            Renderer renderer = renderers[i];
            if (renderer == null)
                continue;

            Material[] materials = renderer.sharedMaterials;
            List<string> materialDescriptions = new List<string>();
            for (int materialIndex = 0;
                 materials != null && materialIndex < materials.Length && materialIndex < 6;
                 materialIndex++)
            {
                Material material = materials[materialIndex];
                if (material == null)
                {
                    materialDescriptions.Add("<null>");
                    continue;
                }

                Texture texture = material.mainTexture;
                materialDescriptions.Add(
                    material.name + ":" + (texture == null ? "<no-texture>" : texture.name));
            }

            descriptions.Add(
                renderer.name + "[" + string.Join(",", materialDescriptions.ToArray()) + "]");
        }
        return string.Join(";", descriptions.ToArray());
    }

    private static int CountTextureIds(
        AvatarColorCtrl[] controllers,
        bool firstSlot)
    {
        if (controllers == null)
            return 0;

        int count = 0;
        for (int i = 0; i < controllers.Length; i++)
        {
            AvatarColorCtrl controller = controllers[i];
            if (controller == null)
                continue;

            count += firstSlot
                ? CountTextureIds(controller.Textures1, controller.PrefixTextureName1)
                : CountTextureIds(controller.Textures2, controller.PrefixTextureName2);
        }
        return count;
    }

    private static Transform GetAvatarShop(winAvatar window)
    {
        if (window == null)
            return null;

        FieldInfo playerShopField = typeof(winAvatar).GetField("PlayerShop", InstanceFields);
        if (ReferenceEquals(playerShopField, null))
            throw new MissingFieldException("winAvatar.PlayerShop was not found.");

        return playerShopField.GetValue(window) as Transform;
    }

    private static List<string> ReadSkinIds(ArrayList source)
    {
        List<string> ids = new List<string>();
        if (source == null)
            return ids;

        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < source.Count; i++)
        {
            ArrayList skinInfo = source[i] as ArrayList;
            if (skinInfo == null || skinInfo.Count == 0)
                continue;

            string id = skinInfo[0] as string;
            if (!string.IsNullOrEmpty(id) && seen.Add(id))
                ids.Add(id);
        }
        return ids;
    }

    private void RefreshCachedSkinList()
    {
        List<string> catalogSkins;
        if (string.IsNullOrEmpty(PreviewConfig.avatarClass) ||
            !_catalogSkinsByAvatar.TryGetValue(PreviewConfig.avatarClass, out catalogSkins))
        {
            catalogSkins = new List<string>();
        }

        _catalogSkinIds = new HashSet<string>(
            catalogSkins,
            StringComparer.OrdinalIgnoreCase);
        UpdateVisibleSkinList(_catalogSkinIds);
    }

    private void UpdateVisibleSkinList(HashSet<string> catalogSkinIds)
    {
        HashSet<string> localSkinIds = GetLocalTextureSkinIds();
        List<string> skins = new List<string>();
        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in catalogSkinIds)
        {
            if (seen.Add(id))
                skins.Add(id);
        }

        List<string> localOnlySkinIds = new List<string>();
        foreach (string id in localSkinIds)
        {
            if (seen.Add(id))
                localOnlySkinIds.Add(id);
        }

        localOnlySkinIds.Sort(StringComparer.OrdinalIgnoreCase);
        skins.AddRange(localOnlySkinIds);
        _localOnlySkinIds = new HashSet<string>(
            localOnlySkinIds,
            StringComparer.OrdinalIgnoreCase);
        _skins = skins.ToArray();

        string[] loggedSkins = new string[_skins.Length];
        for (int i = 0; i < _skins.Length; i++)
        {
            loggedSkins[i] = (_localOnlySkinIds.Contains(_skins[i]) ? "[asset]" : "[catalog]") +
                _skins[i];
        }
        Array.Sort(loggedSkins, StringComparer.OrdinalIgnoreCase);

        string signature = PreviewConfig.avatarClass + "|" + string.Join(",", loggedSkins);
        if (string.Equals(signature, _lastPreviewListSignature, StringComparison.Ordinal))
            return;

        _lastPreviewListSignature = signature;
        if (SkinPreviewPlugin.PluginLog != null)
        {
            SkinPreviewPlugin.PluginLog.LogInfo(
                "[SkinPreview] preview skin list avatar=" +
                (string.IsNullOrEmpty(PreviewConfig.avatarClass)
                    ? "<empty>"
                    : PreviewConfig.avatarClass) +
                " count=" + loggedSkins.Length +
                " skins=" + (loggedSkins.Length == 0
                    ? "<none>"
                    : string.Join(",", loggedSkins)));
        }
    }

    private void SelectAvatar(string avatarId)
    {
        try
        {
            SkinPreviewPatches.RetryLocalAvatarPreview();
            if (_avatarWindow == null)
            {
                PreviewConfig.avatarClass = avatarId;
                PreviewConfig.skin = "Default";
                SkinPreviewPatches.SynchronizeLocalAvatarPreview();
                RefreshCachedSkinList();
                _status = "Selected " + avatarId + " for your local character.";
                return;
            }

            string[] colors = GetCurrentColors(_avatarWindow);
            if (_localOnlyAvatarIds.Contains(avatarId))
            {
                PreviewConfig.avatarClass = avatarId;
                PreviewConfig.skin = "Default";
                SkinPreviewPatches.SynchronizeLocalAvatarPreview();
                RefreshCachedSkinList();
                _status = "Previewing installed avatar " + avatarId + " locally.";
                if (SkinPreviewPlugin.PluginLog != null)
                    SkinPreviewPlugin.PluginLog.LogInfo(
                        "[SkinPreview] local-only avatar selected class=" + avatarId);
                return;
            }

            MethodInfo initAvatar = typeof(winAvatar).GetMethod("InitAvatar", InstanceFields);
            if (ReferenceEquals(initAvatar, null))
                throw new MissingMethodException("winAvatar.InitAvatar was not found.");

            PreviewConfig.avatarClass = avatarId;
            PreviewConfig.skin = "Default";
            initAvatar.Invoke(_avatarWindow, new object[]
            {
                avatarId, "Default", "Default",
                colors[0], colors[1], colors[2], colors[3]
            });

            PreviewConfig.skin = _avatarWindow.sCiuch1;
            RefreshCatalog();
            SkinPreviewPatches.SynchronizeLocalAvatarPreview();
            RefreshCachedSkinList();
            _status = "Applied " + avatarId + " to your local character.";
            if (SkinPreviewPlugin.PluginLog != null)
                SkinPreviewPlugin.PluginLog.LogInfo(
                    "[SkinPreview] avatar selected class=" + PreviewConfig.avatarClass +
                    " skin=" + PreviewConfig.skin);
            ForceReapply();
        }
        catch (Exception exception)
        {
            SkinPreviewPatches.Warn("Could not preview avatar " + avatarId + ": " + exception);
            _status = "Avatar preview failed; check BepInEx\\LogOutput.log.";
        }
    }

    private void SelectSkin(string skinId)
    {
        try
        {
            PreviewConfig.skin = skinId;
            int appliedToCharacter;
            if (_avatarWindow == null)
            {
                appliedToCharacter = ForceReapply();
                _status = appliedToCharacter > 0
                    ? "Applied " + skinId + " to your character locally."
                    : "This texture is not available on your current character model.";
                _releaseKeyboardFocus = true;
                if (SkinPreviewPlugin.PluginLog != null)
                    SkinPreviewPlugin.PluginLog.LogInfo(
                        "[SkinPreview] skin selected=" + skinId +
                        " appliedToLocalCharacter=" + (appliedToCharacter > 0));
                return;
            }

            if (_localOnlySkinIds.Contains(skinId))
            {
                ApplyLocalAssetSkin(skinId);
            }
            else
            {
                FieldInfo skinField = typeof(winAvatar).GetField("CIUCH1", InstanceFields);
                MethodInfo updateNav = typeof(winAvatar).GetMethod("UpdateNav", InstanceFields);
                if (ReferenceEquals(skinField, null) || ReferenceEquals(updateNav, null))
                    throw new MissingMemberException("winAvatar skin preview members were not found.");

                skinField.SetValue(_avatarWindow, skinId);
                if (_avatarWindow.Filtr != null)
                    _avatarWindow.Filtr.value = "";
                updateNav.Invoke(_avatarWindow, null);
            }

            _status = _localOnlySkinIds.Contains(skinId)
                ? "Previewing installed asset " + skinId + " locally; this does not unlock it."
                : "Previewing the existing " + skinId + " skin locally.";
            if (SkinPreviewPlugin.PluginLog != null)
                SkinPreviewPlugin.PluginLog.LogInfo(
                    "[SkinPreview] skin selected class=" + PreviewConfig.avatarClass +
                    " skin=" + PreviewConfig.skin);
            appliedToCharacter = ForceReapply();
            if (appliedToCharacter > 0)
                _status = "Previewed " + skinId + " and applied it to your character locally.";
            else if (!_localOnlySkinIds.Contains(skinId))
                _status = "Previewed " + skinId + " on the mannequin; your current character lacks this texture.";
            else
                _status = "This texture is not available on your current character model.";
            _releaseKeyboardFocus = true;
        }
        catch (Exception exception)
        {
            SkinPreviewPatches.Warn("Could not preview skin " + skinId + ": " + exception);
            _status = "Skin preview failed; check BepInEx\\LogOutput.log.";
        }
    }

    private void ApplyLocalAssetSkin(string skinId)
    {
        FieldInfo currentSkinField = typeof(winAvatar).GetField("CIUCH1", InstanceFields);
        if (ReferenceEquals(currentSkinField, null))
            throw new MissingFieldException("winAvatar.CIUCH1 was not found.");

        Transform playerShop = GetAvatarShop(_avatarWindow);
        if (playerShop == null)
            throw new InvalidOperationException("The game's avatar preview model is not loaded.");

        AvatarColorCtrl controller =
            playerShop.GetComponentInChildren<AvatarColorCtrl>(true);
        if (controller == null)
            throw new MissingComponentException("The avatar preview has no AvatarColorCtrl.");
        if (!SkinPreviewPatches.EnsureSkinTexture(controller, skinId))
            throw new InvalidOperationException(
                "The texture " + skinId + " is not present in this avatar's loaded assets.");

        string[] colors = GetCurrentColors(_avatarWindow);
        controller.SetColor(
            skinId,
            _avatarWindow.sCiuch2,
            colors[0],
            colors[1],
            colors[2],
            colors[3]);
        currentSkinField.SetValue(_avatarWindow, skinId);
        _avatarWindow.sCiuch1 = skinId;
    }

    private static string[] GetCurrentColors(winAvatar window)
    {
        string[] colors = new string[] { "FFFFFF", "FFFFFF", "FFFFFF", "FFFFFF" };
        IDictionary colorMap = GetDictionary(window, "_Colors");
        if (colorMap == null)
            return colors;

        for (int i = 0; i < colors.Length; i++)
        {
            object value = colorMap["Color" + (i + 1)];
            if (value is string && ((string)value).Length == 6)
                colors[i] = (string)value;
        }

        return colors;
    }

    private static IDictionary GetDictionary(object instance, string fieldName)
    {
        FieldInfo field = instance.GetType().GetField(fieldName, InstanceFields);
        return ReferenceEquals(field, null) ? null : field.GetValue(instance) as IDictionary;
    }

    private static Hashtable GetHashtable(object instance, string fieldName)
    {
        return GetDictionary(instance, fieldName) as Hashtable;
    }

    private static ArrayList GetArrayList(object instance, string fieldName)
    {
        FieldInfo field = instance.GetType().GetField(fieldName, InstanceFields);
        return ReferenceEquals(field, null) ? null : field.GetValue(instance) as ArrayList;
    }

    private int ForceReapply()
    {
        SkinPreviewPatches.SynchronizeLocalAvatarPreview();
        if (!PreviewConfig.applyToLocalCharacter)
        {
            _status += " Local-character override is off.";
            return 0;
        }

        woInfo[] entities = FindObjectsOfType<woInfo>();
        int applied = 0;
        for (int i = 0; i < entities.Length; i++)
        {
            try
            {
                if (SkinPreviewPatches.TryForceReapply(entities[i]))
                    applied++;
            }
            catch (Exception exception)
            {
                SkinPreviewPatches.Warn(
                    "Could not re-apply skin for WID=" + entities[i].WID + ": " + exception);
            }
        }

        if (applied == 0)
        {
            _status = "Selected skin applies only if its texture exists on your current model.";
        }
        else
        {
            _status = "Applied the compatible skin texture to your local character.";
        }
        return applied;
    }

}
