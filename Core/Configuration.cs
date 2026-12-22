using System.Numerics;
using Dalamud.Configuration;

namespace MmdAvatar.Core;

public enum AvatarDriveMode
{
    LiveRetarget = 0,     // 实时同步 FF14 角色骨架动作（跑图/打本/坐骑/情感动作全跟随）
    VmdPlayer = 1,        // 手动播放单个 VMD 动作/舞蹈
    StateMachine = 2,     // CustomSteve 风格：按移速/跳跃/游泳/骑乘自动切换 VMD 动作库
}

public enum OriginalHideMode
{
    Transparency = 0,     // 透明隐身（推荐：隐藏本体，保留武器显示 + 镜头高度 + 实时动作同步）
    RenderFlags = 1,      // 引擎可见性隐藏（彻底隐藏本体及武器，适合不显示武器时使用）
    BoneCollapse = 2,     // 骨骼微缩隐藏（仅调试用，会导致游戏镜头高度下降）
    None = 3,             // 不隐藏（对照调试用）
}

public enum WeaponGripMode
{
    TwoHanded = 0,   // 双手武器（暗骑/镰刀/战士/龙骑/武士/白魔/黑魔/绘灵等）
    DualHand = 1,    // 双持或主副手（骑士/忍者/蝰蛇/舞者/武僧/赤魔）
    RightHand = 2,   // 仅右手武器（机工/召唤/学者/青魔）
    LeftHand = 3,    // 仅左手武器（诗人弓等）
    Floating = 4,    // 浮游武器（贤者/占星：仅跟随躯干，不启用手臂 IK）
}

[Serializable]
public sealed class JobWeaponProfile
{
    public bool HideWeapons { get; set; }
    public WeaponGripMode GripMode { get; set; } = WeaponGripMode.TwoHanded;
    public bool EnableHandIk { get; set; } = true;
    public float HandIkWeight { get; set; } = 0.85f;
    public bool AutoRotateToHands { get; set; } = true;
    public float MaxAutoRotateDeg { get; set; } = 25.0f;
    public float DrawnOffsetX { get; set; }
    public float DrawnOffsetY { get; set; }
    public float DrawnOffsetZ { get; set; }
    public float DrawnRotX { get; set; }
    public float DrawnRotY { get; set; }
    public float DrawnRotZ { get; set; }
    public float SheathedOffsetX { get; set; }
    public float SheathedOffsetY { get; set; }
    public float SheathedOffsetZ { get; set; }
    public float SheathedRotX { get; set; }
    public float SheathedRotY { get; set; }
    public float SheathedRotZ { get; set; }

    public Vector3 DrawnOffset => new(DrawnOffsetX, DrawnOffsetY, DrawnOffsetZ);
    public Vector3 DrawnRotationDeg => new(DrawnRotX, DrawnRotY, DrawnRotZ);
    public Vector3 SheathedOffset => new(SheathedOffsetX, SheathedOffsetY, SheathedOffsetZ);
    public Vector3 SheathedRotationDeg => new(SheathedRotX, SheathedRotY, SheathedRotZ);

    public static JobWeaponProfile DefaultForJob(byte classJobId)
    {
        var mode = classJobId switch
        {
            // Floating weapons: AST(33), SGE(40)
            33 or 40 => WeaponGripMode.Floating,
            // Left-hand bow: ARC(5), BRD(23)
            5 or 23 => WeaponGripMode.LeftHand,
            // Dual-wield / Main+Offhand: GLA(1), PLD(19), PGL(2), MNK(20), ROG(29), NIN(30), RDM(35), DNC(38), VPR(41)
            1 or 19 or 2 or 20 or 29 or 30 or 35 or 38 or 41 => WeaponGripMode.DualHand,
            // Single right-hand / book / gun: ACN(26), SMN(27), SCH(28), MCH(31), BLU(36)
            26 or 27 or 28 or 31 or 36 => WeaponGripMode.RightHand,
            // Two-handed weapons: MRD(3), WAR(21), LNC(4), DRG(22), CNJ(6), WHM(24), THM(7), BLM(25), DRK(32), SAM(34), GNB(37), RPR(39), PCT(42)
            _ => WeaponGripMode.TwoHanded,
        };

        // Pugilist (2) & Monk (20) bind weapons onto gloves/gauntlets which looks awkward on MMD hands — hide by default!
        bool hideByDefault = classJobId is 2 or 20;

        return new JobWeaponProfile
        {
            HideWeapons = hideByDefault,
            GripMode = mode,
            EnableHandIk = !hideByDefault && mode != WeaponGripMode.Floating,
            HandIkWeight = (hideByDefault || mode == WeaponGripMode.Floating) ? 0f : 0.85f,
            AutoRotateToHands = !hideByDefault && mode != WeaponGripMode.Floating,
            MaxAutoRotateDeg = 25.0f,
        };
    }

    public void Clamp()
    {
        HandIkWeight = Math.Clamp(HandIkWeight, 0f, 1f);
        MaxAutoRotateDeg = Math.Clamp(MaxAutoRotateDeg, 0f, 60f);
        DrawnOffsetX = Math.Clamp(DrawnOffsetX, -0.5f, 0.5f);
        DrawnOffsetY = Math.Clamp(DrawnOffsetY, -0.5f, 0.5f);
        DrawnOffsetZ = Math.Clamp(DrawnOffsetZ, -0.5f, 0.5f);
        DrawnRotX = Math.Clamp(DrawnRotX, -180f, 180f);
        DrawnRotY = Math.Clamp(DrawnRotY, -180f, 180f);
        DrawnRotZ = Math.Clamp(DrawnRotZ, -180f, 180f);
        SheathedOffsetX = Math.Clamp(SheathedOffsetX, -0.5f, 0.5f);
        SheathedOffsetY = Math.Clamp(SheathedOffsetY, -0.5f, 0.5f);
        SheathedOffsetZ = Math.Clamp(SheathedOffsetZ, -0.5f, 0.5f);
        SheathedRotX = Math.Clamp(SheathedRotX, -180f, 180f);
        SheathedRotY = Math.Clamp(SheathedRotY, -180f, 180f);
        SheathedRotZ = Math.Clamp(SheathedRotZ, -180f, 180f);
    }
}

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 6;

    public bool Enabled { get; set; } = true;
    public string ModelsDirectory { get; set; } = "";
    public string CustomSteveMotionsDir { get; set; } = "";
    public string ActivePmxPath { get; set; } = "";
    public string ActiveVmdPath { get; set; } = "";

    // CustomSteve state machine VMD bindings
    public string IdleVmdPath { get; set; } = "";
    public string WalkVmdPath { get; set; } = "";
    public string RunVmdPath { get; set; } = "";
    public string SprintVmdPath { get; set; } = "";
    public string JumpVmdPath { get; set; } = "";
    public string FallVmdPath { get; set; } = "";
    public string SwimIdleVmdPath { get; set; } = "";
    public string SwimMoveVmdPath { get; set; } = "";
    public string MountVmdPath { get; set; } = "";
    public string FlyVmdPath { get; set; } = "";

    public AvatarDriveMode DriveMode { get; set; } = AvatarDriveMode.LiveRetarget;
    public OriginalHideMode HideMode { get; set; } = OriginalHideMode.Transparency;

    // Eye-anchored Camera, First-Person Body Visibility & Local Nameplate Height
    public bool EnableEyeCamera { get; set; } = true;
    public bool ShowModelInFirstPerson { get; set; } = true;
    public bool HideHeadInFirstPerson { get; set; } = true;
    public float FirstPersonForwardOffset { get; set; } = 0.08f;
    public float FirstPersonHeightOffset { get; set; } = 0.0f;
    public float ThirdPersonHeightOffset { get; set; } = 0.0f;
    public float ThirdPersonForwardOffset { get; set; } = 0.0f;
    public bool EnableNameplateHeightSync { get; set; } = true;
    public float NameplateHeightOffset { get; set; } = 0.0f;

    // Original FFXIV Weapon Display (Per-Job Saved Profiles!)
    public bool ShowOriginalWeapons { get; set; } = true;
    public bool AutoAlignWeaponsToHands { get; set; } = true;
    public bool AutoRetargetWhenWeaponDrawn { get; set; } = true;
    public Dictionary<byte, JobWeaponProfile> WeaponProfilesByJob { get; set; } = new();

    // Expression mapping & VMD morph gating
    public bool EnableExpressionMapping { get; set; } = true;
    public float ExpressionIntensity { get; set; } = 1.0f;
    public bool ApplyStateMachineVmdMorphs { get; set; } = false;

    // Transform adjustments
    public float ModelScale { get; set; } = 1.0f;
    public float HeightOffsetMeters { get; set; } = 0.0f;
    public float YawOffsetDegrees { get; set; } = 0.0f;
    public float PelvisTranslationScale { get; set; } = 1.0f;

    // Visual settings
    public bool EnableDepthOcclusion { get; set; } = true;
    public bool AutoDepthUvScale { get; set; } = true;
    public float DepthBias { get; set; } = 0.0f;
    public float SceneDepthUvScale { get; set; } = 1.0f;
    public bool UseCameraMatrix { get; set; } = false;
    public bool ForceTwoSided { get; set; } = false;
    public bool EnableOutline { get; set; } = true;
    public float OutlineThickness { get; set; } = 0.0020f;
    public float Brightness { get; set; } = 1.05f;
    public float CelShadowSoftness { get; set; } = 0.04f;
    public bool EnableGameLighting { get; set; } = true;
    public float GameLightingStrength { get; set; } = 0.75f;
    public float MinAmbientFloor { get; set; } = 0.52f;
    public bool EnableContactShadow { get; set; } = true;
    public float RenderScale { get; set; } = 1.0f;

    // Per-model hidden material indices (key = full PMX path)
    public Dictionary<string, List<int>> HiddenMaterialsByModel { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // Physics & animation
    public bool EnablePhysics { get; set; } = true;
    public float PhysicsStiffness { get; set; } = 1.0f;
    public float PhysicsDrag { get; set; } = 1.0f;
    public bool AutoBlink { get; set; } = true;
    public bool VmdLoop { get; set; } = true;
    public float VmdSpeed { get; set; } = 1.0f;
    public float StateCrossfadeSeconds { get; set; } = 0.16f;
    public float IdlePerformanceDelay { get; set; } = 6.0f;

    // Safety toggles
    public bool HideInCutscene { get; set; } = true;
    public bool HideWhenMounted { get; set; } = false;

    public JobWeaponProfile GetJobWeaponProfile(byte classJobId)
    {
        WeaponProfilesByJob ??= new();
        if (!WeaponProfilesByJob.TryGetValue(classJobId, out var prof) || prof == null)
        {
            prof = JobWeaponProfile.DefaultForJob(classJobId);
            WeaponProfilesByJob[classJobId] = prof;
        }
        prof.Clamp();
        return prof;
    }

    public void ResetJobWeaponProfile(byte classJobId)
    {
        WeaponProfilesByJob ??= new();
        WeaponProfilesByJob[classJobId] = JobWeaponProfile.DefaultForJob(classJobId);
    }

    public void ResetAllWeaponProfiles()
    {
        WeaponProfilesByJob = new();
    }

    public HashSet<int> GetHiddenMaterialsSet(string pmxPath)
    {
        HiddenMaterialsByModel ??= new(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(pmxPath)) return [];
        return HiddenMaterialsByModel.TryGetValue(pmxPath, out var list) ? [.. list] : [];
    }

    public void SetMaterialHidden(string pmxPath, int materialIndex, bool hidden)
    {
        HiddenMaterialsByModel ??= new(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(pmxPath)) return;
        if (!HiddenMaterialsByModel.TryGetValue(pmxPath, out var list))
        {
            list = [];
            HiddenMaterialsByModel[pmxPath] = list;
        }
        if (hidden)
        {
            if (!list.Contains(materialIndex)) list.Add(materialIndex);
        }
        else
        {
            list.Remove(materialIndex);
        }
    }

    public void Clamp()
    {
        if (Version < 5)
        {
            HideMode = OriginalHideMode.Transparency;
            ShowOriginalWeapons = true;
            AutoAlignWeaponsToHands = true;
            AutoRetargetWhenWeaponDrawn = true;
            EnableEyeCamera = true;
            ShowModelInFirstPerson = true;
            HideHeadInFirstPerson = true;
            EnableExpressionMapping = true;
            ApplyStateMachineVmdMorphs = false;
            DepthBias = 0.0f;
        }
        if (Version < 6)
        {
            Version = 6;
            if (DriveMode == AvatarDriveMode.StateMachine)
                DriveMode = AvatarDriveMode.LiveRetarget;
            WeaponProfilesByJob ??= new();
            // Apply Monk / Pugilist default weapon-hide on existing profiles created before v6
            if (WeaponProfilesByJob.TryGetValue(2, out var pgl) && pgl != null) pgl.HideWeapons = true;
            if (WeaponProfilesByJob.TryGetValue(20, out var mnk) && mnk != null) mnk.HideWeapons = true;
        }

        if (DriveMode == AvatarDriveMode.StateMachine)
            DriveMode = AvatarDriveMode.LiveRetarget;

        HiddenMaterialsByModel ??= new(StringComparer.OrdinalIgnoreCase);
        WeaponProfilesByJob ??= new();
        foreach (var p in WeaponProfilesByJob.Values) p?.Clamp();
        ModelScale = Math.Clamp(ModelScale, 0.25f, 3.0f);
        HeightOffsetMeters = Math.Clamp(HeightOffsetMeters, -1.0f, 1.5f);
        YawOffsetDegrees = Math.Clamp(YawOffsetDegrees, -180f, 180f);
        PelvisTranslationScale = Math.Clamp(PelvisTranslationScale, 0f, 2.0f);
        FirstPersonForwardOffset = Math.Clamp(FirstPersonForwardOffset, -0.25f, 0.40f);
        FirstPersonHeightOffset = Math.Clamp(FirstPersonHeightOffset, -0.35f, 0.35f);
        ThirdPersonHeightOffset = Math.Clamp(ThirdPersonHeightOffset, -0.60f, 0.60f);
        ThirdPersonForwardOffset = Math.Clamp(ThirdPersonForwardOffset, -0.60f, 0.60f);
        NameplateHeightOffset = Math.Clamp(NameplateHeightOffset, -1.0f, 1.2f);
        ExpressionIntensity = Math.Clamp(ExpressionIntensity, 0f, 1.5f);
        OutlineThickness = Math.Clamp(OutlineThickness, 0f, 0.015f);
        DepthBias = Math.Clamp(DepthBias, -0.002f, 0.01f);
        SceneDepthUvScale = Math.Clamp(SceneDepthUvScale, 0.5f, 1.0f);
        Brightness = Math.Clamp(Brightness, 0.4f, 2.0f);
        CelShadowSoftness = Math.Clamp(CelShadowSoftness, 0.005f, 0.25f);
        GameLightingStrength = Math.Clamp(GameLightingStrength, 0f, 1f);
        MinAmbientFloor = Math.Clamp(MinAmbientFloor, 0.20f, 0.85f);
        RenderScale = Math.Clamp(RenderScale, 0.5f, 1.0f);
        PhysicsStiffness = Math.Clamp(PhysicsStiffness, 0.1f, 3.0f);
        PhysicsDrag = Math.Clamp(PhysicsDrag, 0.2f, 2.5f);
        VmdSpeed = Math.Clamp(VmdSpeed, 0.1f, 3.0f);
        StateCrossfadeSeconds = Math.Clamp(StateCrossfadeSeconds, 0.02f, 0.6f);
        IdlePerformanceDelay = Math.Clamp(IdlePerformanceDelay, 1.5f, 30.0f);
    }
}
