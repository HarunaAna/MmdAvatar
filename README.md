# MmdAvatar · FF14 本地 MMD 人物替换插件（CustomSteve 风格）

在《最终幻想 14》（国服 DX11 · Dalamud API 15）中直接本地加载 **`.pmx`** MMD 人物模型与 **`.vmd`** 动作，像 Minecraft 的 **CustomSteve / Yes Steve Model** 一样将本机角色替换为二次元 MMD 人物并游玩。

> **免责声明**：本插件仅修改本机本地渲染，不修改游戏服务器数据或任何文件包，且无跨客户端同步。官方条款严禁第三方插件，请低调单机自娱自乐，切勿用于公开直播或公开晒图。

---

## 核心特性

1. **零转换直读 MMD 资产**
   * 完整解析 **PMX 2.0 / 2.1**（UTF-16/UTF-8、32 位大索引支持高面数模型、BDEF1/BDEF2/BDEF4/SDEF 权重、材质/球面贴图/共享 Toon、骨骼层级/付与亲/CCD-IK 角度限制、顶点/骨骼/组合 Morph、刚体与关节）。
   * 完整解析 **VMD 0002**（原生 Shift-JIS 骨名/表情解码、四通道三次贝塞尔曲线插值）。
   * 零外部依赖贴图加载：内置支持 **PNG / JPG / BMP / GIF / TGA (含 RLE) / DDS (RGBA & DXT1/3/5)** 以及程序生成 MMD 共享 Toon 渐变。
2. **三种动作驱动模式**
   * **实时同步 FF14 动作（Live Retarget，默认推荐）**：Hook 游戏动画回调后实时读取角色 `hkaPose` 模型空间姿态，结合 `ReferencePose` 自动补偿 A-Pose/T-Pose 差异，驱动 MMD 骨骼——日常走跑跳、放技能、情感动作、坐骑、甚至与 Kinesis 叠加都能自动跟随。
   * **VMD 动作播放器（VMD Player）**：直接选择任意 `.vmd` 文件在游戏内播放（支持播放/暂停/循环/进度条/倍速）。
   * **CustomSteve 状态机（StateMachine）**：可分别绑定待机/步行/慢跑/疾跑/跳跃的 `.vmd`，按游戏内移速与跳跃状态自动切换并平滑过渡。
3. **DX11 独立渲染 + 场景真实深度遮挡**
   * 私有 DX11 Deferred Context 渲染，不污染游戏渲染状态。
   * GPU `StructuredBuffer` 蒙皮（无 256 骨骼数量上限）、MMD Toon 着色、球面贴图（乘算/加算）、背面法线描边、脚底接触阴影。
   * 采样 FF14 真实场景深度缓冲（`RenderTargetManager->DepthStencil`），支持 Reversed-Z 深度剔除——人物可以正确被墙壁、柱子、地面和 NPC 遮挡。
4. **头发 / 裙摆弹簧物理 & 自动眨眼**
   * 直接读取 PMX 刚体与关节生成 Verlet/弹簧动态链与身体碰撞球，奔跑、转身、跳跃时头发和裙摆自然飘动，无需外挂 Bullet C++ DLL。
5. **安全隐藏原版角色**
   * 默认采用**骨骼微缩隐藏（BoneCollapse）**：在动画回调读取完真实 `hkaPose` 后将 `n_root` 缩放微缩至 `0.0001`，下一帧前自动恢复——原版角色彻底隐身且不挡深度，但 FF14 原生动作依然 100% 实时更新；插件关闭或卸载时瞬间无痕还原。

---

## 编译与安装（卫月开发版加载）

环境要求：Windows x64、`.NET 10 SDK`、已安装国服卫月（`%APPDATA%\XIVLauncherCN\addon\Hooks\dev`）。

```powershell
# 编译插件本体
dotnet build MmdAvatar.csproj -c Release

# 运行自动化测试（含 PMX/VMD 解析、IK/物理/重定向校验、DX11 WARP 离屏渲染回读）
dotnet run --project Tests\MmdAvatar.Tests\MmdAvatar.Tests.csproj -c Release
```

在卫月中加载：
1. 打开卫月「设置 → 实验性 → 开发插件位置」，添加编译输出目录：`MmdAvatar\bin\x64\Release\net10.0-windows7.0`。
2. 在插件安装器的「开发工具」标签中启用 **MmdAvatar**。
3. 游戏内输入 **`/mmd`** 打开控制面板（支持 `/mmd on` 和 `/mmd off` 快捷开关）。
4. 把你的 MMD 模型文件夹（包含 `.pmx` 和贴图，以及可选的 `.vmd`）放进面板里显示的模型目录，点击「刷新扫描」并点选 `.pmx` 即可生效！
