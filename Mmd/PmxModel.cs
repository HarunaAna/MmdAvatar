using System.Numerics;
using System.Text;

namespace MmdAvatar.Mmd;

public enum PmxWeightType : byte
{
    Bdef1 = 0,
    Bdef2 = 1,
    Bdef4 = 2,
    Sdef = 3,
    Qdef = 4,
}

[Flags]
public enum PmxMaterialFlags : byte
{
    None = 0,
    NoCull = 0x01,
    GroundShadow = 0x02,
    DrawShadow = 0x04,
    ReceiveShadow = 0x08,
    HasEdge = 0x10,
    VertexColor = 0x20,
    PointDraw = 0x40,
    LineDraw = 0x80,
}

public enum PmxSphereMode : byte
{
    None = 0,
    Multiply = 1,
    Add = 2,
    SubTexture = 3,
}

[Flags]
public enum PmxBoneFlags : ushort
{
    None = 0,
    IndexedTailPosition = 0x0001,
    Rotatable = 0x0002,
    Translatable = 0x0004,
    Visible = 0x0008,
    Enabled = 0x0010,
    Ik = 0x0020,
    LocalInherit = 0x0080,
    InheritRotation = 0x0100,
    InheritTranslation = 0x0200,
    FixedAxis = 0x0400,
    LocalCoordinate = 0x0800,
    PhysicsAfterDeform = 0x1000,
    ExternalParent = 0x2000,
}

public enum PmxMorphType : byte
{
    Group = 0,
    Vertex = 1,
    Bone = 2,
    Uv = 3,
    AddUv1 = 4,
    AddUv2 = 5,
    AddUv3 = 6,
    AddUv4 = 7,
    Material = 8,
    Flip = 9,
    Impulse = 10,
}

public enum PmxRigidBodyMode : byte
{
    FollowBone = 0,
    Physics = 1,
    PhysicsWithBonePosition = 2,
}

public struct PmxVertex
{
    public Vector3 Position;
    public Vector3 Normal;
    public Vector2 Uv;
    public PmxWeightType WeightType;
    public int Bone0, Bone1, Bone2, Bone3;
    public float Weight0, Weight1, Weight2, Weight3;
    public Vector3 SdefC, SdefR0, SdefR1;
    public float EdgeScale;
}

public sealed class PmxMaterial
{
    public string Name = "";
    public string NameEn = "";
    public Vector4 Diffuse;
    public Vector3 Specular;
    public float SpecularPower;
    public Vector3 Ambient;
    public PmxMaterialFlags Flags;
    public Vector4 EdgeColor;
    public float EdgeSize;
    public int TextureIndex;
    public int SphereTextureIndex;
    public PmxSphereMode SphereMode;
    public bool SharedToon;
    public int ToonIndex;
    public string Memo = "";
    public int IndexOffset;
    public int IndexCount;
}

public struct PmxIkLink
{
    public int BoneIndex;
    public bool HasLimit;
    public Vector3 LimitMin;
    public Vector3 LimitMax;
}

public sealed class PmxBone
{
    public int Index;
    public string Name = "";
    public string NameEn = "";
    public Vector3 Position;
    public int ParentIndex;
    public int Layer;
    public PmxBoneFlags Flags;
    public Vector3 TailOffset;
    public int TailBoneIndex = -1;
    public int GrantParentIndex = -1;
    public float GrantWeight;
    public Vector3 FixedAxis;
    public Vector3 LocalAxisX;
    public Vector3 LocalAxisZ;
    public int ExternalParentKey;

    // IK data
    public int IkTargetIndex = -1;
    public int IkLoopCount;
    public float IkLimitRadian;
    public PmxIkLink[] IkLinks = [];

    public bool IsIk => (Flags & PmxBoneFlags.Ik) != 0;
    public bool InheritRotation => (Flags & PmxBoneFlags.InheritRotation) != 0;
    public bool InheritTranslation => (Flags & PmxBoneFlags.InheritTranslation) != 0;
    public bool PhysicsAfterDeform => (Flags & PmxBoneFlags.PhysicsAfterDeform) != 0;
}

public struct PmxVertexMorphOffset
{
    public int VertexIndex;
    public Vector3 Offset;
}

public struct PmxBoneMorphOffset
{
    public int BoneIndex;
    public Vector3 Translation;
    public Quaternion Rotation;
}

public struct PmxGroupMorphOffset
{
    public int MorphIndex;
    public float Weight;
}

public struct PmxMaterialMorphOffset
{
    public int MaterialIndex; // -1 = all materials
    public byte Operation;    // 0 = Multiply, 1 = Add
    public Vector4 Diffuse;
    public Vector3 Specular;
    public float SpecularPower;
    public Vector3 Ambient;
    public Vector4 EdgeColor;
    public float EdgeSize;
    public Vector4 TextureTint;
}

public sealed class PmxMorph
{
    public string Name = "";
    public string NameEn = "";
    public byte Panel;
    public PmxMorphType Type;
    public PmxVertexMorphOffset[] VertexOffsets = [];
    public PmxBoneMorphOffset[] BoneOffsets = [];
    public PmxGroupMorphOffset[] GroupOffsets = [];
    public PmxMaterialMorphOffset[] MaterialOffsets = [];
}

public sealed class PmxRigidBody
{
    public string Name = "";
    public string NameEn = "";
    public int BoneIndex;
    public byte Group;
    public ushort CollisionMask;
    public byte Shape; // 0=Sphere, 1=Box, 2=Capsule
    public Vector3 Size;
    public Vector3 Position;
    public Vector3 Rotation;
    public float Mass;
    public float LinearDamping;
    public float AngularDamping;
    public float Restitution;
    public float Friction;
    public PmxRigidBodyMode Mode;
}

public sealed class PmxJoint
{
    public string Name = "";
    public string NameEn = "";
    public byte Type;
    public int RigidBodyA;
    public int RigidBodyB;
    public Vector3 Position;
    public Vector3 Rotation;
    public Vector3 PositionLowerLimit;
    public Vector3 PositionUpperLimit;
    public Vector3 RotationLowerLimit;
    public Vector3 RotationUpperLimit;
    public Vector3 PositionSpring;
    public Vector3 RotationSpring;
}

/// <summary>
/// Full PMX 2.0 / 2.1 model parsed and converted at load time into FFXIV's
/// Right-Handed Y-up +Z-forward meter coordinate space (1 MMD unit = 0.08 m).
/// </summary>
public sealed class PmxModel
{
    public const float MmdToMeters = 0.08f;

    public string FilePath { get; init; } = "";
    public string BaseDirectory { get; init; } = "";
    public float Version { get; init; }
    public string Name { get; init; } = "";
    public string NameEn { get; init; } = "";
    public string Comment { get; init; } = "";
    public string CommentEn { get; init; } = "";

    public PmxVertex[] Vertices { get; init; } = [];
    public uint[] Indices { get; init; } = [];
    public string[] Textures { get; init; } = [];
    public PmxMaterial[] Materials { get; init; } = [];
    public PmxBone[] Bones { get; init; } = [];
    public PmxMorph[] Morphs { get; init; } = [];
    public PmxRigidBody[] RigidBodies { get; init; } = [];
    public PmxJoint[] Joints { get; init; } = [];

    public Dictionary<string, int> BoneByName { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> MorphByName { get; } = new(StringComparer.Ordinal);
    public Vector3 BoundsMin { get; private set; }
    public Vector3 BoundsMax { get; private set; }
    public float ModelHeight => MathF.Max(0.01f, BoundsMax.Y - BoundsMin.Y);

    public static Vector3 ConvertPosition(float x, float y, float z) =>
        new(x * MmdToMeters, y * MmdToMeters, -z * MmdToMeters);

    public static Vector3 ConvertNormal(float x, float y, float z)
    {
        var v = new Vector3(x, y, -z);
        float len = v.Length();
        return len > 1e-6f ? v / len : Vector3.UnitY;
    }

    public static Quaternion ConvertQuaternion(float x, float y, float z, float w)
    {
        var q = new Quaternion(-x, -y, z, w);
        float lenSq = q.LengthSquared();
        return lenSq > 1e-8f ? Quaternion.Normalize(q) : Quaternion.Identity;
    }

    public static PmxModel Load(string path)
    {
        using var fs = File.OpenRead(path);
        return Load(fs, path);
    }

    public static PmxModel Load(Stream stream, string virtualPath = "")
    {
        using var r = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

        var sig = r.ReadBytes(4);
        if (sig.Length != 4 || sig[0] != (byte)'P' || sig[1] != (byte)'M' || sig[2] != (byte)'X' || sig[3] != (byte)' ')
            throw new InvalidDataException("Not a valid PMX file (missing 'PMX ' header).");

        float version = r.ReadSingle();
        if (version < 1.99f || version > 2.2f)
            throw new InvalidDataException($"Unsupported PMX version: {version:F1}");

        byte globalsCount = r.ReadByte();
        if (globalsCount < 8)
            throw new InvalidDataException($"Invalid PMX globals length: {globalsCount}");

        var globals = r.ReadBytes(globalsCount);
        bool utf8 = globals[0] == 1;
        int addUvCount = globals[1];
        int vertexIndexSize = globals[2];
        int textureIndexSize = globals[3];
        int materialIndexSize = globals[4];
        int boneIndexSize = globals[5];
        int morphIndexSize = globals[6];
        int rigidBodyIndexSize = globals[7];

        string ReadText()
        {
            int len = r.ReadInt32();
            if (len <= 0) return "";
            var bytes = r.ReadBytes(len);
            return utf8 ? Encoding.UTF8.GetString(bytes) : Encoding.Unicode.GetString(bytes);
        }

        int ReadIndex(int size, bool unsignedVertex = false) => size switch
        {
            1 => unsignedVertex ? r.ReadByte() : r.ReadSByte(),
            2 => unsignedVertex ? r.ReadUInt16() : r.ReadInt16(),
            4 => r.ReadInt32(),
            _ => throw new InvalidDataException($"Unsupported PMX index byte size: {size}"),
        };

        Vector3 ReadRawV3() => new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        Vector3 ReadPos() => ConvertPosition(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());

        string name = ReadText();
        string nameEn = ReadText();
        string comment = ReadText();
        string commentEn = ReadText();

        // 1. Vertices
        int vertexCount = r.ReadInt32();
        var vertices = new PmxVertex[vertexCount];
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);

        for (int i = 0; i < vertexCount; i++)
        {
            var pos = ReadPos();
            var norm = ConvertNormal(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            var uv = new Vector2(r.ReadSingle(), r.ReadSingle());
            if (addUvCount > 0)
                r.BaseStream.Seek(addUvCount * 16L, SeekOrigin.Current);

            var wt = (PmxWeightType)r.ReadByte();
            var v = new PmxVertex
            {
                Position = pos,
                Normal = norm,
                Uv = uv,
                WeightType = wt,
                Bone0 = -1,
                Bone1 = -1,
                Bone2 = -1,
                Bone3 = -1,
            };

            switch (wt)
            {
                case PmxWeightType.Bdef1:
                    v.Bone0 = ReadIndex(boneIndexSize);
                    v.Weight0 = 1f;
                    break;
                case PmxWeightType.Bdef2:
                    v.Bone0 = ReadIndex(boneIndexSize);
                    v.Bone1 = ReadIndex(boneIndexSize);
                    v.Weight0 = r.ReadSingle();
                    v.Weight1 = 1f - v.Weight0;
                    break;
                case PmxWeightType.Bdef4:
                case PmxWeightType.Qdef:
                    v.Bone0 = ReadIndex(boneIndexSize);
                    v.Bone1 = ReadIndex(boneIndexSize);
                    v.Bone2 = ReadIndex(boneIndexSize);
                    v.Bone3 = ReadIndex(boneIndexSize);
                    v.Weight0 = r.ReadSingle();
                    v.Weight1 = r.ReadSingle();
                    v.Weight2 = r.ReadSingle();
                    v.Weight3 = r.ReadSingle();
                    float sum = v.Weight0 + v.Weight1 + v.Weight2 + v.Weight3;
                    if (sum > 1e-6f)
                    {
                        float inv = 1f / sum;
                        v.Weight0 *= inv;
                        v.Weight1 *= inv;
                        v.Weight2 *= inv;
                        v.Weight3 *= inv;
                    }
                    else
                    {
                        v.Weight0 = 1f;
                    }
                    break;
                case PmxWeightType.Sdef:
                    v.Bone0 = ReadIndex(boneIndexSize);
                    v.Bone1 = ReadIndex(boneIndexSize);
                    v.Weight0 = r.ReadSingle();
                    v.Weight1 = 1f - v.Weight0;
                    v.SdefC = ReadPos();
                    v.SdefR0 = ReadPos();
                    v.SdefR1 = ReadPos();
                    break;
                default:
                    throw new InvalidDataException($"Unknown PMX weight type {(byte)wt} at vertex {i}");
            }

            v.EdgeScale = r.ReadSingle();
            vertices[i] = v;
            min = Vector3.Min(min, pos);
            max = Vector3.Max(max, pos);
        }

        // 2. Surfaces (indices)
        // MMD is LH (+X left, +Y up, -Z front, CW front-face).
        // FFXIV is RH (+X left, +Y up, +Z front, CW front-face in DX11).
        // Both model and camera undergo the Z -> -Z reflection, so CW winding stays (i0, i1, i2).
        int indexCount = r.ReadInt32();
        var indices = new uint[indexCount];
        for (int i = 0; i + 2 < indexCount; i += 3)
        {
            uint i0 = (uint)ReadIndex(vertexIndexSize, unsignedVertex: true);
            uint i1 = (uint)ReadIndex(vertexIndexSize, unsignedVertex: true);
            uint i2 = (uint)ReadIndex(vertexIndexSize, unsignedVertex: true);
            indices[i] = i0;
            indices[i + 1] = i1;
            indices[i + 2] = i2;
        }

        // 3. Textures
        int texCount = r.ReadInt32();
        var textures = new string[texCount];
        for (int i = 0; i < texCount; i++)
            textures[i] = ReadText().Replace('/', Path.DirectorySeparatorChar);

        // 4. Materials
        int matCount = r.ReadInt32();
        var materials = new PmxMaterial[matCount];
        int runningOffset = 0;
        for (int i = 0; i < matCount; i++)
        {
            var m = new PmxMaterial
            {
                Name = ReadText(),
                NameEn = ReadText(),
                Diffuse = new Vector4(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()),
                Specular = ReadRawV3(),
                SpecularPower = r.ReadSingle(),
                Ambient = ReadRawV3(),
                Flags = (PmxMaterialFlags)r.ReadByte(),
                EdgeColor = new Vector4(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()),
                EdgeSize = r.ReadSingle(),
                TextureIndex = ReadIndex(textureIndexSize),
                SphereTextureIndex = ReadIndex(textureIndexSize),
                SphereMode = (PmxSphereMode)r.ReadByte(),
            };
            byte sharedToon = r.ReadByte();
            m.SharedToon = sharedToon != 0;
            m.ToonIndex = m.SharedToon ? r.ReadByte() : ReadIndex(textureIndexSize);
            m.Memo = ReadText();
            m.IndexOffset = runningOffset;
            m.IndexCount = r.ReadInt32();
            runningOffset += m.IndexCount;
            materials[i] = m;
        }

        // 5. Bones
        int boneCount = r.ReadInt32();
        var bones = new PmxBone[boneCount];
        for (int i = 0; i < boneCount; i++)
        {
            var b = new PmxBone
            {
                Index = i,
                Name = ReadText(),
                NameEn = ReadText(),
                Position = ReadPos(),
                ParentIndex = ReadIndex(boneIndexSize),
                Layer = r.ReadInt32(),
                Flags = (PmxBoneFlags)r.ReadUInt16(),
            };

            if ((b.Flags & PmxBoneFlags.IndexedTailPosition) != 0)
                b.TailBoneIndex = ReadIndex(boneIndexSize);
            else
                b.TailOffset = ReadPos();

            if ((b.Flags & (PmxBoneFlags.InheritRotation | PmxBoneFlags.InheritTranslation)) != 0)
            {
                b.GrantParentIndex = ReadIndex(boneIndexSize);
                b.GrantWeight = r.ReadSingle();
            }

            if ((b.Flags & PmxBoneFlags.FixedAxis) != 0)
                b.FixedAxis = ConvertNormal(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());

            if ((b.Flags & PmxBoneFlags.LocalCoordinate) != 0)
            {
                b.LocalAxisX = ConvertNormal(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                b.LocalAxisZ = ConvertNormal(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            }

            if ((b.Flags & PmxBoneFlags.ExternalParent) != 0)
                b.ExternalParentKey = r.ReadInt32();

            if ((b.Flags & PmxBoneFlags.Ik) != 0)
            {
                b.IkTargetIndex = ReadIndex(boneIndexSize);
                b.IkLoopCount = r.ReadInt32();
                b.IkLimitRadian = r.ReadSingle();
                int linkCount = r.ReadInt32();
                b.IkLinks = new PmxIkLink[linkCount];
                for (int k = 0; k < linkCount; k++)
                {
                    int linkBone = ReadIndex(boneIndexSize);
                    bool hasLimit = r.ReadByte() != 0;
                    Vector3 lmin = default, lmax = default;
                    if (hasLimit)
                    {
                        var rawMin = ReadRawV3();
                        var rawMax = ReadRawV3();
                        // Under Z -> -Z reflection: rx -> -rx, ry -> -ry, rz -> rz
                        lmin = new Vector3(-rawMax.X, -rawMax.Y, rawMin.Z);
                        lmax = new Vector3(-rawMin.X, -rawMin.Y, rawMax.Z);
                    }
                    b.IkLinks[k] = new PmxIkLink
                    {
                        BoneIndex = linkBone,
                        HasLimit = hasLimit,
                        LimitMin = lmin,
                        LimitMax = lmax,
                    };
                }
            }

            bones[i] = b;
        }

        // 6. Morphs
        int morphCount = r.ReadInt32();
        var morphs = new PmxMorph[morphCount];
        for (int i = 0; i < morphCount; i++)
        {
            var m = new PmxMorph
            {
                Name = ReadText(),
                NameEn = ReadText(),
                Panel = r.ReadByte(),
                Type = (PmxMorphType)r.ReadByte(),
            };
            int count = r.ReadInt32();
            switch (m.Type)
            {
                case PmxMorphType.Group:
                case PmxMorphType.Flip:
                    m.GroupOffsets = new PmxGroupMorphOffset[count];
                    for (int k = 0; k < count; k++)
                    {
                        m.GroupOffsets[k] = new PmxGroupMorphOffset
                        {
                            MorphIndex = ReadIndex(morphIndexSize),
                            Weight = r.ReadSingle(),
                        };
                    }
                    break;
                case PmxMorphType.Vertex:
                    m.VertexOffsets = new PmxVertexMorphOffset[count];
                    for (int k = 0; k < count; k++)
                    {
                        m.VertexOffsets[k] = new PmxVertexMorphOffset
                        {
                            VertexIndex = ReadIndex(vertexIndexSize, unsignedVertex: true),
                            Offset = ReadPos(),
                        };
                    }
                    break;
                case PmxMorphType.Bone:
                    m.BoneOffsets = new PmxBoneMorphOffset[count];
                    for (int k = 0; k < count; k++)
                    {
                        int bi = ReadIndex(boneIndexSize);
                        var tr = ReadPos();
                        var rot = ConvertQuaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                        m.BoneOffsets[k] = new PmxBoneMorphOffset
                        {
                            BoneIndex = bi,
                            Translation = tr,
                            Rotation = rot,
                        };
                    }
                    break;
                case PmxMorphType.Uv:
                case PmxMorphType.AddUv1:
                case PmxMorphType.AddUv2:
                case PmxMorphType.AddUv3:
                case PmxMorphType.AddUv4:
                    r.BaseStream.Seek(count * (long)(vertexIndexSize + 16), SeekOrigin.Current);
                    break;
                case PmxMorphType.Material:
                    m.MaterialOffsets = new PmxMaterialMorphOffset[count];
                    for (int k = 0; k < count; k++)
                    {
                        int matIdx = ReadIndex(materialIndexSize);
                        byte op = r.ReadByte();
                        var diff = new Vector4(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                        var spec = ReadRawV3();
                        float specPow = r.ReadSingle();
                        var amb = ReadRawV3();
                        var edgeCol = new Vector4(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                        float edgeSz = r.ReadSingle();
                        var texTint = new Vector4(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                        // Skip sphereTint (16) + toonTint (16)
                        r.BaseStream.Seek(32, SeekOrigin.Current);
                        m.MaterialOffsets[k] = new PmxMaterialMorphOffset
                        {
                            MaterialIndex = matIdx,
                            Operation = op,
                            Diffuse = diff,
                            Specular = spec,
                            SpecularPower = specPow,
                            Ambient = amb,
                            EdgeColor = edgeCol,
                            EdgeSize = edgeSz,
                            TextureTint = texTint,
                        };
                    }
                    break;
                case PmxMorphType.Impulse:
                    // RigidBodyIndex + LocalFlag(1) + Velocity(12) + Torque(12) = 25 + rbIdxSize
                    r.BaseStream.Seek(count * (long)(rigidBodyIndexSize + 25), SeekOrigin.Current);
                    break;
                default:
                    throw new InvalidDataException($"Unknown PMX morph type {(byte)m.Type}");
            }
            morphs[i] = m;
        }

        // 7. Display frames (skip cleanly)
        if (r.BaseStream.Position < r.BaseStream.Length)
        {
            int frameCount = r.ReadInt32();
            for (int i = 0; i < frameCount; i++)
            {
                _ = ReadText();
                _ = ReadText();
                _ = r.ReadByte(); // special flag
                int elemCount = r.ReadInt32();
                for (int k = 0; k < elemCount; k++)
                {
                    byte elemType = r.ReadByte();
                    _ = ReadIndex(elemType == 0 ? boneIndexSize : morphIndexSize);
                }
            }
        }

        // 8. Rigid bodies
        PmxRigidBody[] rigidBodies = [];
        if (r.BaseStream.Position < r.BaseStream.Length)
        {
            int rbCount = r.ReadInt32();
            rigidBodies = new PmxRigidBody[rbCount];
            for (int i = 0; i < rbCount; i++)
            {
                rigidBodies[i] = new PmxRigidBody
                {
                    Name = ReadText(),
                    NameEn = ReadText(),
                    BoneIndex = ReadIndex(boneIndexSize),
                    Group = r.ReadByte(),
                    CollisionMask = r.ReadUInt16(),
                    Shape = r.ReadByte(),
                    Size = ReadRawV3() * MmdToMeters,
                    Position = ReadPos(),
                    Rotation = ReadRawV3(),
                    Mass = r.ReadSingle(),
                    LinearDamping = r.ReadSingle(),
                    AngularDamping = r.ReadSingle(),
                    Restitution = r.ReadSingle(),
                    Friction = r.ReadSingle(),
                    Mode = (PmxRigidBodyMode)r.ReadByte(),
                };
            }
        }

        // 9. Joints
        PmxJoint[] joints = [];
        if (r.BaseStream.Position < r.BaseStream.Length)
        {
            int jointCount = r.ReadInt32();
            joints = new PmxJoint[jointCount];
            for (int i = 0; i < jointCount; i++)
            {
                var j = new PmxJoint
                {
                    Name = ReadText(),
                    NameEn = ReadText(),
                    Type = r.ReadByte(),
                    RigidBodyA = ReadIndex(rigidBodyIndexSize),
                    RigidBodyB = ReadIndex(rigidBodyIndexSize),
                    Position = ReadPos(),
                    Rotation = ReadRawV3(),
                    PositionLowerLimit = ReadRawV3() * MmdToMeters,
                    PositionUpperLimit = ReadRawV3() * MmdToMeters,
                    RotationLowerLimit = ReadRawV3(),
                    RotationUpperLimit = ReadRawV3(),
                    PositionSpring = ReadRawV3(),
                    RotationSpring = ReadRawV3(),
                };
                joints[i] = j;
            }
        }

        var model = new PmxModel
        {
            FilePath = virtualPath,
            BaseDirectory = string.IsNullOrEmpty(virtualPath) ? "" : Path.GetDirectoryName(virtualPath) ?? "",
            Version = version,
            Name = name,
            NameEn = nameEn,
            Comment = comment,
            CommentEn = commentEn,
            Vertices = vertices,
            Indices = indices,
            Textures = textures,
            Materials = materials,
            Bones = bones,
            Morphs = morphs,
            RigidBodies = rigidBodies,
            Joints = joints,
            BoundsMin = vertexCount > 0 ? min : Vector3.Zero,
            BoundsMax = vertexCount > 0 ? max : new Vector3(0, 1.6f, 0),
        };

        for (int i = 0; i < bones.Length; i++)
            model.BoneByName.TryAdd(bones[i].Name, i);
        for (int i = 0; i < morphs.Length; i++)
            model.MorphByName.TryAdd(morphs[i].Name, i);

        return model;
    }
}
