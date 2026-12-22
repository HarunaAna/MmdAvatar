using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Graphics.Environment;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;

namespace MmdAvatar.Core;

public readonly record struct LiveGameLighting(
    bool Valid,
    Vector3 LightDirection,
    Vector3 KeyLightColor,
    Vector3 AmbientSkyColor,
    Vector3 AmbientGroundColor,
    float DayHours,
    bool IsIndoor,
    float RainAmount,
    byte WeatherId,
    bool HasShadowCamDir);

/// <summary>
/// Safely reads FFXIV's live environmental lighting state from EnvManager &amp; GraphicsConfig:
/// - Real-time directional sun/moon vector extracted directly from EnvManager->ShadowCamera.Camera.ViewMatrix
/// - Eorzea time-of-day (DayTimeSeconds) dawn/day/sunset/night key &amp; sky/ground hemisphere color curves
/// - Indoor state (GraphicsConfig->IsIndoor) and live rain/storm intensity (EnvState.Rain)
/// - Zone color grading tint (EnvState.ColorFilter / ColorFilterOverride)
/// All values are defensively validated and smoothly damped to prevent sudden lighting pops.
/// </summary>
public sealed unsafe class FfxivLightingBridge
{
    private static readonly Vector3 DefaultDir = Vector3.Normalize(new Vector3(0.45f, 0.85f, 0.35f));

    private bool initialized;
    private Vector3 smoothedDir = DefaultDir;
    private Vector3 smoothedKey = Vector3.One;
    private Vector3 smoothedSky = new(0.74f, 0.78f, 0.84f);
    private Vector3 smoothedGround = new(0.56f, 0.54f, 0.58f);

    public LiveGameLighting Current { get; private set; } = new(
        Valid: false,
        LightDirection: DefaultDir,
        KeyLightColor: Vector3.One,
        AmbientSkyColor: new Vector3(0.74f, 0.78f, 0.84f),
        AmbientGroundColor: new Vector3(0.56f, 0.54f, 0.58f),
        DayHours: 12f,
        IsIndoor: false,
        RainAmount: 0f,
        WeatherId: 0,
        HasShadowCamDir: false);

    public void Reset()
    {
        initialized = false;
        smoothedDir = DefaultDir;
        smoothedKey = Vector3.One;
        smoothedSky = new Vector3(0.74f, 0.78f, 0.84f);
        smoothedGround = new Vector3(0.56f, 0.54f, 0.58f);
    }

    public LiveGameLighting Sample(float dt)
    {
        var env = EnvManager.Instance();
        if (env == null)
            return Current;

        // 1. Eorzea time of day (0..24 hours)
        float rawSec = env->DayTimeSeconds;
        float dayHours = float.IsFinite(rawSec) ? ((rawSec / 3600f) % 24f + 24f) % 24f : 12f;
        byte weatherId = env->ActiveWeather;
        float rain = float.IsFinite(env->EnvState.Rain) ? Math.Clamp(env->EnvState.Rain, 0f, 1f) : 0f;

        var gcfg = GraphicsConfig.Instance();
        bool isIndoor = gcfg != null && gcfg->IsIndoor;

        // 2. Real-time sun/moon light direction from FFXIV's own ShadowCamera ViewMatrix
        bool hasShadowDir = false;
        Vector3 targetDir = ComputeSunDirFromTime(dayHours);

        var sv = env->ShadowCamera.Camera.ViewMatrix;
        var camZ = new Vector3(sv.M13, sv.M23, sv.M33);
        float zLenSq = camZ.LengthSquared();
        if (float.IsFinite(zLenSq) && zLenSq is > 0.25f and < 4.0f)
        {
            Vector3 candidate = camZ / MathF.Sqrt(zLenSq);
            // Shadow camera looks along the light ray; ensure light shines from above horizon
            if (candidate.Y < 0.05f && -candidate.Y > 0.05f)
                candidate = -candidate;
            if (candidate.Y >= 0.05f)
            {
                if (candidate.Y < 0.20f)
                    candidate = Vector3.Normalize(new Vector3(candidate.X, 0.20f, candidate.Z));
                targetDir = candidate;
                hasShadowDir = true;
            }
        }

        // 3. Evaluate physically-inspired anime daylight/twilight/night color palette
        EvaluateTimePalette(dayHours, out Vector3 keyCol, out Vector3 skyCol, out Vector3 groundCol);

        // 4. Indoor adaptation: soft, warm-neutral interior ambient instead of harsh noon sun
        if (isIndoor)
        {
            keyCol = Vector3.Lerp(keyCol, new Vector3(0.95f, 0.91f, 0.86f), 0.72f);
            skyCol = Vector3.Lerp(skyCol, new Vector3(0.68f, 0.66f, 0.68f), 0.75f);
            groundCol = Vector3.Lerp(groundCol, new Vector3(0.50f, 0.48f, 0.50f), 0.75f);
            // Gently elevate indoor light direction so faces stay well-lit
            targetDir = Vector3.Normalize(Vector3.Lerp(targetDir, new Vector3(0.30f, 0.88f, 0.36f), 0.45f));
        }

        // 5. Rain / storm adaptation: cooler, overcast diffused lighting
        if (rain > 0.02f)
        {
            float r = Math.Clamp(rain * 0.85f, 0f, 0.80f);
            keyCol = Vector3.Lerp(keyCol, new Vector3(0.76f, 0.82f, 0.90f), r);
            skyCol = Vector3.Lerp(skyCol, new Vector3(0.58f, 0.64f, 0.74f), r);
            groundCol = Vector3.Lerp(groundCol, new Vector3(0.42f, 0.46f, 0.54f), r);
        }

        // 6. Incorporate FFXIV zone color filter (EnvState.ColorFilter / ColorFilterOverride) gently
        ApplyZoneColorFilter(env->EnvState.ColorFilter, ref keyCol, ref skyCol, ref groundCol);
        ApplyZoneColorFilter(env->ColorFilterOverride, ref keyCol, ref skyCol, ref groundCol);

        // Clamp colors to clean anime-safe range
        keyCol = ClampColor(keyCol, 0.42f, 1.25f);
        skyCol = ClampColor(skyCol, 0.28f, 1.10f);
        groundCol = ClampColor(groundCol, 0.22f, 0.95f);

        // Smooth temporal damping so weather/zone transitions look cinematic
        float alpha = !initialized ? 1f : (1f - MathF.Exp(-Math.Clamp(dt, 0.001f, 0.1f) / 0.20f));
        smoothedDir = Vector3.Normalize(Vector3.Lerp(smoothedDir, targetDir, alpha));
        smoothedKey = Vector3.Lerp(smoothedKey, keyCol, alpha);
        smoothedSky = Vector3.Lerp(smoothedSky, skyCol, alpha);
        smoothedGround = Vector3.Lerp(smoothedGround, groundCol, alpha);
        initialized = true;

        Current = new LiveGameLighting(
            Valid: true,
            LightDirection: smoothedDir,
            KeyLightColor: smoothedKey,
            AmbientSkyColor: smoothedSky,
            AmbientGroundColor: smoothedGround,
            DayHours: dayHours,
            IsIndoor: isIndoor,
            RainAmount: rain,
            WeatherId: weatherId,
            HasShadowCamDir: hasShadowDir);

        return Current;
    }

    private static Vector3 ComputeSunDirFromTime(float hours)
    {
        // Sun rises around 6:00, peaks at 12:00, sets around 18:00; moon arcs gently at night
        bool isDay = hours is >= 5.5f and <= 18.5f;
        float t = isDay
            ? (hours - 5.5f) / 13.0f
            : ((hours >= 18.5f ? hours - 18.5f : hours + 5.5f) / 11.0f);
        float angle = Math.Clamp(t, 0f, 1f) * MathF.PI;
        float x = MathF.Cos(angle) * 0.85f;
        float y = MathF.Max(0.24f, MathF.Sin(angle) * 0.92f);
        float z = isDay ? 0.38f : -0.32f;
        return Vector3.Normalize(new Vector3(x, y, z));
    }

    private static void EvaluateTimePalette(float h, out Vector3 key, out Vector3 sky, out Vector3 ground)
    {
        // Keyframes across 24h cycle: (hour, keyRGB, skyRGB, groundRGB)
        ReadOnlySpan<(float H, Vector3 K, Vector3 S, Vector3 G)> stops =
        [
            (0.0f,  new(0.64f, 0.74f, 0.94f), new(0.38f, 0.46f, 0.64f), new(0.28f, 0.33f, 0.46f)), // Midnight
            (4.5f,  new(0.66f, 0.74f, 0.92f), new(0.40f, 0.48f, 0.65f), new(0.30f, 0.34f, 0.46f)), // Pre-dawn
            (6.2f,  new(1.04f, 0.80f, 0.62f), new(0.62f, 0.58f, 0.72f), new(0.48f, 0.42f, 0.46f)), // Sunrise
            (8.5f,  new(1.02f, 0.98f, 0.92f), new(0.72f, 0.78f, 0.88f), new(0.56f, 0.55f, 0.56f)), // Morning
            (12.5f, new(1.04f, 1.02f, 0.98f), new(0.76f, 0.82f, 0.92f), new(0.60f, 0.58f, 0.60f)), // Noon
            (16.0f, new(1.03f, 0.96f, 0.86f), new(0.72f, 0.76f, 0.84f), new(0.56f, 0.53f, 0.54f)), // Afternoon
            (18.0f, new(1.05f, 0.74f, 0.50f), new(0.62f, 0.52f, 0.64f), new(0.46f, 0.38f, 0.44f)), // Sunset
            (19.8f, new(0.70f, 0.72f, 0.90f), new(0.44f, 0.48f, 0.66f), new(0.32f, 0.35f, 0.48f)), // Dusk
            (24.0f, new(0.64f, 0.74f, 0.94f), new(0.38f, 0.46f, 0.64f), new(0.28f, 0.33f, 0.46f)), // Midnight wrap
        ];

        for (int i = 0; i < stops.Length - 1; i++)
        {
            if (h <= stops[i + 1].H)
            {
                float span = MathF.Max(0.001f, stops[i + 1].H - stops[i].H);
                float t = Math.Clamp((h - stops[i].H) / span, 0f, 1f);
                // Smoothstep for silky dawn/dusk transitions
                t = t * t * (3f - 2f * t);
                key = Vector3.Lerp(stops[i].K, stops[i + 1].K, t);
                sky = Vector3.Lerp(stops[i].S, stops[i + 1].S, t);
                ground = Vector3.Lerp(stops[i].G, stops[i + 1].G, t);
                return;
            }
        }

        key = Vector3.One;
        sky = new Vector3(0.72f, 0.78f, 0.86f);
        ground = new Vector3(0.55f, 0.54f, 0.58f);
    }

    private static void ApplyZoneColorFilter(
        in EnvColorFilterParameters cf,
        ref Vector3 keyCol,
        ref Vector3 skyCol,
        ref Vector3 groundCol)
    {
        float strength = float.IsFinite(cf.Strength) ? Math.Clamp(cf.Strength, 0f, 1f) : 0f;
        if (strength <= 0.01f) return;

        float tintStr = float.IsFinite(cf.TintStrength) ? Math.Clamp(cf.TintStrength * strength * 0.40f, 0f, 0.35f) : 0f;
        if (tintStr > 0.005f)
        {
            var tc = new Vector3(cf.TintColor.X, cf.TintColor.Y, cf.TintColor.Z);
            if (float.IsFinite(tc.X) && float.IsFinite(tc.Y) && float.IsFinite(tc.Z) && tc.LengthSquared() > 0.01f)
            {
                tc = ClampColor(tc, 0.25f, 1.35f);
                keyCol = Vector3.Lerp(keyCol, keyCol * tc, tintStr);
                skyCol = Vector3.Lerp(skyCol, skyCol * tc, tintStr);
            }
        }

        float darkStr = float.IsFinite(cf.DarkTintStrength) ? Math.Clamp(cf.DarkTintStrength * strength * 0.45f, 0f, 0.40f) : 0f;
        if (darkStr > 0.005f)
        {
            var dtc = new Vector3(cf.DarkTintColor.X, cf.DarkTintColor.Y, cf.DarkTintColor.Z);
            if (float.IsFinite(dtc.X) && float.IsFinite(dtc.Y) && float.IsFinite(dtc.Z) && dtc.LengthSquared() > 0.01f)
            {
                dtc = ClampColor(dtc, 0.20f, 1.25f);
                groundCol = Vector3.Lerp(groundCol, groundCol * dtc, darkStr);
            }
        }
    }

    private static Vector3 ClampColor(Vector3 c, float min, float max) =>
        new(Math.Clamp(c.X, min, max), Math.Clamp(c.Y, min, max), Math.Clamp(c.Z, min, max));
}
