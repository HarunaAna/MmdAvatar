using System.Numerics;
using Dalamud.Bindings.ImGui;
using MmdAvatar.Core;
using MmdAvatar.Mmd;

namespace MmdAvatar.UI;

public sealed class MainWindow
{
    private readonly Plugin plugin;
    private bool isOpen;
    private string[] scannedPmxFiles = [];
    private string[] scannedVmdFiles = [];
    private string modelsDirInput = "";
    private string customPmxInput = "";
    private string customVmdInput = "";

    public MainWindow(Plugin plugin)
    {
        this.plugin = plugin;
        modelsDirInput = plugin.Config.ModelsDirectory;
        customPmxInput = plugin.Config.ActivePmxPath;
        customVmdInput = plugin.Config.ActiveVmdPath;
        ScanDirectory();
    }

    public void Open() => isOpen = true;
    public void Toggle() => isOpen = !isOpen;

    public void ScanDirectory()
    {
        try
        {
            var dir = plugin.Config.ModelsDirectory;
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            {
                scannedPmxFiles = [];
                scannedVmdFiles = [];
                return;
            }
            scannedPmxFiles = Directory.GetFiles(dir, "*.pmx", SearchOption.AllDirectories);
            scannedVmdFiles = Directory.GetFiles(dir, "*.vmd", SearchOption.AllDirectories);
            Array.Sort(scannedPmxFiles, StringComparer.OrdinalIgnoreCase);
            Array.Sort(scannedVmdFiles, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            scannedPmxFiles = [];
            scannedVmdFiles = [];
        }
    }

    public void Draw()
    {
        if (!isOpen) return;

        ImGui.SetNextWindowSize(new Vector2(600, 600), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("MmdAvatar · 本地 MMD 人物替换", ref isOpen))
        {
            ImGui.End();
            return;
        }

        var cfg = plugin.Config;

        bool enabled = cfg.Enabled;
        if (ImGui.Checkbox("启用本地 MMD 人物替换", ref enabled))
        {
            cfg.Enabled = enabled;
            if (!enabled)
            {
                plugin.Bridge.ClearTrackingAndRestore();
                plugin.CameraCtrl.Clear();
            }
            plugin.SaveConfig();
        }
        ImGui.SameLine();
        if (ImGui.Button("重置物理"))
            plugin.Physics?.Reset();

        if (!string.IsNullOrEmpty(plugin.LastError))
        {
            ImGui.TextColored(new Vector4(1f, 0.35f, 0.35f, 1f), plugin.LastError);
            ImGui.SameLine();
            if (ImGui.Button("重置渲染器"))
                plugin.ResetGraphicsFault();
        }
        else
        {
            ImGui.TextColored(new Vector4(0.6f, 0.9f, 0.7f, 1f), plugin.StatusMessage);
        }

        ImGui.Separator();

        if (ImGui.BeginTabBar("MmdAvatarTabs"))
        {
            if (ImGui.BeginTabItem("模型库与武器"))
            {
                DrawModelsAndWeaponsTab();
                ImGui.EndTabItem();
            }
            if (ImGui.BeginTabItem("摄像机与视角"))
            {
                DrawCameraTab();
                ImGui.EndTabItem();
            }
            if (ImGui.BeginTabItem("动作与表情"))
            {
                DrawDriveAndExpressionTab();
                ImGui.EndTabItem();
            }
            if (ImGui.BeginTabItem("材质与光影"))
            {
                DrawVisualMaterialsTab();
                ImGui.EndTabItem();
            }
            if (ImGui.BeginTabItem("诊断信息"))
            {
                DrawDiagnosticsTab();
                ImGui.EndTabItem();
            }
            ImGui.EndTabBar();
        }

        ImGui.End();
    }

    private void DrawModelsAndWeaponsTab()
    {
        var cfg = plugin.Config;

        ImGui.Text("模型根目录（将 .pmx / .vmd 放入子文件夹即可扫描）：");
        ImGui.SetNextItemWidth(-120);
        if (ImGui.InputText("##ModelsDir", ref modelsDirInput, 512))
        {
            cfg.ModelsDirectory = modelsDirInput;
            plugin.SaveConfig();
        }
        ImGui.SameLine();
        if (ImGui.Button("刷新扫描", new Vector2(110, 0)))
        {
            if (!string.IsNullOrWhiteSpace(cfg.ModelsDirectory) && !Directory.Exists(cfg.ModelsDirectory))
                Directory.CreateDirectory(cfg.ModelsDirectory);
            ScanDirectory();
        }

        ImGui.Text("或直接输入 .pmx 完整路径加载：");
        ImGui.SetNextItemWidth(-120);
        ImGui.InputText("##DirectPmx", ref customPmxInput, 512);
        ImGui.SameLine();
        if (ImGui.Button("加载 PMX", new Vector2(110, 0)) && File.Exists(customPmxInput))
            plugin.TryLoadPmx(customPmxInput);

        if (ImGui.BeginChild("PmxList", new Vector2(0, 155), true))
        {
            foreach (var file in scannedPmxFiles)
            {
                string label = Path.GetRelativePath(cfg.ModelsDirectory, file);
                bool selected = string.Equals(file, cfg.ActivePmxPath, StringComparison.OrdinalIgnoreCase);
                if (ImGui.Selectable(label, selected))
                {
                    customPmxInput = file;
                    plugin.TryLoadPmx(file);
                }
            }
            if (scannedPmxFiles.Length == 0)
                ImGui.TextDisabled("目录中暂无 .pmx 文件，请把 MMD 模型文件夹放进上述路径后点“刷新扫描”。");
        }
        ImGui.EndChild();

        ImGui.Separator();
        int hideIdx = (int)cfg.HideMode;
        string[] hideModes =
        [
            "透明隐身（推荐：隐藏本体，保留武器 + 正常镜头 + 实时同步）",
            "引擎 RenderFlags 隐藏（彻底隐藏本体与武器）",
            "骨骼微缩隐藏（仅调试用，会导致游戏镜头偏低）",
            "不隐藏原版角色（对照调试）",
        ];
        ImGui.SetNextItemWidth(-1);
        if (ImGui.Combo("原版角色隐藏方式", ref hideIdx, hideModes, hideModes.Length))
        {
            cfg.HideMode = (OriginalHideMode)hideIdx;
            plugin.SaveConfig();
        }

        ImGui.Spacing();
        ImGui.Text("FF14 原版武器显示（待机背负 / 战斗拔刀手持）：");
        bool showWep = cfg.ShowOriginalWeapons;
        if (ImGui.Checkbox("显示 FF14 主手 / 副手武器（含发光特效）", ref showWep))
        {
            cfg.ShowOriginalWeapons = showWep;
            if (showWep && cfg.HideMode == OriginalHideMode.RenderFlags)
                cfg.HideMode = OriginalHideMode.Transparency;
            plugin.SaveConfig();
        }

        if (cfg.ShowOriginalWeapons)
        {
            bool autoAlign = cfg.AutoAlignWeaponsToHands;
            if (ImGui.Checkbox("自动移动游戏武器骨骼 (n_buki) 贴合 MMD 双手 / 后背", ref autoAlign))
            {
                cfg.AutoAlignWeaponsToHands = autoAlign;
                plugin.SaveConfig();
            }

            // Per-Job bound weapon profile!
            byte jobId = plugin.LastClassJob;
            var prof = cfg.GetJobWeaponProfile(jobId);

            ImGui.Separator();
            ImGui.TextColored(new Vector4(0.55f, 0.85f, 1f, 1f), $"当前绑定职业配置：{plugin.LastClassJobName}（按职业独立保存）");

            bool hideJobWep = prof.HideWeapons;
            if (ImGui.Checkbox("隐藏当前职业的原版武器（武僧/格斗家默认开启，避免拳套与手套冲突）", ref hideJobWep))
            {
                prof.HideWeapons = hideJobWep;
                plugin.SaveConfig();
            }

            if (!prof.HideWeapons)
            {
                ImGui.TextDisabled($"实测武器挂点骨：主手={plugin.Bridge.MainAttachBoneName} | 副手={plugin.Bridge.OffAttachBoneName}");

                int gripIdx = (int)prof.GripMode;
                string[] gripModes =
                [
                    "双手武器（暗骑/镰刀/战士/龙骑/武士/白魔/黑魔/绘灵）",
                    "双持或主副手（骑士/忍者/蝰蛇/舞者/赤魔）",
                    "仅右手武器（机工/召唤/学者/青魔）",
                    "仅左手武器（诗人弓等）",
                    "浮游武器（贤者/占星：仅跟随躯干，不拉扯手臂）",
                ];
                ImGui.SetNextItemWidth(-1);
                if (ImGui.Combo("当前职业持武模式", ref gripIdx, gripModes, gripModes.Length))
                {
                    prof.GripMode = (WeaponGripMode)gripIdx;
                    if (prof.GripMode == WeaponGripMode.Floating) prof.EnableHandIk = false;
                    plugin.SaveConfig();
                }

                if (prof.GripMode != WeaponGripMode.Floating)
                {
                    bool autoRot = prof.AutoRotateToHands;
                    if (ImGui.Checkbox("自动小角度旋转武器主动贴合双手动作（推荐）", ref autoRot))
                    {
                        prof.AutoRotateToHands = autoRot;
                        plugin.SaveConfig();
                    }
                    if (prof.AutoRotateToHands)
                    {
                        float maxDeg = prof.MaxAutoRotateDeg;
                        if (ImGui.SliderFloat("武器最大自动贴合角度 (度)", ref maxDeg, 0f, 60f, "%.1f°"))
                        {
                            prof.MaxAutoRotateDeg = maxDeg;
                            plugin.SaveConfig();
                        }
                    }

                    bool handIk = prof.EnableHandIk;
                    if (ImGui.Checkbox("拔刀启用双臂握持 IK（双手自动贴紧武器柄）", ref handIk))
                    {
                        prof.EnableHandIk = handIk;
                        plugin.SaveConfig();
                    }
                    if (prof.EnableHandIk)
                    {
                        float ikW = prof.HandIkWeight;
                        if (ImGui.SliderFloat("握持 IK 强度", ref ikW, 0f, 1f, "%.2f"))
                        {
                            prof.HandIkWeight = ikW;
                            plugin.SaveConfig();
                        }
                    }
                }

                if (cfg.AutoAlignWeaponsToHands)
                {
                    var drawn = prof.DrawnOffset;
                    if (ImGui.SliderFloat3("拔刀位置微调 (X/Y/Z 米)", ref drawn, -0.45f, 0.45f, "%.3f"))
                    {
                        prof.DrawnOffsetX = drawn.X; prof.DrawnOffsetY = drawn.Y; prof.DrawnOffsetZ = drawn.Z;
                        plugin.SaveConfig();
                    }
                    var drawnRot = prof.DrawnRotationDeg;
                    if (ImGui.SliderFloat3("拔刀角度微调 (P/Y/R 度)", ref drawnRot, -180f, 180f, "%.1f"))
                    {
                        prof.DrawnRotX = drawnRot.X; prof.DrawnRotY = drawnRot.Y; prof.DrawnRotZ = drawnRot.Z;
                        plugin.SaveConfig();
                    }
                    var sheath = prof.SheathedOffset;
                    if (ImGui.SliderFloat3("收纳位置微调 (X/Y/Z 米)", ref sheath, -0.45f, 0.45f, "%.3f"))
                    {
                        prof.SheathedOffsetX = sheath.X; prof.SheathedOffsetY = sheath.Y; prof.SheathedOffsetZ = sheath.Z;
                        plugin.SaveConfig();
                    }
                    var sheathRot = prof.SheathedRotationDeg;
                    if (ImGui.SliderFloat3("收纳角度微调 (P/Y/R 度)", ref sheathRot, -180f, 180f, "%.1f"))
                    {
                        prof.SheathedRotX = sheathRot.X; prof.SheathedRotY = sheathRot.Y; prof.SheathedRotZ = sheathRot.Z;
                        plugin.SaveConfig();
                    }
                }
            }

            if (ImGui.Button("重置当前职业武器配置"))
            {
                cfg.ResetJobWeaponProfile(jobId);
                plugin.SaveConfig();
            }
            ImGui.SameLine();
            if (ImGui.Button("重置全部职业武器配置"))
            {
                cfg.ResetAllWeaponProfiles();
                plugin.SaveConfig();
            }
        }

        ImGui.Separator();
        bool hideCut = cfg.HideInCutscene;
        if (ImGui.Checkbox("过场动画 / 切图时自动恢复原版角色", ref hideCut)) { cfg.HideInCutscene = hideCut; plugin.SaveConfig(); }
        bool hideMount = cfg.HideWhenMounted;
        if (ImGui.Checkbox("骑乘坐骑时自动恢复原版角色", ref hideMount)) { cfg.HideWhenMounted = hideMount; plugin.SaveConfig(); }
    }

    private void DrawCameraTab()
    {
        var cfg = plugin.Config;

        ImGui.TextWrapped("将 FF14 摄像机自动锚定到 MMD 模型双眼中间（左目 / 右目中点），保证第三人称镜头高度与角色身高匹配，且切换第一人称时可低头看到自己的 MMD 身体与服饰。");
        ImGui.Spacing();

        bool eyeCam = cfg.EnableEyeCamera;
        if (ImGui.Checkbox("启用 MMD 双眼摄像机锚定（第三人称 + 第一人称）", ref eyeCam))
        {
            cfg.EnableEyeCamera = eyeCam;
            plugin.SaveConfig();
        }
        ImGui.TextDisabled($"摄像机 Hook 状态：{plugin.CameraCtrl.Status}");

        ImGui.Separator();
        ImGui.Text("第一人称设置（可低头看到 MMD 自身）：");
        bool showFp = cfg.ShowModelInFirstPerson;
        if (ImGui.Checkbox("第一人称模式显示 MMD 自身模型", ref showFp))
        {
            cfg.ShowModelInFirstPerson = showFp;
            plugin.SaveConfig();
        }
        bool hideHeadFp = cfg.HideHeadInFirstPerson;
        if (ImGui.Checkbox("第一人称自动隐藏头部 / 脸 / 头发材质（彻底防穿模，保留身体四肢）", ref hideHeadFp))
        {
            cfg.HideHeadInFirstPerson = hideHeadFp;
            plugin.SaveConfig();
        }

        float fpFwd = cfg.FirstPersonForwardOffset;
        if (ImGui.SliderFloat("第一人称前后微调 (米，正值前移缓解穿模)", ref fpFwd, -0.20f, 0.35f, "%.3f m"))
        {
            cfg.FirstPersonForwardOffset = fpFwd;
            plugin.SaveConfig();
        }
        float fpH = cfg.FirstPersonHeightOffset;
        if (ImGui.SliderFloat("第一人称高度微调 (米)", ref fpH, -0.30f, 0.30f, "%.3f m"))
        {
            cfg.FirstPersonHeightOffset = fpH;
            plugin.SaveConfig();
        }

        ImGui.Separator();
        ImGui.Text("第三人称设置：");
        float tpH = cfg.ThirdPersonHeightOffset;
        if (ImGui.SliderFloat("第三人称镜头高度微调 (米)", ref tpH, -0.50f, 0.50f, "%.3f m"))
        {
            cfg.ThirdPersonHeightOffset = tpH;
            plugin.SaveConfig();
        }
        float tpFwd = cfg.ThirdPersonForwardOffset;
        if (ImGui.SliderFloat("第三人称镜头前后微调 (米)", ref tpFwd, -0.50f, 0.50f, "%.3f m"))
        {
            cfg.ThirdPersonForwardOffset = tpFwd;
            plugin.SaveConfig();
        }

        if (ImGui.Button("归零所有摄像机偏移"))
        {
            cfg.FirstPersonForwardOffset = 0.08f;
            cfg.FirstPersonHeightOffset = 0f;
            cfg.ThirdPersonHeightOffset = 0f;
            cfg.ThirdPersonForwardOffset = 0f;
            plugin.SaveConfig();
        }

        ImGui.Separator();
        ImGui.Text("游戏角色名牌（头顶名称）本地高度：");
        bool syncNp = cfg.EnableNameplateHeightSync;
        if (ImGui.Checkbox("自动将游戏名称浮动到 MMD 头顶（纯本地 UI 偏移，不影响技能位置判定）", ref syncNp))
        {
            cfg.EnableNameplateHeightSync = syncNp;
            plugin.SaveConfig();
        }
        if (cfg.EnableNameplateHeightSync)
        {
            float npOff = cfg.NameplateHeightOffset;
            if (ImGui.SliderFloat("头顶名称高度微调 (米)", ref npOff, -0.80f, 0.80f, "%.3f m"))
            {
                cfg.NameplateHeightOffset = npOff;
                plugin.SaveConfig();
            }
            if (ImGui.Button("归零名称高度微调"))
            {
                cfg.NameplateHeightOffset = 0f;
                plugin.SaveConfig();
            }
        }
    }

    private void DrawDriveAndExpressionTab()
    {
        var cfg = plugin.Config;

        int modeIdx = cfg.DriveMode == AvatarDriveMode.VmdPlayer ? 1 : 0;
        string[] driveModes =
        [
            "实时同步 FF14 动作（Live Retarget，跑图/打本/情感动作全跟随）",
            "播放单个 VMD 动作 / 舞蹈（VMD Player）",
        ];
        ImGui.SetNextItemWidth(-1);
        if (ImGui.Combo("##DriveMode", ref modeIdx, driveModes, driveModes.Length))
        {
            cfg.DriveMode = modeIdx == 1 ? AvatarDriveMode.VmdPlayer : AvatarDriveMode.LiveRetarget;
            plugin.SaveConfig();
        }

        ImGui.Separator();
        ImGui.Text("FF14 游戏内表情 & 情感动作 → MMD 面部驱动：");
        bool mapExpr = cfg.EnableExpressionMapping;
        if (ImGui.Checkbox("启用游戏内表情与面部骨骼实时映射", ref mapExpr))
        {
            cfg.EnableExpressionMapping = mapExpr;
            plugin.SaveConfig();
        }
        if (cfg.EnableExpressionMapping)
        {
            bool liveFace = plugin.Expressions.UseLiveFaceSkeleton;
            if (ImGui.Checkbox("捕捉 FF14 实时面部骨骼（同步所有情感动作的张嘴/微笑/眨眼/皱眉）", ref liveFace))
                plugin.Expressions.UseLiveFaceSkeleton = liveFace;

            float exprInt = cfg.ExpressionIntensity;
            if (ImGui.SliderFloat("表情幅度", ref exprInt, 0.2f, 1.5f, "%.2f"))
            {
                cfg.ExpressionIntensity = exprInt;
                plugin.SaveConfig();
            }

            var fs = plugin.Bridge.FaceSignals;
            string emoteTxt = string.IsNullOrEmpty(plugin.Expressions.ActiveEmoteKey) ? "(无)" : plugin.Expressions.ActiveEmoteKey;
            ImGui.TextDisabled($"检测表情：{plugin.Expressions.ActiveFaceKey} | 情感动作：{emoteTxt}");
            ImGui.TextDisabled($"激活 MMD Morph：{plugin.Expressions.ActiveMorphSummary}");
            if (fs.Valid)
                ImGui.TextDisabled($"实时面部骨({fs.FaceBoneCount}骨/匹配{fs.MatchedFaceBoneCount})：张嘴={fs.JawOpen:F2} 微笑={fs.Smile:F2} 闭眼=({fs.EyeCloseLeft:F2},{fs.EyeCloseRight:F2}) 怒眉={fs.BrowAngry:F2} 挑眉={fs.BrowUp:F2}");
            else
                ImGui.TextDisabled("实时面部骨：等待采样（请确保已进入游戏场景）");
        }

        if (plugin.ActiveModel is { } activeModel && activeModel.Morphs.Length > 0)
        {
            if (ImGui.CollapsingHeader($"MMD 模型表情 Morph 手动测试（共 {activeModel.Morphs.Length} 个）"))
            {
                if (ImGui.Button("重置全部测试滑条"))
                    plugin.Expressions.ManualTestWeights.Clear();

                if (ImGui.BeginChild("MorphTestList", new Vector2(0, 140), true))
                {
                    for (int i = 0; i < activeModel.Morphs.Length; i++)
                    {
                        var m = activeModel.Morphs[i];
                        float curW = plugin.Expressions.ManualTestWeights.GetValueOrDefault(i, 0f);
                        string label = string.IsNullOrEmpty(m.NameEn)
                            ? $"[{i:D2}] {m.Name} ({m.Type})##mt{i}"
                            : $"[{i:D2}] {m.Name} / {m.NameEn} ({m.Type})##mt{i}";
                        ImGui.SetNextItemWidth(130);
                        if (ImGui.SliderFloat(label, ref curW, 0f, 1f, "%.2f"))
                        {
                            if (curW > 0.005f) plugin.Expressions.ManualTestWeights[i] = curW;
                            else plugin.Expressions.ManualTestWeights.Remove(i);
                        }
                    }
                }
                ImGui.EndChild();
            }
        }

        ImGui.Separator();

        if (cfg.DriveMode != AvatarDriveMode.VmdPlayer)
        {
            ImGui.TextWrapped("实时读取本机 FF14 角色的 Havok 骨架姿态，自动补偿 A-Pose/T-Pose 差异后驱动 MMD 骨骼。");
            float pelvisScale = cfg.PelvisTranslationScale;
            if (ImGui.SliderFloat("腰部上下位移比例", ref pelvisScale, 0f, 2f, "%.2f"))
            {
                cfg.PelvisTranslationScale = pelvisScale;
                plugin.SaveConfig();
            }
            if (plugin.Retargeter != null)
                ImGui.Text($"当前已自动映射核心骨骼：{plugin.Retargeter.MappedBoneCount} 根");
        }
        else
        {
            ImGui.Text("选择或输入 .vmd 文件：");
            ImGui.SetNextItemWidth(-120);
            ImGui.InputText("##DirectVmd", ref customVmdInput, 512);
            ImGui.SameLine();
            if (ImGui.Button("加载 VMD", new Vector2(110, 0)) && File.Exists(customVmdInput))
                plugin.TryLoadVmd(customVmdInput);

            if (scannedVmdFiles.Length > 0 && ImGui.BeginChild("VmdList", new Vector2(0, 130), true))
            {
                foreach (var vf in scannedVmdFiles)
                {
                    string rel = Path.GetRelativePath(cfg.ModelsDirectory, vf);
                    bool sel = string.Equals(vf, cfg.ActiveVmdPath, StringComparison.OrdinalIgnoreCase);
                    if (ImGui.Selectable(rel, sel))
                    {
                        customVmdInput = vf;
                        plugin.TryLoadVmd(vf);
                    }
                }
                ImGui.EndChild();
            }

            if (plugin.ActiveVmd != null)
            {
                if (ImGui.Button(plugin.VmdPlaying ? "暂停" : "播放", new Vector2(80, 0)))
                    plugin.VmdPlaying = !plugin.VmdPlaying;
                ImGui.SameLine();
                if (ImGui.Button("重头播放", new Vector2(90, 0)))
                {
                    plugin.VmdCurrentSeconds = 0f;
                    plugin.VmdPlaying = true;
                }
                ImGui.SameLine();
                bool loop = cfg.VmdLoop;
                if (ImGui.Checkbox("循环", ref loop)) { cfg.VmdLoop = loop; plugin.SaveConfig(); }

                float cur = plugin.VmdCurrentSeconds;
                float dur = MathF.Max(0.05f, plugin.ActiveVmd.DurationSeconds);
                if (ImGui.SliderFloat("播放进度 (秒)", ref cur, 0f, dur, "%.2f s"))
                    plugin.VmdCurrentSeconds = cur;

                float spd = cfg.VmdSpeed;
                if (ImGui.SliderFloat("播放倍速", ref spd, 0.1f, 2.5f, "%.2fx"))
                {
                    cfg.VmdSpeed = spd;
                    plugin.SaveConfig();
                }
            }
        }
    }

    private void DrawVisualMaterialsTab()
    {
        var cfg = plugin.Config;

        ImGui.Text("位置与比例");
        float scale = cfg.ModelScale;
        if (ImGui.SliderFloat("模型缩放", ref scale, 0.3f, 2.5f, "%.2f")) { cfg.ModelScale = scale; plugin.SaveConfig(); }

        float height = cfg.HeightOffsetMeters;
        if (ImGui.SliderFloat("高度微调 (米)", ref height, -0.8f, 0.8f, "%.3f m")) { cfg.HeightOffsetMeters = height; plugin.SaveConfig(); }

        float yaw = cfg.YawOffsetDegrees;
        if (ImGui.SliderFloat("朝向修正 (度)", ref yaw, -180f, 180f, "%.1f°")) { cfg.YawOffsetDegrees = yaw; plugin.SaveConfig(); }

        ImGui.Separator();
        ImGui.Text("FF14 游戏实时光照联动（太阳方向 / 昼夜 / 室内 / 雨天 / 地图色调）：");
        bool liveLight = cfg.EnableGameLighting;
        if (ImGui.Checkbox("启用游戏实时光照联动（随场景明暗与昼夜自动调色）", ref liveLight))
        {
            cfg.EnableGameLighting = liveLight;
            plugin.SaveConfig();
        }
        if (cfg.EnableGameLighting)
        {
            float lStr = cfg.GameLightingStrength;
            if (ImGui.SliderFloat("游戏光照融合强度", ref lStr, 0f, 1f, "%.2f"))
            {
                cfg.GameLightingStrength = lStr;
                plugin.SaveConfig();
            }
            float minAmb = cfg.MinAmbientFloor;
            if (ImGui.SliderFloat("夜间/暗处防黑脸保底亮度", ref minAmb, 0.25f, 0.85f, "%.2f"))
            {
                cfg.MinAmbientFloor = minAmb;
                plugin.SaveConfig();
            }
            var lg = plugin.Lighting.Current;
            if (lg.Valid)
            {
                int etH = (int)lg.DayHours;
                int etM = (int)((lg.DayHours - etH) * 60f);
                ImGui.TextDisabled($"当前环境：ET {etH:D2}:{etM:D2} | {(lg.IsIndoor ? "室内" : "室外")} | 降雨={lg.RainAmount:F2} | 太阳向={(lg.HasShadowCamDir ? "阴影相机实时" : "昼夜推算")}");
                ImGui.TextDisabled($"主光色=({lg.KeyLightColor.X:F2},{lg.KeyLightColor.Y:F2},{lg.KeyLightColor.Z:F2}) | 天空环境=({lg.AmbientSkyColor.X:F2},{lg.AmbientSkyColor.Y:F2},{lg.AmbientSkyColor.Z:F2})");
            }
        }

        ImGui.Separator();
        ImGui.Text("二次元光影、深度遮挡与物理");
        bool depth = cfg.EnableDepthOcclusion;
        if (ImGui.Checkbox("启用 FF14 场景深度遮挡", ref depth)) { cfg.EnableDepthOcclusion = depth; plugin.SaveConfig(); }
        ImGui.SameLine();
        bool autoUv = cfg.AutoDepthUvScale;
        if (ImGui.Checkbox("自动适配 FSR/DLSS 缩放", ref autoUv)) { cfg.AutoDepthUvScale = autoUv; plugin.SaveConfig(); }

        if (cfg.EnableDepthOcclusion)
        {
            float bias = cfg.DepthBias * 10000f;
            if (ImGui.SliderFloat("额外深度偏移 (×1e-4，默认 0)", ref bias, -20f, 50f, "%.2f"))
            {
                cfg.DepthBias = bias / 10000f;
                plugin.SaveConfig();
            }
        }

        bool twoSided = cfg.ForceTwoSided;
        if (ImGui.Checkbox("强制双面渲染", ref twoSided)) { cfg.ForceTwoSided = twoSided; plugin.SaveConfig(); }
        ImGui.SameLine();
        bool shadow = cfg.EnableContactShadow;
        if (ImGui.Checkbox("脚底接触阴影", ref shadow)) { cfg.EnableContactShadow = shadow; plugin.SaveConfig(); }
        ImGui.SameLine();
        bool outline = cfg.EnableOutline;
        if (ImGui.Checkbox("二次元描边", ref outline)) { cfg.EnableOutline = outline; plugin.SaveConfig(); }

        float thick = cfg.OutlineThickness * 1000f;
        if (ImGui.SliderFloat("描边粗细 (mm)", ref thick, 0f, 10f, "%.2f mm")) { cfg.OutlineThickness = thick / 1000f; plugin.SaveConfig(); }

        float bright = cfg.Brightness;
        if (ImGui.SliderFloat("模型亮度", ref bright, 0.5f, 1.8f, "%.2f")) { cfg.Brightness = bright; plugin.SaveConfig(); }

        float cel = cfg.CelShadowSoftness;
        if (ImGui.SliderFloat("卡通明暗交界柔化", ref cel, 0.005f, 0.20f, "%.3f")) { cfg.CelShadowSoftness = cel; plugin.SaveConfig(); }

        bool phys = cfg.EnablePhysics;
        if (ImGui.Checkbox("PMX 头发/裙摆弹簧物理", ref phys)) { cfg.EnablePhysics = phys; plugin.SaveConfig(); }
        ImGui.SameLine();
        bool blink = cfg.AutoBlink;
        if (ImGui.Checkbox("自动自然眨眼", ref blink)) { cfg.AutoBlink = blink; plugin.SaveConfig(); }

        if (cfg.EnablePhysics)
        {
            float stiff = cfg.PhysicsStiffness;
            if (ImGui.SliderFloat("物理刚度", ref stiff, 0.2f, 2.5f, "%.2f")) { cfg.PhysicsStiffness = stiff; plugin.SaveConfig(); }
            float drag = cfg.PhysicsDrag;
            if (ImGui.SliderFloat("空气阻尼", ref drag, 0.3f, 2.2f, "%.2f")) { cfg.PhysicsDrag = drag; plugin.SaveConfig(); }
        }

        // Per-material visibility inspector (instant fix for any stray facial overlay / decal mesh!)
        if (plugin.ActiveModel is { } model && model.Materials.Length > 0)
        {
            ImGui.Separator();
            ImGui.Text($"材质列表（{model.Materials.Length} 个 — 取消勾选可隐藏脸前异常贴图/杂项材质）：");
            var hiddenSet = cfg.GetHiddenMaterialsSet(cfg.ActivePmxPath);
            if (ImGui.BeginChild("MatVisibilityList", new Vector2(0, 140), true))
            {
                for (int i = 0; i < model.Materials.Length; i++)
                {
                    var m = model.Materials[i];
                    bool visible = !hiddenSet.Contains(i);
                    string matLabel = $"[{i:D2}] {(string.IsNullOrEmpty(m.Name) ? m.NameEn : m.Name)} (a={m.Diffuse.W:F2})##mat{i}";
                    if (ImGui.Checkbox(matLabel, ref visible))
                    {
                        cfg.SetMaterialHidden(cfg.ActivePmxPath, i, !visible);
                        plugin.SaveConfig();
                    }
                }
            }
            ImGui.EndChild();
        }
    }

    private void DrawDiagnosticsTab()
    {
        ImGui.Text($"动画 Hook：{plugin.Bridge.HookStatus}");
        ImGui.Text($"摄像机 Hook：{plugin.CameraCtrl.Status}");
        ImGui.Text($"隐藏方式：{plugin.Config.HideMode} | 透明Hook：{plugin.Bridge.TransparencyHookActive} | Alpha={plugin.Bridge.LastPlayerAlpha:F2} / Transp={plugin.Bridge.LastModelTransparency:F2} | 可见武器：{plugin.Bridge.LastVisibleWeapons} | 武器骨：{plugin.Bridge.CachedBukiBoneCount}");
        var jobProf = plugin.Config.GetJobWeaponProfile(plugin.LastClassJob);
        ImGui.Text($"当前职业：{plugin.LastClassJobName} (ID={plugin.LastClassJob}) | 隐藏武器：{jobProf.HideWeapons} | 持武模式：{jobProf.GripMode}");
        ImGui.Text($"第一人称：{plugin.LastIsFirstPerson}（游戏相机距 {plugin.LastGameCamDistance:F2}m）| 眼位 Y={plugin.LastEyeWorldPos.Y:F3}m | 已渲染帧数：{plugin.RenderedFrames}");
        ImGui.Text($"名牌偏移 Y：{plugin.Bridge.LastNameplateOrigY:F3} → {plugin.Bridge.LastNameplateAppliedY:F3} | 实时光照：有效={plugin.Lighting.Current.Valid}, 室内={plugin.Lighting.Current.IsIndoor}, 雨={plugin.Lighting.Current.RainAmount:F2}");
        ImGui.Text($"游戏表情：{plugin.Expressions.ActiveFaceKey} | 情感动作：{plugin.Expressions.ActiveEmoteKey} | MMD Morph：{plugin.Expressions.ActiveMorphSummary}");
        ImGui.Text($"FF14 骨架采样：{plugin.Bridge.Snapshot.Valid}（体={plugin.Bridge.Snapshot.BoneCount} 骨 / 面={plugin.Bridge.FaceSignals.FaceBoneCount} 骨，样本：{plugin.Bridge.FaceBoneSample}）");

        if (plugin.Renderer is { } r)
        {
            ImGui.Separator();
            ImGui.Text($"深度模式：{(r.LastReversedZ ? "Reversed-Z (近1远0)" : "Standard-Z (近0远1)")} | 场景深度绑定：{r.LastDepthBound}");
            ImGui.Text($"相机距离：{r.LastCameraDistance:F2} m | 模型 NDC Z：{r.LastModelNdcZ:F6}");
            ImGui.Text($"深度探针：z(1m)={r.LastProbeZ1m:F6}, z(10m)={r.LastProbeZ10m:F6}");
            ImGui.Text($"渲染目标：{r.LastRenderWidth}x{r.LastRenderHeight} | 场景深度图：{r.LastSceneDepthWidth}x{r.LastSceneDepthHeight}");
            ImGui.Text($"游戏分辨率：{plugin.LastGameResWidth}x{plugin.LastGameResHeight} | RezoScale=({plugin.LastRezoScaleX:F3}, {plugin.LastRezoScaleY:F3}) | Upscaler={plugin.LastUpscalerScale:F3}");
        }

        if (plugin.ActiveModel is { } m)
        {
            ImGui.Separator();
            ImGui.Text($"模型名称：{m.Name} ({m.NameEn}) | 身高：{m.ModelHeight:F3} m");
            ImGui.Text($"顶点：{m.Vertices.Length} | 三角面：{m.Indices.Length / 3} | 材质：{m.Materials.Length} | 骨骼：{m.Bones.Length} | Morph：{m.Morphs.Length}");
            if (plugin.Physics != null)
                ImGui.Text($"物理动态骨：{plugin.Physics.DynamicBoneCount} | 身体碰撞球：{plugin.Physics.ColliderCount}");
            if (plugin.Retargeter != null)
                ImGui.Text($"实时重定向已映射骨骼：{plugin.Retargeter.MappedBoneCount}");
        }
    }
}
