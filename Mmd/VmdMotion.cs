using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace MmdAvatar.Mmd;

public struct VmdBezier
{
    public float X1, Y1, X2, Y2;

    public float Evaluate(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        if (MathF.Abs(X1 - Y1) < 1e-4f && MathF.Abs(X2 - Y2) < 1e-4f)
            return t;

        // Solve cubic Bezier X(s) = t via Newton-Raphson with bisection fallback
        float s = t;
        for (int iter = 0; iter < 8; iter++)
        {
            float inv = 1f - s;
            float x = 3f * inv * inv * s * X1 + 3f * inv * s * s * X2 + s * s * s;
            float err = x - t;
            if (MathF.Abs(err) < 1e-5f) break;
            float dx = 3f * inv * inv * X1 + 6f * inv * s * (X2 - X1) + 3f * s * s * (1f - X2);
            if (MathF.Abs(dx) < 1e-6f) break;
            s = Math.Clamp(s - err / dx, 0f, 1f);
        }

        float u = 1f - s;
        return 3f * u * u * s * Y1 + 3f * u * s * s * Y2 + s * s * s;
    }
}

public struct VmdBoneKey
{
    public uint Frame;
    public Vector3 Translation;
    public Quaternion Rotation;
    public VmdBezier CurveX, CurveY, CurveZ, CurveR;
}

public struct VmdMorphKey
{
    public uint Frame;
    public float Weight;
}

/// <summary>
/// Vocaloid Motion Data (.vmd) parser with Shift-JIS bone/morph name decoding
/// and MMD -> FFXIV Right-Handed meter space conversion.
/// </summary>
public sealed class VmdMotion
{
    public const float Fps = 30f;

    public string FilePath { get; init; } = "";
    public string ModelName { get; init; } = "";
    public uint MaxFrame { get; private set; }
    public float DurationSeconds => MaxFrame / Fps;

    public Dictionary<string, VmdBoneKey[]> BoneTracks { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, VmdMorphKey[]> MorphTracks { get; } = new(StringComparer.Ordinal);

    public static VmdMotion Load(string path)
    {
        using var fs = File.OpenRead(path);
        return Load(fs, path);
    }

    public static VmdMotion Load(Stream stream, string virtualPath = "")
    {
        using var r = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);

        var headerBytes = r.ReadBytes(30);
        if (headerBytes.Length < 30)
            throw new InvalidDataException("VMD file is truncated.");
        var headerStr = Encoding.ASCII.GetString(headerBytes).TrimEnd('\0');
        if (!headerStr.StartsWith("Vocaloid Motion Data", StringComparison.Ordinal))
            throw new InvalidDataException($"Invalid VMD header: {headerStr}");

        int modelNameLen = headerStr.Contains("0002", StringComparison.Ordinal) ? 20 : 10;
        string modelName = DecodeShiftJis(r.ReadBytes(modelNameLen));

        var motion = new VmdMotion
        {
            FilePath = virtualPath,
            ModelName = modelName,
        };

        var boneLists = new Dictionary<string, List<VmdBoneKey>>(StringComparer.Ordinal);
        uint maxFrame = 0;

        uint boneKeyCount = r.ReadUInt32();
        for (uint i = 0; i < boneKeyCount; i++)
        {
            string boneName = DecodeShiftJis(r.ReadBytes(15));
            uint frame = r.ReadUInt32();
            var tr = PmxModel.ConvertPosition(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            var rot = PmxModel.ConvertQuaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            var interp = r.ReadBytes(64);

            if (frame > maxFrame) maxFrame = frame;

            var key = new VmdBoneKey
            {
                Frame = frame,
                Translation = tr,
                Rotation = rot,
                CurveX = ReadBezier(interp, 0),
                CurveY = ReadBezier(interp, 1),
                CurveZ = ReadBezier(interp, 2),
                CurveR = ReadBezier(interp, 3),
            };

            if (!boneLists.TryGetValue(boneName, out var list))
            {
                list = new List<VmdBoneKey>(32);
                boneLists[boneName] = list;
            }
            list.Add(key);
        }

        foreach (var (k, list) in boneLists)
        {
            list.Sort((a, b) => a.Frame.CompareTo(b.Frame));
            motion.BoneTracks[k] = list.ToArray();
        }

        var morphLists = new Dictionary<string, List<VmdMorphKey>>(StringComparer.Ordinal);
        if (r.BaseStream.Position + 4 <= r.BaseStream.Length)
        {
            uint morphKeyCount = r.ReadUInt32();
            for (uint i = 0; i < morphKeyCount; i++)
            {
                string morphName = DecodeShiftJis(r.ReadBytes(15));
                uint frame = r.ReadUInt32();
                float weight = r.ReadSingle();
                if (frame > maxFrame) maxFrame = frame;

                if (!morphLists.TryGetValue(morphName, out var list))
                {
                    list = new List<VmdMorphKey>(16);
                    morphLists[morphName] = list;
                }
                list.Add(new VmdMorphKey { Frame = frame, Weight = weight });
            }
        }

        foreach (var (k, list) in morphLists)
        {
            list.Sort((a, b) => a.Frame.CompareTo(b.Frame));
            motion.MorphTracks[k] = list.ToArray();
        }

        motion.MaxFrame = maxFrame;
        return motion;
    }

    public static void SampleBone(VmdBoneKey[] keys, float frame, out Vector3 translation, out Quaternion rotation)
    {
        if (keys.Length == 0)
        {
            translation = Vector3.Zero;
            rotation = Quaternion.Identity;
            return;
        }
        if (keys.Length == 1 || frame <= keys[0].Frame)
        {
            translation = keys[0].Translation;
            rotation = keys[0].Rotation;
            return;
        }
        if (frame >= keys[^1].Frame)
        {
            translation = keys[^1].Translation;
            rotation = keys[^1].Rotation;
            return;
        }

        int lo = 0, hi = keys.Length - 1;
        while (lo + 1 < hi)
        {
            int mid = (lo + hi) >> 1;
            if (keys[mid].Frame <= frame) lo = mid;
            else hi = mid;
        }

        ref readonly var a = ref keys[lo];
        ref readonly var b = ref keys[hi];
        float span = MathF.Max(1e-5f, b.Frame - a.Frame);
        float t = Math.Clamp((frame - a.Frame) / span, 0f, 1f);

        float tx = b.CurveX.Evaluate(t);
        float ty = b.CurveY.Evaluate(t);
        float tz = b.CurveZ.Evaluate(t);
        float tr = b.CurveR.Evaluate(t);

        translation = new Vector3(
            a.Translation.X + (b.Translation.X - a.Translation.X) * tx,
            a.Translation.Y + (b.Translation.Y - a.Translation.Y) * ty,
            a.Translation.Z + (b.Translation.Z - a.Translation.Z) * tz);

        var qa = a.Rotation;
        var qb = b.Rotation;
        if (Quaternion.Dot(qa, qb) < 0f) qb = -qb;
        rotation = Quaternion.Normalize(Quaternion.Slerp(qa, qb, tr));
    }

    public static float SampleMorph(VmdMorphKey[] keys, float frame)
    {
        if (keys.Length == 0) return 0f;
        if (keys.Length == 1 || frame <= keys[0].Frame) return keys[0].Weight;
        if (frame >= keys[^1].Frame) return keys[^1].Weight;

        int lo = 0, hi = keys.Length - 1;
        while (lo + 1 < hi)
        {
            int mid = (lo + hi) >> 1;
            if (keys[mid].Frame <= frame) lo = mid;
            else hi = mid;
        }

        float span = MathF.Max(1e-5f, keys[hi].Frame - keys[lo].Frame);
        float t = Math.Clamp((frame - keys[lo].Frame) / span, 0f, 1f);
        return keys[lo].Weight + (keys[hi].Weight - keys[lo].Weight) * t;
    }

    private static VmdBezier ReadBezier(byte[] interp, int channel)
    {
        // Standard VMD 64-byte interpolation layout:
        // channel 0=X, 1=Y, 2=Z, 3=R -> x1=[0+c], y1=[4+c], x2=[8+c], y2=[12+c]
        return new VmdBezier
        {
            X1 = interp[channel] / 127f,
            Y1 = interp[4 + channel] / 127f,
            X2 = interp[8 + channel] / 127f,
            Y2 = interp[12 + channel] / 127f,
        };
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int MultiByteToWideChar(
        uint codePage, uint dwFlags, byte[] lpMultiByteStr, int cbMultiByte, char[]? lpWideCharStr, int cchWideChar);

    public static string DecodeShiftJis(byte[] raw)
    {
        int len = Array.IndexOf(raw, (byte)0);
        if (len < 0) len = raw.Length;
        if (len == 0) return "";

        const uint cpShiftJis = 932;
        int chars = MultiByteToWideChar(cpShiftJis, 0, raw, len, null, 0);
        if (chars <= 0)
            return Encoding.UTF8.GetString(raw, 0, len);

        var buf = new char[chars];
        MultiByteToWideChar(cpShiftJis, 0, raw, len, buf, chars);
        return new string(buf);
    }
}
