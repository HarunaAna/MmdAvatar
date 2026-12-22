cbuffer FrameConstants : register(b0)
{
    row_major float4x4 Model;
    row_major float4x4 View;
    row_major float4x4 ViewProjection;
    float4 CameraPosAndOutline;   // xyz = world camera pos, w = global outline thickness
    float4 LightDirAndAmbient;    // xyz = normalized light dir, w = brightness boost
    float4 ScreenParams;          // xy = inv render target size, z = use scene depth, w = reversed Z
    float4 DepthParams;           // x = extra depth bias, y = scene depth U scale, z = scene depth V scale, w = cel shadow softness
    float4 KeyLightColorAndBlend; // rgb = live FFXIV key light color, w = game lighting blend weight (0..1)
    float4 AmbientSkyAndFloor;    // rgb = live FFXIV sky ambient color, w = min ambient floor (night face protection)
    float4 AmbientGroundAndSoft;  // rgb = live FFXIV ground ambient color, w = extra cel softness (indoor/rain)
};

cbuffer MaterialConstants : register(b1)
{
    float4 DiffuseColor;          // rgb + alpha
    float4 SpecularAndPower;      // rgb + power
    float4 AmbientAndSphereMode;  // rgb + sphere mode (0=none, 1=mul, 2=add)
    float4 EdgeColor;             // rgba
    float4 MaterialFlags;         // x = edgeSize, y = hasTex, z = hasSphere, w = isFaceNpr (0=normal, 1=face/skin soft NPR)
};

struct BoneMatrix
{
    row_major float4x4 M;
};

StructuredBuffer<BoneMatrix> BonePalette : register(t0);
Texture2D<float4> AlbedoTex : register(t1);
Texture2D<float4> SphereTex : register(t2);
Texture2D<float4> ToonTex : register(t3);
Texture2D<float> SceneDepth : register(t4);
StructuredBuffer<float3> MorphOffsets : register(t5);

SamplerState LinearWrap : register(s0);
SamplerState LinearClamp : register(s1);

struct VIn
{
    float3 Position : POSITION;
    float3 Normal : NORMAL;
    float2 Uv : TEXCOORD0;
    uint4 BoneIndices : BLENDINDICES;
    float4 BoneWeights : BLENDWEIGHT;
    float EdgeScale : TEXCOORD1;
    uint VertexId : SV_VertexID;
};

struct VOut
{
    float4 Clip : SV_POSITION;
    float3 WorldPos : TEXCOORD0;
    float3 WorldNormal : TEXCOORD1;
    float2 Uv : TEXCOORD2;
};

void SkinVertex(VIn v, out float3 skinnedPos, out float3 skinnedNormal)
{
    float3 basePos = v.Position + MorphOffsets[v.VertexId];
    float4 p4 = float4(basePos, 1.0);
    float3 p = float3(0, 0, 0);
    float3 n = float3(0, 0, 0);

    float wSum = 0.0;
    [unroll]
    for (int i = 0; i < 4; i++)
    {
        float w = v.BoneWeights[i];
        if (w > 0.0001)
        {
            row_major float4x4 m = BonePalette[v.BoneIndices[i]].M;
            p += mul(p4, m).xyz * w;
            n += mul(v.Normal, (float3x3)m) * w;
            wSum += w;
        }
    }

    if (wSum < 0.0001)
    {
        skinnedPos = basePos;
        skinnedNormal = v.Normal;
    }
    else
    {
        skinnedPos = p / wSum;
        float nLen = length(n);
        skinnedNormal = nLen > 1e-5 ? (n / nLen) : v.Normal;
    }
}

void ApplySceneDepthClip(float4 clipPos)
{
    if (ScreenParams.z > 0.5)
    {
        uint dw, dh;
        SceneDepth.GetDimensions(dw, dh);
        float2 uv = clipPos.xy * ScreenParams.xy * DepthParams.yz;
        uint2 xy = (uint2)(saturate(uv) * float2(dw, dh));
        xy = min(xy, uint2(dw - 1, dh - 1));
        float sceneZ = SceneDepth.Load(int3(xy, 0));

        if (ScreenParams.w > 0.5)
        {
            // Native Reversed-Z: 1.0 = near, 0.0 = far/sky.
            // Use distance-proportional bias (like Kinesis) so buildings in front always occlude cleanly!
            if (sceneZ > 1e-6)
            {
                float bias = 0.0000015 + clipPos.z * 0.0008 + DepthParams.x;
                clip(clipPos.z + bias - sceneZ);
            }
        }
        else
        {
            // Standard-Z: 0.0 = near, 1.0 = far/sky.
            if (sceneZ < 0.999999)
            {
                float bias = 0.0000015 + (1.0 - clipPos.z) * 0.0008 + DepthParams.x;
                clip(sceneZ + bias - clipPos.z);
            }
        }
    }
}

VOut VS_Main(VIn v)
{
    float3 sp, sn;
    SkinVertex(v, sp, sn);

    float4 world = mul(float4(sp, 1.0), Model);
    float4 clipPos = mul(world, ViewProjection);

    VOut o;
    o.Clip = clipPos;
    o.WorldPos = world.xyz;
    o.WorldNormal = normalize(mul(sn, (float3x3)Model));
    o.Uv = v.Uv;
    return o;
}

float4 PS_Main(VOut i, bool isFrontFace : SV_IsFrontFace) : SV_Target
{
    ApplySceneDepthClip(i.Clip);

    float4 tex = MaterialFlags.y > 0.5 ? AlbedoTex.Sample(LinearWrap, i.Uv) : float4(1, 1, 1, 1);
    float alpha = tex.a * DiffuseColor.a;
    clip(alpha - 0.015);

    // CustomSteve two-sided normal fix: flip normal on back-facing double-sided cloth/hair
    float3 N = normalize(isFrontFace ? i.WorldNormal : -i.WorldNormal);
    float3 V = normalize(CameraPosAndOutline.xyz - i.WorldPos);
    float3 L = normalize(LightDirAndAmbient.xyz);

    float ndl = dot(N, L);
    float halfLambert = saturate(ndl * 0.5 + 0.5);

    // CustomSteve-inspired Anime Cel Shading + MMD Toon ramp + Live FFXIV Scene Lighting
    bool isFaceNpr = MaterialFlags.w > 0.5;
    float gameBlend = saturate(KeyLightColorAndBlend.w);
    float celEdge = saturate(DepthParams.w + AmbientGroundAndSoft.w * gameBlend);
    float celBand = smoothstep(0.46 - celEdge, 0.52 + celEdge, halfLambert);
    float faceBand = smoothstep(0.28, 0.58, halfLambert);

    float3 toonTexCol = ToonTex.Sample(LinearClamp, float2(0.5, 1.0 - halfLambert)).rgb;
    float3 celTint = isFaceNpr
        ? lerp(float3(0.92, 0.87, 0.88), float3(1.0, 1.0, 1.0), faceBand)
        : lerp(float3(0.76, 0.77, 0.83), float3(1.0, 1.0, 1.0), celBand);
    float3 toon = lerp(toonTexCol, celTint, isFaceNpr ? 0.65 : 0.45);

    // Live FFXIV key light & hemisphere sky/ground ambient with anime face brightness floor
    float hemi = N.y * 0.5 + 0.5;
    float3 envKey = lerp(float3(1.0, 1.0, 1.0), KeyLightColorAndBlend.rgb, gameBlend);
    float3 envSky = lerp(float3(1.03, 1.03, 1.05), AmbientSkyAndFloor.rgb * 1.28, gameBlend);
    float3 envGround = lerp(float3(0.94, 0.92, 0.96), AmbientGroundAndSoft.rgb * 1.24, gameBlend);
    float3 hemiAmbient = lerp(envGround, envSky, hemi);

    float minFloor = AmbientSkyAndFloor.w * (isFaceNpr ? 1.08 : 0.86);
    float hemiLuma = max(dot(hemiAmbient, float3(0.299, 0.587, 0.114)), 0.001);
    if (gameBlend > 0.01 && hemiLuma < minFloor)
        hemiAmbient *= (minFloor / hemiLuma);
    float keyLuma = max(dot(envKey, float3(0.299, 0.587, 0.114)), 0.001);
    float keyFloor = minFloor * 1.06;
    if (gameBlend > 0.01 && keyLuma < keyFloor)
        envKey *= (keyFloor / keyLuma);

    // Blend lit side (envKey) and shadow side (hemiAmbient) smoothly for cohesive scene integration
    float litMask = isFaceNpr ? faceBand : celBand;
    float3 sceneLightTint = lerp(hemiAmbient, envKey, lerp(0.35, 0.82, litMask));

    float3 baseColor = tex.rgb * saturate(DiffuseColor.rgb + AmbientAndSphereMode.rgb * 0.50);

    // MMD MatCap / Sphere map
    int sphereMode = (int)(AmbientAndSphereMode.w + 0.5);
    if (MaterialFlags.z > 0.5 && (sphereMode == 1 || sphereMode == 2))
    {
        float3 nView = normalize(mul(N, (float3x3)View));
        float2 sphUv = float2(nView.x * 0.5 + 0.5, -nView.y * 0.5 + 0.5);
        float3 sph = SphereTex.Sample(LinearClamp, sphUv).rgb;
        if (sphereMode == 1)
            baseColor *= sph;
        else
            baseColor += sph * 0.80;
    }

    // Crisp anime specular + Fresnel rim light tinted by live scene key light
    float3 H = normalize(L + V);
    float specPow = max(2.0, SpecularAndPower.w);
    float specTerm = pow(saturate(dot(N, H)), specPow);
    float3 spec = SpecularAndPower.rgb * envKey * specTerm * (isFaceNpr ? 0.08 : 0.30);
    float rim = pow(1.0 - saturate(abs(dot(N, V))), 3.8) * (isFaceNpr ? 0.05 : 0.12);
    float3 rimColor = lerp(float3(0.92, 0.96, 1.0), envKey, gameBlend * 0.85) * rim;

    float3 lit = (baseColor * toon * sceneLightTint + spec + rimColor) * LightDirAndAmbient.w;
    return float4(saturate(lit) * alpha, alpha);
}

VOut VS_Outline(VIn v)
{
    float3 sp, sn;
    SkinVertex(v, sp, sn);

    float4 world = mul(float4(sp, 1.0), Model);
    float3 worldN = normalize(mul(sn, (float3x3)Model));

    float dist = length(CameraPosAndOutline.xyz - world.xyz);
    float thickness = CameraPosAndOutline.w * min(MaterialFlags.x, 2.5) * clamp(v.EdgeScale, 0.0, 2.0) * clamp(dist * 0.25, 0.35, 1.6);
    world.xyz += worldN * thickness;

    float4 clipPos = mul(world, ViewProjection);

    VOut o;
    o.Clip = clipPos;
    o.WorldPos = world.xyz;
    o.WorldNormal = worldN;
    o.Uv = v.Uv;
    return o;
}

float4 PS_Outline(VOut i) : SV_Target
{
    ApplySceneDepthClip(i.Clip);
    float a = EdgeColor.a * DiffuseColor.a;
    clip(a - 0.05);
    float gameBlend = saturate(KeyLightColorAndBlend.w);
    float3 outlineTint = lerp(float3(1.0, 1.0, 1.0), max(AmbientSkyAndFloor.rgb * 1.15, float3(0.45, 0.45, 0.45)), gameBlend * 0.65);
    return float4(saturate(EdgeColor.rgb * outlineTint) * a, a);
}

struct ShadowIn
{
    float3 Position : POSITION;
    float2 Uv : TEXCOORD0;
};

struct ShadowOut
{
    float4 Clip : SV_POSITION;
    float2 Uv : TEXCOORD0;
};

ShadowOut VS_Shadow(ShadowIn v)
{
    float4 world = mul(float4(v.Position, 1.0), Model);
    float4 clipPos = mul(world, ViewProjection);
    ShadowOut o;
    o.Clip = clipPos;
    o.Uv = v.Uv;
    return o;
}

float4 PS_Shadow(ShadowOut i) : SV_Target
{
    ApplySceneDepthClip(i.Clip);
    float2 d = i.Uv * 2.0 - 1.0;
    float r2 = dot(d, d);
    clip(1.0 - r2);
    float a = pow(1.0 - r2, 1.8) * 0.36;
    return float4(0.0, 0.0, 0.0, a);
}
