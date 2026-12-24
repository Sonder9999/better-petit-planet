<p align="center">
  <img src="BetterPetitPlanet/Assets/Brand/logo-emblem.png" width="112" alt="BetterPetitPlanet Logo" />
</p>

# BetterPetitPlanet

<p align="center">
  <a href="https://bpp.hodaru.com"><strong>官方网站</strong></a> ·
  <a href="https://bpp.hodaru.com/docs">使用文档</a> ·
  <a href="https://bpp.hodaru.com/docs?space=kb">游戏知识库</a> ·
  <a href="https://bpp.hodaru.com/models">模型对比与在线测试</a> ·
  <a href="https://bpp.hodaru.com/flows">执行流程图</a> ·
  <a href="https://github.com/Sonder9999/better-petit-planet/releases/latest">最新下载</a>
</p>

> [!IMPORTANT]
> **项目暂停维护公告（2026-12-24）**
>
> 由于个人时间与精力有限（后续需专注毕业设计等学业安排），加之本项目在适配与实机调试上投入了大量时间，经综合考虑，**BetterPetitPlanet 现已暂停维护与更新**。当然，若后续时间充裕，也可能会继续进行开发。感谢一直以来关注、使用并提出建议的各位朋友。
>
> 为回馈开源社区，本项目积累的技术文档、训练模型与代码均开放给社区继续参考与使用：
>
> - **测试数据与经验沉淀**：开发期间整理的游戏机制分析、实机测试数据与经验已归档至 [游戏知识库](https://bpp.hodaru.com/docs/?doc=kb-overview&space=kb)，希望能为社区开发者提供帮助。
> - **开源视觉模型（自由使用）**：本项目基于 **6,800+ 张**（6,000+ 基础样本 + 800+ 补充场景样本）实机标注数据训练的鱼影检测模型 `fishing_v5` 及其他配套 ONNX 模型（可在 [模型对比与在线测试](https://bpp.hodaru.com/models) 与 [better-petit-planet-assets](https://github.com/Sonder9999/better-petit-planet-assets) 获取），均欢迎自由使用与二次开发，仅希望在项目致谢中注明来源 **BetterPetitPlanet**。
> - **欢迎 Fork 与延续开发**：如有开发者希望接力维护或二次开发，欢迎直接 Fork 本仓库。建议优先参考最后一次大规模重构的 [`refactor` 分支](https://github.com/Sonder9999/better-petit-planet/tree/refactor)——尽管该分支目前仍存在部分 Bug 尚未完全完善，但整体架构、代码可读性与可维护性相较主分支均有明显提升，更适合作为后续迭代的起点。

<details>
<summary>测试时长统计</summary>

<p align="center">
  <img src="https://github.com/user-attachments/assets/f15678f9-b743-459b-9524-a4cc6cd682fa" width="48%" alt="Win 11 测试" />
  <img src="https://github.com/user-attachments/assets/1231af6e-e5c8-45ff-bca3-578b5f602679" width="48%" alt="Win 10 测试" />
</p>

</details>

> [!CAUTION]
> **重要风险提示（2026-12-23 更新）**
>
> **2026 年 12 月 23 日 20:00 左右，已有大量玩家在游戏内邮件收到官方安全警告。**
>
> **BetterPetitPlanet 采用完全基于屏幕视觉识别与标准系统输入模拟的纯本地只读方案，不读取或写入游戏内存，不注入进程，也不修改任何游戏客户端文件。** 但即便如此，**任何第三方自动化辅助工具均可能触发官方检测机制并违反游戏用户协议，依然存在收到警告、功能限制乃至账号封禁的风险。**
>
> 请在充分了解上述风险的前提下谨慎评估是否使用。**使用本项目产生的一切账号风险与后果均需由使用者本人自行承担**，开发者不对任何账号处罚负责。

针对游戏《星布谷地》（Petit Planet）开发的免费开源桌面辅助工具箱，基于纯原生 **.NET 8 + WPF (Fluent UI) + DirectComposition + OpenCV + DirectML ONNX** 构建。纯本地只读运行，不修改游戏文件或内存。

项目的界面设计、截图捕获框架以及触发器机制主要参考了 [BetterGI (Better Genshin Impact)](https://github.com/babalae/better-genshin-impact)，窗口布局与登录态交互参考了 [Starward](https://github.com/Scighost/Starward)，整体视觉与百科数据参考了 [Gameta.gg](https://gameta.gg/petit-planet/zh-hans/) 与官方「好星友市集」，地图导出格式参考了 [谷地工坊 (PetitMaker)](https://petitmaker.com.cn/)。现已包含**自动拾取**、**好星友市集（扫码登录 / 市集助手 / 菜市看板）**、**四大百科图鉴（菜谱 / 友邻 / 星海地图 / 鲜花杂交）**、**蓝图施工与迷你悬浮窗**、**自动演奏（支持 JSON/MIDI）与硬件加速悬浮谱面**、**在线安装与增量更新/卸载器**，以及**共享岛屿缓存与 Nav V2 寻路、自动钓鱼（YOLO11 V5 / SpotTour 巡逻）、自动砍树（YOLO11 V2）、地图扫描、音游助手、半自动捉虫/赶海**等功能。

---

## 实机展示与原理演示

> 点击下方 GIF 可前往官网查看对应模块的完整图文文档（[https://bpp.hodaru.com](https://bpp.hodaru.com)）。

| 全自动寻路实机 + GPS 轨迹（Nav V2） | YOLO11 自动钓鱼实机（DirectML） |
| :---: | :---: |
| [<img src="https://bpp.hodaru.com/media/showcase/03_nav_live_with_gps_radar.gif" width="420" alt="全自动寻路实机" />](https://bpp.hodaru.com/docs?doc=auto-nav) | [<img src="https://bpp.hodaru.com/media/showcase/05_auto_fishing_yolo.gif" width="420" alt="YOLO11 自动钓鱼实机" />](https://bpp.hodaru.com/docs?doc=auto-fishing) |
| 连续多点导航、阶梯跳跃与大地图纠偏 · [查看文档](https://bpp.hodaru.com/docs?doc=auto-nav) | 自动转盘切竿、鱼影与浮漂双框追踪 · [查看文档](https://bpp.hodaru.com/docs?doc=auto-fishing) |

| 蓝图施工与迷你悬浮窗（只读地形比对） | 大地图自动平移拼接（全景建图） |
| :---: | :---: |
| [<img src="https://bpp.hodaru.com/media/showcase/04_blueprint_live_overlay.gif" width="420" alt="蓝图施工与迷你悬浮窗" />](https://bpp.hodaru.com/docs?doc=blueprint-overlay) | [<img src="https://bpp.hodaru.com/media/showcase/07_map_scanner_stitching.gif" width="420" alt="大地图自动平移拼接" />](https://bpp.hodaru.com/docs?doc=map-scanner) |
| 堆山挖湖实时刷新高差与水体差异 · [查看文档](https://bpp.hodaru.com/docs?doc=blueprint-overlay) | 自动拖拽 M 键大地图无缝拼接全岛 · [查看文档](https://bpp.hodaru.com/docs?doc=map-scanner) |

| 只读地形缓存扫描与水体识别 | 多状态 A* 寻路演算可视化 |
| :---: | :---: |
| [<img src="https://bpp.hodaru.com/media/showcase/01_cache_terrain_lake_scan.gif" width="420" alt="只读地形缓存扫描" />](https://bpp.hodaru.com/docs?doc=terrain-pathfinding) | [<img src="https://bpp.hodaru.com/media/showcase/02_astar_pathfinding_process.gif" width="420" alt="多状态 A* 寻路演算" />](https://bpp.hodaru.com/docs?doc=terrain-pathfinding) |
| 只读解析本地缓存区分外海与高低湖泊 · [查看文档](https://bpp.hodaru.com/docs?doc=terrain-pathfinding) | 避障波前扩展与 8 方向航段编译 · [查看文档](https://bpp.hodaru.com/docs?doc=terrain-pathfinding) |

- **Bilibili 自动演奏《One Last Kiss》演示**：[点击前往观看 (BV1wVHL6KEEA)](https://www.bilibili.com/video/BV1wVHL6KEEA/)
- **在线 7 键竖笛演奏与 MIDI 转换器**：[petit-flute.hodaru.com](https://petit-flute.hodaru.com/)

> **关于自动演奏效果**：
> 演示视频里的《One Last Kiss》谱子是用 [@指尖灬旋律丿](https://space.bilibili.com/76052941) 大佬原本给原神风物之诗琴扒的谱子改过来的。因为目前《星布谷地》里的基础音域有限，跨八度的音需要往有限键位上映射，实际效果仅供图一乐。

---

## 功能介绍

### 核心功能

#### 1. 自动拾取（AutoPick）

- 基于 ONNX Runtime + DirectML 显卡加速运行本地 PP-OCRv3（支持异常超时自动回退 CPU），结合超轻量预筛选与防连触状态机，实时识别画面交互文字并自动触发拾取键（默认 `F`）。
- **OCR 黑白名单过滤**：
  - **白名单（触发词）**：默认包含 `拾取`、`采摘` 及常见 OCR 误识别容错词（`拾最`、`抢取`、`招取`、`合取`）。
  - **黑名单（忽略词）**：默认包含 `拾取雪球`（防止雪地跑图误拾雪球）。
  - 支持在“实时触发”页面自由增删黑白名单关键词。
- **物品名称辅助识别日志（可选，默认关闭）**：引入 DBNet 文本检测 + 识别双模型，异步非阻塞记录拾取到的物品名称，不影响主拾取按键响应。

#### 2. 自动演奏与硬件加速悬浮谱面（Music & GPU Overlay）

- **多乐器配置化识别与 MIDI 曲谱支持**：支持竖笛、吉他等按乐器分类的本地 JSON/MIDI 曲谱目录（`data/songs/recorder/`、`data/songs/guitar/`）及跨乐器通用的 `data/songs/common/` 目录；内置 `MidiScoreParser` 支持 `.mid` 文件自动解析、自动移调、同轨重叠清理与主旋律简化（Skyline）模式，默认内置 3 首精选曲谱：《稻香》、《One Last Kiss》、《See You Again》。
  - TIP: 目前效果不太好
- **DirectComposition 硬件加速原生悬浮谱面**：基于 DirectComposition / Direct2D 1.1 渲染，零外部浏览器子进程、无需 WebView2，支持事件驱动命中爆发、长按特效、粒子动画、可切换皮肤包与设置页实时预览。
- **丰富的演奏与练习模式**：
  - 自动演奏（`F9`）与纯看谱跟弹模式（`Ctrl+F9`），支持 `F10`/`F11` 切歌、`Ctrl+F12` 悬浮谱面显隐切换。
  - 支持播放倍速调节（0.5x - 2.0x）、下落时长微调、视觉偏移校准、单曲循环 / 列表循环 / 随机播放，以及键盘 / 鼠标输入模式切换。

#### 3. 好星友市集（Starfriend Market）

- 原生集成官方「好星友市集」功能，支持**米哈游扫码登录**与 **Starward 风格 WebView2 网页登录**（本地自动保存登录态）。
- **市集助手**：实时查看「今日菜市」与玩家头像，支持一键分享星空码与「每日自动分享」开关。
- **菜市看板**：支持作物动态筛选、多批次扫描最高价、时段 Top 3 最高价本地缓存与点击卡片一键复制星空码/UID，顶部支持一键跳转官方网页查看与操作。

#### 4. 百科图鉴（菜谱 / 友邻 / 星海地图 / 鲜花杂交）

- 接入 [Gameta.gg](https://gameta.gg/petit-planet/zh-hans/) 星布谷地百科数据源与本地缓存，提供四大独立图鉴页面，各页面顶部均支持一键同步数据与直接跳转 Gameta 原站：
  - **菜谱图鉴**：支持关键词搜索、分类筛选、解锁进度记录、品质排序（蓝→紫→金 / 金→紫→蓝）、仅看有效果筛选及自定义展示栏目。
  - **友邻图鉴**：立绘卡片墙与详情页，涵盖生日、偏好礼物、羁绊等级与自定义展示设置。
  - **星海地图**：三大星域 36 座星屿交互式地图，支持点击查看特产/生物/技能友邻并记录解锁进度。
  - **鲜花杂交**：按花种快速筛选，可视化展示全花种杂交谱系树。

#### 5. 蓝图施工与迷你悬浮窗（Blueprint Guide）

- 实时只读比对本地静态地形缓存（`NVDB + BTID`）与目标施工蓝图，支持 Litematica 风格 2D 分层高差与水体差异提示，支持导出 PetitMaker v3 存档。
- 提供可缩放、可鼠标穿透的迷你悬浮窗，施工过程中实时刷新堆山与挖湖进度。

#### 6. 暖色/深可可双主题与 GPU 动态封面

- 采用暖色浅色 / 深可可暗色双主题视觉体系，支持跟随系统热切换与紧凑窗口自适应（参考 Starward 侧边栏折叠布局）；首页 Banner 内置官网与 GitHub 仓库入口。
- 支持全局快捷键自定义与冲突检测；首页动态封面已切换至 HoYoPlay 1080p 视频源并采用 **WinRT MediaPlayer GPU 硬件渲染管线**，大幅降低解码与渲染占用。

#### 7. 一键安装、增量更新与卸载系统（Installer & Updater）

- 提供独立单文件安装/更新器 `BetterPetitPlanet-Installer.exe` 与干净的 `app/` 嵌套目录布局（根目录仅保留轻量化 `BetterPetitPlanet.exe` 与 `Uninstall.exe`），支持 Windows“添加或删除程序”注册与应用内卸载入口。
- 支持按需勾选组件（OCR 模型、精选曲谱、演奏皮肤）并内置国内 GitHub 镜像加速（失败自动回退直连）；基础运行时（`runtime-base.zip`）与主程序补丁（`app-patch.zip`）分离，更新自动保留本地配置与自定义曲谱。

---

### Beta 实验功能

> 以下功能可在软件左侧底部 **“设置与主题” → “显示 Beta 实验功能”** 中随时开启或隐藏。详细原理与评测见 [官网文档](https://bpp.hodaru.com/docs) 与 [模型对比页](https://bpp.hodaru.com/models)。

- **共享岛屿缓存会话与自动钓鱼（AutoFishing + Nav V2 / SpotTour）**：基于只读地形缓存重建全岛水体与钓位，集成 DirectML ONNX **YOLO11 鱼影与目标检测（内置最新 `fishing_v5.onnx`，支持可插拔 ONNX 模型自动发现与 UI 下拉切换）**、Tab 9 槽轮盘切竿、双通道 8ms 高频咬钩提竿、黄昏 R 通道 Top-Hat 控线与偏心鱼影横向微调，支持 SpotTour 闭环钓位规划、NVDB 码头脱困、连续视角移动、巡逻雷达叠加层及内陆河湖/海岸线自动巡逻。
- **自动砍树（AutoTree，YOLO11 V2）**：接入 `tree_v2.onnx`（5 类）与共享导航会话，支持复杂地形巡逻、阶梯跳跃与体力自动补食。
- **地图扫描（MapScanner）**：在大地图（`M` 键）界面自动控制平移与缩放并拼接整岛高清地图，支持 Auto / 2K / 1080p 预设、区块网格校正、滚轮缩放拖拽，以及导出 PetitMaker v3 格式数据。
- **音游助手（RhythmGame）**：采用原生进程级 WASAPI 音频回环（`Process_Loopback`，自动回退系统回环）+ 视觉双通道判定，支持首拍恢复、延迟偏移微调与按键时长配置。
- **半自动捉虫 / 自动赶海（BugCatching & Beachcombing）**：手持捕虫网或赶海夹跑图时，实时识别目标黄色高亮标并毫秒级自动挥网 / 下钳，支持力气归零按 `Z` 自动补食（带冷却防连吃）。
- **暂隐藏打磨模块**：背包自动扫描（BackpackScanner）、自动采花（AutoFlower）与视觉 Lab（VisionLab）在 `v0.7.0` 中临时隐藏侧边栏入口，待稳定性与精度进一步完善后重新开放。

---

### 当前已知限制（使用前请留意）

- **分辨率适配**：核心自动拾取与自动演奏已支持 2K 非全屏窗口适配并完成 1080P 基础验证；但多数 Beta 实验功能（自动钓鱼、地图扫描、半自动捉虫/赶海等）目前主要在 **2K（2560×1440）** 分辨率下实机测试通过，1080P、4K 或其他缩放比例下可能存在识别偏差。
- **前后台限制**：受游戏客户端输入机制限制，按键模拟需要游戏窗口处于前台激活状态才能稳定生效（详见 [前后台捕获与输入尝试复盘](docs/archive/capture-and-input-attempts.md)）。

---

## 用户使用指南（非开发者）

无需安装任何开发环境，前往本仓库的 [Releases 页面](https://github.com/Sonder9999/better-petit-planet/releases)，任选以下一种方式获取即可：

### 方式一：使用安装/更新器（推荐，支持后续增量更新）

1. 下载最新 Release 中的 `BetterPetitPlanet-Installer.exe`。
2. 双击运行，选择安装目录并勾选所需组件（默认已勾选 OCR 模型、精选曲谱与演奏皮肤，并启用国内镜像加速），点击安装即可自动部署。
3. 后续有新版本发布时，软件内会提示更新，直接一键增量更新即可（仅需下载约 5 MB 补丁，保留本地配置与自添加的曲谱）。

### 方式二：下载免安装便携包（解压即用）

1. 下载最新 Release 中的完整便携压缩包（如 `BetterPetitPlanet-vX.X.X-win-x64.zip`），压缩包内已预置完整主程序、PP-OCRv3 识别与检测双模型、3 首精选曲谱（《稻香》、《One Last Kiss》、《See You Again》）以及演奏皮肤资源。
2. 将压缩包解压到任意文件夹即可直接运行。

### 启动与常用快捷键

1. 右键 `BetterPetitPlanet.exe`，选择**以管理员身份运行**（若无管理员权限，Windows 会拦截程序向游戏窗口发送的模拟按键）。
2. 先启动《星布谷地》并进入游戏画面，然后在工具主页点击**启动**按钮开启截图器。
3. 常用快捷键（均可在“快捷键”页面自定义与检测冲突）：
   - **`F8`**：开关自动拾取。
   - **`F9`**：开始 / 停止自动演奏（需先在游戏内打开乐器演奏界面）。
   - **`Ctrl+F9`**：跟弹模式（仅显示下落音符供手动跟弹，不自动发送按键）。
   - **`F10` / `F11`**：切换上一首 / 下一首曲目。
   - **`Ctrl+F12`**：快速显示或隐藏悬浮谱面。

---

## 开发者说明（源码编译）

### 1. 部署开发所需资产

由于 Git 仓库排除了大型模型文件、曲谱与测试截图样本，克隆源码后请任选以下方式部署：

- **方式一（推荐，一键脚本自动部署）**：在仓库根目录执行自带的 `setup_dev_assets.ps1` 脚本（网络受限时可附加 `-UseMirror` 启用镜像加速）：
  ```powershell
  powershell -ExecutionPolicy Bypass -File .\setup_dev_assets.ps1 -UseMirror
  ```
- **方式二（手动下载并放置）**：前往 [Releases 页面](https://github.com/Sonder9999/better-petit-planet/releases) 下载对应附件并放入本地相对路径：
  - `ch_PP-OCRv3_rec_infer.onnx` 与 `ch_PP-OCRv3_det_infer.onnx`（或解压 `ocr-models.zip`） -> 放入 `BetterPetitPlanet/Assets/Models/Ocr/`
  - `yolo-models.zip`（含 `fishing_v2.onnx` / `tree_v2.onnx`） -> 解压至 `BetterPetitPlanet/Assets/Models/Yolo/`
  - `songs.zip` -> 解压至 `data/songs/`
  - `music-skins.zip` -> 解压至 `data/music-skins/`

### 2. 环境要求与工程文档

本项目完全基于纯原生 **.NET 8.0 (`net8.0-windows10.0.22621.0`)** 开发，**不依赖 Node.js 或 Bun**（悬浮谱面采用纯原生 DirectComposition 渲染，仅好星友市集可选的网页登录标签页使用 Windows 自带的 WebView2 运行时）。详细环境配置、架构设计与发布流程请查阅 `docs/` 目录：

- [开发环境配置与源码构建指南](docs/development/environment-setup.md)
- [编译与发布流程](docs/development/build-and-release.md)
- [项目完整技术文档索引 (docs/)](docs/README.md)

---

## 免责声明与使用礼仪

### 1. 请尊重手弹玩家

本工具的自动演奏功能初衷只是图一乐。**请不要拿着程序自动弹出来的视频或现场演示，去跳脸、炫耀甚至拉踩那些一个按键一个按键手敲练习的手弹玩家。** 手弹玩家花大量时间背谱、练习肌肉记忆非常不容易，脚本自动按键没有任何可值得拿去比拼的地方，请对手动玩家保持尊重。

### 2. 免责声明

- 本项目完全免费且开源，仅供个人学习 .NET / WPF / 计算机视觉技术与交流使用，严禁用于任何商业牟利或倒卖。
- 本工具完全基于 Windows 系统级屏幕画面捕获（Windows Graphics Capture / PrintWindow）与常规键盘/鼠标模拟实现，**不涉及任何读取、注入、篡改游戏进程内存或修改游戏客户端文件的行为**。
- 尽管如此，在网络游戏中使用任何第三方辅助程序仍可能违反游戏服务条款并存在未知的账号风险。是否使用本工具由用户自行决定，由此产生的一切账号风险或损失均由使用者本人承担，项目作者不承担任何责任。

---

## 致谢

### 项目、网站与数据源参考

- **[BetterGI (Better Genshin Impact)](https://github.com/babalae/better-genshin-impact)**：本项目的 UI 架构设计、图像捕获框架以及实时触发器机制大量参考了 BetterGI 的开源代码，特此致谢。
- **[Starward](https://github.com/Scighost/Starward)**：本项目的紧凑启动器窗口布局（`1120×680` / 侧边栏折叠）、HoYoPlay 动态封面获取思路以及 WebView2 网页登录态接入方式参考了 Starward 启动器，特此致谢。
- **[Gameta.gg（星布谷地百科）](https://gameta.gg/petit-planet/zh-hans/)**：本项目「菜谱图鉴、友邻图鉴、星海地图、鲜花杂交」四大百科模块的数据来源与暖色/深可可 UI 视觉风格参考，欢迎前往原站支持与查阅最新攻略。
- **[米哈游官方「好星友市集」](https://act.mihoyo.com/planet/event/e20261204market-r3pqf8/index.html?game_biz=hyg_cn&mhy_presentation_style=fullscreen&mhy_auth_required=true)**：本项目「好星友市集」原生查询与市集助手的数据来源及视觉配色风格参考。
- **[谷地工坊（PetitMaker）](https://petitmaker.com.cn/)**：本项目「地图扫描」模块导出的 PetitMaker v3 岛屿存档格式参考了谷地工坊的数据规范，支持将扫描结果直接导入谷地工坊进行岛屿规划与 3D 预览。
- **[@指尖灬旋律丿](https://space.bilibili.com/76052941)**：感谢大佬在 B 站公开分享的风物之诗琴谱，本项目的测试曲谱基于其琴谱改编映射。

### 开源组件与模型致谢

- **[windows-screen-recorder](https://github.com/zlatanov/windows-screen-recorder)**：Windows Graphics Capture (WGC) WinRT 互操作辅助实现参考。
- **[InputSimulator](https://www.nuget.org/packages/InputSimulator)**：`BetterPetitPlanet.WindowsInput` 底层键鼠模拟封装参考。
- 感谢 **PaddleOCR (PP-OCRv3)**、**Ultralytics YOLO11**、**ONNX Runtime (DirectML)**、**OpenCvSharp4**、**WPF-UI**、**Vortice.Windows (DirectComposition / Direct2D)**、**Melanchall.DryWetMidi** 等优秀开源项目与社区生态。

---

## 开源协议

本项目基于 [GPL-3.0 License](LICENSE) 开源协议发布。
