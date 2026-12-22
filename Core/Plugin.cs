using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using Lumina.Excel.Sheets;
using MmdAvatar.Graphics;
using MmdAvatar.Mmd;
using MmdAvatar.UI;
using TerraFX.Interop.DirectX;
using Character = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using GameCameraManager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager;
using KernelDevice = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device;
using SceneCameraManager = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager;

namespace MmdAvatar.Core;

public sealed unsafe class Plugin : IDalamudPlugin
{
    public const string CommandName = "/mmd";

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly IFramework framework;
    private readonly IObjectTable objectTable;
    private readonly IClientState clientState;
    private readonly ICondition condition;
    private readonly IDataManager dataManager;
    private readonly ICommandManager commandManager;
    private readonly IGameInteropProvider interop;
    private readonly ISigScanner sigScanner;
    private readonly IPluginLog log;

    public Configuration Config { get; }
    public LocalPlayerBridge Bridge { get; }
    public CameraController CameraCtrl { get; }
    public FfxivLightingBridge Lighting { get; } = new();
    public FfxivExpressionMapper Expressions { get; } = new();
    public MainWindow Ui { get; }

    public PmxModel? ActiveModel { get; private set; }
    public MmdPoseSolver? Solver { get; private set; }
    public MmdPhysics? Physics { get; private set; }
    public FfxivRetargeter? Retargeter { get; private set; }
    public VmdMotion? ActiveVmd { get; private set; }

    public bool VmdPlaying { get; set; } = true;
    public float VmdCurrentSeconds { get; set; }

    private MmdGpuRenderer? renderer;
    private bool pendingGpuModelUpload;
    private bool graphicsFaulted;
    private PlayerObservation lastObservation;
    private Matrix4x4 lastWorldMatrix = Matrix4x4.Identity;
    private HashSet<int> cachedHiddenMaterials = [];

    // Live camera, job & RenderTargetManager diagnostics
    public bool LastIsFirstPerson { get; private set; }
    public float LastGameCamDistance { get; private set; }
    public Vector3 LastEyeWorldPos { get; private set; }
    public byte LastClassJob { get; private set; }
    public string LastClassJobName { get; private set; } = "未知职业";
    public float LastRezoScaleX { get; private set; } = 1f;
    public float LastRezoScaleY { get; private set; } = 1f;
    public float LastUpscalerScale { get; private set; } = 1f;
    public uint LastGameResWidth { get; private set; }
    public uint LastGameResHeight { get; private set; }

    // Smooth weapon alignment state (prevents snap/twist during draw/sheathe transitions)
    private bool prevWeaponDrawn;
    private float drawIkRamp;
    private Vector3 smoothedDrawnRightShift;
    private Vector3 smoothedDrawnLeftShift;
    private Vector3 smoothedSheathedShift;
    private Quaternion smoothedDrawnRightRot = Quaternion.Identity;
    private Quaternion smoothedDrawnLeftRot = Quaternion.Identity;
    private bool weaponShiftInitialized;
    private readonly Dictionary<byte, string> jobNameCache = new();

    public string StatusMessage { get; private set; } = "就绪：请选择一个 .pmx 模型";
    public string? LastError { get; private set; }
    public long RenderedFrames => renderer?.FramesRendered ?? 0;
    public MmdGpuRenderer? Renderer => renderer;

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        IFramework framework,
        IObjectTable objectTable,
        IClientState clientState,
        ICondition condition,
        IDataManager dataManager,
        ICommandManager commandManager,
        IGameInteropProvider interop,
        ISigScanner sigScanner,
        IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.framework = framework;
        this.objectTable = objectTable;
        this.clientState = clientState;
        this.condition = condition;
        this.dataManager = dataManager;
        this.commandManager = commandManager;
        this.interop = interop;
        this.sigScanner = sigScanner;
        this.log = log;

        Config = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        if (string.IsNullOrWhiteSpace(Config.ModelsDirectory))
        {
            Config.ModelsDirectory = Path.Combine(pluginInterface.GetPluginConfigDirectory(), "Models");
            Directory.CreateDirectory(Config.ModelsDirectory);
        }
        Config.Clamp();

        Bridge = new LocalPlayerBridge(log);
        CameraCtrl = new CameraController(log);
        Ui = new MainWindow(this);

        commandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "打开 MmdAvatar 控制面板。支持 /mmd on | /mmd off 快速启停。",
        });

        framework.Update += OnFrameworkUpdate;
        pluginInterface.UiBuilder.Draw += OnDraw;
        pluginInterface.UiBuilder.OpenMainUi += Ui.Open;
        pluginInterface.UiBuilder.OpenConfigUi += Ui.Open;

        if (!string.IsNullOrWhiteSpace(Config.ActivePmxPath) && File.Exists(Config.ActivePmxPath))
            TryLoadPmx(Config.ActivePmxPath);
        if (!string.IsNullOrWhiteSpace(Config.ActiveVmdPath) && File.Exists(Config.ActiveVmdPath))
            TryLoadVmd(Config.ActiveVmdPath);

        log.Information("[MmdAvatar] Loaded. ModelsDir={Dir}, HideMode={Hide}, DriveMode={Drive}",
            Config.ModelsDirectory, Config.HideMode, Config.DriveMode);
    }

    public void SaveConfig()
    {
        Config.Clamp();
        RefreshHiddenMaterialsCache();
        pluginInterface.SavePluginConfig(Config);
    }

    public void RefreshHiddenMaterialsCache()
    {
        cachedHiddenMaterials = Config.GetHiddenMaterialsSet(Config.ActivePmxPath);
    }

    public bool TryLoadPmx(string path)
    {
        try
        {
            LastError = null;
            var model = PmxModel.Load(path);
            ActiveModel = model;
            Solver = new MmdPoseSolver(model);
            Physics = new MmdPhysics(model);
            Retargeter = new FfxivRetargeter(model);
            Expressions.Reset();
            pendingGpuModelUpload = true;

            Config.ActivePmxPath = path;
            SaveConfig();
            StatusMessage = $"已加载模型：{model.Name}（{model.Vertices.Length} 顶点 / {model.Bones.Length} 骨骼 / {Physics.DynamicBoneCount} 物理骨）";
            log.Information("[MmdAvatar] Loaded PMX: {Path} ({Verts} verts, {Bones} bones, {Dyn} dyn)",
                path, model.Vertices.Length, model.Bones.Length, Physics.DynamicBoneCount);
            return true;
        }
        catch (Exception ex)
        {
            LastError = $"加载 PMX 失败：{ex.Message}";
            log.Error(ex, "[MmdAvatar] Failed to load PMX: {Path}", path);
            return false;
        }
    }

    public bool TryLoadVmd(string path)
    {
        try
        {
            LastError = null;
            ActiveVmd = VmdMotion.Load(path);
            VmdCurrentSeconds = 0f;
            VmdPlaying = true;
            Config.ActiveVmdPath = path;
            SaveConfig();
            StatusMessage = $"已加载 VMD：{Path.GetFileName(path)}（{ActiveVmd.DurationSeconds:F1}s, {ActiveVmd.BoneTracks.Count} 骨轨）";
            return true;
        }
        catch (Exception ex)
        {
            LastError = $"加载 VMD 失败：{ex.Message}";
            log.Error(ex, "[MmdAvatar] Failed to load VMD: {Path}", path);
            return false;
        }
    }

    private void OnCommand(string command, string args)
    {
        var arg = args.Trim().ToLowerInvariant();
        if (arg == "on")
        {
            Config.Enabled = true;
            SaveConfig();
        }
        else if (arg == "off")
        {
            Config.Enabled = false;
            Bridge.ClearTrackingAndRestore();
            CameraCtrl.Clear();
            SaveConfig();
        }
        else
        {
            Ui.Toggle();
        }
    }

    private void OnFrameworkUpdate(IFramework fw)
    {
        float dt = Math.Clamp((float)fw.UpdateDelta.TotalSeconds, 0f, 0.1f);

        var gameCamMgr = GameCameraManager.Instance();
        var gameCam = gameCamMgr != null ? gameCamMgr->Camera : null;
        if (gameCam != null)
        {
            LastGameCamDistance = gameCam->Distance;
            LastIsFirstPerson = gameCam->ZoomMode == CameraZoomMode.FirstPerson || gameCam->Distance < 0.45f;
        }
        else
        {
            LastIsFirstPerson = false;
        }

        bool inCutscene = condition[ConditionFlag.WatchingCutscene] ||
                          condition[ConditionFlag.WatchingCutscene78] ||
                          condition[ConditionFlag.OccupiedInCutSceneEvent] ||
                          condition[ConditionFlag.BetweenAreas] ||
                          condition[ConditionFlag.BetweenAreas51];

        bool shouldRun = Config.Enabled &&
                         clientState.IsLoggedIn &&
                         ActiveModel != null &&
                         Solver != null &&
                         !(Config.HideInCutscene && inCutscene);

        if (!shouldRun)
        {
            lastObservation = default;
            Bridge.ClearTrackingAndRestore();
            CameraCtrl.Clear();
            return;
        }

        Bridge.EnsureHook(interop, sigScanner);

        var localObj = objectTable.LocalPlayer;
        var playerPtr = localObj != null ? (Character*)localObj.Address : null;
        if (playerPtr == null)
        {
            lastObservation = default;
            Bridge.ClearTrackingAndRestore();
            CameraCtrl.Clear();
            return;
        }

        bool mountedBlocked = Config.HideWhenMounted && playerPtr->IsMounted();
        bool effectiveActive = shouldRun && !mountedBlocked;

        var preJobProf = Config.GetJobWeaponProfile(playerPtr->CharacterData.ClassJob);
        bool effectiveShowWeapons = Config.ShowOriginalWeapons && !preJobProf.HideWeapons;

        bool needLiveSkeleton = Config.DriveMode != AvatarDriveMode.VmdPlayer ||
                                Config.EnableExpressionMapping ||
                                (effectiveShowWeapons && Config.AutoAlignWeaponsToHands);

        lastObservation = Bridge.ObserveAndConfigure(
            interop,
            playerPtr,
            dt,
            effectiveActive,
            Config.HideMode,
            effectiveShowWeapons,
            needLiveSkeleton);

        if (!effectiveActive || !lastObservation.Valid)
        {
            CameraCtrl.Clear();
            return;
        }

        // Handle job switch cleanly: reset physics & weapon smoothing to prevent stray clipping!
        if (lastObservation.ClassJob != LastClassJob)
        {
            LastClassJob = lastObservation.ClassJob;
            LastClassJobName = ResolveJobName(LastClassJob);
            Physics?.Reset();
            weaponShiftInitialized = false;
            drawIkRamp = 0f;
            smoothedDrawnRightShift = Vector3.Zero;
            smoothedDrawnLeftShift = Vector3.Zero;
            smoothedSheathedShift = Vector3.Zero;
            smoothedDrawnRightRot = Quaternion.Identity;
            smoothedDrawnLeftRot = Quaternion.Identity;
        }

        var yawExtra = Quaternion.CreateFromAxisAngle(Vector3.UnitY, Config.YawOffsetDegrees * (MathF.PI / 180f));
        var worldRot = Quaternion.Normalize(lastObservation.WorldRotation * yawExtra);
        var worldPos = lastObservation.Position + new Vector3(0f, Config.HeightOffsetMeters, 0f);
        lastWorldMatrix =
            Matrix4x4.CreateScale(Config.ModelScale) *
            Matrix4x4.CreateFromQuaternion(worldRot) *
            Matrix4x4.CreateTranslation(worldPos);

        var solver = Solver!;

        if (Config.DriveMode == AvatarDriveMode.VmdPlayer)
        {
            solver.ResetPose();
            solver.EnableIk = true;
            if (ActiveVmd != null)
            {
                if (VmdPlaying)
                {
                    VmdCurrentSeconds += dt * Config.VmdSpeed;
                    float dur = MathF.Max(0.033f, ActiveVmd.DurationSeconds);
                    if (Config.VmdLoop)
                        VmdCurrentSeconds %= dur;
                    else if (VmdCurrentSeconds > dur)
                    {
                        VmdCurrentSeconds = dur;
                        VmdPlaying = false;
                    }
                }
                solver.ApplyVmd(ActiveVmd, VmdCurrentSeconds * VmdMotion.Fps, 1f, applyMorphs: true);
            }
        }
        else
        {
            solver.ResetPose();
            solver.EnableIk = false;
            if (Retargeter != null)
            {
                Retargeter.PelvisTranslationScale = Config.PelvisTranslationScale;
                Retargeter.Apply(Bridge.Snapshot, solver);
            }
        }

        // Map FFXIV in-game facial expressions, emotes, live Face PartialSkeleton & chat lips onto MMD morphs
        Expressions.Enabled = Config.EnableExpressionMapping;
        Expressions.ExpressionIntensity = Config.ExpressionIntensity;
        Expressions.UpdateAndApply(playerPtr, dataManager, solver, Bridge.FaceSignals, dt);
        solver.AutoBlink = Config.AutoBlink && !Expressions.SuppressAutoBlink;

        if (Physics != null)
        {
            Physics.Enabled = Config.EnablePhysics;
            Physics.StiffnessMultiplier = Config.PhysicsStiffness;
            Physics.DragMultiplier = Config.PhysicsDrag;
        }

        solver.Solve(dt, Physics, lastWorldMatrix);

        // Per-job smooth weapon-bone alignment (moves real Havok n_buki_r/l & j_buki_* bones!) + 2-Bone Hand Grip IK!
        var jobProf = Config.GetJobWeaponProfile(lastObservation.ClassJob);
        bool doWeaponAlign = effectiveShowWeapons &&
                             !jobProf.HideWeapons &&
                             Config.AutoAlignWeaponsToHands &&
                             Bridge.HasFfxivHandAnchors &&
                             Config.HideMode == OriginalHideMode.Transparency;

        // Smoothly ramp Hand IK weight during draw/sheathe transition so arms never snap or twist
        if (lastObservation.IsWeaponDrawn != prevWeaponDrawn)
        {
            prevWeaponDrawn = lastObservation.IsWeaponDrawn;
            if (!lastObservation.IsWeaponDrawn) drawIkRamp = 0f;
        }
        float targetRamp = lastObservation.IsWeaponDrawn ? 1f : 0f;
        float rampSpeed = lastObservation.IsWeaponDrawn ? 4.0f : 8.0f; // 0.25s smooth ramp-in on draw
        drawIkRamp = Math.Clamp(drawIkRamp + (targetRamp - drawIkRamp) * Math.Min(1f, dt * rampSpeed), 0f, 1f);

        if (doWeaponAlign)
        {
            bool hasMmdR = solver.TryGetBoneWorldTransform(solver.RightHandBoneIndex, lastWorldMatrix, out var mmdR, out var mmdRRot);
            bool hasMmdL = solver.TryGetBoneWorldTransform(solver.LeftHandBoneIndex, lastWorldMatrix, out var mmdL, out var mmdLRot);
            bool hasMmdTorso = solver.TryGetBoneWorldTransform(solver.UpperBodyBoneIndex, lastWorldMatrix, out var mmdTorso, out _);

            if (hasMmdR && hasMmdL)
            {
                var ffMain = Bridge.FfxivMainAttachWorld;
                var ffOff = Bridge.FfxivOffAttachWorld;
                var ffHandR = Bridge.FfxivRightHandWorld;
                var ffHandL = Bridge.FfxivLeftHandWorld;
                var ffTorso = Bridge.FfxivUpperTorsoWorld;

                var drawnOffWorld = Vector3.Transform(jobProf.DrawnOffset, worldRot);
                var sheathOffWorld = Vector3.Transform(jobProf.SheathedOffset, worldRot);
                Vector3 torsoDelta = hasMmdTorso ? (mmdTorso - ffTorso) : 0.5f * ((mmdR - ffHandR) + (mmdL - ffHandL));

                Vector3 targetRightShift, targetLeftShift;
                Quaternion targetRightWorldRot = Quaternion.Identity;
                Quaternion targetLeftWorldRot = Quaternion.Identity;
                float maxAutoRad = jobProf.AutoRotateToHands ? jobProf.MaxAutoRotateDeg * (MathF.PI / 180f) : 0f;

                switch (jobProf.GripMode)
                {
                    case WeaponGripMode.TwoHanded:
                        // Active small-angle weapon tilt: align FFXIV's two-hand shaft axis -> MMD's two-hand shaft axis!
                        if (maxAutoRad > 1e-3f && lastObservation.IsWeaponDrawn)
                        {
                            Vector3 ffAxis = ffHandL - ffHandR;
                            Vector3 mmdAxis = mmdL - mmdR;
                            if (ffAxis.LengthSquared() > 0.008f && mmdAxis.LengthSquared() > 0.008f)
                            {
                                targetRightWorldRot = ClampedShortestArc(
                                    Vector3.Normalize(ffAxis),
                                    Vector3.Normalize(mmdAxis),
                                    maxAutoRad * drawIkRamp);
                            }
                        }

                        // Compensate pivot swing around ffMain so rotated weapon grip midpoint lands dead-center between MMD hands!
                        Vector3 ffMid = 0.5f * (ffHandR + ffHandL);
                        Vector3 mmdMid = 0.5f * (mmdR + mmdL);
                        Vector3 rotMid = ffMain + Vector3.Transform(ffMid - ffMain, targetRightWorldRot);
                        targetRightShift = (mmdMid - rotMid) + drawnOffWorld;
                        targetLeftShift = (mmdL - ffHandL) + drawnOffWorld;
                        break;

                    case WeaponGripMode.LeftHand:
                        if (maxAutoRad > 1e-3f && lastObservation.IsWeaponDrawn)
                            targetRightWorldRot = targetLeftWorldRot = ClampedDeltaRotation(Bridge.FfxivLeftHandWorldRot, mmdLRot, maxAutoRad * drawIkRamp);
                        {
                            Vector3 rotGripL = ffMain + Vector3.Transform(ffHandL - ffMain, targetRightWorldRot);
                            targetRightShift = (mmdL - rotGripL) + drawnOffWorld;
                            targetLeftShift = targetRightShift;
                        }
                        break;

                    case WeaponGripMode.RightHand:
                        if (maxAutoRad > 1e-3f && lastObservation.IsWeaponDrawn)
                            targetRightWorldRot = ClampedDeltaRotation(Bridge.FfxivRightHandWorldRot, mmdRRot, maxAutoRad * drawIkRamp);
                        {
                            Vector3 rotGripR = ffMain + Vector3.Transform(ffHandR - ffMain, targetRightWorldRot);
                            targetRightShift = (mmdR - rotGripR) + drawnOffWorld;
                            targetLeftShift = (mmdL - ffHandL) + drawnOffWorld;
                        }
                        break;

                    case WeaponGripMode.Floating:
                        targetRightShift = torsoDelta + drawnOffWorld;
                        targetLeftShift = torsoDelta + drawnOffWorld;
                        break;

                    default: // DualHand
                        if (maxAutoRad > 1e-3f && lastObservation.IsWeaponDrawn)
                        {
                            targetRightWorldRot = ClampedDeltaRotation(Bridge.FfxivRightHandWorldRot, mmdRRot, maxAutoRad * drawIkRamp);
                            targetLeftWorldRot = ClampedDeltaRotation(Bridge.FfxivLeftHandWorldRot, mmdLRot, maxAutoRad * drawIkRamp);
                        }
                        {
                            Vector3 rotGripR = ffMain + Vector3.Transform(ffHandR - ffMain, targetRightWorldRot);
                            Vector3 rotGripL = ffOff + Vector3.Transform(ffHandL - ffOff, targetLeftWorldRot);
                            targetRightShift = (mmdR - rotGripR) + drawnOffWorld;
                            targetLeftShift = (mmdL - rotGripL) + drawnOffWorld;
                        }
                        break;
                }

                Vector3 targetSheathShift = torsoDelta + sheathOffWorld;

                float smoothAlpha = !weaponShiftInitialized ? 1f : (1f - MathF.Exp(-Math.Clamp(dt, 0.001f, 0.1f) / 0.055f));
                smoothedDrawnRightShift = Vector3.Lerp(smoothedDrawnRightShift, targetRightShift, smoothAlpha);
                smoothedDrawnLeftShift = Vector3.Lerp(smoothedDrawnLeftShift, targetLeftShift, smoothAlpha);
                smoothedSheathedShift = Vector3.Lerp(smoothedSheathedShift, targetSheathShift, smoothAlpha);
                smoothedDrawnRightRot = SafeSlerp(smoothedDrawnRightRot, targetRightWorldRot, smoothAlpha);
                smoothedDrawnLeftRot = SafeSlerp(smoothedDrawnLeftRot, targetLeftWorldRot, smoothAlpha);
                weaponShiftInitialized = true;

                var drawnRotQ = EulerDegToQuat(jobProf.DrawnRotationDeg);
                var sheathRotQ = EulerDegToQuat(jobProf.SheathedRotationDeg);

                Bridge.SetWeaponBoneAlignment(
                    enable: true,
                    isWeaponDrawn: lastObservation.IsWeaponDrawn,
                    drawnRightShiftWorld: smoothedDrawnRightShift,
                    drawnLeftShiftWorld: smoothedDrawnLeftShift,
                    drawnRightWorldRot: smoothedDrawnRightRot,
                    drawnLeftWorldRot: smoothedDrawnLeftRot,
                    drawnLocalExtraRot: drawnRotQ,
                    sheathedShiftWorld: smoothedSheathedShift,
                    sheathedLocalExtraRot: sheathRotQ);

                // Pull MMD hands cleanly onto the ACTUAL shifted & small-angle-rotated weapon grip points!
                float ikW = jobProf.EnableHandIk ? jobProf.HandIkWeight * drawIkRamp : 0f;
                if (lastObservation.IsWeaponDrawn && ikW > 0.01f && jobProf.GripMode != WeaponGripMode.Floating)
                {
                    Vector3 pivotMain = ffMain + smoothedDrawnRightShift;
                    Vector3 gripR = pivotMain + Vector3.Transform(ffHandR - ffMain, smoothedDrawnRightRot);
                    switch (jobProf.GripMode)
                    {
                        case WeaponGripMode.TwoHanded:
                        {
                            Vector3 gripL = pivotMain + Vector3.Transform(ffHandL - ffMain, smoothedDrawnRightRot);
                            solver.SolveArmIkWorld(isLeft: false, gripR, lastWorldMatrix, ikW);
                            solver.SolveArmIkWorld(isLeft: true, gripL, lastWorldMatrix, ikW);
                            break;
                        }
                        case WeaponGripMode.DualHand:
                        {
                            Vector3 gripL = (ffOff + smoothedDrawnLeftShift) + Vector3.Transform(ffHandL - ffOff, smoothedDrawnLeftRot);
                            solver.SolveArmIkWorld(isLeft: false, gripR, lastWorldMatrix, ikW);
                            solver.SolveArmIkWorld(isLeft: true, gripL, lastWorldMatrix, ikW);
                            break;
                        }
                        case WeaponGripMode.RightHand:
                            solver.SolveArmIkWorld(isLeft: false, gripR, lastWorldMatrix, ikW);
                            break;
                        case WeaponGripMode.LeftHand:
                        {
                            Vector3 gripL = pivotMain + Vector3.Transform(ffHandL - ffMain, smoothedDrawnRightRot);
                            solver.SolveArmIkWorld(isLeft: true, gripL, lastWorldMatrix, ikW);
                            break;
                        }
                    }
                    solver.FinalizeSkinningMatrices();
                }
            }
            else
            {
                Bridge.SetWeaponBoneAlignment(false, false, default, default, Quaternion.Identity, Quaternion.Identity, Quaternion.Identity, default, Quaternion.Identity);
            }
        }
        else
        {
            Bridge.SetWeaponBoneAlignment(false, false, default, default, Quaternion.Identity, Quaternion.Identity, Quaternion.Identity, default, Quaternion.Identity);
        }

        // Sample live FFXIV environmental lighting (sun direction, Eorzea time, indoor, rain, zone tint)
        if (Config.EnableGameLighting)
            Lighting.Sample(dt);

        // Update eye-anchored camera (3rd-person height + 1st-person between MMD eyes!)
        Vector3 eyeWorld = solver.GetWorldEyePosition(lastWorldMatrix);
        LastEyeWorldPos = eyeWorld;
        float standEyeHeight = solver.RestEyeHeight * Config.ModelScale + Config.HeightOffsetMeters;
        CameraCtrl.UpdateAnchor(
            interop,
            isActive: true,
            useEyeCamera: Config.EnableEyeCamera,
            eyeWorldPos: eyeWorld,
            baseY: lastObservation.Position.Y,
            standingEyeHeight: standEyeHeight,
            firstPersonForward: Config.FirstPersonForwardOffset,
            firstPersonHeight: Config.FirstPersonHeightOffset,
            thirdPersonHeight: Config.ThirdPersonHeightOffset,
            thirdPersonForward: Config.ThirdPersonForwardOffset);

        // Locally float native FFXIV nameplate above the MMD model's head (pure UI offset; never touches Position/Height!)
        float mmdCrownAboveFeet = MathF.Max(0.45f, (eyeWorld.Y + 0.16f * Config.ModelScale) - lastObservation.Position.Y);
        float ffxivCrownAboveFeet = Bridge.HasFfxivHeadAnchor
            ? MathF.Max(0.45f, (Bridge.FfxivHeadWorldY + 0.18f) - lastObservation.Position.Y)
            : MathF.Max(0.60f, playerPtr->Height);
        Bridge.SetLocalNameplateHeight(
            enable: Config.EnableNameplateHeightSync,
            mmdCrownAboveFeet: mmdCrownAboveFeet,
            ffxivCrownAboveFeet: ffxivCrownAboveFeet,
            userExtraOffset: Config.NameplateHeightOffset,
            dt: dt);
    }

    private void OnDraw()
    {
        DrawAvatarOverlay();
        Ui.Draw();
    }

    private void DrawAvatarOverlay()
    {
        if (graphicsFaulted || !Config.Enabled || !lastObservation.Valid || ActiveModel == null || Solver == null)
            return;
        if (LastIsFirstPerson && !Config.ShowModelInFirstPerson)
            return;

        try
        {
            var kernel = KernelDevice.Instance();
            var camMgr = SceneCameraManager.Instance();
            var control = Control.Instance();
            if (kernel == null || kernel->D3D11DeviceContext == null || camMgr == null || camMgr->CurrentCamera == null || control == null)
                return;

            var camera = camMgr->CurrentCamera;
            if (camera->RenderCamera == null) return;

            var immediateCtx = (ID3D11DeviceContext*)kernel->D3D11DeviceContext;
            if (renderer == null)
            {
                ID3D11Device* device = null;
                immediateCtx->GetDevice(&device);
                if (device == null) return;
                try { renderer = new MmdGpuRenderer(device); }
                finally { device->Release(); }
                pendingGpuModelUpload = true;
            }

            if (pendingGpuModelUpload && ActiveModel != null)
            {
                renderer.LoadModel(ActiveModel);
                pendingGpuModelUpload = false;
            }

            if (!renderer.HasModel) return;

            var viewport = ImGui.GetMainViewport();
            Vector2 vpSize = viewport.Size;
            Vector2 vpOrigin = viewport.Pos;
            if (vpSize.X < 32 || vpSize.Y < 32) return;

            var targets = RenderTargetManager.Instance();
            ID3D11ShaderResourceView* sceneDepthSrv = null;
            float depthScaleU = Config.SceneDepthUvScale;
            float depthScaleV = Config.SceneDepthUvScale;

            if (targets != null)
            {
                LastGameResWidth = targets->Resolution_Width;
                LastGameResHeight = targets->Resolution_Height;
                LastRezoScaleX = targets->GraphicsRezoScale;
                LastRezoScaleY = targets->GraphicsRezoScaleY;
                LastUpscalerScale = targets->UpscalerRenderScale;

                if (targets->DepthStencil != null)
                    sceneDepthSrv = (ID3D11ShaderResourceView*)targets->DepthStencil->D3D11ShaderResourceView;

                if (Config.AutoDepthUvScale)
                {
                    if (targets->GraphicsRezoScale is > 0.25f and < 0.999f)
                        depthScaleU = targets->GraphicsRezoScale;
                    if (targets->GraphicsRezoScaleY is > 0.25f and < 0.999f)
                        depthScaleV = targets->GraphicsRezoScaleY;
                }
            }

            Matrix4x4 projMat = camera->RenderCamera->ProjectionMatrix;
            Matrix4x4 viewMat = camera->ViewMatrix;
            viewMat.M14 = viewMat.M24 = viewMat.M34 = 0f;
            viewMat.M44 = 1f;
            if (!Matrix4x4.Invert(viewMat, out _))
            {
                Vector3 eye = camera->Position;
                Vector3 at = camera->LookAtVector;
                var up = MathF.Abs(Vector3.Normalize(at - eye).Y) > 0.995f ? Vector3.UnitZ : Vector3.UnitY;
                viewMat = Matrix4x4.CreateLookAt(eye, at, up);
            }
            Matrix4x4 vpMat = Config.UseCameraMatrix ? (viewMat * projMat) : control->ViewProjectionMatrix;

            float scale = Math.Clamp(Config.RenderScale, 0.5f, 1.0f);
            uint rw = (uint)Math.Clamp(vpSize.X * scale, 32, 3840);
            uint rh = (uint)Math.Clamp(vpSize.Y * scale, 32, 2160);

            bool hideHeadNow = LastIsFirstPerson && Config.HideHeadInFirstPerson;
            var lg = Lighting.Current;
            bool useLiveLight = Config.EnableGameLighting && lg.Valid;
            float extraSoft = useLiveLight ? ((lg.IsIndoor ? 0.03f : 0f) + lg.RainAmount * 0.04f) : 0f;

            var renderSettings = new RenderSettings(
                OutlineThickness: Config.OutlineThickness,
                Brightness: Config.Brightness,
                EnableOutline: Config.EnableOutline,
                EnableDepthOcclusion: Config.EnableDepthOcclusion,
                EnableContactShadow: Config.EnableContactShadow,
                DepthBias: Config.DepthBias,
                SceneDepthScaleU: depthScaleU,
                SceneDepthScaleV: depthScaleV,
                CelShadowSoftness: Config.CelShadowSoftness,
                ForceTwoSided: Config.ForceTwoSided,
                HideHeadMaterials: hideHeadNow,
                HiddenMaterials: cachedHiddenMaterials,
                LightDirection: useLiveLight ? lg.LightDirection : default,
                KeyLightColor: useLiveLight ? lg.KeyLightColor : Vector3.One,
                AmbientSkyColor: useLiveLight ? lg.AmbientSkyColor : default,
                AmbientGroundColor: useLiveLight ? lg.AmbientGroundColor : default,
                GameLightingBlend: useLiveLight ? Config.GameLightingStrength : 0f,
                MinAmbientFloor: Config.MinAmbientFloor,
                ExtraCelSoftness: extraSoft);

            nint srv = renderer.Draw(
                immediateCtx,
                sceneDepthSrv,
                Solver,
                lastWorldMatrix,
                viewMat,
                projMat,
                vpMat,
                rw,
                rh,
                renderSettings);

            if (srv != 0)
            {
                ImGui.GetBackgroundDrawList(viewport).AddImage(
                    new ImTextureID(srv),
                    vpOrigin,
                    vpOrigin + vpSize);
            }
        }
        catch (Exception ex)
        {
            graphicsFaulted = true;
            LastError = $"DX11 渲染异常已自动熔断：{ex.Message}";
            log.Error(ex, "[MmdAvatar] DX11 renderer faulted.");
        }
    }

    public void ResetGraphicsFault()
    {
        renderer?.Dispose();
        renderer = null;
        pendingGpuModelUpload = true;
        graphicsFaulted = false;
        LastError = null;
    }

    private string ResolveJobName(byte classJobId)
    {
        if (jobNameCache.TryGetValue(classJobId, out var cached))
            return cached;
        string name = $"职业 #{classJobId}";
        try
        {
            var sheet = dataManager.GetExcelSheet<ClassJob>();
            if (sheet != null && sheet.TryGetRow(classJobId, out var row))
            {
                string n = row.Name.ExtractText();
                string abbr = row.Abbreviation.ExtractText();
                name = string.IsNullOrEmpty(abbr) ? n : $"{n} ({abbr})";
            }
        }
        catch { }
        jobNameCache[classJobId] = name;
        return name;
    }

    private static Quaternion EulerDegToQuat(Vector3 deg)
    {
        if (deg.LengthSquared() < 1e-4f) return Quaternion.Identity;
        const float d2r = MathF.PI / 180f;
        var qx = Quaternion.CreateFromAxisAngle(Vector3.UnitX, deg.X * d2r);
        var qy = Quaternion.CreateFromAxisAngle(Vector3.UnitY, deg.Y * d2r);
        var qz = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, deg.Z * d2r);
        return Quaternion.Normalize(qz * qy * qx);
    }

    private static Quaternion ClampedShortestArc(Vector3 from, Vector3 to, float maxAngleRad)
    {
        float dot = Math.Clamp(Vector3.Dot(from, to), -1f, 1f);
        if (dot > 0.99999f || maxAngleRad <= 1e-4f) return Quaternion.Identity;
        float angle = MathF.Min(MathF.Acos(dot), maxAngleRad);
        Vector3 axis = Vector3.Cross(from, to);
        float len = axis.Length();
        if (len < 1e-5f) return Quaternion.Identity;
        return Quaternion.CreateFromAxisAngle(axis / len, angle);
    }

    private static Quaternion ClampedDeltaRotation(Quaternion fromRot, Quaternion toRot, float maxAngleRad)
    {
        if (maxAngleRad <= 1e-4f) return Quaternion.Identity;
        var delta = Quaternion.Normalize(toRot * Quaternion.Conjugate(fromRot));
        if (delta.W < 0f) delta = -delta;
        var v = new Vector3(delta.X, delta.Y, delta.Z);
        float sinHalf = v.Length();
        if (sinHalf < 1e-5f) return Quaternion.Identity;
        float angle = 2f * MathF.Atan2(sinHalf, delta.W);
        float clamped = MathF.Min(angle, maxAngleRad);
        return Quaternion.CreateFromAxisAngle(v / sinHalf, clamped);
    }

    private static Quaternion SafeSlerp(Quaternion a, Quaternion b, float t)
    {
        if (Quaternion.Dot(a, b) < 0f) b = -b;
        return Quaternion.Normalize(Quaternion.Slerp(a, b, Math.Clamp(t, 0f, 1f)));
    }

    public void Dispose()
    {
        framework.Update -= OnFrameworkUpdate;
        pluginInterface.UiBuilder.Draw -= OnDraw;
        pluginInterface.UiBuilder.OpenMainUi -= Ui.Open;
        pluginInterface.UiBuilder.OpenConfigUi -= Ui.Open;
        commandManager.RemoveHandler(CommandName);

        CameraCtrl.Dispose();
        Bridge.Dispose();
        renderer?.Dispose();
        renderer = null;
    }
}
