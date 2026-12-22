using System.Numerics;

namespace MmdAvatar.Mmd;

/// <summary>
/// Full MMD bone/IK/append-parent/morph solver producing GPU skinning matrices
/// in FFXIV's Right-Handed meter coordinate space.
/// </summary>
public sealed class MmdPoseSolver
{
    public PmxModel Model { get; }

    public Vector3[] LocalTranslation { get; }
    public Quaternion[] LocalRotation { get; }
    public Vector3[] AppendTranslation { get; }
    public Quaternion[] AppendRotation { get; }
    public Quaternion[] IkRotation { get; }
    public Matrix4x4[] GlobalMatrices { get; }
    public Matrix4x4[] SkinningMatrices { get; }

    public float[] MorphWeights { get; }
    public Vector3[] VertexMorphOffsets { get; }
    public Vector4[] MaterialDiffuseOverride { get; }
    public Vector4[] MaterialEdgeOverride { get; }
    public bool VertexMorphsDirty { get; private set; } = true;

    public bool EnableIk { get; set; } = true;
    public bool AutoBlink { get; set; } = true;

    // Eye & head bone indices for eye-anchored camera and weapon snapping
    public int HeadBoneIndex { get; } = -1;
    public int LeftEyeBoneIndex { get; } = -1;
    public int RightEyeBoneIndex { get; } = -1;
    public int RightArmBoneIndex { get; } = -1;
    public int RightElbowBoneIndex { get; } = -1;
    public int RightHandBoneIndex { get; } = -1;
    public int LeftArmBoneIndex { get; } = -1;
    public int LeftElbowBoneIndex { get; } = -1;
    public int LeftHandBoneIndex { get; } = -1;
    public int UpperBodyBoneIndex { get; } = -1;
    public int LowerBodyBoneIndex { get; } = -1;
    public float RestEyeHeight { get; } = 1.45f;

    private readonly int[] beforePhysicsOrder;
    private readonly int[] afterPhysicsOrder;
    private readonly float[] resolvedMorphWeights;
    private readonly Vector3[] boneMorphTranslation;
    private readonly Quaternion[] boneMorphRotation;
    private readonly int blinkMorphIndex = -1;
    private float blinkTimer;
    private float nextBlinkInterval = 3.2f;

    public MmdPoseSolver(PmxModel model)
    {
        Model = model;
        int n = model.Bones.Length;
        LocalTranslation = new Vector3[n];
        LocalRotation = new Quaternion[n];
        AppendTranslation = new Vector3[n];
        AppendRotation = new Quaternion[n];
        IkRotation = new Quaternion[n];
        GlobalMatrices = new Matrix4x4[n];
        SkinningMatrices = new Matrix4x4[n];
        boneMorphTranslation = new Vector3[n];
        boneMorphRotation = new Quaternion[n];

        MorphWeights = new float[model.Morphs.Length];
        resolvedMorphWeights = new float[model.Morphs.Length];
        VertexMorphOffsets = new Vector3[model.Vertices.Length];
        MaterialDiffuseOverride = new Vector4[model.Materials.Length];
        MaterialEdgeOverride = new Vector4[model.Materials.Length];
        for (int i = 0; i < model.Materials.Length; i++)
        {
            MaterialDiffuseOverride[i] = model.Materials[i].Diffuse;
            MaterialEdgeOverride[i] = model.Materials[i].EdgeColor;
        }

        int FindBone(params string[] names)
        {
            foreach (var bn in names)
                if (model.BoneByName.TryGetValue(bn, out int idx)) return idx;
            return -1;
        }

        HeadBoneIndex = FindBone("頭", "head", "Head");
        LeftEyeBoneIndex = FindBone("左目", "left eye", "LeftEye");
        RightEyeBoneIndex = FindBone("右目", "right eye", "RightEye");
        RightArmBoneIndex = FindBone("右腕", "right arm", "RightArm");
        RightElbowBoneIndex = FindBone("右ひじ", "right elbow", "RightElbow");
        RightHandBoneIndex = FindBone("右手首", "right wrist", "RightWrist");
        LeftArmBoneIndex = FindBone("左腕", "left arm", "LeftArm");
        LeftElbowBoneIndex = FindBone("左ひじ", "left elbow", "LeftElbow");
        LeftHandBoneIndex = FindBone("左手首", "left wrist", "LeftWrist");
        UpperBodyBoneIndex = FindBone("上半身2", "上半身", "upper body2", "upper body");
        LowerBodyBoneIndex = FindBone("下半身", "腰", "センター", "lower body");

        if (LeftEyeBoneIndex >= 0 && RightEyeBoneIndex >= 0)
            RestEyeHeight = 0.5f * (model.Bones[LeftEyeBoneIndex].Position.Y + model.Bones[RightEyeBoneIndex].Position.Y);
        else if (HeadBoneIndex >= 0)
            RestEyeHeight = model.Bones[HeadBoneIndex].Position.Y + 0.085f;
        else
            RestEyeHeight = model.BoundsMax.Y * 0.90f;

        // Find standard eye-blink morph if present
        string[] blinkNames = ["まばたき", "Blink", "blink", "ウィンク両", "閉じ目"];
        foreach (var bn in blinkNames)
        {
            if (model.MorphByName.TryGetValue(bn, out int idx))
            {
                blinkMorphIndex = idx;
                break;
            }
        }

        // Partition bones into BeforePhysics and AfterPhysics sorted by (Layer, Index)
        var before = new List<int>(n);
        var after = new List<int>(n);
        for (int i = 0; i < n; i++)
        {
            if (model.Bones[i].PhysicsAfterDeform) after.Add(i);
            else before.Add(i);
        }

        int CompareBones(int a, int b)
        {
            int cmp = model.Bones[a].Layer.CompareTo(model.Bones[b].Layer);
            return cmp != 0 ? cmp : a.CompareTo(b);
        }

        before.Sort(CompareBones);
        after.Sort(CompareBones);
        beforePhysicsOrder = before.ToArray();
        afterPhysicsOrder = after.ToArray();

        ResetPose();
        Solve(0f, null, Matrix4x4.Identity);
    }

    public void ResetPose()
    {
        Array.Clear(LocalTranslation);
        Array.Fill(LocalRotation, Quaternion.Identity);
        Array.Clear(AppendTranslation);
        Array.Fill(AppendRotation, Quaternion.Identity);
        Array.Fill(IkRotation, Quaternion.Identity);
        Array.Clear(MorphWeights);
    }

    public Vector3 GetWorldEyePosition(in Matrix4x4 worldMatrix)
    {
        Vector3 localEye;
        if (LeftEyeBoneIndex >= 0 && RightEyeBoneIndex >= 0)
        {
            localEye = 0.5f * (GlobalMatrices[LeftEyeBoneIndex].Translation + GlobalMatrices[RightEyeBoneIndex].Translation);
        }
        else if (HeadBoneIndex >= 0)
        {
            localEye = Vector3.Transform(new Vector3(0f, 0.085f, 0.055f), GlobalMatrices[HeadBoneIndex]);
        }
        else
        {
            localEye = new Vector3(0f, RestEyeHeight, 0.05f);
        }
        return Vector3.Transform(localEye, worldMatrix);
    }

    public bool TryGetBoneWorldTransform(int boneIndex, in Matrix4x4 worldMatrix, out Vector3 worldPos, out Quaternion worldRot)
    {
        if ((uint)boneIndex >= (uint)GlobalMatrices.Length)
        {
            worldPos = default;
            worldRot = Quaternion.Identity;
            return false;
        }
        var m = GlobalMatrices[boneIndex] * worldMatrix;
        if (Matrix4x4.Decompose(m, out _, out worldRot, out worldPos))
        {
            worldRot = Quaternion.Normalize(worldRot);
            return true;
        }
        worldPos = m.Translation;
        worldRot = Quaternion.Identity;
        return true;
    }

    public void ApplyVmd(VmdMotion vmd, float frame, float blendWeight = 1f, bool applyMorphs = true)
    {
        if (blendWeight <= 0f) return;
        bool replace = blendWeight >= 0.999f;

        foreach (var (boneName, keys) in vmd.BoneTracks)
        {
            if (!Model.BoneByName.TryGetValue(boneName, out int idx)) continue;
            VmdMotion.SampleBone(keys, frame, out var tr, out var rot);
            if (replace)
            {
                LocalTranslation[idx] = tr;
                LocalRotation[idx] = rot;
            }
            else
            {
                LocalTranslation[idx] = Vector3.Lerp(LocalTranslation[idx], tr, blendWeight);
                var q0 = LocalRotation[idx];
                var q1 = Quaternion.Dot(q0, rot) < 0f ? -rot : rot;
                LocalRotation[idx] = Quaternion.Normalize(Quaternion.Slerp(q0, q1, blendWeight));
            }
        }

        if (!applyMorphs) return;

        foreach (var (morphName, keys) in vmd.MorphTracks)
        {
            if (!Model.MorphByName.TryGetValue(morphName, out int idx)) continue;
            float w = VmdMotion.SampleMorph(keys, frame);
            MorphWeights[idx] = replace ? w : MorphWeights[idx] + (w - MorphWeights[idx]) * blendWeight;
        }
    }

    public void Solve(float dt, MmdPhysics? physics, in Matrix4x4 worldTransform)
    {
        UpdateAutoBlink(dt);
        EvaluateMorphs();

        Array.Clear(AppendTranslation);
        Array.Fill(AppendRotation, Quaternion.Identity);
        Array.Fill(IkRotation, Quaternion.Identity);

        // Pass 1: Pre-physics bones (FK + Append Parent + IK)
        EvaluateBonePass(beforePhysicsOrder, solveIk: EnableIk);

        // Pass 2: Secondary physics (hair, skirt, ribbons)
        physics?.Step(dt, worldTransform, this);

        // Pass 3: Post-physics bones
        EvaluateBonePass(afterPhysicsOrder, solveIk: false);

        // Finalize GPU skinning palette: SkinMatrix = Translate(-BindPos) * GlobalMatrix
        FinalizeSkinningMatrices();
    }

    public void FinalizeSkinningMatrices()
    {
        var bones = Model.Bones;
        for (int i = 0; i < bones.Length; i++)
        {
            var invBind = Matrix4x4.CreateTranslation(-bones[i].Position);
            SkinningMatrices[i] = invBind * GlobalMatrices[i];
        }
    }

    /// <summary>
    /// Closed-form 2-bone analytic arm IK (UpperArm -> Elbow -> Wrist) that pulls
    /// the MMD hand onto a target world-space weapon grip point while preserving
    /// natural elbow bend direction and wrist orientation.
    /// </summary>
    public void SolveArmIkWorld(bool isLeft, Vector3 targetWorldPos, in Matrix4x4 worldMatrix, float weight = 1.0f)
    {
        if (weight <= 0.01f) return;
        int upperIdx = isLeft ? LeftArmBoneIndex : RightArmBoneIndex;
        int lowerIdx = isLeft ? LeftElbowBoneIndex : RightElbowBoneIndex;
        int handIdx = isLeft ? LeftHandBoneIndex : RightHandBoneIndex;
        if (upperIdx < 0 || lowerIdx < 0 || handIdx < 0) return;
        if (!Matrix4x4.Invert(worldMatrix, out var invWorld)) return;

        Vector3 targetModel = Vector3.Transform(targetWorldPos, invWorld);
        Vector3 a = GlobalMatrices[upperIdx].Translation;
        Vector3 b = GlobalMatrices[lowerIdx].Translation;
        Vector3 c = GlobalMatrices[handIdx].Translation;

        // Blend target smoothly by weight
        Vector3 goal = Vector3.Lerp(c, targetModel, Math.Clamp(weight, 0f, 1f));

        float l1 = Vector3.Distance(a, b);
        float l2 = Vector3.Distance(b, c);
        if (l1 < 0.02f || l2 < 0.02f) return;

        Vector3 toGoal = goal - a;
        float dist = toGoal.Length();
        if (dist < 1e-4f) return;

        float minDist = MathF.Abs(l1 - l2) + 0.01f;
        float maxDist = (l1 + l2) * 0.995f;
        float clampedDist = Math.Clamp(dist, minDist, maxDist);
        Vector3 dir = toGoal / dist;

        // Preserve existing elbow bend plane (pole vector)
        Vector3 ab = b - a;
        Vector3 ac = c - a;
        Vector3 pole = ab - dir * Vector3.Dot(ab, dir);
        if (pole.LengthSquared() < 1e-5f)
            pole = new Vector3(isLeft ? 0.35f : -0.35f, -0.25f, -0.90f);
        else
            pole = Vector3.Normalize(pole);

        // Law of cosines for exact elbow position
        float cosAlpha = Math.Clamp((l1 * l1 + clampedDist * clampedDist - l2 * l2) / (2f * l1 * clampedDist), -1f, 1f);
        float sinAlpha = MathF.Sqrt(MathF.Max(0f, 1f - cosAlpha * cosAlpha));
        Vector3 bDesired = a + (dir * cosAlpha + pole * sinAlpha) * l1;

        // Preserve original hand model-space rotation so fingers keep gripping naturally
        Quaternion origHandRot = ExtractRotation(GlobalMatrices[handIdx]);

        // Step 1: Rotate upper arm so (b - a) aligns with (bDesired - a)
        ApplyModelSpaceDeltaRotation(upperIdx, ShortestArc(Vector3.Normalize(ab), Vector3.Normalize(bDesired - a)));
        UpdateSubtreeFrom(upperIdx);

        // Step 2: Rotate forearm so (cNow - bNow) aligns with (goal - bNow)
        Vector3 bNow = GlobalMatrices[lowerIdx].Translation;
        Vector3 cNow = GlobalMatrices[handIdx].Translation;
        Vector3 curFore = cNow - bNow;
        Vector3 desFore = goal - bNow;
        if (curFore.LengthSquared() > 1e-6f && desFore.LengthSquared() > 1e-6f)
        {
            ApplyModelSpaceDeltaRotation(lowerIdx, ShortestArc(Vector3.Normalize(curFore), Vector3.Normalize(desFore)));
            UpdateSubtreeFrom(lowerIdx);
        }

        // Step 3: Restore wrist global orientation so fingers still wrap the weapon
        int handParent = Model.Bones[handIdx].ParentIndex;
        Quaternion parentRot = handParent >= 0 ? ExtractRotation(GlobalMatrices[handParent]) : Quaternion.Identity;
        LocalRotation[handIdx] = Quaternion.Normalize(Quaternion.Conjugate(parentRot) * origHandRot);
        UpdateSubtreeFrom(handIdx);
    }

    private void ApplyModelSpaceDeltaRotation(int boneIdx, Quaternion modelDelta)
    {
        Quaternion curGlobal = ExtractRotation(GlobalMatrices[boneIdx]);
        Quaternion newGlobal = Quaternion.Normalize(modelDelta * curGlobal);
        int p = Model.Bones[boneIdx].ParentIndex;
        Quaternion parentGlobal = p >= 0 ? ExtractRotation(GlobalMatrices[p]) : Quaternion.Identity;
        LocalRotation[boneIdx] = Quaternion.Normalize(Quaternion.Conjugate(parentGlobal) * newGlobal);
    }

    private void UpdateSubtreeFrom(int rootBone)
    {
        var bones = Model.Bones;
        UpdateBoneGlobal(rootBone);
        // Update descendants (PMX children generally have higher indices; scan forward safely)
        for (int i = rootBone + 1; i < bones.Length; i++)
        {
            int p = bones[i].ParentIndex;
            while (p >= rootBone)
            {
                if (p == rootBone)
                {
                    UpdateBoneGlobal(i);
                    break;
                }
                p = bones[p].ParentIndex;
            }
        }
    }

    private static Quaternion ExtractRotation(in Matrix4x4 m)
    {
        var q = Quaternion.CreateFromRotationMatrix(m);
        return q.LengthSquared() > 1e-6f ? Quaternion.Normalize(q) : Quaternion.Identity;
    }

    private static Quaternion ShortestArc(Vector3 from, Vector3 to)
    {
        float dot = Math.Clamp(Vector3.Dot(from, to), -1f, 1f);
        if (dot > 0.99999f) return Quaternion.Identity;
        if (dot < -0.99999f)
        {
            var ortho = MathF.Abs(from.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(from, ortho)), MathF.PI);
        }
        var cross = Vector3.Cross(from, to);
        return Quaternion.Normalize(new Quaternion(cross.X, cross.Y, cross.Z, 1f + dot));
    }

    public void ClearVertexMorphDirty() => VertexMorphsDirty = false;

    private void UpdateAutoBlink(float dt)
    {
        if (!AutoBlink || blinkMorphIndex < 0 || dt <= 0f) return;
        // Respect explicit morph weight if VMD already drives it
        if (MorphWeights[blinkMorphIndex] > 0.01f) return;

        blinkTimer += dt;
        const float blinkDuration = 0.16f;
        if (blinkTimer >= nextBlinkInterval)
        {
            float t = (blinkTimer - nextBlinkInterval) / blinkDuration;
            if (t >= 1f)
            {
                blinkTimer = 0f;
                // Deterministic slight variation 2.6s..4.8s
                nextBlinkInterval = 2.6f + ((int)(nextBlinkInterval * 137.5f) % 22) * 0.1f;
            }
            else
            {
                float blink = t < 0.5f ? t * 2f : (1f - t) * 2f;
                MorphWeights[blinkMorphIndex] = blink * blink;
            }
        }
    }

    private void EvaluateMorphs()
    {
        // Reset material overrides to PMX base values
        for (int i = 0; i < Model.Materials.Length; i++)
        {
            MaterialDiffuseOverride[i] = Model.Materials[i].Diffuse;
            MaterialEdgeOverride[i] = Model.Materials[i].EdgeColor;
        }

        var morphs = Model.Morphs;
        if (morphs.Length == 0)
        {
            Array.Clear(boneMorphTranslation);
            Array.Fill(boneMorphRotation, Quaternion.Identity);
            return;
        }

        Array.Clear(resolvedMorphWeights);
        for (int i = 0; i < morphs.Length; i++)
        {
            float w = MorphWeights[i];
            if (MathF.Abs(w) < 1e-5f) continue;
            AccumulateMorphWeight(i, w, 0);
        }

        Array.Clear(boneMorphTranslation);
        Array.Fill(boneMorphRotation, Quaternion.Identity);

        bool anyVertexMorph = false;
        for (int i = 0; i < morphs.Length; i++)
        {
            float w = resolvedMorphWeights[i];
            if (MathF.Abs(w) < 1e-5f) continue;
            var m = morphs[i];
            if (m.Type == PmxMorphType.Vertex && m.VertexOffsets.Length > 0)
            {
                anyVertexMorph = true;
            }
            else if (m.Type == PmxMorphType.Bone)
            {
                foreach (ref readonly var bo in m.BoneOffsets.AsSpan())
                {
                    if ((uint)bo.BoneIndex >= (uint)Model.Bones.Length) continue;
                    boneMorphTranslation[bo.BoneIndex] += bo.Translation * w;
                    var q = Quaternion.Slerp(Quaternion.Identity, bo.Rotation, Math.Clamp(w, 0f, 1f));
                    boneMorphRotation[bo.BoneIndex] = Quaternion.Normalize(boneMorphRotation[bo.BoneIndex] * q);
                }
            }
            else if (m.Type == PmxMorphType.Material)
            {
                foreach (ref readonly var mo in m.MaterialOffsets.AsSpan())
                {
                    int start = mo.MaterialIndex < 0 ? 0 : mo.MaterialIndex;
                    int end = mo.MaterialIndex < 0 ? Model.Materials.Length - 1 : mo.MaterialIndex;
                    for (int mi = start; mi <= end; mi++)
                    {
                        if ((uint)mi >= (uint)MaterialDiffuseOverride.Length) continue;
                        if (mo.Operation == 0) // Multiply
                        {
                            var mulD = Vector4.Lerp(Vector4.One, mo.Diffuse, w);
                            var mulT = Vector4.Lerp(Vector4.One, mo.TextureTint, w);
                            MaterialDiffuseOverride[mi] *= mulD * mulT;
                            MaterialEdgeOverride[mi] *= Vector4.Lerp(Vector4.One, mo.EdgeColor, w);
                        }
                        else // Add
                        {
                            MaterialDiffuseOverride[mi] += mo.Diffuse * w;
                            MaterialEdgeOverride[mi] += mo.EdgeColor * w;
                        }
                    }
                }
            }
        }

        Array.Clear(VertexMorphOffsets);
        if (anyVertexMorph)
        {
            for (int i = 0; i < morphs.Length; i++)
            {
                float w = resolvedMorphWeights[i];
                if (MathF.Abs(w) < 1e-5f || morphs[i].Type != PmxMorphType.Vertex) continue;
                foreach (ref readonly var vo in morphs[i].VertexOffsets.AsSpan())
                {
                    if ((uint)vo.VertexIndex < (uint)VertexMorphOffsets.Length)
                        VertexMorphOffsets[vo.VertexIndex] += vo.Offset * w;
                }
            }
        }
        VertexMorphsDirty = true;
    }

    private void AccumulateMorphWeight(int index, float weight, int depth)
    {
        if (depth > 4 || (uint)index >= (uint)Model.Morphs.Length) return;
        var m = Model.Morphs[index];
        if (m.Type == PmxMorphType.Group)
        {
            foreach (ref readonly var g in m.GroupOffsets.AsSpan())
                AccumulateMorphWeight(g.MorphIndex, weight * g.Weight, depth + 1);
        }
        else
        {
            resolvedMorphWeights[index] += weight;
        }
    }

    private void EvaluateBonePass(int[] order, bool solveIk)
    {
        var bones = Model.Bones;
        for (int k = 0; k < order.Length; k++)
        {
            int i = order[k];
            UpdateBoneGlobal(i);

            var bone = bones[i];
            if (solveIk && bone.IsIk && bone.IkLinks.Length > 0 && (uint)bone.IkTargetIndex < (uint)bones.Length)
            {
                SolveCcdIk(bone);
            }
        }
    }

    public void UpdateBoneGlobal(int i)
    {
        var bones = Model.Bones;
        var bone = bones[i];

        // Compute Append Parent (付与亲)
        if ((bone.InheritRotation || bone.InheritTranslation) && (uint)bone.GrantParentIndex < (uint)bones.Length)
        {
            int gp = bone.GrantParentIndex;
            float gw = bone.GrantWeight;
            if (bone.InheritRotation)
            {
                var qSrc = Quaternion.Normalize(IkRotation[gp] * LocalRotation[gp] * boneMorphRotation[gp] * AppendRotation[gp]);
                AppendRotation[i] = ScaleRotation(qSrc, gw);
            }
            if (bone.InheritTranslation)
            {
                AppendTranslation[i] = (LocalTranslation[gp] + boneMorphTranslation[gp] + AppendTranslation[gp]) * gw;
            }
        }

        Vector3 restOffset = bone.ParentIndex >= 0 && bone.ParentIndex < bones.Length
            ? bone.Position - bones[bone.ParentIndex].Position
            : bone.Position;

        var totalTrans = restOffset + LocalTranslation[i] + boneMorphTranslation[i] + AppendTranslation[i];
        var totalRot = Quaternion.Normalize(IkRotation[i] * LocalRotation[i] * boneMorphRotation[i] * AppendRotation[i]);

        var localMat = Matrix4x4.CreateFromQuaternion(totalRot) * Matrix4x4.CreateTranslation(totalTrans);
        GlobalMatrices[i] = bone.ParentIndex >= 0 && bone.ParentIndex < bones.Length
            ? localMat * GlobalMatrices[bone.ParentIndex]
            : localMat;
    }

    private void SolveCcdIk(PmxBone ikBone)
    {
        var bones = Model.Bones;
        int targetIdx = ikBone.IkTargetIndex;
        Vector3 goalPos = GlobalMatrices[ikBone.Index].Translation;
        int loops = Math.Clamp(ikBone.IkLoopCount, 1, 64);
        float maxAngle = MathF.Max(0.01f, ikBone.IkLimitRadian);

        // Build update chain from each link down to effector
        for (int iter = 0; iter < loops; iter++)
        {
            Vector3 effNow = GlobalMatrices[targetIdx].Translation;
            if (Vector3.DistanceSquared(effNow, goalPos) < 1e-7f)
                break;

            for (int l = 0; l < ikBone.IkLinks.Length; l++)
            {
                ref readonly var link = ref ikBone.IkLinks[l];
                int bi = link.BoneIndex;
                if ((uint)bi >= (uint)bones.Length) continue;

                Vector3 effPos = GlobalMatrices[targetIdx].Translation;
                if (Vector3.DistanceSquared(effPos, goalPos) < 1e-7f)
                    return;

                if (!Matrix4x4.Invert(GlobalMatrices[bi], out var invLink))
                    continue;

                Vector3 localEff = Vector3.Transform(effPos, invLink);
                Vector3 localGoal = Vector3.Transform(goalPos, invLink);

                float lenE = localEff.Length();
                float lenG = localGoal.Length();
                if (lenE < 1e-5f || lenG < 1e-5f) continue;

                Vector3 dirE = localEff / lenE;
                Vector3 dirG = localGoal / lenG;
                float dot = Math.Clamp(Vector3.Dot(dirE, dirG), -1f, 1f);
                if (dot > 0.99999f) continue;

                float angle = MathF.Min(MathF.Acos(dot), maxAngle);
                Vector3 axis = Vector3.Cross(dirE, dirG);
                float axisLen = axis.Length();
                if (axisLen < 1e-5f) continue;
                axis /= axisLen;

                // Apply delta in link bone's local space
                var delta = Quaternion.CreateFromAxisAngle(axis, angle);
                var nextIk = Quaternion.Normalize(IkRotation[bi] * delta);

                if (link.HasLimit)
                {
                    // Combine with local rotation, clamp Euler XYZ, then back-solve IkRotation
                    var combined = Quaternion.Normalize(nextIk * LocalRotation[bi]);
                    var euler = ToEulerXyz(combined);
                    euler = Vector3.Clamp(euler, link.LimitMin, link.LimitMax);
                    var clamped = FromEulerXyz(euler);
                    nextIk = Quaternion.Normalize(clamped * Quaternion.Conjugate(LocalRotation[bi]));
                }

                IkRotation[bi] = nextIk;

                // Refresh globals along chain from link down to effector
                UpdateBoneGlobal(bi);
                for (int r = l - 1; r >= 0; r--)
                {
                    int childIdx = ikBone.IkLinks[r].BoneIndex;
                    if ((uint)childIdx < (uint)bones.Length)
                        UpdateBoneGlobal(childIdx);
                }
                UpdateBoneGlobal(targetIdx);
            }
        }
    }

    private static Quaternion ScaleRotation(Quaternion q, float weight)
    {
        if (MathF.Abs(weight) < 1e-5f) return Quaternion.Identity;
        if (q.W < 0f) q = -q;
        if (weight < 0f)
        {
            q = Quaternion.Conjugate(q);
            weight = -weight;
        }
        if (weight <= 1f)
            return Quaternion.Normalize(Quaternion.Slerp(Quaternion.Identity, q, weight));

        // Extrapolate via axis-angle for weight > 1
        var v = new Vector3(q.X, q.Y, q.Z);
        float sinHalf = v.Length();
        if (sinHalf < 1e-6f) return Quaternion.Identity;
        float halfAngle = MathF.Atan2(sinHalf, q.W) * weight;
        return Quaternion.CreateFromAxisAngle(v / sinHalf, halfAngle * 2f);
    }

    public static Vector3 ToEulerXyz(Quaternion q)
    {
        // Standard intrinsic X-Y-Z (or extrinsic Z-Y-X) extraction for hinge-limited MMD joints
        var m = Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(q));
        float sy = Math.Clamp(-m.M13, -1f, 1f);
        float y = MathF.Asin(sy);
        float x, z;
        if (MathF.Abs(sy) < 0.9999f)
        {
            x = MathF.Atan2(m.M23, m.M33);
            z = MathF.Atan2(m.M12, m.M11);
        }
        else
        {
            x = MathF.Atan2(-m.M32, m.M22);
            z = 0f;
        }
        return new Vector3(x, y, z);
    }

    public static Quaternion FromEulerXyz(Vector3 e)
    {
        var qx = Quaternion.CreateFromAxisAngle(Vector3.UnitX, e.X);
        var qy = Quaternion.CreateFromAxisAngle(Vector3.UnitY, e.Y);
        var qz = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, e.Z);
        return Quaternion.Normalize(qz * qy * qx);
    }
}
