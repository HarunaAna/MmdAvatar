using System.Numerics;
using System.Text;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.Havok.Animation.Rig;
using MmdAvatar.Mmd;
using Character = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

namespace MmdAvatar.Core;

public readonly record struct FaceRigSignals(
    bool Valid,
    int FaceBoneCount,
    int MatchedFaceBoneCount,
    float JawOpen,
    float MouthWide,
    float MouthPucker,
    float Smile,
    float Frown,
    float EyeCloseLeft,
    float EyeCloseRight,
    float BrowAngry,
    float BrowSad,
    float BrowUp);

public readonly record struct PlayerObservation(
    bool Valid,
    Vector3 Position,
    Quaternion WorldRotation,
    Vector3 WorldScale,
    float HorizontalSpeed,
    float VerticalSpeed,
    bool IsJumping,
    bool IsSwimming,
    bool IsInCombat,
    bool IsMounted,
    bool IsWeaponDrawn,
    byte ClassJob);

/// <summary>
/// Manages local player observation, safe Transparency hiding (preserving weapons,
/// camera height, and live hkaPose), AND direct Havok hkaPose weapon-bone shifting
/// (n_buki_r / n_buki_l / j_buki_sebo_* / j_buki_kosi_*) inside OnAfterAnimation
/// so FFXIV's own Attach system moves both the weapon mesh AND glowing VFX right
/// into the MMD model's hands!
/// </summary>
public sealed unsafe class LocalPlayerBridge : IDisposable
{
    private delegate void AnimationUpdateDelegate(nint context, nint request);
    private delegate void SetTransparencyDelegate(CharacterBase* self, float transparency);

    private const string AnimationPassSig = "48 89 5C 24 ?? 48 89 74 24 ?? 57 48 83 EC 30 F3 0F 10 81 ?? ?? ?? ?? 48 8B FA";
    private const float CollapsedScale = 0.0001f;
    private const VisibilityFlags HideModelFlag = (VisibilityFlags)0x02;

    private readonly IPluginLog log;
    private readonly object sync = new();
    private Hook<AnimationUpdateDelegate>? animHook;
    private Hook<SetTransparencyDelegate>? bodyTranspHook;
    private Hook<SetTransparencyDelegate>? weaponTranspHook;
    private nint bodyTranspFn;
    private nint weaponTranspFn;
    private bool animHookAttempted;
    private bool disposed;

    private nint targetPlayerPtr;
    private uint targetEntityId;
    private ushort targetObjectIndex;
    private nint targetDrawPtr;
    private nint targetSkeletonPtr;
    private readonly nint[] targetWeaponDraws = new nint[3];
    private bool wantsBoneCollapse;
    private bool wantsLiveSnapshot;
    private bool wantsTransparencyHide;
    private bool wantsShowWeapons;

    // Direct Havok weapon-attach bone shifting & small-angle rotation (runs inside OnAfterAnimation!)
    private bool wantsWeaponBoneShift;
    private bool weaponDrawnState;
    private Vector3 shiftDrawnRightWorld;
    private Vector3 shiftDrawnLeftWorld;
    private Vector3 shiftSheathedWorld;
    private Quaternion rotDrawnRightWorld = Quaternion.Identity;
    private Quaternion rotDrawnLeftWorld = Quaternion.Identity;
    private Quaternion rotDrawnLocalExtra = Quaternion.Identity;
    private Quaternion rotSheathedLocalExtra = Quaternion.Identity;

    // Live attach bone indices detected safely via spatial matching (DrawObject.Position vs hkaPose *buki* bones)
    private int liveMainAttachBone = -1;
    private int liveOffAttachBone = -1;
    private bool hasObservedMainWeaponPos;
    private bool hasObservedOffWeaponPos;
    private Vector3 observedMainWeaponPos;
    private Vector3 observedOffWeaponPos;
    private readonly Dictionary<int, Vector3> lastAppliedBoneShift = new(8);
    public string MainAttachBoneName { get; private set; } = "(未检测)";
    public string OffAttachBoneName { get; private set; } = "(无)";

    // Cached indices of FFXIV weapon attach bones on Human's skeleton
    private nint cachedBukiRigId;
    private int[] allBukiIdx = [];
    private int[] rightDrawnBukiIdx = [];
    private int[] leftDrawnBukiIdx = [];
    private int[] sheathedBukiIdx = [];

    // Restore buffer for modified buki bones (prevents double-shift if OnAfterAnimation runs >1x/frame)
    private readonly List<(int BoneIdx, Vector3 Translation, Quaternion Rotation)> savedBukiLocal = new(16);
    private nint savedBukiPosePtr;

    // Restore state for BoneCollapse
    private bool collapsedLastTick;
    private int collapsedPartialCount;
    private readonly nint[] lastCollapsedPoses = new nint[16];
    private readonly Vector3[] savedRootScales = new Vector3[16];

    // Restore state for RenderFlags / Transparency hiding
    private bool hiddenViaRenderFlags;
    private nint lastHiddenObject;
    private bool hiddenViaTransparency;
    private nint lastTransparentPlayer;
    private nint lastTransparentModel;

    // Local UI-only Nameplate height sync (NEVER touches Position or Height!)
    private bool wantsNameplateOffset;
    private bool nameplateModified;
    private nint lastNameplatePlayer;
    private float savedOrigNameplateY;
    private float smoothedNameplateY;
    private bool nameplateSmoothingInit;
    public float LastNameplateOrigY => savedOrigNameplateY;
    public float LastNameplateAppliedY => smoothedNameplateY;
    public bool HasFfxivHeadAnchor { get; private set; }
    public float FfxivHeadWorldY { get; private set; }

    // Auto-calibrated polarity of DrawObject.SetTransparency
    private bool polarityCalibrated;
    private float opaqueTranspValue = 1.0f;
    private float invisibleTranspValue = 0.0f;

    // Velocity tracking
    private Vector3 prevPos;
    private bool hasPrevPos;

    // Live FFXIV world-space hand, attach-bone & torso anchors (captured BEFORE weapon-bone shift!)
    public bool HasFfxivHandAnchors { get; private set; }
    public Vector3 FfxivRightHandWorld { get; private set; }
    public Vector3 FfxivLeftHandWorld { get; private set; }
    public Quaternion FfxivRightHandWorldRot { get; private set; } = Quaternion.Identity;
    public Quaternion FfxivLeftHandWorldRot { get; private set; } = Quaternion.Identity;
    public Vector3 FfxivMainAttachWorld { get; private set; }
    public Vector3 FfxivOffAttachWorld { get; private set; }
    public Vector3 FfxivUpperTorsoWorld { get; private set; }
    public bool HasOffWeaponActive { get; private set; }

    public FfxivSkeletonSnapshot Snapshot { get; } = new();
    public FaceRigSignals FaceSignals { get; private set; }
    public string FaceBoneSample { get; private set; } = "(未检测)";
    public bool HookAvailable => animHook?.IsEnabled == true;

    // Cached Face PartialSkeleton (PartialSkeletons[1]) bind-pose metadata for real-time facial expression capture
    private nint cachedFaceRigId;
    private int faceBoneCount;
    private int faceHeadIdx = -1;
    private int faceJawIdx = -1;
    private int[] faceUpperLipIdx = [];
    private int[] faceLowerLipIdx = [];
    private int[] faceMouthLeftIdx = [];
    private int[] faceMouthRightIdx = [];
    private int[] faceUpperLidLIdx = [];
    private int[] faceUpperLidRIdx = [];
    private int[] faceInnerBrowLIdx = [];
    private int[] faceInnerBrowRIdx = [];
    private int[] faceOuterBrowLIdx = [];
    private int[] faceOuterBrowRIdx = [];
    private Vector3[] faceBindHeadLocalPos = [];
    private Quaternion faceJawBindLocalRot = Quaternion.Identity;
    public string HookStatus { get; private set; } = "未初始化";
    public int LastCollapsedPartials => collapsedPartialCount;
    public int LastVisibleWeapons { get; private set; }
    public float LastPlayerAlpha { get; private set; } = 1f;
    public float LastModelTransparency { get; private set; } = 1f;
    public bool TransparencyHookActive => bodyTranspHook?.IsEnabled == true;
    public int CachedBukiBoneCount => rightDrawnBukiIdx.Length + leftDrawnBukiIdx.Length + sheathedBukiIdx.Length;

    public LocalPlayerBridge(IPluginLog log)
    {
        this.log = log;
    }

    public void EnsureHook(IGameInteropProvider interop, ISigScanner scanner)
    {
        if (animHookAttempted) return;
        animHookAttempted = true;
        try
        {
            if (hkaPose.Addresses.GetSyncedPoseLocalSpace.Value == 0 ||
                hkaPose.Addresses.GetSyncedPoseModelSpace.Value == 0)
            {
                HookStatus = "缺少 hkaPose 同步地址（降级为 Framework 采样）";
                return;
            }
            if (!scanner.TryScanText(AnimationPassSig, out var addr) || addr == 0)
            {
                HookStatus = "未匹配动画回调签名（降级为 Framework 采样）";
                return;
            }
            animHook = interop.HookFromAddress<AnimationUpdateDelegate>(addr, OnAfterAnimation);
            animHook.Enable();
            HookStatus = "动画回调就绪（支持实时动作同步与武器骨骼对齐）";
            log.Information("[MmdAvatar] Post-animation hook active.");
        }
        catch (Exception ex)
        {
            HookStatus = $"动画回调初始化失败：{ex.Message}";
            log.Warning(ex, "[MmdAvatar] Failed to initialize post-animation hook; falling back.");
        }
    }

    public PlayerObservation ObserveAndConfigure(
        IGameInteropProvider interop,
        Character* player,
        float dt,
        bool pluginActive,
        OriginalHideMode hideMode,
        bool showOriginalWeapons,
        bool needLiveSkeleton)
    {
        if (player == null)
        {
            ClearTrackingAndRestore();
            hasPrevPos = false;
            return default;
        }

        var model = player->GetCharacterBase();
        if (model == null || model->Skeleton == null)
        {
            ClearTrackingAndRestore();
            return default;
        }

        if (!polarityCalibrated && !hiddenViaTransparency)
        {
            float baseT = model->GetTransparency();
            if (float.IsFinite(baseT))
            {
                opaqueTranspValue = baseT > 0.5f ? 1.0f : 0.0f;
                invisibleTranspValue = baseT > 0.5f ? 0.0f : 1.0f;
                polarityCalibrated = true;
                log.Information("[MmdAvatar] Calibrated SetTransparency polarity: opaque={Opaque}, invisible={Invisible}",
                    opaqueTranspValue, invisibleTranspValue);
            }
        }

        EnsureTransparencyHooks(interop, player, model);

        var skTransform = model->Skeleton->Transform;
        Vector3 pos = skTransform.Position;
        Quaternion rot = skTransform.Rotation;
        if (!(rot.LengthSquared() is > 0.85f and < 1.15f))
            rot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, player->Rotation);
        else
            rot = Quaternion.Normalize(rot);

        Vector3 scale = skTransform.Scale;
        if (!(scale.LengthSquared() is > 0.05f and < 25f))
            scale = Vector3.One;

        var posNow = new Vector3(player->Position.X, player->Position.Y, player->Position.Z);
        float speed = 0f;
        float vSpeed = 0f;
        if (hasPrevPos && dt > 1e-4f)
        {
            speed = Vector2.Distance(new Vector2(posNow.X, posNow.Z), new Vector2(prevPos.X, prevPos.Z)) / dt;
            vSpeed = (posNow.Y - prevPos.Y) / dt;
        }
        prevPos = posNow;
        hasPrevPos = true;

        bool jumping = player->IsJumping();
        bool swimming = player->MoveController.IsSwimming;
        bool inCombat = player->InCombat;
        bool mounted = player->IsMounted();
        bool weaponDrawn = player->IsWeaponDrawn;
        byte classJob = player->CharacterData.ClassJob;

        bool useRenderFlags = pluginActive && hideMode == OriginalHideMode.RenderFlags;
        bool useTransparency = pluginActive && hideMode == OriginalHideMode.Transparency;

        lock (sync)
        {
            targetPlayerPtr = (nint)player;
            targetEntityId = player->EntityId;
            targetObjectIndex = player->ObjectIndex;
            targetDrawPtr = (nint)model;
            targetSkeletonPtr = (nint)model->Skeleton;
            wantsBoneCollapse = pluginActive && hideMode == OriginalHideMode.BoneCollapse;
            wantsLiveSnapshot = pluginActive && needLiveSkeleton;
            wantsTransparencyHide = useTransparency;
            wantsShowWeapons = showOriginalWeapons;
            weaponDrawnState = weaponDrawn;

            var weapons = player->DrawData.WeaponData;
            HasOffWeaponActive = false;
            hasObservedMainWeaponPos = false;
            hasObservedOffWeaponPos = false;

            for (int i = 0; i < targetWeaponDraws.Length; i++)
            {
                if (i < weapons.Length && weapons[i].DrawData.DrawObject != null)
                {
                    var wDraw = weapons[i].DrawData.DrawObject;
                    bool visibleNow = weaponDrawn || !weapons[i].IsHidden;
                    targetWeaponDraws[i] = visibleNow ? (nint)wDraw : 0;
                    if (visibleNow)
                    {
                        var wp = new Vector3(wDraw->Position.X, wDraw->Position.Y, wDraw->Position.Z);
                        if (float.IsFinite(wp.X) && float.IsFinite(wp.Y) && float.IsFinite(wp.Z))
                        {
                            if (i == 0)
                            {
                                hasObservedMainWeaponPos = true;
                                observedMainWeaponPos = wp;
                            }
                            else if (i == 1)
                            {
                                HasOffWeaponActive = true;
                                hasObservedOffWeaponPos = true;
                                observedOffWeaponPos = wp;
                            }
                        }
                    }
                }
                else
                {
                    targetWeaponDraws[i] = 0;
                }
            }
        }

        ApplyRenderFlags((GameObject*)player, useRenderFlags);
        ApplyTransparencyHiding(player, model, useTransparency, showOriginalWeapons, weaponDrawn);

        LastPlayerAlpha = player->Alpha;
        LastModelTransparency = model->GetTransparency();

        if (!HookAvailable && pluginActive && needLiveSkeleton)
        {
            var sk = model->Skeleton;
            if (sk->PartialSkeletonCount > 0 && sk->PartialSkeletons != null)
            {
                var pose = sk->PartialSkeletons[0].GetHavokPose(0);
                if (pose != null && pose->Skeleton != null)
                {
                    lock (sync)
                    {
                        CapturePoseSnapshot(pose);
                        UpdateFfxivWorldAnchors(sk);
                        CaptureFaceSignals(sk);
                    }
                }
            }
        }

        return new PlayerObservation(
            Valid: true,
            Position: pos,
            WorldRotation: rot,
            WorldScale: scale,
            HorizontalSpeed: speed,
            VerticalSpeed: vSpeed,
            IsJumping: jumping,
            IsSwimming: swimming,
            IsInCombat: inCombat,
            IsMounted: mounted,
            IsWeaponDrawn: weaponDrawn,
            ClassJob: classJob);
    }

    /// <summary>
    /// Configures world-space weapon translation shift + automatic small-angle world rotation
    /// + manual local rotation applied directly to the weapon's exact live Attach bones in hkaPose!
    /// </summary>
    public void SetWeaponBoneAlignment(
        bool enable,
        bool isWeaponDrawn,
        Vector3 drawnRightShiftWorld,
        Vector3 drawnLeftShiftWorld,
        Quaternion drawnRightWorldRot,
        Quaternion drawnLeftWorldRot,
        Quaternion drawnLocalExtraRot,
        Vector3 sheathedShiftWorld,
        Quaternion sheathedLocalExtraRot)
    {
        lock (sync)
        {
            wantsWeaponBoneShift = enable;
            weaponDrawnState = isWeaponDrawn;
            shiftDrawnRightWorld = drawnRightShiftWorld;
            shiftDrawnLeftWorld = drawnLeftShiftWorld;
            rotDrawnRightWorld = drawnRightWorldRot;
            rotDrawnLeftWorld = drawnLeftWorldRot;
            rotDrawnLocalExtra = drawnLocalExtraRot;
            shiftSheathedWorld = sheathedShiftWorld;
            rotSheathedLocalExtra = sheathedLocalExtraRot;
        }
    }

    private string FormatAttachBoneName(int boneIndex)
    {
        if (boneIndex <= 1) return "(无)";
        if (!Snapshot.Valid || (uint)boneIndex >= (uint)Snapshot.BoneCount) return $"#{boneIndex}";
        return string.IsNullOrEmpty(Snapshot.BoneNames[boneIndex]) ? $"#{boneIndex}" : Snapshot.BoneNames[boneIndex]!;
    }

    public void SetLocalNameplateHeight(
        bool enable,
        float mmdCrownAboveFeet,
        float ffxivCrownAboveFeet,
        float userExtraOffset,
        float dt)
    {
        lock (sync)
        {
            if (!enable || targetPlayerPtr == 0)
            {
                wantsNameplateOffset = false;
                if (nameplateModified)
                    RestoreNameplateOffsetLocked();
                return;
            }

            var obj = ResolveActivePlayerObjectLocked();
            if (obj == null) return;

            if (!nameplateModified || lastNameplatePlayer != (nint)obj)
            {
                if (nameplateModified && lastNameplatePlayer != (nint)obj)
                    RestoreNameplateOffsetLocked();

                float curY = obj->NameplateOffset.Y;
                savedOrigNameplateY = float.IsFinite(curY) ? curY : 0f;
                smoothedNameplateY = savedOrigNameplateY;
                nameplateSmoothingInit = false;
                nameplateModified = true;
                lastNameplatePlayer = (nint)obj;
            }

            // Self-calibrate whether GameObject.NameplateOffset.Y is a delta (~0) or absolute height (~1.6m)
            float targetY = MathF.Abs(savedOrigNameplateY) < 0.35f
                ? savedOrigNameplateY + (mmdCrownAboveFeet - ffxivCrownAboveFeet) + userExtraOffset
                : mmdCrownAboveFeet + userExtraOffset;

            if (!float.IsFinite(targetY)) return;
            targetY = Math.Clamp(targetY, -1.5f, 3.8f);

            float alpha = !nameplateSmoothingInit ? 1f : (1f - MathF.Exp(-Math.Clamp(dt, 0.001f, 0.1f) / 0.05f));
            smoothedNameplateY = smoothedNameplateY + (targetY - smoothedNameplateY) * alpha;
            nameplateSmoothingInit = true;
            wantsNameplateOffset = true;

            obj->NameplateOffset.Y = smoothedNameplateY;
            obj->NameplateOffsetTarget.Y = smoothedNameplateY;
        }
    }

    private GameObject* ResolveActivePlayerObjectLocked()
    {
        if (targetPlayerPtr == 0) return null;
        var mgr = GameObjectManager.Instance();
        if (mgr == null) return null;
        var objects = mgr->Objects.IndexSorted;
        if (targetObjectIndex >= objects.Length) return null;
        var obj = objects[targetObjectIndex].Value;
        if (obj == null || (nint)obj != targetPlayerPtr || obj->EntityId != targetEntityId) return null;
        return obj;
    }

    private void RestoreNameplateOffsetLocked()
    {
        nint prevPtr = lastNameplatePlayer;
        float restoreY = savedOrigNameplateY;
        nameplateModified = false;
        wantsNameplateOffset = false;
        lastNameplatePlayer = 0;
        nameplateSmoothingInit = false;
        if (prevPtr == 0) return;

        var mgr = GameObjectManager.Instance();
        if (mgr == null) return;
        var objects = mgr->Objects.IndexSorted;
        for (int i = 0; i < objects.Length; i++)
        {
            var o = objects[i].Value;
            if ((nint)o == prevPtr)
            {
                o->NameplateOffset.Y = restoreY;
                o->NameplateOffsetTarget.Y = restoreY;
                return;
            }
        }
    }

    public void ClearTrackingAndRestore()
    {
        lock (sync)
        {
            RestoreNameplateOffsetLocked();
            wantsBoneCollapse = false;
            wantsLiveSnapshot = false;
            wantsTransparencyHide = false;
            wantsWeaponBoneShift = false;
            targetPlayerPtr = 0;
            targetDrawPtr = 0;
            targetSkeletonPtr = 0;
            Array.Clear(targetWeaponDraws);
            savedBukiLocal.Clear();
            savedBukiPosePtr = 0;
            liveMainAttachBone = -1;
            liveOffAttachBone = -1;
            hasObservedMainWeaponPos = false;
            hasObservedOffWeaponPos = false;
            lastAppliedBoneShift.Clear();
            MainAttachBoneName = "(未检测)";
            OffAttachBoneName = "(无)";
            FaceSignals = default;
            HasFfxivHeadAnchor = false;
        }
        HasFfxivHandAnchors = false;

        if (hiddenViaRenderFlags && lastHiddenObject != 0)
            RestoreRenderFlagsIfPresent(lastHiddenObject);

        if (hiddenViaTransparency && (lastTransparentPlayer != 0 || lastTransparentModel != 0))
            RestoreTransparencyIfPresent(lastTransparentPlayer, lastTransparentModel);
    }

    private void EnsureTransparencyHooks(IGameInteropProvider interop, Character* player, CharacterBase* model)
    {
        if (disposed) return;

        if (bodyTranspHook == null && model->VirtualTable != null && model->VirtualTable->SetTransparency != null)
        {
            nint fn = (nint)model->VirtualTable->SetTransparency;
            if (fn != 0)
            {
                try
                {
                    bodyTranspFn = fn;
                    bodyTranspHook = interop.HookFromAddress<SetTransparencyDelegate>(fn, OnBodySetTransparency);
                    bodyTranspHook.Enable();
                    log.Information("[MmdAvatar] CharacterBase.SetTransparency vtable hook active.");
                }
                catch (Exception ex)
                {
                    log.Warning(ex, "[MmdAvatar] Failed to hook CharacterBase.SetTransparency");
                }
            }
        }

        if (weaponTranspHook == null)
        {
            var weapons = player->DrawData.WeaponData;
            for (int i = 0; i < weapons.Length; i++)
            {
                var wDraw = weapons[i].DrawData.DrawObject;
                if (wDraw == null || wDraw->VirtualTable == null || wDraw->VirtualTable->SetTransparency == null)
                    continue;
                nint wfn = (nint)wDraw->VirtualTable->SetTransparency;
                if (wfn != 0 && wfn != bodyTranspFn)
                {
                    try
                    {
                        weaponTranspFn = wfn;
                        weaponTranspHook = interop.HookFromAddress<SetTransparencyDelegate>(wfn, OnWeaponSetTransparency);
                        weaponTranspHook.Enable();
                        log.Information("[MmdAvatar] Weapon.SetTransparency vtable hook active.");
                    }
                    catch (Exception ex)
                    {
                        log.Warning(ex, "[MmdAvatar] Failed to hook Weapon.SetTransparency");
                    }
                }
                break;
            }
        }
    }

    private void OnBodySetTransparency(CharacterBase* self, float transparency)
    {
        float value = FilterTransparency((nint)self, transparency);
        bodyTranspHook!.Original(self, value);
    }

    private void OnWeaponSetTransparency(CharacterBase* self, float transparency)
    {
        float value = FilterTransparency((nint)self, transparency);
        weaponTranspHook!.Original(self, value);
    }

    private float FilterTransparency(nint selfPtr, float incoming)
    {
        if (disposed || selfPtr == 0) return incoming;
        lock (sync)
        {
            if (!wantsTransparencyHide) return incoming;
            if (selfPtr == targetDrawPtr) return invisibleTranspValue;
            for (int i = 0; i < targetWeaponDraws.Length; i++)
            {
                if (targetWeaponDraws[i] != 0 && selfPtr == targetWeaponDraws[i])
                    return wantsShowWeapons ? opaqueTranspValue : invisibleTranspValue;
            }
        }
        return incoming;
    }

    private void ApplyTransparencyHiding(Character* player, CharacterBase* model, bool hideBody, bool showWeapons, bool weaponDrawn)
    {
        LastVisibleWeapons = 0;

        if (hideBody)
        {
            if (hiddenViaTransparency && (lastTransparentPlayer != (nint)player || lastTransparentModel != (nint)model))
                RestoreTransparencyIfPresent(lastTransparentPlayer, lastTransparentModel);

            // CRITICAL: Keep Character.Alpha = 1.0f! Setting player->Alpha = 0f causes FFXIV ActionManager
            // to reject self-target / no-target skills (RPR Hell's Ingress/Egress, MCH Hypercharge, etc.)
            // with "无法指定目标" AND hides the player's own nameplate!
            // Hiding purely via DrawObject/CharacterBase.SetTransparency + vtable hook keeps both skills & nameplate intact!
            if (player->Alpha < 0.99f)
                player->Alpha = 1.0f;

            model->SetTransparency(invisibleTranspValue);
            hiddenViaTransparency = true;
            lastTransparentPlayer = (nint)player;
            lastTransparentModel = (nint)model;

            var weapons = player->DrawData.WeaponData;
            for (int i = 0; i < weapons.Length; i++)
            {
                ref var wd = ref weapons[i];
                var wDraw = wd.DrawData.DrawObject;
                if (wDraw == null) continue;
                bool shouldBeVisible = showWeapons && (weaponDrawn || !wd.IsHidden);
                if (shouldBeVisible)
                {
                    wDraw->SetTransparency(opaqueTranspValue);
                    wDraw->IsVisible = true;
                    LastVisibleWeapons++;
                }
                else
                {
                    wDraw->SetTransparency(invisibleTranspValue);
                }
            }
        }
        else if (hiddenViaTransparency)
        {
            player->Alpha = 1.0f;
            model->SetTransparency(opaqueTranspValue);
            var weapons = player->DrawData.WeaponData;
            for (int i = 0; i < weapons.Length; i++)
            {
                var wDraw = weapons[i].DrawData.DrawObject;
                if (wDraw != null)
                    wDraw->SetTransparency(opaqueTranspValue);
            }
            if (lastTransparentPlayer != (nint)player || lastTransparentModel != (nint)model)
                RestoreTransparencyIfPresent(lastTransparentPlayer, lastTransparentModel);
            hiddenViaTransparency = false;
            lastTransparentPlayer = 0;
            lastTransparentModel = 0;
        }
    }

    private void RestoreTransparencyIfPresent(nint playerPtr, nint drawPtr)
    {
        hiddenViaTransparency = false;
        lastTransparentPlayer = 0;
        lastTransparentModel = 0;
        if (playerPtr == 0 && drawPtr == 0) return;

        var mgr = GameObjectManager.Instance();
        if (mgr == null) return;
        var objects = mgr->Objects.IndexSorted;
        for (int i = 0; i < objects.Length; i++)
        {
            var o = objects[i].Value;
            if (o == null) continue;
            if ((nint)o == playerPtr || (nint)o->DrawObject == drawPtr)
            {
                var ch = (Character*)o;
                ch->Alpha = 1.0f;
                if (o->DrawObject != null)
                    o->DrawObject->SetTransparency(opaqueTranspValue);
                var weapons = ch->DrawData.WeaponData;
                for (int w = 0; w < weapons.Length; w++)
                    if (weapons[w].DrawData.DrawObject != null)
                        weapons[w].DrawData.DrawObject->SetTransparency(opaqueTranspValue);
                return;
            }
        }
    }

    private void OnAfterAnimation(nint context, nint request)
    {
        RestoreCollapsedPoseBeforeTick();
        RestoreBukiBonesBeforeTick();

        animHook!.Original(context, request);

        if (disposed) return;

        try
        {
            lock (sync)
            {
                if (!wantsLiveSnapshot && !wantsBoneCollapse && !wantsWeaponBoneShift && !wantsTransparencyHide)
                    return;
                if (targetPlayerPtr == 0 || targetDrawPtr == 0 || targetSkeletonPtr == 0)
                    return;

                var sk = ResolveActivePlayerSkeleton(out var model);
                if (sk == null || model == null || sk->PartialSkeletonCount is 0 or > 64 || sk->PartialSkeletons == null)
                    return;

                // Keep newly reloaded gear pieces hidden immediately after job switch!
                if (wantsTransparencyHide)
                    model->SetTransparency(invisibleTranspValue);

                // Keep local UI nameplate height synced to MMD head without touching Position/Height!
                if (wantsNameplateOffset && nameplateModified)
                {
                    var obj = ResolveActivePlayerObjectLocked();
                    if (obj != null)
                    {
                        obj->NameplateOffset.Y = smoothedNameplateY;
                        obj->NameplateOffsetTarget.Y = smoothedNameplateY;
                    }
                }

                var bodyPose = sk->PartialSkeletons[0].GetHavokPose(0);
                if (bodyPose != null && bodyPose->Skeleton != null && (wantsLiveSnapshot || wantsWeaponBoneShift))
                {
                    // 1. Capture UNMODIFIED FFXIV skeleton & anchors BEFORE editing buki bones!
                    CapturePoseSnapshot(bodyPose);
                    UpdateFfxivWorldAnchors(sk);

                    // 2. Capture live FFXIV Face PartialSkeleton (PartialSkeletons[1]) for real-time facial expressions!
                    CaptureFaceSignals(sk);

                    // 3. Shift FFXIV weapon-attach bones (n_buki_r / n_buki_l / j_buki_*) directly in Havok hkaPose!
                    if (wantsWeaponBoneShift)
                        ApplyWeaponBoneShift(sk, bodyPose);
                }

                if (wantsBoneCollapse)
                    CollapseAllPartials(sk);
            }
        }
        catch (Exception ex)
        {
            wantsBoneCollapse = false;
            wantsWeaponBoneShift = false;
            log.Error(ex, "[MmdAvatar] Post-animation pass faulted.");
        }
    }

    private Skeleton* ResolveActivePlayerSkeleton(out CharacterBase* outModel)
    {
        outModel = null;
        var mgr = GameObjectManager.Instance();
        if (mgr == null) return null;
        var objects = mgr->Objects.IndexSorted;
        if (targetObjectIndex >= objects.Length) return null;
        var obj = objects[targetObjectIndex].Value;
        if (obj == null || (nint)obj != targetPlayerPtr || obj->EntityId != targetEntityId) return null;
        if (obj->DrawObject == null || (nint)obj->DrawObject != targetDrawPtr) return null;

        var model = (CharacterBase*)obj->DrawObject;
        var sk = model->Skeleton;
        if (sk == null || (nint)sk != targetSkeletonPtr || sk->PartialSkeletonCount is 0 or > 64 || sk->PartialSkeletons == null)
            return null;

        outModel = model;
        return sk;
    }

    private void RestoreBukiBonesBeforeTick()
    {
        lock (sync)
        {
            if (savedBukiLocal.Count == 0) return;
            var sk = ResolveActivePlayerSkeleton(out _);
            if (sk == null) { savedBukiLocal.Clear(); savedBukiPosePtr = 0; return; }

            var pose = sk->PartialSkeletons[0].GetHavokPose(0);
            if (pose == null || (nint)pose != savedBukiPosePtr)
            {
                savedBukiLocal.Clear();
                savedBukiPosePtr = 0;
                return;
            }

            var local = hkaPose.Addresses.AccessSyncedPoseLocalSpace.Value != 0
                ? pose->AccessSyncedPoseLocalSpace()
                : pose->GetSyncedPoseLocalSpace();
            if (local != null && local->Data != null)
            {
                foreach (var (idx, tr, rot) in savedBukiLocal)
                {
                    if ((uint)idx >= (uint)local->Length) continue;
                    local->Data[idx].Translation.X = tr.X;
                    local->Data[idx].Translation.Y = tr.Y;
                    local->Data[idx].Translation.Z = tr.Z;
                    local->Data[idx].Rotation.X = rot.X;
                    local->Data[idx].Rotation.Y = rot.Y;
                    local->Data[idx].Rotation.Z = rot.Z;
                    local->Data[idx].Rotation.W = rot.W;
                }
                pose->GetSyncedPoseModelSpace();
            }

            savedBukiLocal.Clear();
            savedBukiPosePtr = 0;
        }
    }

    private void EnsureBukiBoneCache()
    {
        if (!Snapshot.Valid || cachedBukiRigId == Snapshot.RigIdentity) return;

        cachedBukiRigId = Snapshot.RigIdentity;
        lastAppliedBoneShift.Clear();
        liveMainAttachBone = -1;
        liveOffAttachBone = -1;

        var allList = new List<int>();
        var rList = new List<int>();
        var lList = new List<int>();
        var sList = new List<int>();

        for (int i = 1; i < Snapshot.BoneCount; i++)
        {
            var name = Snapshot.BoneNames[i];
            if (string.IsNullOrEmpty(name) || !name.Contains("buki", StringComparison.OrdinalIgnoreCase))
                continue;

            allList.Add(i);
            if (name is "n_buki_r" or "n_buki_tate_r" || (name.StartsWith("n_buki", StringComparison.OrdinalIgnoreCase) && name.EndsWith("_r", StringComparison.OrdinalIgnoreCase)))
                rList.Add(i);
            else if (name is "n_buki_l" or "n_buki_tate_l" || (name.StartsWith("n_buki", StringComparison.OrdinalIgnoreCase) && name.EndsWith("_l", StringComparison.OrdinalIgnoreCase)))
                lList.Add(i);
            else
                sList.Add(i);
        }

        allBukiIdx = allList.ToArray();
        rightDrawnBukiIdx = rList.ToArray();
        leftDrawnBukiIdx = lList.ToArray();
        sheathedBukiIdx = sList.ToArray();
    }

    private void ApplyWeaponBoneShift(Skeleton* sk, hkaPose* pose)
    {
        if (!Snapshot.Valid) return;

        EnsureBukiBoneCache();

        var t = sk->Transform;
        Quaternion skRot = t.Rotation;
        Vector3 skScale = t.Scale;
        if (!(skRot.LengthSquared() is > 0.85f and < 1.15f)) return;
        if (!(skScale.X is > 0.1f and < 10f && skScale.Y is > 0.1f and < 10f && skScale.Z is > 0.1f and < 10f)) return;
        skRot = Quaternion.Normalize(skRot);

        var local = hkaPose.Addresses.AccessSyncedPoseLocalSpace.Value != 0
            ? pose->AccessSyncedPoseLocalSpace()
            : pose->GetSyncedPoseLocalSpace();
        if (local == null || local->Data == null || local->Length < Snapshot.BoneCount) return;

        savedBukiLocal.Clear();
        savedBukiPosePtr = (nint)pose;
        lastAppliedBoneShift.Clear();
        bool anyEdited = false;

        void ShiftAndRotateBone(int bukiIdx, Vector3 worldShift, Quaternion worldDeltaRot, Quaternion localExtraRot)
        {
            if (bukiIdx <= 1 || bukiIdx >= Snapshot.BoneCount) return;
            if (!float.IsFinite(worldShift.X) || !float.IsFinite(worldShift.Y) || !float.IsFinite(worldShift.Z)) return;
            if (worldShift.LengthSquared() > 2.25f) return;

            short parent = Snapshot.ParentIndices[bukiIdx];
            Quaternion parentModelRot = (parent >= 0 && parent < Snapshot.BoneCount)
                ? Snapshot.LiveModelRotations[parent]
                : Quaternion.Identity;
            Quaternion parentWorldRot = Quaternion.Normalize(skRot * parentModelRot);
            Quaternion bukiWorldRot = Quaternion.Normalize(skRot * Snapshot.LiveModelRotations[bukiIdx]);

            // World delta -> Skeleton model space -> Parent bone local space!
            Vector3 modelDelta = Vector3.Transform(worldShift, Quaternion.Conjugate(skRot)) / skScale;
            Vector3 localDelta = Vector3.Transform(modelDelta, Quaternion.Conjugate(parentModelRot));
            if (!float.IsFinite(localDelta.X) || !float.IsFinite(localDelta.Y) || !float.IsFinite(localDelta.Z)) return;

            ref var b = ref local->Data[bukiIdx];
            var origT = new Vector3(b.Translation.X, b.Translation.Y, b.Translation.Z);
            var origR = new Quaternion(b.Rotation.X, b.Rotation.Y, b.Rotation.Z, b.Rotation.W);
            savedBukiLocal.Add((bukiIdx, origT, origR));

            b.Translation.X = origT.X + localDelta.X;
            b.Translation.Y = origT.Y + localDelta.Y;
            b.Translation.Z = origT.Z + localDelta.Z;

            bool hasWorldRot = worldDeltaRot != Quaternion.Identity && worldDeltaRot.LengthSquared() > 0.5f;
            bool hasLocalRot = localExtraRot != Quaternion.Identity && localExtraRot.LengthSquared() > 0.5f;
            if ((hasWorldRot || hasLocalRot) && origR.LengthSquared() > 0.5f)
            {
                Quaternion desiredWorldRot = hasWorldRot
                    ? Quaternion.Normalize(worldDeltaRot * bukiWorldRot)
                    : bukiWorldRot;
                Quaternion newLocal = Quaternion.Normalize(Quaternion.Conjugate(parentWorldRot) * desiredWorldRot);
                if (hasLocalRot)
                    newLocal = Quaternion.Normalize(newLocal * localExtraRot);

                if (float.IsFinite(newLocal.X) && float.IsFinite(newLocal.Y) && float.IsFinite(newLocal.Z) && float.IsFinite(newLocal.W) &&
                    newLocal.LengthSquared() is > 0.8f and < 1.2f)
                {
                    b.Rotation.X = newLocal.X;
                    b.Rotation.Y = newLocal.Y;
                    b.Rotation.Z = newLocal.Z;
                    b.Rotation.W = newLocal.W;
                }
            }

            lastAppliedBoneShift[bukiIdx] = worldShift;
            anyEdited = true;
        }

        // Prefer spatially-detected live weapon attach bone (100% crash-proof, handles DRK/WAR/BRD/SGE/etc.!)
        var editedSet = new HashSet<int>();
        if (weaponDrawnState)
        {
            if (liveMainAttachBone > 1)
            {
                if (editedSet.Add(liveMainAttachBone))
                    ShiftAndRotateBone(liveMainAttachBone, shiftDrawnRightWorld, rotDrawnRightWorld, rotDrawnLocalExtra);
            }
            else
            {
                foreach (int idx in rightDrawnBukiIdx)
                    if (editedSet.Add(idx))
                        ShiftAndRotateBone(idx, shiftDrawnRightWorld, rotDrawnRightWorld, rotDrawnLocalExtra);
            }

            if (liveOffAttachBone > 1)
            {
                if (editedSet.Add(liveOffAttachBone))
                    ShiftAndRotateBone(liveOffAttachBone, shiftDrawnLeftWorld, rotDrawnLeftWorld, rotDrawnLocalExtra);
            }
            else if (HasOffWeaponActive)
            {
                foreach (int idx in leftDrawnBukiIdx)
                    if (editedSet.Add(idx))
                        ShiftAndRotateBone(idx, shiftDrawnLeftWorld, rotDrawnLeftWorld, rotDrawnLocalExtra);
            }
        }
        else
        {
            if (liveMainAttachBone > 1 || liveOffAttachBone > 1)
            {
                if (liveMainAttachBone > 1 && editedSet.Add(liveMainAttachBone))
                    ShiftAndRotateBone(liveMainAttachBone, shiftSheathedWorld, Quaternion.Identity, rotSheathedLocalExtra);
                if (liveOffAttachBone > 1 && editedSet.Add(liveOffAttachBone))
                    ShiftAndRotateBone(liveOffAttachBone, shiftSheathedWorld, Quaternion.Identity, rotSheathedLocalExtra);
            }
            else
            {
                foreach (int idx in sheathedBukiIdx)
                    if (editedSet.Add(idx))
                        ShiftAndRotateBone(idx, shiftSheathedWorld, Quaternion.Identity, rotSheathedLocalExtra);
            }
        }

        if (anyEdited)
            pose->GetSyncedPoseModelSpace();
    }

    private int FindClosestBukiBone(Vector3 weaponWorldPos, Matrix4x4 skMat, int excludeIdx)
    {
        if (allBukiIdx.Length == 0) return -1;
        int bestIdx = -1;
        float bestScore = 0.45f; // max 45cm match radius

        for (int k = 0; k < allBukiIdx.Length; k++)
        {
            int idx = allBukiIdx[k];
            if (idx == excludeIdx || (uint)idx >= (uint)Snapshot.BoneCount) continue;

            Vector3 expectedWorld = Vector3.Transform(Snapshot.LiveModelPositions[idx], skMat);
            if (lastAppliedBoneShift.TryGetValue(idx, out var prevShift))
                expectedWorld += prevShift;

            float dist = Vector3.Distance(weaponWorldPos, expectedWorld);
            var name = Snapshot.BoneNames[idx];
            bool isDrawnName = name != null && name.StartsWith("n_buki", StringComparison.OrdinalIgnoreCase);

            // Slight tie-break bias toward drawn bones when drawn, and sheathed bones when sheathed
            float score = dist;
            if (weaponDrawnState && isDrawnName) score -= 0.025f;
            else if (!weaponDrawnState && !isDrawnName) score -= 0.025f;

            if (score < bestScore)
            {
                bestScore = score;
                bestIdx = idx;
            }
        }

        return bestIdx;
    }

    private void UpdateFfxivWorldAnchors(Skeleton* sk)
    {
        if (!Snapshot.Valid) return;
        EnsureBukiBoneCache();

        var t = sk->Transform;
        Vector3 skPos = t.Position;
        Quaternion skRot = t.Rotation;
        Vector3 skScale = t.Scale;
        if (!(skRot.LengthSquared() is > 0.85f and < 1.15f)) return;
        skRot = Quaternion.Normalize(skRot);
        var skMat = Matrix4x4.CreateScale(skScale) * Matrix4x4.CreateFromQuaternion(skRot) * Matrix4x4.CreateTranslation(skPos);

        // Safely detect which *buki* bone carries MainHand & OffHand using DrawObject.Position (zero unsafe Attach deref!)
        liveMainAttachBone = hasObservedMainWeaponPos
            ? FindClosestBukiBone(observedMainWeaponPos, skMat, excludeIdx: -1)
            : -1;
        liveOffAttachBone = hasObservedOffWeaponPos
            ? FindClosestBukiBone(observedOffWeaponPos, skMat, excludeIdx: liveMainAttachBone)
            : -1;

        MainAttachBoneName = liveMainAttachBone > 1
            ? FormatAttachBoneName(liveMainAttachBone)
            : (weaponDrawnState ? "n_buki_r (默认)" : "j_buki_* (默认)");
        OffAttachBoneName = liveOffAttachBone > 1
            ? FormatAttachBoneName(liveOffAttachBone)
            : (HasOffWeaponActive ? "n_buki_l (默认)" : "(无)");

        bool TryWorld(string boneName, out Vector3 world, out Quaternion worldRot)
        {
            if (Snapshot.BoneIndexByName.TryGetValue(boneName, out int idx) && (uint)idx < (uint)Snapshot.BoneCount)
            {
                world = Vector3.Transform(Snapshot.LiveModelPositions[idx], skMat);
                worldRot = Quaternion.Normalize(skRot * Snapshot.LiveModelRotations[idx]);
                return true;
            }
            world = default;
            worldRot = Quaternion.Identity;
            return false;
        }

        bool TryIndexWorld(int liveIdx, string fallbackName, out Vector3 world)
        {
            if (liveIdx > 1 && (uint)liveIdx < (uint)Snapshot.BoneCount)
            {
                world = Vector3.Transform(Snapshot.LiveModelPositions[liveIdx], skMat);
                return true;
            }
            return TryWorld(fallbackName, out world, out _);
        }

        bool hasR = TryWorld("j_te_r", out var rPos, out var rRot);
        bool hasL = TryWorld("j_te_l", out var lPos, out var lRot);
        bool hasMainAttach = TryIndexWorld(liveMainAttachBone, "n_buki_r", out var mainAttachPos);
        bool hasOffAttach = TryIndexWorld(liveOffAttachBone, "n_buki_l", out var offAttachPos);
        bool hasTorso = TryWorld("j_sebo_c", out var torsoPos, out _) || TryWorld("j_sebo_b", out torsoPos, out _);
        if (TryWorld("j_kao", out var headPos, out _))
        {
            FfxivHeadWorldY = headPos.Y;
            HasFfxivHeadAnchor = true;
        }

        if (hasR && hasL)
        {
            FfxivRightHandWorld = rPos;
            FfxivLeftHandWorld = lPos;
            FfxivRightHandWorldRot = rRot;
            FfxivLeftHandWorldRot = lRot;
            FfxivMainAttachWorld = hasMainAttach ? mainAttachPos : rPos;
            FfxivOffAttachWorld = hasOffAttach ? offAttachPos : lPos;
            FfxivUpperTorsoWorld = hasTorso ? torsoPos : 0.5f * (rPos + lPos);
            HasFfxivHandAnchors = true;
        }
    }

    private void RestoreCollapsedPoseBeforeTick()
    {
        lock (sync)
        {
            if (!collapsedLastTick) return;
            collapsedLastTick = false;
            var sk = ResolveActivePlayerSkeleton(out _);
            if (sk == null) { collapsedPartialCount = 0; return; }

            int count = Math.Min(collapsedPartialCount, Math.Min((int)sk->PartialSkeletonCount, lastCollapsedPoses.Length));
            for (int p = 0; p < count; p++)
            {
                var pose = sk->PartialSkeletons[p].GetHavokPose(0);
                if (pose == null || (nint)pose != lastCollapsedPoses[p]) continue;

                var local = hkaPose.Addresses.AccessSyncedPoseLocalSpace.Value != 0
                    ? pose->AccessSyncedPoseLocalSpace()
                    : pose->GetSyncedPoseLocalSpace();
                if (local == null || local->Data == null || local->Length < 1) continue;

                local->Data[0].Scale.X = savedRootScales[p].X;
                local->Data[0].Scale.Y = savedRootScales[p].Y;
                local->Data[0].Scale.Z = savedRootScales[p].Z;
                pose->GetSyncedPoseModelSpace();
            }
        }
    }

    private void CollapseAllPartials(Skeleton* sk)
    {
        int count = Math.Min((int)sk->PartialSkeletonCount, lastCollapsedPoses.Length);
        int hidden = 0;
        for (int p = 0; p < count; p++)
        {
            var pose = sk->PartialSkeletons[p].GetHavokPose(0);
            if (pose == null || pose->Skeleton == null)
            {
                lastCollapsedPoses[p] = 0;
                continue;
            }
            var local = hkaPose.Addresses.AccessSyncedPoseLocalSpace.Value != 0
                ? pose->AccessSyncedPoseLocalSpace()
                : pose->GetSyncedPoseLocalSpace();
            if (local == null || local->Data == null || local->Length < 1)
            {
                lastCollapsedPoses[p] = 0;
                continue;
            }

            var s = local->Data[0].Scale;
            savedRootScales[p] = (s.X > 0.01f && s.Y > 0.01f && s.Z > 0.01f)
                ? new Vector3(s.X, s.Y, s.Z)
                : Vector3.One;

            local->Data[0].Scale.X = CollapsedScale;
            local->Data[0].Scale.Y = CollapsedScale;
            local->Data[0].Scale.Z = CollapsedScale;
            pose->GetSyncedPoseModelSpace();

            lastCollapsedPoses[p] = (nint)pose;
            hidden++;
        }

        collapsedPartialCount = count;
        collapsedLastTick = hidden > 0;
    }

    private void CapturePoseSnapshot(hkaPose* pose)
    {
        var rig = pose->Skeleton;
        int n = rig->Bones.Length;
        if (n is < 10 or > 1024 || rig->Bones.Data == null || rig->ParentIndices.Data == null || rig->ParentIndices.Length < n)
            return;

        var modelSpace = pose->GetSyncedPoseModelSpace();
        if (modelSpace == null || modelSpace->Data == null || modelSpace->Length < n)
            return;

        nint rigId = (nint)rig ^ ((nint)rig->Bones.Data << 1) ^ n;
        if (Snapshot.RigIdentity != rigId || Snapshot.BoneCount != n)
        {
            Snapshot.RigIdentity = rigId;
            Snapshot.BoneCount = n;
            Snapshot.BoneNames = new string?[n];
            Snapshot.ParentIndices = new short[n];
            Snapshot.BindModelRotations = new Quaternion[n];
            Snapshot.BindModelPositions = new Vector3[n];
            Snapshot.LiveModelRotations = new Quaternion[n];
            Snapshot.LiveModelPositions = new Vector3[n];
            Snapshot.BoneIndexByName.Clear();

            for (int i = 0; i < n; i++)
            {
                string? name = ReadBoneName(rig->Bones.Data + i);
                Snapshot.BoneNames[i] = name;
                Snapshot.ParentIndices[i] = rig->ParentIndices.Data[i];
                if (name != null)
                    Snapshot.BoneIndexByName.TryAdd(name, i);
            }

            bool hasRef = rig->ReferencePose.Data != null && rig->ReferencePose.Length >= n;
            for (int i = 0; i < n; i++)
            {
                Quaternion localQ = Quaternion.Identity;
                Vector3 localP = Vector3.Zero;
                if (hasRef)
                {
                    var rf = rig->ReferencePose.Data[i];
                    var q = new Quaternion(rf.Rotation.X, rf.Rotation.Y, rf.Rotation.Z, rf.Rotation.W);
                    if (q.LengthSquared() > 0.5f) localQ = Quaternion.Normalize(q);
                    localP = new Vector3(rf.Translation.X, rf.Translation.Y, rf.Translation.Z);
                }

                short p = Snapshot.ParentIndices[i];
                if (p >= 0 && p < i)
                {
                    var pRot = Snapshot.BindModelRotations[p];
                    var pPos = Snapshot.BindModelPositions[p];
                    Snapshot.BindModelRotations[i] = Quaternion.Normalize(pRot * localQ);
                    Snapshot.BindModelPositions[i] = pPos + Vector3.Transform(localP, pRot);
                }
                else
                {
                    Snapshot.BindModelRotations[i] = localQ;
                    Snapshot.BindModelPositions[i] = localP;
                }
            }
        }

        for (int i = 0; i < n; i++)
        {
            var t = modelSpace->Data[i];
            var q = new Quaternion(t.Rotation.X, t.Rotation.Y, t.Rotation.Z, t.Rotation.W);
            Snapshot.LiveModelRotations[i] = q.LengthSquared() > 0.5f ? Quaternion.Normalize(q) : Quaternion.Identity;
            Snapshot.LiveModelPositions[i] = new Vector3(t.Translation.X, t.Translation.Y, t.Translation.Z);
        }

        Snapshot.Valid = true;
    }

    /// <summary>
    /// Safely reads FFXIV's Face PartialSkeleton (PartialSkeletons[1]) in head-canonical space
    /// and extracts continuous real-time facial expression weights (jaw/lips, smile/frown,
    /// left/right eyelid closure, and eyebrows) from ReferencePose deltas.
    /// Works for ALL emotes, expressions, chat lip-sync, shouts, and patch 7.x face rigs!
    /// </summary>
    private void CaptureFaceSignals(Skeleton* sk)
    {
        if (sk == null || sk->PartialSkeletonCount < 2 || sk->PartialSkeletons == null)
        {
            FaceSignals = default;
            return;
        }

        var facePose = sk->PartialSkeletons[1].GetHavokPose(0);
        if (facePose == null || facePose->Skeleton == null)
        {
            FaceSignals = default;
            return;
        }

        var rig = facePose->Skeleton;
        int n = rig->Bones.Length;
        if (n is < 4 or > 512 || rig->Bones.Data == null || rig->ParentIndices.Data == null || rig->ParentIndices.Length < n)
        {
            FaceSignals = default;
            return;
        }

        var modelSpace = facePose->GetSyncedPoseModelSpace();
        if (modelSpace == null || modelSpace->Data == null || modelSpace->Length < n)
            return;

        nint rigId = (nint)rig ^ ((nint)rig->Bones.Data << 1) ^ (n << 8);
        if (cachedFaceRigId != rigId || faceBoneCount != n)
        {
            cachedFaceRigId = rigId;
            faceBoneCount = n;
            faceHeadIdx = 0;
            faceJawIdx = -1;

            var ulip = new List<int>();
            var dlip = new List<int>();
            var lipL = new List<int>();
            var lipR = new List<int>();
            var lidL = new List<int>();
            var lidR = new List<int>();
            var inBrowL = new List<int>();
            var inBrowR = new List<int>();
            var outBrowL = new List<int>();
            var outBrowR = new List<int>();
            var sampleNames = new List<string>(10);

            var bindPos = new Vector3[n];
            var bindRot = new Quaternion[n];
            bool hasRef = rig->ReferencePose.Data != null && rig->ReferencePose.Length >= n;

            for (int i = 0; i < n; i++)
            {
                string? rawName = ReadBoneName(rig->Bones.Data + i);
                string nm = rawName?.ToLowerInvariant() ?? "";

                if (nm == "j_kao") faceHeadIdx = i;
                else if (nm == "j_f_ago" || nm.Contains("f_ago") || nm.Contains("jaw")) faceJawIdx = i;
                else if (nm.Contains("ulip") || nm.Contains("u_lip") || nm.Contains("lip_u")) ulip.Add(i);
                else if (nm.Contains("dlip") || nm.Contains("d_lip") || nm.Contains("lip_d")) dlip.Add(i);
                else if ((nm.Contains("lip") || nm.Contains("mouth")) && (nm.EndsWith("_l") || nm.Contains("_cl") || nm.Contains("lip_l"))) lipL.Add(i);
                else if ((nm.Contains("lip") || nm.Contains("mouth")) && (nm.EndsWith("_r") || nm.Contains("_cr") || nm.Contains("lip_r"))) lipR.Add(i);
                else if ((nm.Contains("umab") || nm.Contains("mabup") || nm.Contains("eyelid_u") || nm.Contains("u_lid")) && nm.Contains("_l")) lidL.Add(i);
                else if ((nm.Contains("umab") || nm.Contains("mabup") || nm.Contains("eyelid_u") || nm.Contains("u_lid")) && nm.Contains("_r")) lidR.Add(i);
                else if ((nm.Contains("miken") || nm.Contains("brow_in")) && nm.Contains("_l")) inBrowL.Add(i);
                else if ((nm.Contains("miken") || nm.Contains("brow_in")) && nm.Contains("_r")) inBrowR.Add(i);
                else if ((nm.Contains("mayu") || nm.Contains("eyeb") || nm.Contains("brow")) && nm.Contains("_l")) outBrowL.Add(i);
                else if ((nm.Contains("mayu") || nm.Contains("eyeb") || nm.Contains("brow")) && nm.Contains("_r")) outBrowR.Add(i);

                if (sampleNames.Count < 8 && nm.StartsWith("j_f_"))
                    sampleNames.Add(rawName!);

                Quaternion localQ = Quaternion.Identity;
                Vector3 localP = Vector3.Zero;
                if (hasRef)
                {
                    var rf = rig->ReferencePose.Data[i];
                    var q = new Quaternion(rf.Rotation.X, rf.Rotation.Y, rf.Rotation.Z, rf.Rotation.W);
                    if (q.LengthSquared() > 0.5f) localQ = Quaternion.Normalize(q);
                    localP = new Vector3(rf.Translation.X, rf.Translation.Y, rf.Translation.Z);
                }

                short p = rig->ParentIndices.Data[i];
                if (p >= 0 && p < i)
                {
                    bindRot[i] = Quaternion.Normalize(bindRot[p] * localQ);
                    bindPos[i] = bindPos[p] + Vector3.Transform(localP, bindRot[p]);
                }
                else
                {
                    bindRot[i] = localQ;
                    bindPos[i] = localP;
                }
            }

            faceUpperLipIdx = ulip.ToArray();
            faceLowerLipIdx = dlip.ToArray();
            faceMouthLeftIdx = lipL.ToArray();
            faceMouthRightIdx = lipR.ToArray();
            faceUpperLidLIdx = lidL.ToArray();
            faceUpperLidRIdx = lidR.ToArray();
            faceInnerBrowLIdx = inBrowL.ToArray();
            faceInnerBrowRIdx = inBrowR.ToArray();
            faceOuterBrowLIdx = outBrowL.ToArray();
            faceOuterBrowRIdx = outBrowR.ToArray();

            var headBindPos = bindPos[faceHeadIdx];
            var invHeadBindRot = Quaternion.Conjugate(bindRot[faceHeadIdx]);
            faceBindHeadLocalPos = new Vector3[n];
            for (int i = 0; i < n; i++)
                faceBindHeadLocalPos[i] = Vector3.Transform(bindPos[i] - headBindPos, invHeadBindRot);

            faceJawBindLocalRot = faceJawIdx >= 0
                ? Quaternion.Normalize(invHeadBindRot * bindRot[faceJawIdx])
                : Quaternion.Identity;

            FaceBoneSample = sampleNames.Count > 0 ? string.Join(", ", sampleNames) : $"({n}骨)";
        }

        // Transform live face bone positions into head-canonical space (+Y=up, +Z=forward, +X=left)
        var ht = modelSpace->Data[faceHeadIdx];
        var headLivePos = new Vector3(ht.Translation.X, ht.Translation.Y, ht.Translation.Z);
        var hq = new Quaternion(ht.Rotation.X, ht.Rotation.Y, ht.Rotation.Z, ht.Rotation.W);
        if (hq.LengthSquared() < 0.5f) return;
        var invHeadLiveRot = Quaternion.Conjugate(Quaternion.Normalize(hq));

        Vector3 AvgDelta(int[] indices)
        {
            if (indices.Length == 0) return Vector3.Zero;
            Vector3 sum = Vector3.Zero;
            int valid = 0;
            for (int k = 0; k < indices.Length; k++)
            {
                int bi = indices[k];
                if ((uint)bi >= (uint)n) continue;
                var bt = modelSpace->Data[bi];
                var lp = new Vector3(bt.Translation.X, bt.Translation.Y, bt.Translation.Z);
                var headLocal = Vector3.Transform(lp - headLivePos, invHeadLiveRot);
                var d = headLocal - faceBindHeadLocalPos[bi];
                if (float.IsFinite(d.X) && float.IsFinite(d.Y) && float.IsFinite(d.Z))
                {
                    sum += d;
                    valid++;
                }
            }
            return valid > 0 ? sum / valid : Vector3.Zero;
        }

        // 1. Jaw & Lip opening
        float jawOpen = 0f;
        if (faceJawIdx >= 0 && faceJawIdx < n)
        {
            var jt = modelSpace->Data[faceJawIdx];
            var jq = new Quaternion(jt.Rotation.X, jt.Rotation.Y, jt.Rotation.Z, jt.Rotation.W);
            if (jq.LengthSquared() > 0.5f)
            {
                var curJawRel = Quaternion.Normalize(invHeadLiveRot * Quaternion.Normalize(jq));
                float dot = MathF.Abs(Math.Clamp(Quaternion.Dot(curJawRel, faceJawBindLocalRot), -1f, 1f));
                float angleDeg = 2f * MathF.Acos(dot) * (180f / MathF.PI);
                jawOpen = Math.Clamp((angleDeg - 1.5f) / 16f, 0f, 1f);
            }
        }
        if (faceUpperLipIdx.Length > 0 && faceLowerLipIdx.Length > 0)
        {
            var du = AvgDelta(faceUpperLipIdx);
            var dd = AvgDelta(faceLowerLipIdx);
            float lipGap = (du.Y - dd.Y);
            jawOpen = MathF.Max(jawOpen, Math.Clamp((lipGap - 0.002f) / 0.020f, 0f, 1f));
        }

        // 2. Mouth corners: Smile / Frown / Wide / Pucker
        float smile = 0f, frown = 0f, mouthWide = 0f, mouthPucker = 0f;
        if (faceMouthLeftIdx.Length > 0 && faceMouthRightIdx.Length > 0)
        {
            var dl = AvgDelta(faceMouthLeftIdx);
            var dr = AvgDelta(faceMouthRightIdx);
            float cornerY = 0.5f * (dl.Y + dr.Y);
            float widthDelta = dl.X - dr.X; // +X is character's left, -X is character's right
            smile = Math.Clamp((cornerY - 0.0010f) / 0.0065f, 0f, 1f);
            frown = Math.Clamp((-cornerY - 0.0010f) / 0.0065f, 0f, 1f);
            mouthWide = Math.Clamp((widthDelta - 0.0015f) / 0.0080f, 0f, 1f);
            mouthPucker = Math.Clamp((-widthDelta - 0.0015f) / 0.0080f, 0f, 1f);
        }

        // 3. Upper Eyelids: Left & Right closure
        float eyeCloseL = 0f, eyeCloseR = 0f;
        if (faceUpperLidLIdx.Length > 0)
            eyeCloseL = Math.Clamp((-AvgDelta(faceUpperLidLIdx).Y - 0.0008f) / 0.0060f, 0f, 1f);
        if (faceUpperLidRIdx.Length > 0)
            eyeCloseR = Math.Clamp((-AvgDelta(faceUpperLidRIdx).Y - 0.0008f) / 0.0060f, 0f, 1f);

        // 4. Eyebrows: Angry / Sad / Surprised
        float browAngry = 0f, browSad = 0f, browUp = 0f;
        bool hasInBrow = faceInnerBrowLIdx.Length > 0 || faceInnerBrowRIdx.Length > 0;
        bool hasOutBrow = faceOuterBrowLIdx.Length > 0 || faceOuterBrowRIdx.Length > 0;
        float inY = hasInBrow ? 0.5f * (AvgDelta(faceInnerBrowLIdx).Y + AvgDelta(faceInnerBrowRIdx).Y) : 0f;
        float outY = hasOutBrow ? 0.5f * (AvgDelta(faceOuterBrowLIdx).Y + AvgDelta(faceOuterBrowRIdx).Y) : inY;
        if (hasInBrow || hasOutBrow)
        {
            float avgBrow = 0.5f * (inY + outY);
            browAngry = Math.Clamp((-inY - 0.0008f) / 0.0055f, 0f, 1f);
            browUp = Math.Clamp((avgBrow - 0.0008f) / 0.0060f, 0f, 1f);
            if (hasInBrow && hasOutBrow)
                browSad = Math.Clamp(((inY - outY) - 0.0008f) / 0.0055f, 0f, 1f);
        }

        int matched = (faceJawIdx >= 0 ? 1 : 0) + faceUpperLipIdx.Length + faceLowerLipIdx.Length +
                      faceMouthLeftIdx.Length + faceMouthRightIdx.Length +
                      faceUpperLidLIdx.Length + faceUpperLidRIdx.Length +
                      faceInnerBrowLIdx.Length + faceInnerBrowRIdx.Length +
                      faceOuterBrowLIdx.Length + faceOuterBrowRIdx.Length;

        FaceSignals = new FaceRigSignals(
            Valid: matched > 0,
            FaceBoneCount: n,
            MatchedFaceBoneCount: matched,
            JawOpen: jawOpen,
            MouthWide: mouthWide,
            MouthPucker: mouthPucker,
            Smile: smile,
            Frown: frown,
            EyeCloseLeft: eyeCloseL,
            EyeCloseRight: eyeCloseR,
            BrowAngry: browAngry,
            BrowSad: browSad,
            BrowUp: browUp);
    }

    private void ApplyRenderFlags(GameObject* obj, bool hide)
    {
        if (obj == null) return;
        if (hide)
        {
            if (hiddenViaRenderFlags && lastHiddenObject != (nint)obj)
                RestoreRenderFlagsIfPresent(lastHiddenObject);
            obj->RenderFlags |= HideModelFlag;
            hiddenViaRenderFlags = true;
            lastHiddenObject = (nint)obj;
        }
        else if (hiddenViaRenderFlags)
        {
            obj->RenderFlags &= ~HideModelFlag;
            if (lastHiddenObject != (nint)obj)
                RestoreRenderFlagsIfPresent(lastHiddenObject);
            hiddenViaRenderFlags = false;
            lastHiddenObject = 0;
        }
    }

    private void RestoreRenderFlagsIfPresent(nint objPtr)
    {
        hiddenViaRenderFlags = false;
        lastHiddenObject = 0;
        if (objPtr == 0) return;

        var mgr = GameObjectManager.Instance();
        if (mgr == null) return;
        var objects = mgr->Objects.IndexSorted;
        for (int i = 0; i < objects.Length; i++)
        {
            var o = objects[i].Value;
            if ((nint)o == objPtr)
            {
                o->RenderFlags &= ~HideModelFlag;
                return;
            }
        }
    }

    private static string? ReadBoneName(hkaBone* bone)
    {
        var ptr = (byte*)((nint)bone->Name.StringAndFlag & ~(nint)1);
        if (ptr == null) return null;
        int len = 0;
        while (len < 96 && ptr[len] != 0) len++;
        return len is 0 or 96 ? null : Encoding.UTF8.GetString(ptr, len);
    }

    public void Dispose()
    {
        disposed = true;
        RestoreBukiBonesBeforeTick();
        RestoreCollapsedPoseBeforeTick();
        ClearTrackingAndRestore();
        weaponTranspHook?.Dispose();
        weaponTranspHook = null;
        bodyTranspHook?.Dispose();
        bodyTranspHook = null;
        animHook?.Dispose();
        animHook = null;
    }
}
