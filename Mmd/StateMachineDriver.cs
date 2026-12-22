namespace MmdAvatar.Mmd;

public enum AvatarLocomotionState
{
    Idle,
    IdlePerformance,
    Walk,
    Run,
    Sprint,
    Jump,
    Fall,
    SwimIdle,
    SwimMove,
    Mount,
    Fly,
}

public readonly record struct LocomotionInput(
    float HorizontalSpeed,
    float VerticalSpeed,
    bool IsJumping,
    bool IsSwimming,
    bool IsMounted,
    bool IsFlying);

/// <summary>
/// Full CustomSteve + Kinesis-inspired VMD locomotion state machine:
/// drives Idle, IdlePerformance (stand_Idle_1/2/3), Walk, Run, Sprint, Jump, Fall,
/// Swim, Mount, and Fly from a CustomSteve motions directory with smooth crossfading.
/// </summary>
public sealed class StateMachineDriver
{
    public VmdMotion? IdleClip { get; set; }
    public List<VmdMotion> IdlePerformanceClips { get; } = [];
    public VmdMotion? WalkClip { get; set; }
    public VmdMotion? RunClip { get; set; }
    public VmdMotion? SprintClip { get; set; }
    public VmdMotion? JumpClip { get; set; }
    public VmdMotion? FallClip { get; set; }
    public VmdMotion? SwimIdleClip { get; set; }
    public VmdMotion? SwimMoveClip { get; set; }
    public VmdMotion? MountClip { get; set; }
    public VmdMotion? FlyClip { get; set; }

    public float CrossfadeSeconds { get; set; } = 0.16f;
    public float IdlePerformanceDelay { get; set; } = 6.0f;
    public bool ApplyVmdMorphs { get; set; } = false;
    public AvatarLocomotionState CurrentState { get; private set; } = AvatarLocomotionState.Idle;
    public string ActiveClipName => currentClip != null ? Path.GetFileName(currentClip.FilePath) : "(无)";

    private VmdMotion? currentClip;
    private VmdMotion? previousClip;
    private float currentTime;
    private float previousTime;
    private float blendElapsed;
    private float idleStillSeconds;
    private int idlePerfIndex;
    private bool inIdlePerf;

    public bool HasAnyClip =>
        IdleClip != null || WalkClip != null || RunClip != null || SprintClip != null ||
        JumpClip != null || FallClip != null || SwimIdleClip != null || MountClip != null || FlyClip != null;

    public int LoadedClipCount =>
        (IdleClip != null ? 1 : 0) +
        IdlePerformanceClips.Count +
        (WalkClip != null ? 1 : 0) +
        (RunClip != null ? 1 : 0) +
        (SprintClip != null ? 1 : 0) +
        (JumpClip != null ? 1 : 0) +
        (FallClip != null ? 1 : 0) +
        (SwimIdleClip != null ? 1 : 0) +
        (SwimMoveClip != null ? 1 : 0) +
        (MountClip != null ? 1 : 0) +
        (FlyClip != null ? 1 : 0);

    public int LoadFromCustomSteveDirectory(string directory)
    {
        IdlePerformanceClips.Clear();
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return 0;

        VmdMotion? TryLoad(params string[] names)
        {
            foreach (var name in names)
            {
                string full = Path.Combine(directory, name);
                if (File.Exists(full))
                {
                    try { return VmdMotion.Load(full); }
                    catch { }
                }
            }
            return null;
        }

        IdleClip = TryLoad("stand.vmd", "idle.vmd");
        WalkClip = TryLoad("walk.vmd");
        RunClip = TryLoad("run.vmd");
        SprintClip = TryLoad("sprint.vmd");
        JumpClip = TryLoad("jump.vmd");
        FallClip = TryLoad("fall.vmd");
        SwimIdleClip = TryLoad("swim.vmd");
        SwimMoveClip = TryLoad("swimming.vmd", "swim.vmd");
        MountClip = TryLoad("riding.vmd", "horseRiding.vmd");
        FlyClip = TryLoad("flying.vmd", "fly.vmd");

        foreach (var perfName in new[] { "stand_Idle_1.vmd", "stand_Idle_2.vmd", "stand_Idle_3.vmd" })
        {
            var clip = TryLoad(perfName);
            if (clip != null) IdlePerformanceClips.Add(clip);
        }

        Reset();
        return LoadedClipCount;
    }

    public void Reset()
    {
        CurrentState = AvatarLocomotionState.Idle;
        currentClip = IdleClip;
        previousClip = null;
        currentTime = 0f;
        previousTime = 0f;
        blendElapsed = CrossfadeSeconds;
        idleStillSeconds = 0f;
        inIdlePerf = false;
    }

    public bool Evaluate(float dt, float horizontalSpeed, bool isJumping, MmdPoseSolver solver) =>
        Evaluate(dt, new LocomotionInput(horizontalSpeed, 0f, isJumping, false, false, false), solver);

    public bool Evaluate(float dt, in LocomotionInput input, MmdPoseSolver solver)
    {
        if (!HasAnyClip) return false;

        var nextState = ClassifyState(dt, input);
        var (targetClip, speedScale, loop) = ResolveClip(nextState);
        if (targetClip == null) return false;

        if (targetClip != currentClip)
        {
            previousClip = currentClip;
            previousTime = currentTime;
            currentClip = targetClip;
            currentTime = 0f;
            blendElapsed = 0f;
        }
        CurrentState = nextState;

        currentTime += dt * speedScale;
        previousTime += dt;
        blendElapsed += dt;

        // When an IdlePerformance finishes one full cycle, return cleanly to normal Idle
        if (nextState == AvatarLocomotionState.IdlePerformance &&
            targetClip.DurationSeconds > 0.1f &&
            currentTime >= targetClip.DurationSeconds)
        {
            inIdlePerf = false;
            idleStillSeconds = 0f;
            idlePerfIndex = (idlePerfIndex + 1) % Math.Max(1, IdlePerformanceClips.Count);
        }

        solver.ResetPose();
        solver.EnableIk = true;

        float curFrame = WrapFrame(currentClip, currentTime, loop);
        if (previousClip != null && blendElapsed < CrossfadeSeconds && CrossfadeSeconds > 1e-4f)
        {
            float prevFrame = WrapFrame(previousClip, previousTime, true);
            float alpha = Math.Clamp(blendElapsed / CrossfadeSeconds, 0f, 1f);
            alpha = alpha * alpha * (3f - 2f * alpha);
            solver.ApplyVmd(previousClip, prevFrame, 1f, ApplyVmdMorphs);
            solver.ApplyVmd(currentClip, curFrame, alpha, ApplyVmdMorphs);
        }
        else
        {
            previousClip = null;
            solver.ApplyVmd(currentClip, curFrame, 1f, ApplyVmdMorphs);
        }

        return true;
    }

    private AvatarLocomotionState ClassifyState(float dt, in LocomotionInput input)
    {
        if (input.IsFlying)
        {
            ResetIdleTimer();
            return AvatarLocomotionState.Fly;
        }
        if (input.IsMounted)
        {
            ResetIdleTimer();
            return AvatarLocomotionState.Mount;
        }
        if (input.IsSwimming)
        {
            ResetIdleTimer();
            return input.HorizontalSpeed > 0.35f ? AvatarLocomotionState.SwimMove : AvatarLocomotionState.SwimIdle;
        }
        if (input.IsJumping)
        {
            ResetIdleTimer();
            return input.VerticalSpeed < -1.8f && FallClip != null
                ? AvatarLocomotionState.Fall
                : AvatarLocomotionState.Jump;
        }
        if (input.HorizontalSpeed >= 6.8f)
        {
            ResetIdleTimer();
            return AvatarLocomotionState.Sprint;
        }
        if (input.HorizontalSpeed >= 3.2f)
        {
            ResetIdleTimer();
            return AvatarLocomotionState.Run;
        }
        if (input.HorizontalSpeed >= 0.30f)
        {
            ResetIdleTimer();
            return AvatarLocomotionState.Walk;
        }

        // Standing still: trigger Kinesis-style idle performance after IdlePerformanceDelay
        if (IdlePerformanceClips.Count > 0)
        {
            if (inIdlePerf) return AvatarLocomotionState.IdlePerformance;
            idleStillSeconds += dt;
            if (idleStillSeconds >= IdlePerformanceDelay)
            {
                inIdlePerf = true;
                return AvatarLocomotionState.IdlePerformance;
            }
        }
        return AvatarLocomotionState.Idle;
    }

    private void ResetIdleTimer()
    {
        idleStillSeconds = 0f;
        inIdlePerf = false;
    }

    private (VmdMotion? Clip, float Rate, bool Loop) ResolveClip(AvatarLocomotionState state) => state switch
    {
        AvatarLocomotionState.Fly => (FlyClip ?? MountClip ?? IdleClip, 1.0f, true),
        AvatarLocomotionState.Mount => (MountClip ?? IdleClip, 1.0f, true),
        AvatarLocomotionState.SwimMove => (SwimMoveClip ?? SwimIdleClip ?? WalkClip ?? IdleClip, 1.0f, true),
        AvatarLocomotionState.SwimIdle => (SwimIdleClip ?? IdleClip, 1.0f, true),
        AvatarLocomotionState.Fall => (FallClip ?? JumpClip ?? IdleClip, 1.0f, true),
        AvatarLocomotionState.Jump => (JumpClip ?? FallClip ?? RunClip ?? IdleClip, 1.0f, false),
        AvatarLocomotionState.Sprint => SprintClip != null
            ? (SprintClip, 1.0f, true)
            : (RunClip ?? WalkClip ?? IdleClip, 1.25f, true),
        AvatarLocomotionState.Run => (RunClip ?? WalkClip ?? SprintClip ?? IdleClip, 1.0f, true),
        AvatarLocomotionState.Walk => (WalkClip ?? RunClip ?? IdleClip, 1.0f, true),
        AvatarLocomotionState.IdlePerformance => IdlePerformanceClips.Count > 0
            ? (IdlePerformanceClips[idlePerfIndex % IdlePerformanceClips.Count], 1.0f, false)
            : (IdleClip, 1.0f, true),
        _ => (IdleClip ?? WalkClip ?? RunClip, 1.0f, true),
    };

    private static float WrapFrame(VmdMotion clip, float seconds, bool loop)
    {
        float f = seconds * VmdMotion.Fps;
        if (clip.MaxFrame == 0) return 0f;
        return loop ? f % (clip.MaxFrame + 1) : Math.Min(f, clip.MaxFrame);
    }
}
