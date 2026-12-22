using System.Numerics;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using GameCamera = FFXIVClientStructs.FFXIV.Client.Game.Camera;
using GameCameraManager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager;

namespace MmdAvatar.Core;

/// <summary>
/// Hooks FFXIV's Game.Camera.Update via its vtable to anchor the camera cleanly
/// to the midpoint between the MMD model's two eyes:
/// - In 3rd-person: aligns orbit pivot height to the MMD model's eye height (+ user height/forward trim).
/// - In 1st-person: places the camera right between the MMD model's eyes with configurable
///   forward/back and vertical offsets so the player can look down and see their own MMD body!
/// </summary>
public sealed unsafe class CameraController : IDisposable
{
    private delegate void CameraUpdateDelegate(GameCamera* self);

    private readonly IPluginLog log;
    private readonly object sync = new();
    private Hook<CameraUpdateDelegate>? hook;
    private nint hookedVtableFn;
    private bool disposed;

    // Live anchor parameters pushed from Framework.Update
    private bool active;
    private bool enableEyeCamera;
    private nint targetCameraPtr;
    private Vector3 mmdEyeWorldPos;
    private float playerBaseY;
    private float mmdStandingEyeHeight;
    private float fpForwardOffset;
    private float fpHeightOffset;
    private float tpHeightOffset;
    private float tpForwardOffset;

    public bool HookAvailable => hook?.IsEnabled == true;
    public string Status { get; private set; } = "未初始化";

    public CameraController(IPluginLog log)
    {
        this.log = log;
    }

    public void UpdateAnchor(
        IGameInteropProvider interop,
        bool isActive,
        bool useEyeCamera,
        Vector3 eyeWorldPos,
        float baseY,
        float standingEyeHeight,
        float firstPersonForward,
        float firstPersonHeight,
        float thirdPersonHeight,
        float thirdPersonForward)
    {
        var mgr = GameCameraManager.Instance();
        var cam = mgr != null ? mgr->Camera : null;

        if (cam != null && cam->VirtualTable != null && cam->VirtualTable->Update != null && !disposed)
        {
            nint fn = (nint)cam->VirtualTable->Update;
            if (hook == null && fn != 0)
            {
                try
                {
                    hookedVtableFn = fn;
                    hook = interop.HookFromAddress<CameraUpdateDelegate>(fn, OnCameraUpdate);
                    hook.Enable();
                    Status = "摄像机眼部对齐已就绪";
                    log.Information("[MmdAvatar] Camera.Update vtable hook active.");
                }
                catch (Exception ex)
                {
                    Status = $"摄像机 Hook 失败：{ex.Message}";
                    log.Warning(ex, "[MmdAvatar] Failed to hook Camera.Update");
                }
            }
        }

        lock (sync)
        {
            active = isActive && cam != null;
            enableEyeCamera = useEyeCamera;
            targetCameraPtr = (nint)cam;
            mmdEyeWorldPos = eyeWorldPos;
            playerBaseY = baseY;
            mmdStandingEyeHeight = standingEyeHeight;
            fpForwardOffset = firstPersonForward;
            fpHeightOffset = firstPersonHeight;
            tpHeightOffset = thirdPersonHeight;
            tpForwardOffset = thirdPersonForward;
        }
    }

    public void Clear()
    {
        lock (sync)
            active = false;
    }

    private void OnCameraUpdate(GameCamera* self)
    {
        hook!.Original(self);
        if (disposed || self == null) return;

        bool run;
        Vector3 eyePos;
        float baseY, standEyeH, fpFwd, fpH, tpH, tpFwd;
        lock (sync)
        {
            run = active && enableEyeCamera && (nint)self == targetCameraPtr;
            eyePos = mmdEyeWorldPos;
            baseY = playerBaseY;
            standEyeH = mmdStandingEyeHeight;
            fpFwd = fpForwardOffset;
            fpH = fpHeightOffset;
            tpH = tpHeightOffset;
            tpFwd = tpForwardOffset;
        }

        if (!run || self->IsEventCameraAutoControl) return;

        ref var sceneCam = ref self->CameraBase.SceneCamera;
        Vector3 camPos = sceneCam.Position;
        Vector3 lookAt = sceneCam.LookAtVector;
        Vector3 lookVec = lookAt - camPos;
        float lookLen = lookVec.Length();
        if (lookLen < 1e-4f || !float.IsFinite(lookLen)) return;
        Vector3 lookDir = lookVec / lookLen;

        bool isFirstPerson = self->ZoomMode == CameraZoomMode.FirstPerson || self->Distance < 0.45f;
        if (isFirstPerson)
        {
            // Place camera right between the MMD model's two eyes + user forward/back & height trim
            Vector3 desiredPos = eyePos + lookDir * fpFwd + new Vector3(0f, fpH, 0f);
            if (!float.IsFinite(desiredPos.LengthSquared())) return;

            sceneCam.Position = desiredPos;
            sceneCam.LookAtVector = desiredPos + lookDir;
        }
        else
        {
            // Third-person: align orbit target height to the MMD model's eye height + user trim
            float desiredTargetY = baseY + standEyeH + tpH;
            float dy = Math.Clamp(desiredTargetY - lookAt.Y, -1.2f, 1.2f);

            var horiz = new Vector3(lookDir.X, 0f, lookDir.Z);
            float hLen = horiz.Length();
            Vector3 horizOffset = hLen > 1e-4f ? (horiz / hLen) * tpFwd : Vector3.Zero;

            Vector3 shift = new Vector3(horizOffset.X, dy, horizOffset.Z);
            if (!float.IsFinite(shift.LengthSquared())) return;

            sceneCam.Position = camPos + shift;
            sceneCam.LookAtVector = lookAt + shift;
        }
    }

    public void Dispose()
    {
        disposed = true;
        Clear();
        hook?.Dispose();
        hook = null;
        hookedVtableFn = 0;
    }
}
