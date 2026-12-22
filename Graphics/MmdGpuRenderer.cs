using System.Numerics;
using System.Runtime.InteropServices;
using MmdAvatar.Mmd;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.D3D11_BLEND;
using static TerraFX.Interop.DirectX.D3D11_COMPARISON_FUNC;
using static TerraFX.Interop.DirectX.D3D11_CPU_ACCESS_FLAG;
using static TerraFX.Interop.DirectX.D3D11_CULL_MODE;
using static TerraFX.Interop.DirectX.D3D11_FILTER;
using static TerraFX.Interop.DirectX.D3D11_MAP;
using static TerraFX.Interop.DirectX.D3D11_RESOURCE_MISC_FLAG;
using static TerraFX.Interop.DirectX.D3D11_TEXTURE_ADDRESS_MODE;
using static TerraFX.Interop.DirectX.D3D11_USAGE;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace MmdAvatar.Graphics;

public readonly record struct RenderSettings(
    float OutlineThickness = 0.0020f,
    float Brightness = 1.05f,
    bool EnableOutline = true,
    bool EnableDepthOcclusion = true,
    bool EnableContactShadow = true,
    float DepthBias = 0.0f,
    float SceneDepthScaleU = 1.0f,
    float SceneDepthScaleV = 1.0f,
    float CelShadowSoftness = 0.04f,
    bool ForceTwoSided = false,
    bool HideHeadMaterials = false,
    HashSet<int>? HiddenMaterials = null,
    Vector3 LightDirection = default,
    Vector3 KeyLightColor = default,
    Vector3 AmbientSkyColor = default,
    Vector3 AmbientGroundColor = default,
    float GameLightingBlend = 0.0f,
    float MinAmbientFloor = 0.52f,
    float ExtraCelSoftness = 0.0f);

/// <summary>
/// Private DX11 deferred-context Skinned MMD Renderer with native Reversed-Z / Standard-Z
/// depth buffer support, FFXIV scene-depth occlusion, Toon + SphereMap shading,
/// backface anime outlines, and contact shadow.
/// </summary>
public sealed unsafe class MmdGpuRenderer : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct GpuVertex
    {
        public Vector3 Position;
        public Vector3 Normal;
        public Vector2 Uv;
        public uint Bone0, Bone1, Bone2, Bone3;
        public float Weight0, Weight1, Weight2, Weight3;
        public float EdgeScale;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShadowVertex
    {
        public Vector3 Position;
        public Vector2 Uv;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FrameConstants
    {
        public Matrix4x4 Model;
        public Matrix4x4 View;
        public Matrix4x4 ViewProjection;
        public Vector4 CameraPosAndOutline;
        public Vector4 LightDirAndAmbient;
        public Vector4 ScreenParams;
        public Vector4 DepthParams;
        public Vector4 KeyLightColorAndBlend;
        public Vector4 AmbientSkyAndFloor;
        public Vector4 AmbientGroundAndSoft;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MaterialConstants
    {
        public Vector4 DiffuseColor;
        public Vector4 SpecularAndPower;
        public Vector4 AmbientAndSphereMode;
        public Vector4 EdgeColor;
        public Vector4 MaterialFlags;
    }

    private struct GpuMaterial
    {
        public int Index;
        public int IndexOffset;
        public int IndexCount;
        public bool TwoSided;
        public bool HasEdge;
        public bool Transparent;
        public bool IsHeadOrHair;
        public MaterialConstants Constants;
        public nint AlbedoSrv;
        public nint SphereSrv;
        public nint ToonSrv;
    }

    private ID3D11Device* dev;
    private ID3D11DeviceContext* deferred;
    private ID3D11VertexShader* vsMain, vsOutline, vsShadow;
    private ID3D11PixelShader* psMain, psOutline, psShadow;
    private ID3D11InputLayout* mainLayout, shadowLayout;
    private ID3D11Buffer* frameCb, materialCb;
    private ID3D11Buffer* shadowVb, shadowIb;
    private ID3D11SamplerState* linearWrap, linearClamp;
    private ID3D11RasterizerState* cullBack, cullFront, cullNone;
    private ID3D11DepthStencilState* depthWriteStd, depthReadOnlyStd;
    private ID3D11DepthStencilState* depthWriteRev, depthReadOnlyRev;
    private ID3D11BlendState* premultBlend;

    // Render target resources (resized dynamically to viewport)
    private ID3D11Texture2D* colorTarget;
    private ID3D11RenderTargetView* rtv;
    private ID3D11ShaderResourceView* outputSrv;
    private ID3D11DepthStencilView* dsv;
    private uint rtWidth, rtHeight;

    // Shared fallbacks
    private nint whiteSrv;
    private readonly nint[] sharedToonSrvs = new nint[10];

    // Active PMX model GPU buffers
    private ID3D11Buffer* vertexBuffer;
    private ID3D11Buffer* indexBuffer;
    private ID3D11Buffer* bonePaletteBuffer;
    private ID3D11ShaderResourceView* bonePaletteSrv;
    private ID3D11Buffer* morphBuffer;
    private ID3D11ShaderResourceView* morphSrv;
    private int loadedBoneCount;
    private int loadedVertexCount;
    private GpuMaterial[] gpuMaterials = [];
    private int[] opaqueMaterials = [];
    private int[] transparentMaterials = [];

    private readonly List<nint> permanentHandles = [];
    private readonly List<nint> sizedHandles = [];
    private readonly List<nint> modelHandles = [];

    public bool HasModel => vertexBuffer != null && indexBuffer != null && gpuMaterials.Length > 0;
    public ID3D11Texture2D* OutputTexture => colorTarget;
    public nint DevicePointer => (nint)dev;
    public long FramesRendered { get; private set; }

    // Live render diagnostics
    public bool LastReversedZ { get; private set; }
    public bool LastDepthBound { get; private set; }
    public float LastCameraDistance { get; private set; }
    public float LastModelNdcZ { get; private set; }
    public float LastProbeZ1m { get; private set; }
    public float LastProbeZ10m { get; private set; }
    public uint LastSceneDepthWidth { get; private set; }
    public uint LastSceneDepthHeight { get; private set; }
    public uint LastRenderWidth => rtWidth;
    public uint LastRenderHeight => rtHeight;

    public MmdGpuRenderer(ID3D11Device* device)
    {
        if (device == null) throw new ArgumentNullException(nameof(device));
        dev = device;
        dev->AddRef();
        Keep(dev, permanentHandles);

        try
        {
            ID3D11DeviceContext* ctx = null;
            Check(dev->CreateDeferredContext(0, &ctx));
            deferred = ctx;
            Keep(ctx, permanentHandles);

            InitPipelineStates();
            InitSharedTextures();
            InitShadowQuad();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void LoadModel(PmxModel model)
    {
        FreeHandles(modelHandles);
        vertexBuffer = null;
        indexBuffer = null;
        bonePaletteBuffer = null;
        bonePaletteSrv = null;
        morphBuffer = null;
        morphSrv = null;
        gpuMaterials = [];
        opaqueMaterials = [];
        transparentMaterials = [];
        loadedBoneCount = 0;
        loadedVertexCount = 0;

        if (model.Vertices.Length == 0 || model.Indices.Length == 0)
            return;

        loadedVertexCount = model.Vertices.Length;
        loadedBoneCount = Math.Max(1, model.Bones.Length);

        var gpuVerts = new GpuVertex[model.Vertices.Length];
        for (int i = 0; i < model.Vertices.Length; i++)
        {
            ref readonly var v = ref model.Vertices[i];
            gpuVerts[i] = new GpuVertex
            {
                Position = v.Position,
                Normal = v.Normal,
                Uv = v.Uv,
                Bone0 = (uint)Math.Clamp(v.Bone0, 0, loadedBoneCount - 1),
                Bone1 = (uint)Math.Clamp(v.Bone1, 0, loadedBoneCount - 1),
                Bone2 = (uint)Math.Clamp(v.Bone2, 0, loadedBoneCount - 1),
                Bone3 = (uint)Math.Clamp(v.Bone3, 0, loadedBoneCount - 1),
                Weight0 = v.Bone0 >= 0 ? v.Weight0 : 0f,
                Weight1 = v.Bone1 >= 0 ? v.Weight1 : 0f,
                Weight2 = v.Bone2 >= 0 ? v.Weight2 : 0f,
                Weight3 = v.Bone3 >= 0 ? v.Weight3 : 0f,
                EdgeScale = v.EdgeScale,
            };
        }

        fixed (GpuVertex* pV = gpuVerts)
            vertexBuffer = CreateBuffer(pV, (uint)(gpuVerts.Length * sizeof(GpuVertex)), D3D11_BIND_VERTEX_BUFFER, D3D11_USAGE_IMMUTABLE, 0, 0, 0, modelHandles);

        fixed (uint* pI = model.Indices)
            indexBuffer = CreateBuffer(pI, (uint)(model.Indices.Length * sizeof(uint)), D3D11_BIND_INDEX_BUFFER, D3D11_USAGE_IMMUTABLE, 0, 0, 0, modelHandles);

        bonePaletteBuffer = CreateBuffer(null, (uint)(loadedBoneCount * sizeof(Matrix4x4)),
            D3D11_BIND_SHADER_RESOURCE, D3D11_USAGE_DYNAMIC, (uint)D3D11_CPU_ACCESS_WRITE,
            (uint)D3D11_RESOURCE_MISC_BUFFER_STRUCTURED, (uint)sizeof(Matrix4x4), modelHandles);
        bonePaletteSrv = CreateStructuredSrv(bonePaletteBuffer, (uint)loadedBoneCount, modelHandles);

        morphBuffer = CreateBuffer(null, (uint)(loadedVertexCount * sizeof(Vector3)),
            D3D11_BIND_SHADER_RESOURCE, D3D11_USAGE_DYNAMIC, (uint)D3D11_CPU_ACCESS_WRITE,
            (uint)D3D11_RESOURCE_MISC_BUFFER_STRUCTURED, (uint)sizeof(Vector3), modelHandles);
        morphSrv = CreateStructuredSrv(morphBuffer, (uint)loadedVertexCount, modelHandles);

        var texSrvs = new nint[model.Textures.Length];
        var texHasSemiAlpha = new bool[model.Textures.Length];
        for (int i = 0; i < model.Textures.Length; i++)
        {
            string fullPath = string.IsNullOrEmpty(model.BaseDirectory)
                ? model.Textures[i]
                : Path.Combine(model.BaseDirectory, model.Textures[i]);
            var img = TextureLoader.LoadFile(fullPath);
            texHasSemiAlpha[i] = HasSemiTransparentPixels(img);
            texSrvs[i] = UploadTexture(img, modelHandles);
        }

        gpuMaterials = new GpuMaterial[model.Materials.Length];
        var opaqueIdx = new List<int>();
        var transIdx = new List<int>();

        for (int i = 0; i < model.Materials.Length; i++)
        {
            var m = model.Materials[i];
            nint albedo = (uint)m.TextureIndex < (uint)texSrvs.Length ? texSrvs[m.TextureIndex] : whiteSrv;
            nint sphere = (uint)m.SphereTextureIndex < (uint)texSrvs.Length ? texSrvs[m.SphereTextureIndex] : whiteSrv;
            nint toon = m.SharedToon
                ? sharedToonSrvs[Math.Clamp(m.ToonIndex, 0, 9)]
                : ((uint)m.ToonIndex < (uint)texSrvs.Length ? texSrvs[m.ToonIndex] : sharedToonSrvs[0]);

            bool hasTex = (uint)m.TextureIndex < (uint)texSrvs.Length;
            bool hasSphere = (uint)m.SphereTextureIndex < (uint)texSrvs.Length && m.SphereMode is PmxSphereMode.Multiply or PmxSphereMode.Add;
            bool semiAlphaTex = hasTex && texHasSemiAlpha[m.TextureIndex];
            bool isOverlayMat = IsFacialOverlayMaterial(m.Name, m.NameEn);
            bool transparent = m.Diffuse.W < 0.995f || isOverlayMat || (semiAlphaTex && IsFaceOrSkinMaterial(m.Name, m.NameEn));
            bool isFaceNpr = IsFaceOrSkinMaterial(m.Name, m.NameEn);
            bool isHeadOrHair = IsHeadOrHairMaterial(m.Name, m.NameEn);

            gpuMaterials[i] = new GpuMaterial
            {
                Index = i,
                IndexOffset = m.IndexOffset,
                IndexCount = m.IndexCount,
                TwoSided = (m.Flags & PmxMaterialFlags.NoCull) != 0,
                HasEdge = (m.Flags & PmxMaterialFlags.HasEdge) != 0 && m.EdgeSize > 0.001f && m.EdgeColor.W > 0.01f && !isOverlayMat,
                Transparent = transparent,
                IsHeadOrHair = isHeadOrHair,
                AlbedoSrv = albedo,
                SphereSrv = sphere,
                ToonSrv = toon,
                Constants = new MaterialConstants
                {
                    DiffuseColor = m.Diffuse,
                    SpecularAndPower = new Vector4(m.Specular, MathF.Max(1f, m.SpecularPower)),
                    AmbientAndSphereMode = new Vector4(m.Ambient, (float)(byte)m.SphereMode),
                    EdgeColor = m.EdgeColor,
                    MaterialFlags = new Vector4(m.EdgeSize, hasTex ? 1f : 0f, hasSphere ? 1f : 0f, isFaceNpr ? 1f : 0f),
                },
            };

            if (transparent) transIdx.Add(i);
            else opaqueIdx.Add(i);
        }

        opaqueMaterials = opaqueIdx.ToArray();
        transparentMaterials = transIdx.ToArray();
    }

    /// <summary>
    /// Renders the skinned MMD model into an offscreen RGBA8 texture using the exact
    /// native depth convention (Reversed-Z or Standard-Z) of ViewProjectionMatrix.
    /// </summary>
    public nint Draw(
        ID3D11DeviceContext* immediate,
        ID3D11ShaderResourceView* sceneDepthSrv,
        MmdPoseSolver solver,
        in Matrix4x4 worldModelMatrix,
        in Matrix4x4 viewMatrix,
        in Matrix4x4 projectionMatrix,
        in Matrix4x4 viewProjectionMatrix,
        uint width,
        uint height,
        in RenderSettings settings)
    {
        if (immediate == null || deferred == null || !HasModel || width < 16 || height < 16 || width > 8192 || height > 8192)
            return 0;
        if (!Matrix4x4.Invert(viewMatrix, out var invView))
            return 0;

        EnsureTargets(width, height);

        // Validate scene depth SRV and query its dimensions for diagnostics
        ID3D11ShaderResourceView* validDepth = null;
        LastSceneDepthWidth = 0;
        LastSceneDepthHeight = 0;
        if (settings.EnableDepthOcclusion && sceneDepthSrv != null)
        {
            D3D11_SHADER_RESOURCE_VIEW_DESC d;
            sceneDepthSrv->GetDesc(&d);
            if (d.ViewDimension == D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D)
            {
                validDepth = sceneDepthSrv;
                ID3D11Resource* res = null;
                sceneDepthSrv->GetResource(&res);
                if (res != null)
                {
                    try
                    {
                        D3D11_TEXTURE2D_DESC td;
                        ((ID3D11Texture2D*)res)->GetDesc(&td);
                        LastSceneDepthWidth = td.Width;
                        LastSceneDepthHeight = td.Height;
                    }
                    finally
                    {
                        res->Release();
                    }
                }
            }
        }
        LastDepthBound = validDepth != null;

        // Detect Reversed-Z directly by probing 1m vs 10m along camera forward in ViewProjectionMatrix
        Vector3 camPos = invView.Translation;
        Vector3 modelAnchor = worldModelMatrix.Translation + new Vector3(0f, 0.85f, 0f);
        Vector3 toModel = modelAnchor - camPos;
        LastCameraDistance = toModel.Length();
        Vector3 probeDir = LastCameraDistance > 1e-4f ? toModel / LastCameraDistance : -Vector3.UnitZ;

        var c1 = Vector4.Transform(new Vector4(camPos + probeDir * 1.0f, 1f), viewProjectionMatrix);
        var c10 = Vector4.Transform(new Vector4(camPos + probeDir * 10.0f, 1f), viewProjectionMatrix);
        var cm = Vector4.Transform(new Vector4(modelAnchor, 1f), viewProjectionMatrix);

        float z1 = MathF.Abs(c1.W) > 1e-6f ? c1.Z / c1.W : 0f;
        float z10 = MathF.Abs(c10.W) > 1e-6f ? c10.Z / c10.W : 1f;
        LastProbeZ1m = z1;
        LastProbeZ10m = z10;
        LastModelNdcZ = MathF.Abs(cm.W) > 1e-6f ? cm.Z / cm.W : float.NaN;

        // Reversed-Z has closer points at HIGHER NDC Z (z1 > z10)
        bool reversedZ = z1 > z10;
        LastReversedZ = reversedZ;

        // Upload Bone Palette & Morphs
        UploadDynamic(bonePaletteBuffer, solver.SkinningMatrices.AsSpan(0, Math.Min(loadedBoneCount, solver.SkinningMatrices.Length)));
        if (solver.VertexMorphsDirty)
        {
            UploadDynamic(morphBuffer, solver.VertexMorphOffsets.AsSpan(0, Math.Min(loadedVertexCount, solver.VertexMorphOffsets.Length)));
            solver.ClearVertexMorphDirty();
        }

        var lightDir = settings.LightDirection.LengthSquared() > 1e-4f
            ? Vector3.Normalize(settings.LightDirection)
            : Vector3.Normalize(new Vector3(0.45f, 0.85f, 0.35f));

        var keyCol = settings.KeyLightColor.LengthSquared() > 1e-4f ? settings.KeyLightColor : Vector3.One;
        var skyCol = settings.AmbientSkyColor.LengthSquared() > 1e-4f ? settings.AmbientSkyColor : new Vector3(0.76f, 0.80f, 0.86f);
        var gndCol = settings.AmbientGroundColor.LengthSquared() > 1e-4f ? settings.AmbientGroundColor : new Vector3(0.56f, 0.54f, 0.58f);

        var frame = new FrameConstants
        {
            Model = worldModelMatrix,
            View = viewMatrix,
            ViewProjection = viewProjectionMatrix,
            CameraPosAndOutline = new Vector4(camPos, settings.OutlineThickness),
            LightDirAndAmbient = new Vector4(lightDir, settings.Brightness),
            ScreenParams = new Vector4(1f / width, 1f / height, validDepth != null ? 1f : 0f, reversedZ ? 1f : 0f),
            DepthParams = new Vector4(settings.DepthBias, settings.SceneDepthScaleU, settings.SceneDepthScaleV, settings.CelShadowSoftness),
            KeyLightColorAndBlend = new Vector4(keyCol, Math.Clamp(settings.GameLightingBlend, 0f, 1f)),
            AmbientSkyAndFloor = new Vector4(skyCol, Math.Clamp(settings.MinAmbientFloor, 0.15f, 0.90f)),
            AmbientGroundAndSoft = new Vector4(gndCol, Math.Clamp(settings.ExtraCelSoftness, 0f, 0.18f)),
        };
        WriteConstantBuffer(frameCb, frame);

        // Select native depth states & clear value matching Reversed-Z vs Standard-Z
        var dsWrite = reversedZ ? depthWriteRev : depthWriteStd;
        var dsReadOnly = reversedZ ? depthReadOnlyRev : depthReadOnlyStd;
        float clearDepth = reversedZ ? 0.0f : 1.0f;

        Vector4 clear = Vector4.Zero;
        deferred->ClearRenderTargetView(rtv, (float*)&clear);
        deferred->ClearDepthStencilView(dsv, (uint)D3D11_CLEAR_FLAG.D3D11_CLEAR_DEPTH, clearDepth, 0);

        var targetRtv = rtv;
        deferred->OMSetRenderTargets(1, &targetRtv, dsv);
        deferred->OMSetBlendState(premultBlend, null, uint.MaxValue);

        var vp = new D3D11_VIEWPORT { Width = width, Height = height, MaxDepth = 1f };
        deferred->RSSetViewports(1, &vp);
        deferred->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);

        var cb0 = frameCb;
        var cb1 = materialCb;
        deferred->VSSetConstantBuffers(0, 1, &cb0);
        deferred->PSSetConstantBuffers(0, 1, &cb0);
        deferred->VSSetConstantBuffers(1, 1, &cb1);
        deferred->PSSetConstantBuffers(1, 1, &cb1);

        var sam0 = linearWrap;
        var sam1 = linearClamp;
        deferred->PSSetSamplers(0, 1, &sam0);
        deferred->PSSetSamplers(1, 1, &sam1);
        deferred->PSSetShaderResources(4, 1, &validDepth);

        // Pass 0: Soft contact shadow under character feet
        if (settings.EnableContactShadow)
        {
            uint shStride = (uint)sizeof(ShadowVertex), shOff = 0;
            var svb = shadowVb;
            deferred->IASetInputLayout(shadowLayout);
            deferred->IASetVertexBuffers(0, 1, &svb, &shStride, &shOff);
            deferred->IASetIndexBuffer(shadowIb, DXGI_FORMAT_R16_UINT, 0);
            deferred->VSSetShader(vsShadow, null, 0);
            deferred->PSSetShader(psShadow, null, 0);
            deferred->RSSetState(cullNone);
            deferred->OMSetDepthStencilState(dsReadOnly, 0);
            deferred->DrawIndexed(6, 0, 0);
        }

        // Bind skinned model geometry & structured buffers
        uint vStride = (uint)sizeof(GpuVertex), vOff = 0;
        var vb = vertexBuffer;
        deferred->IASetInputLayout(mainLayout);
        deferred->IASetVertexBuffers(0, 1, &vb, &vStride, &vOff);
        deferred->IASetIndexBuffer(indexBuffer, DXGI_FORMAT_R32_UINT, 0);

        var boneSrv = bonePaletteSrv;
        var mSrv = morphSrv;
        deferred->VSSetShaderResources(0, 1, &boneSrv);
        deferred->VSSetShaderResources(5, 1, &mSrv);

        // Pass 1: Opaque Main MMD Toon + SphereMap Shading (writes depth first!)
        deferred->VSSetShader(vsMain, null, 0);
        deferred->PSSetShader(psMain, null, 0);
        deferred->OMSetDepthStencilState(dsWrite, 0);
        DrawMaterialList(opaqueMaterials, solver, settings);

        // Pass 2: Backface Outlines (tested against Pass 1 depth so outlines never eat front faces!)
        if (settings.EnableOutline && settings.OutlineThickness > 0.0001f)
        {
            deferred->VSSetShader(vsOutline, null, 0);
            deferred->PSSetShader(psOutline, null, 0);
            deferred->RSSetState(cullFront);
            deferred->OMSetDepthStencilState(dsWrite, 0);

            for (int k = 0; k < opaqueMaterials.Length; k++)
            {
                ref readonly var mat = ref gpuMaterials[opaqueMaterials[k]];
                if (!mat.HasEdge || mat.IndexCount <= 0) continue;
                if (IsMaterialHidden(mat, settings)) continue;
                var mc = ResolveMaterialConstants(mat, solver);
                if (mc.DiffuseColor.W < 0.02f || mc.EdgeColor.W < 0.02f) continue;
                WriteConstantBuffer(materialCb, mc);
                deferred->DrawIndexed((uint)mat.IndexCount, (uint)mat.IndexOffset, 0);
            }
        }

        // Pass 3: Transparent materials (depth-read only)
        if (transparentMaterials.Length > 0)
        {
            deferred->VSSetShader(vsMain, null, 0);
            deferred->PSSetShader(psMain, null, 0);
            deferred->OMSetDepthStencilState(dsReadOnly, 0);
            DrawMaterialList(transparentMaterials, solver, settings);
        }

        ID3D11CommandList* cmdList = null;
        Check(deferred->FinishCommandList(false, &cmdList));
        try
        {
            immediate->ExecuteCommandList(cmdList, true);
        }
        finally
        {
            cmdList->Release();
        }

        FramesRendered++;
        return (nint)outputSrv;
    }

    private static bool IsMaterialHidden(in GpuMaterial mat, in RenderSettings settings)
    {
        if (settings.HideHeadMaterials && mat.IsHeadOrHair) return true;
        if (settings.HiddenMaterials != null && settings.HiddenMaterials.Contains(mat.Index)) return true;
        return false;
    }

    private static MaterialConstants ResolveMaterialConstants(in GpuMaterial mat, MmdPoseSolver solver)
    {
        var mc = mat.Constants;
        if ((uint)mat.Index < (uint)solver.MaterialDiffuseOverride.Length)
        {
            mc.DiffuseColor = solver.MaterialDiffuseOverride[mat.Index];
            mc.EdgeColor = solver.MaterialEdgeOverride[mat.Index];
        }
        return mc;
    }

    private void DrawMaterialList(int[] list, MmdPoseSolver solver, in RenderSettings settings)
    {
        for (int k = 0; k < list.Length; k++)
        {
            ref readonly var mat = ref gpuMaterials[list[k]];
            if (mat.IndexCount <= 0 || IsMaterialHidden(mat, settings)) continue;
            var mc = ResolveMaterialConstants(mat, solver);
            if (mc.DiffuseColor.W < 0.01f) continue;

            WriteConstantBuffer(materialCb, mc);
            deferred->RSSetState((settings.ForceTwoSided || mat.TwoSided) ? cullNone : cullBack);

            var aSrv = (ID3D11ShaderResourceView*)mat.AlbedoSrv;
            var sSrv = (ID3D11ShaderResourceView*)mat.SphereSrv;
            var tSrv = (ID3D11ShaderResourceView*)mat.ToonSrv;
            deferred->PSSetShaderResources(1, 1, &aSrv);
            deferred->PSSetShaderResources(2, 1, &sSrv);
            deferred->PSSetShaderResources(3, 1, &tSrv);

            deferred->DrawIndexed((uint)mat.IndexCount, (uint)mat.IndexOffset, 0);
        }
    }

    private static bool HasSemiTransparentPixels(DecodedImage img)
    {
        var px = img.RgbaPixels;
        int step = Math.Max(4, (px.Length / 4096) & ~3);
        for (int i = 3; i < px.Length; i += step)
            if (px[i] is > 8 and < 245) return true;
        return false;
    }

    private static bool IsFacialOverlayMaterial(string jp, string en)
    {
        string combined = $"{jp} {en}".ToLowerInvariant();
        string[] keywords = ["照れ", "赤面", "青ざめ", "汗", "涙", "表情", "顔影", "blush", "cheek", "sweat", "tear", "gloom", "shadow_face"];
        foreach (var kw in keywords)
            if (combined.Contains(kw, StringComparison.Ordinal))
                return true;
        return false;
    }

    private static bool IsHeadOrHairMaterial(string jp, string en)
    {
        string combined = $"{jp} {en}".ToLowerInvariant();
        string[] keywords = ["顔", "脸", "頭", "头", "髪", "发", "目", "眼", "瞳", "眉", "まつげ", "睫", "口", "歯", "舌", "耳", "頬", "カチューシャ", "髪飾", "face", "head", "hair", "eye", "lash", "brow", "mouth", "teeth", "tongue", "blush", "ear"];
        foreach (var kw in keywords)
            if (combined.Contains(kw, StringComparison.Ordinal))
                return true;
        return false;
    }

    private static bool IsFaceOrSkinMaterial(string jp, string en)
    {
        string combined = $"{jp} {en}".ToLowerInvariant();
        string[] keywords = ["顔", "脸", "肌", "肤", "頬", "口", "目", "眼", "眉", "face", "skin", "head", "eye", "mouth", "brow", "cheek"];
        foreach (var kw in keywords)
            if (combined.Contains(kw, StringComparison.Ordinal))
                return true;
        return false;
    }

    private void InitPipelineStates()
    {
        var hlsl = ShaderCompiler.LoadEmbeddedHlsl();
        var vsMainBin = ShaderCompiler.Compile(hlsl, "VS_Main", "vs_5_0");
        var psMainBin = ShaderCompiler.Compile(hlsl, "PS_Main", "ps_5_0");
        var vsOutBin = ShaderCompiler.Compile(hlsl, "VS_Outline", "vs_5_0");
        var psOutBin = ShaderCompiler.Compile(hlsl, "PS_Outline", "ps_5_0");
        var vsShBin = ShaderCompiler.Compile(hlsl, "VS_Shadow", "vs_5_0");
        var psShBin = ShaderCompiler.Compile(hlsl, "PS_Shadow", "ps_5_0");

        vsMain = CreateVs(vsMainBin);
        psMain = CreatePs(psMainBin);
        vsOutline = CreateVs(vsOutBin);
        psOutline = CreatePs(psOutBin);
        vsShadow = CreateVs(vsShBin);
        psShadow = CreatePs(psShBin);

        fixed (byte* pVs = vsMainBin,
                     sPos = "POSITION\0"u8,
                     sNorm = "NORMAL\0"u8,
                     sTex = "TEXCOORD\0"u8,
                     sIdx = "BLENDINDICES\0"u8,
                     sWgt = "BLENDWEIGHT\0"u8)
        {
            D3D11_INPUT_ELEMENT_DESC* el = stackalloc D3D11_INPUT_ELEMENT_DESC[6];
            el[0] = new() { SemanticName = (sbyte*)sPos, Format = DXGI_FORMAT_R32G32B32_FLOAT, AlignedByteOffset = 0 };
            el[1] = new() { SemanticName = (sbyte*)sNorm, Format = DXGI_FORMAT_R32G32B32_FLOAT, AlignedByteOffset = 12 };
            el[2] = new() { SemanticName = (sbyte*)sTex, SemanticIndex = 0, Format = DXGI_FORMAT_R32G32_FLOAT, AlignedByteOffset = 24 };
            el[3] = new() { SemanticName = (sbyte*)sIdx, Format = DXGI_FORMAT_R32G32B32A32_UINT, AlignedByteOffset = 32 };
            el[4] = new() { SemanticName = (sbyte*)sWgt, Format = DXGI_FORMAT_R32G32B32A32_FLOAT, AlignedByteOffset = 48 };
            el[5] = new() { SemanticName = (sbyte*)sTex, SemanticIndex = 1, Format = DXGI_FORMAT_R32_FLOAT, AlignedByteOffset = 64 };
            ID3D11InputLayout* il = null;
            Check(dev->CreateInputLayout(el, 6, pVs, (nuint)vsMainBin.Length, &il));
            mainLayout = il;
            Keep(il, permanentHandles);
        }

        fixed (byte* pVs = vsShBin, sPos = "POSITION\0"u8, sTex = "TEXCOORD\0"u8)
        {
            D3D11_INPUT_ELEMENT_DESC* el = stackalloc D3D11_INPUT_ELEMENT_DESC[2];
            el[0] = new() { SemanticName = (sbyte*)sPos, Format = DXGI_FORMAT_R32G32B32_FLOAT, AlignedByteOffset = 0 };
            el[1] = new() { SemanticName = (sbyte*)sTex, Format = DXGI_FORMAT_R32G32_FLOAT, AlignedByteOffset = 12 };
            ID3D11InputLayout* il = null;
            Check(dev->CreateInputLayout(el, 2, pVs, (nuint)vsShBin.Length, &il));
            shadowLayout = il;
            Keep(il, permanentHandles);
        }

        frameCb = CreateBuffer(null, (uint)sizeof(FrameConstants), D3D11_BIND_CONSTANT_BUFFER, D3D11_USAGE_DYNAMIC, (uint)D3D11_CPU_ACCESS_WRITE, 0, 0, permanentHandles);
        materialCb = CreateBuffer(null, (uint)sizeof(MaterialConstants), D3D11_BIND_CONSTANT_BUFFER, D3D11_USAGE_DYNAMIC, (uint)D3D11_CPU_ACCESS_WRITE, 0, 0, permanentHandles);

        linearWrap = CreateSampler(D3D11_TEXTURE_ADDRESS_WRAP);
        linearClamp = CreateSampler(D3D11_TEXTURE_ADDRESS_CLAMP);

        cullBack = CreateRasterizer(D3D11_CULL_BACK);
        cullFront = CreateRasterizer(D3D11_CULL_FRONT);
        cullNone = CreateRasterizer(D3D11_CULL_NONE);

        depthWriteStd = CreateDepthState(D3D11_COMPARISON_LESS_EQUAL, true);
        depthReadOnlyStd = CreateDepthState(D3D11_COMPARISON_LESS_EQUAL, false);
        depthWriteRev = CreateDepthState(D3D11_COMPARISON_GREATER_EQUAL, true);
        depthReadOnlyRev = CreateDepthState(D3D11_COMPARISON_GREATER_EQUAL, false);

        var bd = new D3D11_BLEND_DESC();
        bd.RenderTarget[0] = new D3D11_RENDER_TARGET_BLEND_DESC
        {
            BlendEnable = true,
            SrcBlend = D3D11_BLEND_ONE,
            DestBlend = D3D11_BLEND_INV_SRC_ALPHA,
            BlendOp = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
            SrcBlendAlpha = D3D11_BLEND_ONE,
            DestBlendAlpha = D3D11_BLEND_INV_SRC_ALPHA,
            BlendOpAlpha = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
            RenderTargetWriteMask = 15,
        };
        ID3D11BlendState* bs = null;
        Check(dev->CreateBlendState(&bd, &bs));
        premultBlend = bs;
        Keep(bs, permanentHandles);
    }

    private ID3D11DepthStencilState* CreateDepthState(D3D11_COMPARISON_FUNC func, bool write)
    {
        var ds = new D3D11_DEPTH_STENCIL_DESC
        {
            DepthEnable = true,
            DepthFunc = func,
            DepthWriteMask = write
                ? D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ALL
                : D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ZERO,
        };
        ID3D11DepthStencilState* dss = null;
        Check(dev->CreateDepthStencilState(&ds, &dss));
        Keep(dss, permanentHandles);
        return dss;
    }

    private void InitSharedTextures()
    {
        whiteSrv = UploadTexture(TextureLoader.CreateSolid(255, 255, 255, 255), permanentHandles);
        for (int i = 0; i < 10; i++)
            sharedToonSrvs[i] = UploadTexture(TextureLoader.CreateSharedToon(i), permanentHandles);
    }

    private void InitShadowQuad()
    {
        const float r = 0.42f;
        const float y = 0.008f;
        ShadowVertex[] verts =
        [
            new() { Position = new(-r, y, -r), Uv = new(0, 0) },
            new() { Position = new(r, y, -r), Uv = new(1, 0) },
            new() { Position = new(r, y, r), Uv = new(1, 1) },
            new() { Position = new(-r, y, r), Uv = new(0, 1) },
        ];
        ushort[] idx = [0, 1, 2, 0, 2, 3];
        fixed (ShadowVertex* pv = verts)
            shadowVb = CreateBuffer(pv, (uint)(verts.Length * sizeof(ShadowVertex)), D3D11_BIND_VERTEX_BUFFER, D3D11_USAGE_IMMUTABLE, 0, 0, 0, permanentHandles);
        fixed (ushort* pi = idx)
            shadowIb = CreateBuffer(pi, (uint)(idx.Length * sizeof(ushort)), D3D11_BIND_INDEX_BUFFER, D3D11_USAGE_IMMUTABLE, 0, 0, 0, permanentHandles);
    }

    private void EnsureTargets(uint w, uint h)
    {
        if (w == rtWidth && h == rtHeight && colorTarget != null) return;
        deferred->ClearState();
        FreeHandles(sizedHandles);
        colorTarget = null;
        rtv = null;
        outputSrv = null;
        dsv = null;
        rtWidth = rtHeight = 0;

        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = w,
            Height = h,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_R8G8B8A8_UNORM,
            SampleDesc = new() { Count = 1 },
            Usage = D3D11_USAGE_DEFAULT,
            BindFlags = (uint)(D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE),
        };
        ID3D11Texture2D* tex = null;
        Check(dev->CreateTexture2D(&desc, null, &tex));
        colorTarget = tex;
        Keep(tex, sizedHandles);

        ID3D11RenderTargetView* rt = null;
        Check(dev->CreateRenderTargetView((ID3D11Resource*)tex, null, &rt));
        rtv = rt;
        Keep(rt, sizedHandles);

        ID3D11ShaderResourceView* srv = null;
        Check(dev->CreateShaderResourceView((ID3D11Resource*)tex, null, &srv));
        outputSrv = srv;
        Keep(srv, sizedHandles);

        desc.Format = DXGI_FORMAT_D32_FLOAT;
        desc.BindFlags = (uint)D3D11_BIND_DEPTH_STENCIL;
        ID3D11Texture2D* depthTex = null;
        Check(dev->CreateTexture2D(&desc, null, &depthTex));
        Keep(depthTex, sizedHandles);

        ID3D11DepthStencilView* ds = null;
        Check(dev->CreateDepthStencilView((ID3D11Resource*)depthTex, null, &ds));
        dsv = ds;
        Keep(ds, sizedHandles);

        rtWidth = w;
        rtHeight = h;
    }

    private ID3D11VertexShader* CreateVs(byte[] bin)
    {
        fixed (byte* p = bin)
        {
            ID3D11VertexShader* s = null;
            Check(dev->CreateVertexShader(p, (nuint)bin.Length, null, &s));
            Keep(s, permanentHandles);
            return s;
        }
    }

    private ID3D11PixelShader* CreatePs(byte[] bin)
    {
        fixed (byte* p = bin)
        {
            ID3D11PixelShader* s = null;
            Check(dev->CreatePixelShader(p, (nuint)bin.Length, null, &s));
            Keep(s, permanentHandles);
            return s;
        }
    }

    private ID3D11SamplerState* CreateSampler(D3D11_TEXTURE_ADDRESS_MODE mode)
    {
        var sd = new D3D11_SAMPLER_DESC
        {
            Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR,
            AddressU = mode,
            AddressV = mode,
            AddressW = mode,
            ComparisonFunc = D3D11_COMPARISON_NEVER,
            MaxAnisotropy = 1,
            MaxLOD = float.MaxValue,
        };
        ID3D11SamplerState* s = null;
        Check(dev->CreateSamplerState(&sd, &s));
        Keep(s, permanentHandles);
        return s;
    }

    private ID3D11RasterizerState* CreateRasterizer(D3D11_CULL_MODE cull)
    {
        var rs = new D3D11_RASTERIZER_DESC
        {
            FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID,
            CullMode = cull,
            DepthClipEnable = true,
        };
        ID3D11RasterizerState* r = null;
        Check(dev->CreateRasterizerState(&rs, &r));
        Keep(r, permanentHandles);
        return r;
    }

    private ID3D11Buffer* CreateBuffer(void* initialData, uint byteWidth, D3D11_BIND_FLAG bind, D3D11_USAGE usage, uint cpuAccess, uint miscFlags, uint structStride, List<nint> bucket)
    {
        var desc = new D3D11_BUFFER_DESC
        {
            ByteWidth = byteWidth,
            Usage = usage,
            BindFlags = (uint)bind,
            CPUAccessFlags = cpuAccess,
            MiscFlags = miscFlags,
            StructureByteStride = structStride,
        };
        ID3D11Buffer* buf = null;
        if (initialData != null)
        {
            var init = new D3D11_SUBRESOURCE_DATA { pSysMem = initialData };
            Check(dev->CreateBuffer(&desc, &init, &buf));
        }
        else
        {
            Check(dev->CreateBuffer(&desc, null, &buf));
        }
        Keep(buf, bucket);
        return buf;
    }

    private ID3D11ShaderResourceView* CreateStructuredSrv(ID3D11Buffer* buffer, uint count, List<nint> bucket)
    {
        var desc = new D3D11_SHADER_RESOURCE_VIEW_DESC
        {
            Format = DXGI_FORMAT_UNKNOWN,
            ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_BUFFER,
        };
        desc.Anonymous.Buffer.NumElements = count;
        ID3D11ShaderResourceView* srv = null;
        Check(dev->CreateShaderResourceView((ID3D11Resource*)buffer, &desc, &srv));
        Keep(srv, bucket);
        return srv;
    }

    private nint UploadTexture(DecodedImage img, List<nint> bucket)
    {
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)img.Width,
            Height = (uint)img.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_R8G8B8A8_UNORM,
            SampleDesc = new() { Count = 1 },
            Usage = D3D11_USAGE_IMMUTABLE,
            BindFlags = (uint)D3D11_BIND_SHADER_RESOURCE,
        };
        ID3D11ShaderResourceView* srv = null;
        fixed (byte* px = img.RgbaPixels)
        {
            var data = new D3D11_SUBRESOURCE_DATA { pSysMem = px, SysMemPitch = (uint)(img.Width * 4) };
            ID3D11Texture2D* tex = null;
            Check(dev->CreateTexture2D(&desc, &data, &tex));
            try
            {
                Check(dev->CreateShaderResourceView((ID3D11Resource*)tex, null, &srv));
                Keep(srv, bucket);
            }
            finally
            {
                tex->Release();
            }
        }
        return (nint)srv;
    }

    private void WriteConstantBuffer<T>(ID3D11Buffer* buf, in T value) where T : unmanaged
    {
        D3D11_MAPPED_SUBRESOURCE map;
        Check(deferred->Map((ID3D11Resource*)buf, 0, D3D11_MAP_WRITE_DISCARD, 0, &map));
        *(T*)map.pData = value;
        deferred->Unmap((ID3D11Resource*)buf, 0);
    }

    private void UploadDynamic<T>(ID3D11Buffer* buf, ReadOnlySpan<T> span) where T : unmanaged
    {
        if (span.IsEmpty || buf == null) return;
        D3D11_MAPPED_SUBRESOURCE map;
        Check(deferred->Map((ID3D11Resource*)buf, 0, D3D11_MAP_WRITE_DISCARD, 0, &map));
        fixed (T* src = span)
            Buffer.MemoryCopy(src, map.pData, span.Length * sizeof(T), span.Length * sizeof(T));
        deferred->Unmap((ID3D11Resource*)buf, 0);
    }

    private static void Check(HRESULT hr) => Marshal.ThrowExceptionForHR(hr);
    private static void Keep(void* ptr, List<nint> bucket)
    {
        if (ptr == null) throw new InvalidOperationException("Null DirectX COM pointer.");
        bucket.Add((nint)ptr);
    }

    private static void FreeHandles(List<nint> list)
    {
        for (int i = list.Count - 1; i >= 0; i--)
            ((IUnknown*)list[i])->Release();
        list.Clear();
    }

    public void Dispose()
    {
        FreeHandles(modelHandles);
        FreeHandles(sizedHandles);
        FreeHandles(permanentHandles);
        deferred = null;
        dev = null;
    }
}
