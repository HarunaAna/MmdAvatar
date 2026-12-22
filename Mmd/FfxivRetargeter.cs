using System.Numerics;

namespace MmdAvatar.Mmd;

/// <summary>
/// Snapshot of the local FFXIV character's Havok skeleton captured safely on the game thread.
/// </summary>
public sealed class FfxivSkeletonSnapshot
{
    public nint RigIdentity;
    public int BoneCount;
    public string?[] BoneNames = [];
    public short[] ParentIndices = [];
    public Quaternion[] BindModelRotations = [];
    public Vector3[] BindModelPositions = [];
    public Quaternion[] LiveModelRotations = [];
    public Vector3[] LiveModelPositions = [];
    public Dictionary<string, int> BoneIndexByName { get; } = new(StringComparer.Ordinal);
    public bool Valid;
}

/// <summary>
/// Runtime retargeter that drives any standard MMD PMX skeleton from FFXIV's live
/// hkaPose using model-space bind-to-live rotation deltas + automatic rest-pose
/// alignment (A-pose vs T-pose compensation). Works across all FFXIV races.
/// </summary>
public sealed class FfxivRetargeter
{
    private readonly record struct BoneMapSpec(
        string FfxivBone,
        string? FfxivChildForRestDir,
        string[] MmdCandidates,
        string? MmdChildForRestDir,
        bool ApplyTranslation = false);

    private static readonly BoneMapSpec[] MappingSpecs =
    [
        // Pelvis / Center
        new("n_hara", null, ["センター", "腰", "グルーブ", "center"], null, ApplyTranslation: true),
        new("j_kosi", null, ["下半身", "lower body"], null),

        // Spine & Head
        new("j_sebo_a", null, ["上半身", "upper body"], null),
        new("j_sebo_b", null, ["上半身2", "upper body2"], null),
        new("j_sebo_c", null, ["上半身3", "upper body3"], null),
        new("j_kubi", null, ["首", "neck"], null),
        new("j_kao", null, ["頭", "head"], null),

        // Left Arm (with rest-pose direction alignment for A-pose <-> T-pose!)
        new("j_sako_l", "j_ude_a_l", ["左肩", "left shoulder"], "左腕"),
        new("j_ude_a_l", "j_ude_b_l", ["左腕", "left arm"], "左ひじ"),
        new("j_ude_b_l", "j_te_l", ["左ひじ", "left elbow"], "左手首"),
        new("j_te_l", "j_naka_a_l", ["左手首", "left wrist"], "左中指１"),

        // Right Arm
        new("j_sako_r", "j_ude_a_r", ["右肩", "right shoulder"], "右腕"),
        new("j_ude_a_r", "j_ude_b_r", ["右腕", "right arm"], "右ひじ"),
        new("j_ude_b_r", "j_te_r", ["右ひじ", "right elbow"], "右手首"),
        new("j_te_r", "j_naka_a_r", ["右手首", "right wrist"], "右中指１"),

        // Left Leg (FK driven — IK is disabled during live retarget so FFXIV legs drive directly!)
        new("j_asi_a_l", "j_asi_b_l", ["左足", "left leg"], "左ひざ"),
        new("j_asi_c_l", "j_asi_d_l", ["左ひざ", "left knee"], "左足首"),
        new("j_asi_d_l", "j_asi_e_l", ["左足首", "left ankle"], "左つま先"),

        // Right Leg
        new("j_asi_a_r", "j_asi_b_r", ["右足", "right leg"], "右ひざ"),
        new("j_asi_c_r", "j_asi_d_r", ["右ひざ", "right knee"], "右足首"),
        new("j_asi_d_r", "j_asi_e_r", ["右足首", "right ankle"], "右つま先"),

        // Left Fingers
        new("j_oya_a_l", null, ["左親指１", "left thumb1"], null),
        new("j_oya_b_l", null, ["左親指２", "left thumb2"], null),
        new("j_hito_a_l", null, ["左人指１", "left index1"], null),
        new("j_hito_b_l", null, ["左人指２", "left index2"], null),
        new("j_naka_a_l", null, ["左中指１", "left middle1"], null),
        new("j_naka_b_l", null, ["左中指２", "left middle2"], null),
        new("j_kusu_a_l", null, ["左薬指１", "left ring1"], null),
        new("j_kusu_b_l", null, ["左薬指２", "left ring2"], null),
        new("j_ko_a_l", null, ["左小指１", "left pinky1"], null),
        new("j_ko_b_l", null, ["左小指２", "left pinky2"], null),

        // Right Fingers
        new("j_oya_a_r", null, ["右親指１", "right thumb1"], null),
        new("j_oya_b_r", null, ["右親指２", "right thumb2"], null),
        new("j_hito_a_r", null, ["右人指１", "right index1"], null),
        new("j_hito_b_r", null, ["右人指２", "right index2"], null),
        new("j_naka_a_r", null, ["右中指１", "right middle1"], null),
        new("j_naka_b_r", null, ["右中指２", "right middle2"], null),
        new("j_kusu_a_r", null, ["右薬指１", "right ring1"], null),
        new("j_kusu_b_r", null, ["右薬指２", "right ring2"], null),
        new("j_ko_a_r", null, ["右小指１", "right pinky1"], null),
        new("j_ko_b_r", null, ["右小指２", "right pinky2"], null),
    ];

    private struct BoundEntry
    {
        public int FfxivIndex;
        public int MmdIndex;
        public int MmdParentMappedIndex; // index in boundEntries or -1
        public Quaternion RestAlign;     // aligns MMD bind limb direction -> FFXIV bind limb direction
        public bool ApplyTranslation;
    }

    private readonly PmxModel model;
    private BoundEntry[] boundEntries = [];
    private nint boundRigIdentity;
    private float heightRatio = 1f;
    private int ffHaraIndex = -1;
    private int mmdCenterIndex = -1;
    private readonly Quaternion[] targetGlobalRot;

    public int MappedBoneCount => boundEntries.Length;
    public float PelvisTranslationScale { get; set; } = 1.0f;

    public FfxivRetargeter(PmxModel model)
    {
        this.model = model;
        targetGlobalRot = new Quaternion[model.Bones.Length];
    }

    public void Apply(FfxivSkeletonSnapshot snap, MmdPoseSolver solver)
    {
        if (!snap.Valid || snap.BoneCount <= 0) return;
        if (boundRigIdentity != snap.RigIdentity || boundEntries.Length == 0)
            RebuildBinding(snap);

        Array.Fill(targetGlobalRot, Quaternion.Identity);

        // Compute target model-space global rotations for mapped MMD bones
        for (int i = 0; i < boundEntries.Length; i++)
        {
            ref readonly var e = ref boundEntries[i];
            if ((uint)e.FfxivIndex >= (uint)snap.BoneCount) continue;

            // Model-space delta rotation from FFXIV bind pose to live pose:
            // v_live = Transform(v_bind, R_live * conj(R_bind))
            var deltaModel = Quaternion.Normalize(
                snap.LiveModelRotations[e.FfxivIndex] * Quaternion.Conjugate(snap.BindModelRotations[e.FfxivIndex]));

            var desiredGlobal = Quaternion.Normalize(deltaModel * e.RestAlign);
            targetGlobalRot[e.MmdIndex] = desiredGlobal;
        }

        // Convert desired model-space rotations to MMD parent-local rotations (top-down order)
        for (int i = 0; i < boundEntries.Length; i++)
        {
            ref readonly var e = ref boundEntries[i];
            var desiredGlobal = targetGlobalRot[e.MmdIndex];

            // Walk up MMD parents to find nearest mapped ancestor rotation
            Quaternion parentGlobal = Quaternion.Identity;
            int p = model.Bones[e.MmdIndex].ParentIndex;
            while (p >= 0 && p < model.Bones.Length)
            {
                if (targetGlobalRot[p] != Quaternion.Identity)
                {
                    parentGlobal = targetGlobalRot[p];
                    break;
                }
                p = model.Bones[p].ParentIndex;
            }

            solver.LocalRotation[e.MmdIndex] = Quaternion.Normalize(
                Quaternion.Conjugate(parentGlobal) * desiredGlobal);

            if (e.ApplyTranslation && ffHaraIndex >= 0 && ffHaraIndex < snap.BoneCount)
            {
                var ffDelta = snap.LiveModelPositions[ffHaraIndex] - snap.BindModelPositions[ffHaraIndex];
                solver.LocalTranslation[e.MmdIndex] = ffDelta * (heightRatio * PelvisTranslationScale);
            }
        }
    }

    private void RebuildBinding(FfxivSkeletonSnapshot snap)
    {
        boundRigIdentity = snap.RigIdentity;
        var list = new List<BoundEntry>(MappingSpecs.Length);
        var usedMmd = new HashSet<int>();

        foreach (var spec in MappingSpecs)
        {
            if (!snap.BoneIndexByName.TryGetValue(spec.FfxivBone, out int ffIdx))
                continue;

            int mmdIdx = -1;
            foreach (var cand in spec.MmdCandidates)
            {
                if (model.BoneByName.TryGetValue(cand, out int found))
                {
                    mmdIdx = found;
                    break;
                }
            }
            if (mmdIdx < 0 || !usedMmd.Add(mmdIdx)) continue;

            // Compute automatic A-pose / T-pose rest alignment for limbs
            Quaternion restAlign = Quaternion.Identity;
            if (spec.FfxivChildForRestDir != null && spec.MmdChildForRestDir != null &&
                snap.BoneIndexByName.TryGetValue(spec.FfxivChildForRestDir, out int ffChild) &&
                model.BoneByName.TryGetValue(spec.MmdChildForRestDir, out int mmdChild))
            {
                var ffDir = snap.BindModelPositions[ffChild] - snap.BindModelPositions[ffIdx];
                var mmdDir = model.Bones[mmdChild].Position - model.Bones[mmdIdx].Position;
                if (ffDir.LengthSquared() > 1e-5f && mmdDir.LengthSquared() > 1e-5f)
                {
                    restAlign = ShortestArc(Vector3.Normalize(mmdDir), Vector3.Normalize(ffDir));
                }
            }

            if (spec.ApplyTranslation)
            {
                ffHaraIndex = ffIdx;
                mmdCenterIndex = mmdIdx;
            }

            list.Add(new BoundEntry
            {
                FfxivIndex = ffIdx,
                MmdIndex = mmdIdx,
                MmdParentMappedIndex = -1,
                RestAlign = restAlign,
                ApplyTranslation = spec.ApplyTranslation,
            });
        }

        // Sort top-down by MMD bone index so parents always resolve before children
        list.Sort((a, b) => a.MmdIndex.CompareTo(b.MmdIndex));
        boundEntries = list.ToArray();

        // Compute pelvis height scale ratio between MMD and player's FFXIV body
        float ffHipY = ffHaraIndex >= 0 ? MathF.Max(0.2f, snap.BindModelPositions[ffHaraIndex].Y) : 0.95f;
        float mmdHipY = mmdCenterIndex >= 0 ? MathF.Max(0.2f, model.Bones[mmdCenterIndex].Position.Y) : 0.80f;
        heightRatio = Math.Clamp(mmdHipY / ffHipY, 0.4f, 2.5f);
    }

    private static Quaternion ShortestArc(Vector3 from, Vector3 to)
    {
        float dot = Math.Clamp(Vector3.Dot(from, to), -1f, 1f);
        if (dot > 0.99999f) return Quaternion.Identity;
        if (dot < -0.99999f)
        {
            var axis = MathF.Abs(from.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(from, axis)), MathF.PI);
        }
        var cross = Vector3.Cross(from, to);
        return Quaternion.Normalize(new Quaternion(cross.X, cross.Y, cross.Z, 1f + dot));
    }
}
