using System.Numerics;

namespace MmdAvatar.Mmd;

/// <summary>
/// Lightweight, deterministic Verlet/Spring secondary-motion physics solver
/// constructed directly from PMX RigidBodies and Joints. Simulates hair, ribbons,
/// sleeves, and skirt sway with world-space movement inertia and body collision
/// spheres without requiring any external native C++ physics binaries.
/// </summary>
public sealed class MmdPhysics
{
    private struct DynamicNode
    {
        public int BoneIndex;
        public int ParentBoneIndex;
        public Vector3 RestLocalTip;
        public float BoneLength;
        public float Stiffness;
        public float Damping;
        public float GravityScale;
        public float MaxAngleRad;
        public float Radius;
        public Vector3 PrevWorldTip;
        public Vector3 CurrWorldTip;
        public bool Initialized;
    }

    private struct KinematicCollider
    {
        public int BoneIndex;
        public Vector3 LocalOffset;
        public float Radius;
    }

    private readonly DynamicNode[] nodes;
    private readonly KinematicCollider[] colliders;

    public bool Enabled { get; set; } = true;
    public float StiffnessMultiplier { get; set; } = 1.0f;
    public float GravityStrength { get; set; } = 9.8f;
    public float DragMultiplier { get; set; } = 1.0f;
    public int DynamicBoneCount => nodes.Length;
    public int ColliderCount => colliders.Length;

    public MmdPhysics(PmxModel model)
    {
        var dynList = new List<DynamicNode>();
        var colList = new List<KinematicCollider>();
        var usedBones = new HashSet<int>();

        // Map joints to estimate spring stiffness & max swing angle per rigid body
        var bodySpring = new Dictionary<int, (float Stiffness, float MaxAngle)>();
        foreach (var j in model.Joints)
        {
            if ((uint)j.RigidBodyB >= (uint)model.RigidBodies.Length) continue;
            float rotSpan = MathF.Max(
                MathF.Max(MathF.Abs(j.RotationUpperLimit.X - j.RotationLowerLimit.X),
                          MathF.Abs(j.RotationUpperLimit.Y - j.RotationLowerLimit.Y)),
                MathF.Abs(j.RotationUpperLimit.Z - j.RotationLowerLimit.Z));
            float maxAngle = rotSpan > 0.02f ? Math.Clamp(rotSpan * 0.5f, 0.15f, 1.25f) : 0.65f;
            float sp = (j.RotationSpring.X + j.RotationSpring.Y + j.RotationSpring.Z) / 3f;
            float normStiff = Math.Clamp(0.08f + sp * 0.004f, 0.06f, 0.55f);
            bodySpring[j.RigidBodyB] = (normStiff, maxAngle);
        }

        // Collect child bone lookup to find realistic bone tip directions
        var firstChild = new Dictionary<int, int>();
        for (int i = 0; i < model.Bones.Length; i++)
        {
            int p = model.Bones[i].ParentIndex;
            if (p >= 0 && !firstChild.ContainsKey(p))
                firstChild[p] = i;
        }

        for (int i = 0; i < model.RigidBodies.Length; i++)
        {
            var rb = model.RigidBodies[i];
            if ((uint)rb.BoneIndex >= (uint)model.Bones.Length) continue;
            var bone = model.Bones[rb.BoneIndex];

            if (rb.Mode == PmxRigidBodyMode.FollowBone)
            {
                // Approximate kinematic body rigid bodies as collision spheres
                float rad = rb.Shape switch
                {
                    0 => rb.Size.X,
                    1 => MathF.Min(rb.Size.X, MathF.Min(rb.Size.Y, rb.Size.Z)) * 0.85f,
                    _ => rb.Size.X,
                };
                if (rad > 0.015f && rad < 0.45f)
                {
                    colList.Add(new KinematicCollider
                    {
                        BoneIndex = rb.BoneIndex,
                        LocalOffset = rb.Position - bone.Position,
                        Radius = rad,
                    });
                }
                continue;
            }

            if (!usedBones.Add(rb.BoneIndex)) continue;

            Vector3 tipOffset;
            if (bone.TailBoneIndex >= 0 && bone.TailBoneIndex < model.Bones.Length)
                tipOffset = model.Bones[bone.TailBoneIndex].Position - bone.Position;
            else if (bone.TailOffset.LengthSquared() > 1e-5f)
                tipOffset = bone.TailOffset;
            else if (firstChild.TryGetValue(rb.BoneIndex, out int childIdx))
                tipOffset = model.Bones[childIdx].Position - bone.Position;
            else
                tipOffset = (rb.Position - bone.Position) * 2f;

            float len = tipOffset.Length();
            if (len < 0.015f)
            {
                tipOffset = new Vector3(0, -0.08f, 0);
                len = 0.08f;
            }

            var (stiff, maxAng) = bodySpring.TryGetValue(i, out var js) ? js : (0.16f, 0.7f);
            float damp = Math.Clamp(0.08f + rb.LinearDamping * 0.45f, 0.06f, 0.65f);

            dynList.Add(new DynamicNode
            {
                BoneIndex = rb.BoneIndex,
                ParentBoneIndex = bone.ParentIndex,
                RestLocalTip = tipOffset,
                BoneLength = len,
                Stiffness = stiff,
                Damping = damp,
                GravityScale = rb.Mode == PmxRigidBodyMode.PhysicsWithBonePosition ? 0.65f : 1.0f,
                MaxAngleRad = maxAng,
                Radius = Math.Clamp(rb.Size.X, 0.01f, 0.08f),
            });
        }

        // Order dynamic nodes top-down (parent before child) so chains solve cleanly
        dynList.Sort((a, b) => a.BoneIndex.CompareTo(b.BoneIndex));
        nodes = dynList.ToArray();
        colliders = colList.ToArray();
    }

    public void Reset()
    {
        for (int i = 0; i < nodes.Length; i++)
            nodes[i].Initialized = false;
    }

    public void Step(float dt, in Matrix4x4 worldTransform, MmdPoseSolver solver)
    {
        if (!Enabled || nodes.Length == 0 || dt <= 0f) return;
        float stepDt = Math.Clamp(dt, 1f / 240f, 1f / 25f);
        float dtSq = stepDt * stepDt;

        // Precompute world-space collider spheres
        Span<Vector4> spheres = colliders.Length <= 256
            ? stackalloc Vector4[colliders.Length]
            : new Vector4[colliders.Length];

        for (int c = 0; c < colliders.Length; c++)
        {
            ref readonly var col = ref colliders[c];
            var boneWorld = solver.GlobalMatrices[col.BoneIndex] * worldTransform;
            var center = Vector3.Transform(col.LocalOffset, boneWorld);
            spheres[c] = new Vector4(center, col.Radius);
        }

        Vector3 gravity = new(0f, -GravityStrength, 0f);
        float stiffScale = Math.Clamp(StiffnessMultiplier, 0.1f, 3.0f);
        float dragScale = Math.Clamp(DragMultiplier, 0.2f, 2.5f);

        for (int i = 0; i < nodes.Length; i++)
        {
            ref var node = ref nodes[i];
            int bi = node.BoneIndex;
            int pi = node.ParentBoneIndex;

            // Compute bone root world matrix using current parent
            Matrix4x4 parentWorld = pi >= 0 && pi < solver.GlobalMatrices.Length
                ? solver.GlobalMatrices[pi] * worldTransform
                : worldTransform;

            Vector3 restOffset = pi >= 0 && pi < solver.Model.Bones.Length
                ? solver.Model.Bones[bi].Position - solver.Model.Bones[pi].Position
                : solver.Model.Bones[bi].Position;

            Vector3 boneRootWorld = Vector3.Transform(restOffset, parentWorld);
            Vector3 restDirWorld = Vector3.TransformNormal(node.RestLocalTip, parentWorld);
            float restDirLen = restDirWorld.Length();
            if (restDirLen < 1e-5f) continue;
            Vector3 restDirUnit = restDirWorld / restDirLen;
            Vector3 restTipWorld = boneRootWorld + restDirUnit * node.BoneLength;

            if (!node.Initialized || Vector3.DistanceSquared(node.CurrWorldTip, restTipWorld) > 4.0f)
            {
                // Snap cleanly on init or teleport
                node.PrevWorldTip = restTipWorld;
                node.CurrWorldTip = restTipWorld;
                node.Initialized = true;
                continue;
            }

            // Verlet integration with damping, gravity, and spring restoration
            float drag = Math.Clamp(node.Damping * dragScale, 0.04f, 0.85f);
            Vector3 velocity = (node.CurrWorldTip - node.PrevWorldTip) * (1f - drag);
            // Clamp extreme teleport spikes
            float maxVel = 0.35f;
            if (velocity.LengthSquared() > maxVel * maxVel)
                velocity = Vector3.Normalize(velocity) * maxVel;

            node.PrevWorldTip = node.CurrWorldTip;
            Vector3 nextTip = node.CurrWorldTip + velocity + gravity * (node.GravityScale * dtSq);

            // Spring pull toward rest tip
            float springAlpha = 1f - MathF.Exp(-node.Stiffness * stiffScale * 28f * stepDt);
            nextTip = Vector3.Lerp(nextTip, restTipWorld, springAlpha);

            // Push out of kinematic body colliders
            for (int c = 0; c < spheres.Length; c++)
            {
                var sp = spheres[c];
                var center = new Vector3(sp.X, sp.Y, sp.Z);
                float minDist = sp.W + node.Radius;
                var diff = nextTip - center;
                float distSq = diff.LengthSquared();
                if (distSq < minDist * minDist && distSq > 1e-8f)
                {
                    nextTip = center + (diff / MathF.Sqrt(distSq)) * minDist;
                }
            }

            // Constrain bone length
            Vector3 dir = nextTip - boneRootWorld;
            float dirLen = dir.Length();
            if (dirLen < 1e-5f)
                dir = restDirUnit;
            else
                dir /= dirLen;

            // Clamp maximum angular swing relative to rest direction
            float cosAng = Math.Clamp(Vector3.Dot(restDirUnit, dir), -1f, 1f);
            float ang = MathF.Acos(cosAng);
            if (ang > node.MaxAngleRad)
            {
                Vector3 axis = Vector3.Cross(restDirUnit, dir);
                if (axis.LengthSquared() > 1e-8f)
                {
                    var qClamped = Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), node.MaxAngleRad);
                    dir = Vector3.Normalize(Vector3.Transform(restDirUnit, qClamped));
                }
            }

            node.CurrWorldTip = boneRootWorld + dir * node.BoneLength;

            // Convert world-space swing back to parent-local rotation on the bone
            if (Matrix4x4.Invert(parentWorld, out var invParent))
            {
                Vector3 localRest = Vector3.Normalize(node.RestLocalTip);
                Vector3 localActual = Vector3.Normalize(Vector3.TransformNormal(dir, invParent));
                var swing = FromToRotation(localRest, localActual);
                solver.LocalRotation[bi] = swing;
                solver.UpdateBoneGlobal(bi);
            }
        }
    }

    private static Quaternion FromToRotation(Vector3 from, Vector3 to)
    {
        float dot = Math.Clamp(Vector3.Dot(from, to), -1f, 1f);
        if (dot > 0.99999f) return Quaternion.Identity;
        if (dot < -0.99999f)
        {
            var ortho = MathF.Abs(from.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY;
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(from, ortho)), MathF.PI);
        }
        var cross = Vector3.Cross(from, to);
        return Quaternion.Normalize(new Quaternion(cross.X, cross.Y, cross.Z, 1f + dot));
    }
}
