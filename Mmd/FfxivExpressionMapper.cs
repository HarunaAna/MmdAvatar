using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using MmdAvatar.Core;
using Character = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

namespace MmdAvatar.Mmd;

/// <summary>
/// Dual-source FFXIV -> MMD facial expression mapper:
/// 1) Real-time FFXIV Face PartialSkeleton (PartialSkeletons[1] Havok bones: jaw, lips, eyelids, brows)
///    so EVERY emote, expression, shout, idle blink, and chat animation drives the MMD face live!
/// 2) ActionTimeline (face/*, emote/*, lips/*, LipsOverride) for stylized anime cues like blush, tears,
///    wink, pupils, and emote-specific moods.
/// 3) Multilingual (Japanese + Chinese + English) &amp; fuzzy PMX morph resolver + manual test overrides.
/// </summary>
public sealed unsafe class FfxivExpressionMapper
{
    private readonly record struct MorphTarget(string[] Candidates, float Weight, bool SuppressBlink = false);

    private readonly Dictionary<ushort, (string Key, byte Slot)> timelineCache = new();
    private readonly Dictionary<int, float> currentWeights = new();
    private readonly Dictionary<int, float> desiredWeights = new();
    private readonly Dictionary<string, int> resolvedMorphCache = new(StringComparer.Ordinal);
    private PmxModel? cachedModel;
    private float talkPhase;

    public Dictionary<int, float> ManualTestWeights { get; } = new();

    public string ActiveFaceKey { get; private set; } = "(默认)";
    public string ActiveEmoteKey { get; private set; } = "";
    public string ActiveLipsKey { get; private set; } = "";
    public string ActiveMorphSummary { get; private set; } = "(无)";
    public bool SuppressAutoBlink { get; private set; }
    public bool Enabled { get; set; } = true;
    public bool UseLiveFaceSkeleton { get; set; } = true;
    public float ExpressionIntensity { get; set; } = 1.0f;

    public void Reset()
    {
        currentWeights.Clear();
        desiredWeights.Clear();
        ManualTestWeights.Clear();
        resolvedMorphCache.Clear();
        cachedModel = null;
        ActiveFaceKey = "(默认)";
        ActiveEmoteKey = "";
        ActiveLipsKey = "";
        ActiveMorphSummary = "(无)";
        SuppressAutoBlink = false;
    }

    public void UpdateAndApply(
        Character* player,
        IDataManager dataManager,
        MmdPoseSolver solver,
        in FaceRigSignals faceRig,
        float dt)
    {
        if (cachedModel != solver.Model)
        {
            cachedModel = solver.Model;
            resolvedMorphCache.Clear();
            ManualTestWeights.Clear();
        }

        SuppressAutoBlink = false;

        if (!Enabled || player == null)
        {
            ActiveFaceKey = "(已关闭)";
            ActiveEmoteKey = "";
            ActiveLipsKey = "";
            ActiveMorphSummary = "(无)";
            ApplyManualTestsOnly(solver);
            return;
        }

        string faceKey = "";
        string emoteKey = "";
        string lipsKey = "";

        void ScanTimelines(ReadOnlySpan<ushort> ids)
        {
            for (int s = 0; s < ids.Length; s++)
            {
                ushort id = ids[s];
                if (id == 0) continue;
                var (key, slot) = ResolveTimeline(dataManager, id);
                if (string.IsNullOrEmpty(key)) continue;

                if (key.StartsWith("face/", StringComparison.OrdinalIgnoreCase) ||
                    key.Contains("/face_", StringComparison.OrdinalIgnoreCase) ||
                    slot == 2)
                {
                    if (!key.Equals("face/normal", StringComparison.OrdinalIgnoreCase) &&
                        !key.Equals("face/blank", StringComparison.OrdinalIgnoreCase))
                        faceKey = key;
                }
                else if (key.StartsWith("lips/", StringComparison.OrdinalIgnoreCase) || slot == 4)
                {
                    lipsKey = key;
                }
                else if (key.StartsWith("emote/", StringComparison.OrdinalIgnoreCase) ||
                         key.StartsWith("emote_sp/", StringComparison.OrdinalIgnoreCase) ||
                         key.Contains("/emote", StringComparison.OrdinalIgnoreCase))
                {
                    emoteKey = key;
                }
            }
        }

        // Scan primary & secondary timeline slots + LipsOverride
        ScanTimelines(player->Timeline.TimelineSequencer.TimelineIds);
        ScanTimelines(player->Timeline.TimelineSequencer.TimelineIds2);
        if (string.IsNullOrEmpty(lipsKey) && player->Timeline.LipsOverride != 0)
        {
            var (lk, _) = ResolveTimeline(dataManager, player->Timeline.LipsOverride);
            if (!string.IsNullOrEmpty(lk)) lipsKey = lk;
        }

        ActiveFaceKey = string.IsNullOrEmpty(faceKey) ? "(默认)" : faceKey;
        ActiveEmoteKey = emoteKey;
        ActiveLipsKey = lipsKey;

        desiredWeights.Clear();
        bool suppressBlink = false;

        void AddMorph(string[] candidates, float weight, bool closesEyes = false)
        {
            if (weight <= 0.01f) return;
            int idx = FindMorph(solver.Model, candidates);
            if (idx < 0) return;
            float w = Math.Clamp(weight * ExpressionIntensity, 0f, 1.25f);
            if (!desiredWeights.TryGetValue(idx, out float prev) || w > prev)
                desiredWeights[idx] = w;
            if (closesEyes && w > 0.25f)
                suppressBlink = true;
        }

        // 1. Apply persistent facial expression key (face/*)
        if (!string.IsNullOrEmpty(faceKey))
        {
            foreach (var t in MapExpressionKey(faceKey.ToLowerInvariant()))
                AddMorph(t.Candidates, t.Weight, t.SuppressBlink);
        }

        // 2. Apply emote key (emote/*) as fallback/complement for stylized emotes (/laugh, /cry, /furious, /blush, etc.)
        if (!string.IsNullOrEmpty(emoteKey))
        {
            foreach (var t in MapExpressionKey(emoteKey.ToLowerInvariant()))
                AddMorph(t.Candidates, t.Weight * 0.90f, t.SuppressBlink);
        }

        // 3. Apply REAL-TIME FFXIV Face PartialSkeleton signals (works for ALL emotes, expressions, shouts & blinks!)
        if (UseLiveFaceSkeleton && faceRig.Valid)
        {
            // Eyelids: distinguish single-eye wink vs both-eyes blink
            float lidL = faceRig.EyeCloseLeft;
            float lidR = faceRig.EyeCloseRight;
            if (lidL > 0.15f && lidR > 0.15f && MathF.Abs(lidL - lidR) < 0.35f)
            {
                AddMorph(MorphBlink, 0.5f * (lidL + lidR), closesEyes: true);
            }
            else
            {
                if (lidL > 0.18f) AddMorph(MorphWinkLeft, lidL, closesEyes: true);
                if (lidR > 0.18f) AddMorph(MorphWinkRight, lidR, closesEyes: true);
            }

            // Jaw & Mouth shapes
            if (faceRig.JawOpen > 0.08f)
            {
                if (faceRig.MouthPucker > 0.25f)
                    AddMorph(MorphMouthO, faceRig.JawOpen * 0.95f);
                else
                    AddMorph(MorphMouthA, faceRig.JawOpen * 0.95f);
            }
            if (faceRig.MouthWide > 0.18f && faceRig.JawOpen < 0.45f)
                AddMorph(MorphMouthI, faceRig.MouthWide * 0.70f);
            if (faceRig.MouthPucker > 0.20f && faceRig.JawOpen < 0.35f)
                AddMorph(MorphMouthU, faceRig.MouthPucker * 0.75f);

            // Mouth corners (Smile / Frown)
            if (faceRig.Smile > 0.15f)
                AddMorph(MorphSmileMouth, faceRig.Smile * 0.85f);
            if (faceRig.Frown > 0.15f)
                AddMorph(MorphFrownMouth, faceRig.Frown * 0.85f);

            // Eyebrows (Angry / Sad / Surprised)
            if (faceRig.BrowAngry > 0.18f)
                AddMorph(MorphAngry, faceRig.BrowAngry * 0.90f);
            if (faceRig.BrowSad > 0.18f)
                AddMorph(MorphSad, faceRig.BrowSad * 0.90f);
            if (faceRig.BrowUp > 0.20f)
                AddMorph(MorphSurprise, faceRig.BrowUp * 0.85f);
        }

        // 4. Map active chat lip-sync -> rhythmic mouth movement (when face skeleton jaw isn't already open)
        if (!string.IsNullOrEmpty(lipsKey))
        {
            talkPhase += dt * 11.5f;
            float wave = 0.5f + 0.5f * MathF.Sin(talkPhase);
            AddMorph(MorphMouthA, wave * 0.65f);
            AddMorph(MorphMouthO, (1f - wave) * 0.35f);
        }

        SuppressAutoBlink = suppressBlink;

        // Smoothly damp currentWeights toward desiredWeights
        float alpha = 1f - MathF.Exp(-Math.Clamp(dt, 0.001f, 0.1f) / 0.055f);
        var allKeys = new HashSet<int>(currentWeights.Keys);
        foreach (var k in desiredWeights.Keys) allKeys.Add(k);

        var summary = new List<string>(5);
        foreach (int idx in allKeys)
        {
            float target = desiredWeights.GetValueOrDefault(idx, 0f);
            float cur = currentWeights.GetValueOrDefault(idx, 0f);
            float next = cur + (target - cur) * alpha;
            if (next < 0.005f && target == 0f)
            {
                currentWeights.Remove(idx);
                continue;
            }
            currentWeights[idx] = next;
            if ((uint)idx < (uint)solver.MorphWeights.Length)
            {
                solver.MorphWeights[idx] = MathF.Max(solver.MorphWeights[idx], next);
                if (next > 0.06f && summary.Count < 5)
                    summary.Add($"{solver.Model.Morphs[idx].Name}:{next:F2}");
            }
        }

        // Apply any manual test overrides on top
        foreach (var (idx, mw) in ManualTestWeights)
        {
            if (mw <= 0.005f || (uint)idx >= (uint)solver.MorphWeights.Length) continue;
            solver.MorphWeights[idx] = MathF.Max(solver.MorphWeights[idx], mw);
            if (summary.Count < 5)
                summary.Add($"[测]{solver.Model.Morphs[idx].Name}:{mw:F2}");
        }

        ActiveMorphSummary = summary.Count > 0 ? string.Join(", ", summary) : "(无)";
    }

    private void ApplyManualTestsOnly(MmdPoseSolver solver)
    {
        foreach (var (idx, mw) in ManualTestWeights)
            if (mw > 0.005f && (uint)idx < (uint)solver.MorphWeights.Length)
                solver.MorphWeights[idx] = MathF.Max(solver.MorphWeights[idx], mw);
    }

    private (string Key, byte Slot) ResolveTimeline(IDataManager dataManager, ushort id)
    {
        if (timelineCache.TryGetValue(id, out var cached))
            return cached;

        var result = ("", (byte)0);
        try
        {
            var sheet = dataManager.GetExcelSheet<ActionTimeline>();
            if (sheet != null && sheet.TryGetRow(id, out var row))
                result = (row.Key.ExtractText(), row.Slot);
        }
        catch { }

        timelineCache[id] = result;
        return result;
    }

    /// <summary>
    /// Multilingual (Japanese + Chinese + English) &amp; fuzzy PMX morph resolver with per-model caching.
    /// Searches both Name and NameEn: exact -> case-insensitive exact -> substring fallback (len >= 2).
    /// </summary>
    private int FindMorph(PmxModel model, string[] candidates)
    {
        if (candidates.Length == 0 || model.Morphs.Length == 0) return -1;
        string cacheKey = candidates[0];
        if (resolvedMorphCache.TryGetValue(cacheKey, out int cached))
            return cached;

        // Pass 1: exact match on Name
        foreach (var c in candidates)
        {
            if (model.MorphByName.TryGetValue(c, out int idx))
            {
                resolvedMorphCache[cacheKey] = idx;
                return idx;
            }
        }

        // Pass 2: case-insensitive exact match on Name or NameEn
        foreach (var c in candidates)
        {
            for (int i = 0; i < model.Morphs.Length; i++)
            {
                var m = model.Morphs[i];
                if (m.Name.Equals(c, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(m.NameEn) && m.NameEn.Equals(c, StringComparison.OrdinalIgnoreCase)))
                {
                    resolvedMorphCache[cacheKey] = i;
                    return i;
                }
            }
        }

        // Pass 3: substring fallback for tokens of length >= 2 (avoid matching single letter "a" into "hair")
        foreach (var c in candidates)
        {
            if (c.Length < 2) continue;
            for (int i = 0; i < model.Morphs.Length; i++)
            {
                var m = model.Morphs[i];
                if (m.Name.Contains(c, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(m.NameEn) && m.NameEn.Contains(c, StringComparison.OrdinalIgnoreCase)))
                {
                    resolvedMorphCache[cacheKey] = i;
                    return i;
                }
            }
        }

        resolvedMorphCache[cacheKey] = -1;
        return -1;
    }

    // Standard multilingual morph synonym banks (Japanese + Chinese + English)
    private static readonly string[] MorphSmileEye = ["笑い", "にこり", "笑顔", "笑眼", "眯眼笑", "眯眼", "开心", "微笑", "笑", "smile", "happy", "joy", "eye_smile", "laugh"];
    private static readonly string[] MorphSmileMouth = ["にやり", "口角上げ", "にこり", "微笑", "笑嘴", "嘴角上扬", "ω", "ワ", "笑い", "smile", "mouth_smile", "happy"];
    private static readonly string[] MorphBlink = ["まばたき", "まばたき2", "なごみ", "閉じ目", "目閉じ", "闭眼", "眨眼", "双闭眼", "blink", "eye_close", "eyes_close", "close"];
    private static readonly string[] MorphWinkLeft = ["ウィンク", "ウィンク２", "ウィンク2", "ｳｨﾝｸ", "ウィンク左", "左眨眼", "左闭眼", "眨眼左", "wink", "wink_l", "winkl", "left_wink"];
    private static readonly string[] MorphWinkRight = ["ウィンク右", "ウィンク２右", "ｳｨﾝｸ２右", "ｳｨﾝｸ右", "右眨眼", "右闭眼", "眨眼右", "wink_r", "winkr", "right_wink"];
    private static readonly string[] MorphBlush = ["照れ", "赤面", "頬染め", "脸红", "害羞", "红晕", "腮红", "blush", "shy"];
    private static readonly string[] MorphAngry = ["怒り", "怒り眉", "怒", "生气", "愤怒", "皱眉", "angry", "mad", "furious", "brow_angry"];
    private static readonly string[] MorphSerious = ["真面目", "ｷﾘｯ", "キリッ", "じと目", "严肃", "认真", "死鱼眼", "serious", "glare", "stare"];
    private static readonly string[] MorphSad = ["困る", "困り", "困り眉", "悲しみ", "伤心", "悲伤", "难过", "委屈", "困惑", "sad", "sorrow", "trouble", "worry"];
    private static readonly string[] MorphTear = ["涙", "なみだ", "眼泪", "流泪", "哭", "泪", "tear", "tears", "cry"];
    private static readonly string[] MorphFrownMouth = ["口角下げ", "▲", "∧", "撇嘴", "嘴角下垂", "不开心", "frown", "sad_mouth"];
    private static readonly string[] MorphSurprise = ["びっくり", "驚き", "上", "眉上", "惊讶", "震惊", "挑眉", "睁大", "surprise", "shock", "brow_up"];
    private static readonly string[] MorphPupilSmall = ["瞳小", "小瞳", "缩瞳", "pupil_small"];
    private static readonly string[] MorphSmirk = ["にやり", "にやり２", "坏笑", "邪笑", "得意", "smirk", "grin"];
    private static readonly string[] MorphPain = ["はぅ", "><", "＞＜", "痛", "紧闭", "pain", "wince"];
    private static readonly string[] MorphMouthA = ["あ", "あ2", "あ２", "ワ", "啊", "张嘴", "嘴张", "aa", "mouth_a", "a"];
    private static readonly string[] MorphMouthI = ["い", "い2", "一", "咧嘴", "ih", "mouth_i", "i"];
    private static readonly string[] MorphMouthU = ["う", "う2", "呜", "嘟嘴", "ω", "ou", "mouth_u", "u"];
    private static readonly string[] MorphMouthO = ["お", "お2", "哦", "惊嘴", "oh", "mouth_o", "o"];

    private static MorphTarget[] MapExpressionKey(string k)
    {
        // Big grin / laugh / beam / joy / cheer / chuckle / giggle / elated / victory
        if (k.Contains("biggrin") || k.Contains("laugh") || k.Contains("joy") || k.Contains("beam") ||
            k.Contains("happy") || k.Contains("cheer") || k.Contains("elated") || k.Contains("victory") ||
            k.Contains("chuckle") || k.Contains("giggle"))
            return [
                new(MorphSmileEye, 0.95f, SuppressBlink: true),
                new(MorphMouthA, 0.55f),
                new(MorphSmileMouth, 0.65f),
            ];

        // Gentle smile / content / grin / simper / welcome / wave
        if (k.Contains("smile") || k.Contains("grin") || k.Contains("content") || k.Contains("simper") ||
            k.Contains("thumbsup") || k.Contains("welcome") || k.Contains("goodbye") || k.Contains("wave") ||
            k.Contains("bow") || k.Contains("greet"))
            return [
                new(MorphSmileEye, 0.72f, SuppressBlink: true),
                new(MorphSmileMouth, 0.55f),
            ];

        // Wink (right vs left)
        if (k.Contains("wink_r") || k.Contains("winkr"))
            return [
                new(MorphWinkRight, 1.0f, SuppressBlink: true),
                new(MorphSmileMouth, 0.45f),
            ];
        if (k.Contains("wink"))
            return [
                new(MorphWinkLeft, 1.0f, SuppressBlink: true),
                new(MorphSmileMouth, 0.45f),
            ];

        // Blush / shy / embarrassed / blowkiss
        if (k.Contains("blush") || k.Contains("shy") || k.Contains("embarrass"))
            return [
                new(MorphBlush, 0.90f),
                new(MorphSmileMouth, 0.40f),
            ];

        // Furious / angry / rage / glare / upset / psych
        if (k.Contains("furious") || k.Contains("angry") || k.Contains("rage") || k.Contains("glare") || k.Contains("upset"))
            return [
                new(MorphAngry, 1.0f),
                new(MorphSerious, 0.70f),
                new(MorphFrownMouth, 0.55f),
            ];

        // Serious / determined / frown / scowl / concentrate / malcontent
        if (k.Contains("serious") || k.Contains("determined") || k.Contains("frown") || k.Contains("scowl") ||
            k.Contains("concentrat") || k.Contains("malcontent") || k.Contains("confident"))
            return [
                new(MorphSerious, 0.80f),
                new(MorphAngry, 0.50f),
            ];

        // Sad / cry / worried / gloom / despair / disappointed / distress / anxious / tears / comfort
        if (k.Contains("sad") || k.Contains("cry") || k.Contains("worr") || k.Contains("gloom") ||
            k.Contains("despair") || k.Contains("disappoint") || k.Contains("distress") || k.Contains("anxious") ||
            k.Contains("tear"))
            return [
                new(MorphSad, 0.95f),
                new(MorphTear, 0.65f),
                new(MorphFrownMouth, 0.55f),
            ];

        // Surprised / amazed / shock / panic / aback / startled / terror / dread
        if (k.Contains("surprise") || k.Contains("amaze") || k.Contains("shock") || k.Contains("panic") ||
            k.Contains("aback") || k.Contains("startle") || k.Contains("terror") || k.Contains("dread"))
            return [
                new(MorphSurprise, 1.0f),
                new(MorphMouthO, 0.75f),
                new(MorphPupilSmall, 0.35f),
            ];

        // Smirk / taunt / scoff / sneer / smug / mischief
        if (k.Contains("smirk") || k.Contains("taunt") || k.Contains("scoff") || k.Contains("sneer") ||
            k.Contains("smug") || k.Contains("mischief"))
            return [
                new(MorphSmirk, 0.90f),
                new(MorphSerious, 0.55f),
            ];

        // Pain / ouch / wince / grimace / sneeze
        if (k.Contains("pain") || k.Contains("ouch") || k.Contains("wince") || k.Contains("grimace") || k.Contains("sneeze"))
            return [
                new(MorphPain, 1.0f, SuppressBlink: true),
                new(MorphSad, 0.70f),
                new(MorphFrownMouth, 0.45f),
            ];

        // Shut eyes / sleep / doze / close / calm / pray / meditate
        if (k.Contains("shut") || k.Contains("close") || k.Contains("sleep") || k.Contains("doze") ||
            k.Contains("calm") || k.Contains("pray") || k.Contains("meditat"))
            return [
                new(MorphBlink, 1.0f, SuppressBlink: true),
            ];

        // Pucker / kiss / blowkiss / pout / sulk / whistle
        if (k.Contains("pucker") || k.Contains("kiss") || k.Contains("pout") || k.Contains("sulk") || k.Contains("whistle"))
            return [
                new(MorphMouthU, 0.85f),
                new(MorphBlush, 0.45f),
            ];

        // Yawn / shout
        if (k.Contains("yawn") || k.Contains("shout") || k.Contains("roar"))
            return [
                new(MorphMouthA, 0.90f),
                new(MorphMouthO, 0.45f),
            ];

        // Thinking / muse / confused / reflect / bored / meh / shrug
        if (k.Contains("think") || k.Contains("muse") || k.Contains("confus") || k.Contains("reflect") ||
            k.Contains("bored") || k.Contains("meh") || k.Contains("shrug"))
            return [
                new(MorphSerious, 0.45f),
                new(MorphSad, 0.35f),
            ];

        return [];
    }
}
