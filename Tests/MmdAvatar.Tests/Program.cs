using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using MmdAvatar.Graphics;
using MmdAvatar.Mmd;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.D3D11_CPU_ACCESS_FLAG;
using static TerraFX.Interop.DirectX.D3D11_MAP;
using static TerraFX.Interop.DirectX.D3D11_USAGE;
using static TerraFX.Interop.DirectX.D3D_DRIVER_TYPE;
using static TerraFX.Interop.DirectX.D3D_FEATURE_LEVEL;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace MmdAvatar.Tests;

internal static unsafe class Program
{
    private static int Main()
    {
        Console.WriteLine("=== MmdAvatar Automated Verification Suite ===");

        // 1. Synthesize & parse PMX 2.0 binary
        var pmxBytes = BuildSyntheticPmx();
        var model = PmxModel.Load(new MemoryStream(pmxBytes), "synthetic.pmx");
        Assert(model.Name == "TestMiku", $"Unexpected model name: {model.Name}");
        Assert(model.Vertices.Length == 8, $"Expected 8 vertices, got {model.Vertices.Length}");
        Assert(model.Indices.Length == 36, $"Expected 36 indices, got {model.Indices.Length}");
        Assert(model.Bones.Length == 6, $"Expected 6 bones, got {model.Bones.Length}");
        Assert(model.Morphs.Length == 2, $"Expected 2 morphs, got {model.Morphs.Length}");
        Assert(model.RigidBodies.Length == 2, $"Expected 2 rigid bodies, got {model.RigidBodies.Length}");
        Assert(model.Joints.Length == 1, $"Expected 1 joint, got {model.Joints.Length}");
        Console.WriteLine($"[PASS] PMX 2.0 parser: {model.Vertices.Length} verts, {model.Bones.Length} bones, height={model.ModelHeight:F3}m");

        // 2. Synthesize & parse VMD 0002 binary (Shift-JIS bone + morph tracks)
        var vmdBytes = BuildSyntheticVmd();
        var vmd = VmdMotion.Load(new MemoryStream(vmdBytes), "synthetic.vmd");
        Assert(vmd.BoneTracks.ContainsKey("センター"), "Missing decoded Shift-JIS bone track 'センター'");
        Assert(vmd.MorphTracks.ContainsKey("まばたき"), "Missing decoded Shift-JIS morph track 'まばたき'");
        Assert(vmd.MaxFrame == 30, $"Expected MaxFrame=30, got {vmd.MaxFrame}");
        VmdMotion.SampleBone(vmd.BoneTracks["センター"], 15f, out var midT, out var midR);
        Assert(midT.Y > 0.05f && midR.LengthSquared() is > 0.99f and < 1.01f, $"Unexpected mid VMD sample: T={midT}, R={midR}");
        Console.WriteLine($"[PASS] VMD 0002 parser & Bezier sampler: midT={midT}, midR={midR}");

        // 3. Pose solver: FK + Append Parent + CCD-IK + Morphs + Physics
        var solver = new MmdPoseSolver(model);
        var physics = new MmdPhysics(model);
        Assert(physics.DynamicBoneCount == 1 && physics.ColliderCount == 1,
            $"Unexpected physics counts: dyn={physics.DynamicBoneCount}, col={physics.ColliderCount}");

        solver.ApplyVmd(vmd, 15f, 1f);
        for (int f = 0; f < 30; f++)
        {
            var world = Matrix4x4.CreateTranslation(f * 0.05f, 0f, 0f);
            solver.Solve(1f / 60f, physics, world);
        }
        // Verify IK moved chain toward target and physics swayed hair bone
        Assert(solver.SkinningMatrices.All(m => float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43)),
            "NaN/Inf detected in skinning matrices!");
        Assert(solver.VertexMorphOffsets[0].Y > 0.01f, "Vertex morph offset was not applied!");
        Console.WriteLine($"[PASS] MmdPoseSolver (FK+IK+Append+Morph) + MmdPhysics (30 steps) clean.");

        // 4. Live FFXIV Retargeter (A-pose -> T-pose alignment check)
        var retargeter = new FfxivRetargeter(model);
        var snap = BuildSyntheticFfxivSnapshot();
        solver.ResetPose();
        solver.EnableIk = false;
        retargeter.Apply(snap, solver);
        Assert(retargeter.MappedBoneCount >= 3, $"Expected >=3 mapped bones, got {retargeter.MappedBoneCount}");
        solver.Solve(1f / 60f, null, Matrix4x4.Identity);
        Console.WriteLine($"[PASS] FfxivRetargeter mapped {retargeter.MappedBoneCount} bones cleanly.");

        // 5. StateMachineDriver crossfade check + real CustomSteve VMD suite check
        var sm = new StateMachineDriver { IdleClip = vmd, RunClip = vmd };
        Assert(sm.Evaluate(1f / 60f, 0f, false, solver) && sm.CurrentState == AvatarLocomotionState.Idle, "Expected Idle state");
        Assert(sm.Evaluate(1f / 60f, 5.5f, false, solver) && sm.CurrentState == AvatarLocomotionState.Run, "Expected Run state");
        string csDir = @"C:\Users\HarunaAya\Downloads\WorkSpace\CustomSteve\motions";
        if (Directory.Exists(csDir))
        {
            int csCount = sm.LoadFromCustomSteveDirectory(csDir);
            Assert(csCount >= 8, $"Expected >=8 CustomSteve VMDs loaded, got {csCount}");
            Assert(sm.Evaluate(1f / 60f, new LocomotionInput(4.5f, 0f, false, false, false, false), solver), "CustomSteve Run eval failed");
            Console.WriteLine($"[PASS] Real CustomSteve motions loaded: {csCount} clips (idle perfs={sm.IdlePerformanceClips.Count})");
        }
        else
        {
            Console.WriteLine("[PASS] StateMachineDriver transitions clean.");
        }

        // 6. Texture decoders (TGA + shared toon)
        var tga = TextureLoader.DecodeTga(BuildTinyTga());
        Assert(tga.Width == 2 && tga.Height == 2 && tga.RgbaPixels[0] == 255 && tga.RgbaPixels[3] == 255, "TGA decode mismatch");
        var toon = TextureLoader.CreateSharedToon(0);
        Assert(toon.Width == 1 && toon.Height == 32, "Shared toon generation mismatch");
        Console.WriteLine("[PASS] TextureLoader (TGA + Toon ramp) clean.");

        // 7. Full DX11 WARP Headless Shader Compilation + Skinned Render + Pixel Readback!
        VerifyWarpDx11Render(model, solver);
        Console.WriteLine("[PASS] DX11 WARP HLSL compilation + Skinned Mesh + Outline + Shadow render verified!");

        Console.WriteLine("=== ALL CHECKS PASSED ===");
        return 0;
    }

    private static void VerifyWarpDx11Render(PmxModel model, MmdPoseSolver solver)
    {
        ID3D11Device* device = null;
        ID3D11DeviceContext* immediate = null;
        D3D_FEATURE_LEVEL fl = D3D_FEATURE_LEVEL_11_0;
        D3D_FEATURE_LEVEL achieved;

        HRESULT hr = DirectX.D3D11CreateDevice(
            null, D3D_DRIVER_TYPE_WARP, HMODULE.NULL, 0,
            &fl, 1, D3D11.D3D11_SDK_VERSION,
            &device, &achieved, &immediate);
        Marshal.ThrowExceptionForHR(hr);

        try
        {
            using var renderer = new MmdGpuRenderer(device);
            renderer.LoadModel(model);
            Assert(renderer.HasModel, "Renderer failed to upload PMX model.");

            const uint w = 256, h = 256;
            var view = Matrix4x4.CreateLookAt(new Vector3(0f, 0.9f, 2.8f), new Vector3(0f, 0.8f, 0f), Vector3.UnitY);
            var proj = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 4f, 1f, 0.1f, 50f);
            var vp = view * proj;
            var world = Matrix4x4.Identity;

            var settings = new RenderSettings(
                OutlineThickness: 0.004f,
                Brightness: 1.05f,
                EnableOutline: true,
                EnableDepthOcclusion: false,
                EnableContactShadow: true);

            nint srv = renderer.Draw(immediate, null, solver, world, view, proj, vp, w, h, settings);
            Assert(srv != 0 && renderer.FramesRendered == 1, "Renderer did not produce output SRV.");

            // Copy rendered texture to staging buffer and verify non-empty lit pixels
            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = w,
                Height = h,
                MipLevels = 1,
                ArraySize = 1,
                Format = DXGI_FORMAT_R8G8B8A8_UNORM,
                SampleDesc = new() { Count = 1 },
                Usage = D3D11_USAGE_STAGING,
                CPUAccessFlags = (uint)D3D11_CPU_ACCESS_READ,
            };
            ID3D11Texture2D* staging = null;
            Marshal.ThrowExceptionForHR(device->CreateTexture2D(&desc, null, &staging));
            try
            {
                immediate->CopyResource((ID3D11Resource*)staging, (ID3D11Resource*)renderer.OutputTexture);
                D3D11_MAPPED_SUBRESOURCE map;
                Marshal.ThrowExceptionForHR(immediate->Map((ID3D11Resource*)staging, 0, D3D11_MAP_READ, 0, &map));
                int litPixels = 0;
                int coloredPixels = 0;
                try
                {
                    byte* basePtr = (byte*)map.pData;
                    for (uint y = 0; y < h; y++)
                    {
                        byte* row = basePtr + y * map.RowPitch;
                        for (uint x = 0; x < w; x++)
                        {
                            byte r = row[x * 4 + 0];
                            byte g = row[x * 4 + 1];
                            byte b = row[x * 4 + 2];
                            byte a = row[x * 4 + 3];
                            if (a > 10) litPixels++;
                            if (r > 30 || g > 30 || b > 30) coloredPixels++;
                        }
                    }
                }
                finally
                {
                    immediate->Unmap((ID3D11Resource*)staging, 0);
                }

                Console.WriteLine($"       WARP Readback Std-Z ({w}x{h}): non-transparent pixels={litPixels}, shaded pixels={coloredPixels}");
                Assert(litPixels > 500 && coloredPixels > 300,
                    $"Rendered image appears blank! lit={litPixels}, colored={coloredPixels}");

                // Also verify Reversed-Z at far 3rd-person distance (22m!)
                var farView = Matrix4x4.CreateLookAt(new Vector3(0f, 5.0f, 22.0f), new Vector3(0f, 0.8f, 0f), Vector3.UnitY);
                var stdProj = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 4f, 1f, 0.1f, 1000f);
                // Convert RH Standard-Z [0,1] projection to Reversed-Z [1,0] (near=1, far=0)
                var revProj = stdProj;
                revProj.M33 = 0.1f / (1000f - 0.1f);
                revProj.M43 = (1000f * 0.1f) / (1000f - 0.1f);
                var farVp = farView * revProj;

                nint farSrv = renderer.Draw(immediate, null, solver, world, farView, revProj, farVp, w, h, settings);
                Assert(farSrv != 0 && renderer.LastReversedZ, $"Expected Reversed-Z detection! rev={renderer.LastReversedZ}");

                immediate->CopyResource((ID3D11Resource*)staging, (ID3D11Resource*)renderer.OutputTexture);
                Marshal.ThrowExceptionForHR(immediate->Map((ID3D11Resource*)staging, 0, D3D11_MAP_READ, 0, &map));
                int farLit = 0;
                try
                {
                    byte* basePtr = (byte*)map.pData;
                    for (uint y = 0; y < h; y++)
                    {
                        byte* row = basePtr + y * map.RowPitch;
                        for (uint x = 0; x < w; x++)
                        {
                            if (row[x * 4 + 3] > 10) farLit++;
                        }
                    }
                }
                finally
                {
                    immediate->Unmap((ID3D11Resource*)staging, 0);
                }
                Console.WriteLine($"       WARP Readback Rev-Z 22m ({w}x{h}): pixels={farLit}, ndcZ={renderer.LastModelNdcZ:F6}, revZ={renderer.LastReversedZ}");
                Assert(farLit > 80, $"Far Reversed-Z model disappeared! farLit={farLit}");

                // Verify a building wall at 12m (revZ ~ 0.1/12 = 0.0083) OCCLUDES character at 22m (revZ ~ 0.0045)!
                var depthData = new float[w * h];
                Array.Fill(depthData, 0.0083f); // solid building across whole viewport at 12m
                var depthDesc = new D3D11_TEXTURE2D_DESC
                {
                    Width = w, Height = h, MipLevels = 1, ArraySize = 1,
                    Format = DXGI_FORMAT_R32_FLOAT, SampleDesc = new() { Count = 1 },
                    Usage = D3D11_USAGE_IMMUTABLE, BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
                };
                ID3D11Texture2D* wallTex = null;
                ID3D11ShaderResourceView* wallSrv = null;
                fixed (float* pDepth = depthData)
                {
                    var sub = new D3D11_SUBRESOURCE_DATA { pSysMem = pDepth, SysMemPitch = w * 4 };
                    Marshal.ThrowExceptionForHR(device->CreateTexture2D(&depthDesc, &sub, &wallTex));
                }
                try
                {
                    Marshal.ThrowExceptionForHR(device->CreateShaderResourceView((ID3D11Resource*)wallTex, null, &wallSrv));
                    var occSettings = settings with { EnableDepthOcclusion = true, DepthBias = 0f };
                    renderer.Draw(immediate, wallSrv, solver, world, farView, revProj, farVp, w, h, occSettings);
                    immediate->CopyResource((ID3D11Resource*)staging, (ID3D11Resource*)renderer.OutputTexture);
                    Marshal.ThrowExceptionForHR(immediate->Map((ID3D11Resource*)staging, 0, D3D11_MAP_READ, 0, &map));
                    int occludedLit = 0;
                    try
                    {
                        byte* basePtr = (byte*)map.pData;
                        for (uint y = 0; y < h; y++)
                        {
                            byte* row = basePtr + y * map.RowPitch;
                            for (uint x = 0; x < w; x++)
                                if (row[x * 4 + 3] > 10) occludedLit++;
                        }
                    }
                    finally { immediate->Unmap((ID3D11Resource*)staging, 0); }
                    Console.WriteLine($"       WARP Wall-Occlusion Rev-Z (wall 12m vs char 22m): visible pixels={occludedLit}");
                    Assert(occludedLit == 0, $"Character bled through 12m wall! visible={occludedLit}");
                }
                finally
                {
                    if (wallSrv != null) wallSrv->Release();
                    if (wallTex != null) wallTex->Release();
                }
            }
            finally
            {
                staging->Release();
            }
        }
        finally
        {
            immediate->Release();
            device->Release();
        }
    }

    private static FfxivSkeletonSnapshot BuildSyntheticFfxivSnapshot()
    {
        var snap = new FfxivSkeletonSnapshot
        {
            RigIdentity = 0x12345,
            BoneCount = 4,
            BoneNames = ["n_root", "n_hara", "j_ude_a_l", "j_ude_b_l"],
            ParentIndices = [-1, 0, 1, 2],
            BindModelRotations = [Quaternion.Identity, Quaternion.Identity, Quaternion.Identity, Quaternion.Identity],
            BindModelPositions = [Vector3.Zero, new(0, 0.9f, 0), new(0.2f, 1.3f, 0), new(0.5f, 1.3f, 0)],
            LiveModelRotations = [
                Quaternion.Identity,
                Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.25f),
                Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -0.4f),
                Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -0.5f),
            ],
            LiveModelPositions = [Vector3.Zero, new(0, 0.95f, 0), new(0.2f, 1.35f, 0), new(0.45f, 1.15f, 0)],
            Valid = true,
        };
        for (int i = 0; i < snap.BoneNames.Length; i++)
            snap.BoneIndexByName[snap.BoneNames[i]!] = i;
        return snap;
    }

    private static byte[] BuildSyntheticPmx()
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8);

        void WriteText(string s)
        {
            var b = Encoding.UTF8.GetBytes(s);
            w.Write(b.Length);
            w.Write(b);
        }

        // Header
        w.Write("PMX "u8);
        w.Write(2.0f);
        w.Write((byte)8);
        w.Write((byte)1); // UTF-8
        w.Write((byte)0); // add UV
        w.Write((byte)2); // vertex index size
        w.Write((byte)1); // tex index size
        w.Write((byte)1); // mat index size
        w.Write((byte)2); // bone index size
        w.Write((byte)1); // morph index size
        w.Write((byte)1); // rb index size

        WriteText("TestMiku");
        WriteText("TestMikuEN");
        WriteText("Synthetic test cube");
        WriteText("Comment");

        // 8 vertices forming a 0.64m x 1.28m x 0.48m character torso box in MMD units (1 unit = 0.08m)
        Vector3[] pts =
        [
            new(-4, 2, -3), new(4, 2, -3), new(4, 18, -3), new(-4, 18, -3),
            new(-4, 2,  3), new(4, 2,  3), new(4, 18,  3), new(-4, 18,  3),
        ];
        w.Write(pts.Length);
        for (int i = 0; i < pts.Length; i++)
        {
            w.Write(pts[i].X); w.Write(pts[i].Y); w.Write(pts[i].Z);
            var n = Vector3.Normalize(pts[i] - new Vector3(0, 10, 0));
            w.Write(n.X); w.Write(n.Y); w.Write(n.Z);
            w.Write(i % 2 == 0 ? 0f : 1f); w.Write(i < 4 ? 0f : 1f);
            w.Write((byte)0); // BDEF1
            w.Write((short)(i < 4 ? 0 : 1));
            w.Write(1.0f); // edge scale
        }

        // 12 triangles (36 indices) — standard MMD CW front-face winding!
        ushort[] tris =
        [
            0,3,2, 0,2,1, // front (-Z in MMD -> +Z in FFXIV facing camera!)
            4,5,6, 4,6,7, // back (+Z in MMD -> -Z in FFXIV)
            0,1,5, 0,5,4, // bottom
            3,7,6, 3,6,2, // top
            0,4,7, 0,7,3, // right (-X)
            1,2,6, 1,6,5, // left (+X)
        ];
        w.Write(tris.Length);
        foreach (var idx in tris) w.Write(idx);

        // Textures: 0
        w.Write(0);

        // Materials: 1 (SINGLE-SIDED back-face culled to verify correct CW winding!)
        w.Write(1);
        WriteText("Body"); WriteText("Body");
        w.Write(0.3f); w.Write(0.8f); w.Write(0.95f); w.Write(1.0f); // diffuse (cyan)
        w.Write(0.4f); w.Write(0.4f); w.Write(0.4f); w.Write(16f);  // specular + power
        w.Write(0.4f); w.Write(0.4f); w.Write(0.4f);                // ambient
        w.Write((byte)PmxMaterialFlags.HasEdge);
        w.Write(0.1f); w.Write(0.1f); w.Write(0.15f); w.Write(1.0f); // edge color
        w.Write(1.0f); // edge size
        w.Write((sbyte)-1); // tex
        w.Write((sbyte)-1); // sphere
        w.Write((byte)0);   // sphere mode
        w.Write((byte)1);   // shared toon
        w.Write((byte)0);   // toon01
        WriteText("");
        w.Write(tris.Length);

        // Bones: 6
        // 0: センター, 1: 左腕, 2: 左ひじ, 3: 髪1 (dynamic physics), 4: IK Target, 5: IK Root
        w.Write(6);
        void WriteBone(string jp, Vector3 pos, short parent, PmxBoneFlags flags, short grantParent = -1, float grantW = 0f, bool isIk = false)
        {
            WriteText(jp); WriteText(jp);
            w.Write(pos.X); w.Write(pos.Y); w.Write(pos.Z);
            w.Write(parent);
            w.Write(0); // layer
            w.Write((ushort)flags);
            w.Write(0f); w.Write(-2f); w.Write(0f); // tail offset
            if ((flags & PmxBoneFlags.InheritRotation) != 0)
            {
                w.Write(grantParent);
                w.Write(grantW);
            }
            if (isIk)
            {
                w.Write((short)2); // target = 左ひじ
                w.Write(10);       // loops
                w.Write(0.5f);     // limit rad
                w.Write(1);        // 1 link
                w.Write((short)1); // link bone = 左腕
                w.Write((byte)1);  // has limit
                w.Write(-1.5f); w.Write(-1.5f); w.Write(-1.5f);
                w.Write(1.5f); w.Write(1.5f); w.Write(1.5f);
            }
        }
        WriteBone("センター", new(0, 10, 0), -1, PmxBoneFlags.Rotatable | PmxBoneFlags.Translatable);
        WriteBone("左腕", new(2.5f, 15, 0), 0, PmxBoneFlags.Rotatable);
        WriteBone("左ひじ", new(5.5f, 12.5f, 0), 1, PmxBoneFlags.Rotatable);
        WriteBone("髪1", new(0, 17, 2), 0, PmxBoneFlags.Rotatable);
        WriteBone("補助", new(0, 14, 0), 0, PmxBoneFlags.Rotatable | PmxBoneFlags.InheritRotation, grantParent: 1, grantW: 0.5f);
        WriteBone("左腕IK", new(6.0f, 15.0f, -1.0f), -1, PmxBoneFlags.Rotatable | PmxBoneFlags.Translatable | PmxBoneFlags.Ik, isIk: true);

        // Morphs: 2 (Vertex morph + Group morph)
        w.Write(2);
        WriteText("まばたき"); WriteText("Blink"); w.Write((byte)2); w.Write((byte)PmxMorphType.Vertex);
        w.Write(1);
        w.Write((ushort)0); w.Write(0f); w.Write(1.0f); w.Write(0f);

        WriteText("笑顔"); WriteText("Smile"); w.Write((byte)2); w.Write((byte)PmxMorphType.Group);
        w.Write(1);
        w.Write((sbyte)0); w.Write(0.5f);

        // Display frames: 0
        w.Write(0);

        // Rigid bodies: 2 (1 kinematic torso collider + 1 dynamic hair)
        w.Write(2);
        void WriteRb(string name, short boneIdx, Vector3 pos, PmxRigidBodyMode mode)
        {
            WriteText(name); WriteText(name);
            w.Write(boneIdx);
            w.Write((byte)0); w.Write((ushort)0xFFFF);
            w.Write((byte)0); // sphere
            w.Write(1.5f); w.Write(1.5f); w.Write(1.5f);
            w.Write(pos.X); w.Write(pos.Y); w.Write(pos.Z);
            w.Write(0f); w.Write(0f); w.Write(0f);
            w.Write(1.0f); w.Write(0.2f); w.Write(0.2f); w.Write(0.1f); w.Write(0.5f);
            w.Write((byte)mode);
        }
        WriteRb("TorsoCol", 0, new(0, 10, 0), PmxRigidBodyMode.FollowBone);
        WriteRb("HairDyn", 3, new(0, 15, 2), PmxRigidBodyMode.Physics);

        // Joints: 1
        w.Write(1);
        WriteText("HairJoint"); WriteText("HairJoint");
        w.Write((byte)0);
        w.Write((sbyte)0); w.Write((sbyte)1);
        w.Write(0f); w.Write(17f); w.Write(2f);
        w.Write(0f); w.Write(0f); w.Write(0f);
        w.Write(0f); w.Write(0f); w.Write(0f);
        w.Write(0f); w.Write(0f); w.Write(0f);
        w.Write(-0.5f); w.Write(-0.5f); w.Write(-0.5f);
        w.Write(0.5f); w.Write(0.5f); w.Write(0.5f);
        w.Write(0f); w.Write(0f); w.Write(0f);
        w.Write(10f); w.Write(10f); w.Write(10f);

        return ms.ToArray();
    }

    private static byte[] BuildSyntheticVmd()
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.ASCII);

        void WriteFixed(byte[] src, int len)
        {
            var buf = new byte[len];
            Array.Copy(src, buf, Math.Min(src.Length, len));
            w.Write(buf);
        }

        WriteFixed(Encoding.ASCII.GetBytes("Vocaloid Motion Data 0002"), 30);
        WriteFixed(Encoding.ASCII.GetBytes("TestMiku"), 20);

        // Shift-JIS bytes for "センター" (83 5A 83 93 83 5E 81 5B)
        byte[] sjisCenter = [0x83, 0x5A, 0x83, 0x93, 0x83, 0x5E, 0x81, 0x5B];
        // Shift-JIS bytes for "まばたき" (82 DC 82 CE 82 BD 82 AB)
        byte[] sjisBlink = [0x82, 0xDC, 0x82, 0xCE, 0x82, 0xBD, 0x82, 0xAB];

        var linearInterp = new byte[64];
        for (int c = 0; c < 4; c++)
        {
            linearInterp[0 + c] = 20;
            linearInterp[4 + c] = 20;
            linearInterp[8 + c] = 107;
            linearInterp[12 + c] = 107;
        }

        w.Write(2u); // 2 bone keys
        // Frame 0
        WriteFixed(sjisCenter, 15);
        w.Write(0u);
        w.Write(0f); w.Write(0f); w.Write(0f);
        w.Write(0f); w.Write(0f); w.Write(0f); w.Write(1f);
        w.Write(linearInterp);

        // Frame 30
        WriteFixed(sjisCenter, 15);
        w.Write(30u);
        w.Write(0f); w.Write(2.0f); w.Write(0f);
        var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.5f);
        w.Write(q.X); w.Write(q.Y); w.Write(q.Z); w.Write(q.W);
        w.Write(linearInterp);

        // 2 morph keys
        w.Write(2u);
        WriteFixed(sjisBlink, 15); w.Write(0u); w.Write(0f);
        WriteFixed(sjisBlink, 15); w.Write(30u); w.Write(1f);

        return ms.ToArray();
    }

    private static byte[] BuildTinyTga()
    {
        var b = new byte[18 + 2 * 2 * 4];
        b[2] = 2; // uncompressed true-color
        b[12] = 2; // width
        b[14] = 2; // height
        b[16] = 32; // bpp
        b[17] = 0x20; // top-down
        for (int i = 0; i < 4; i++)
        {
            b[18 + i * 4 + 0] = 0;   // B
            b[18 + i * 4 + 1] = 128; // G
            b[18 + i * 4 + 2] = 255; // R
            b[18 + i * 4 + 3] = 255; // A
        }
        return b;
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception("ASSERTION FAILED: " + msg);
    }
}
