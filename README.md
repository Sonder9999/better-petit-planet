<p align="center">
  <img src="src/BetterPetitPlanet.App/Assets/Brand/logo-emblem.png" width="112" alt="BetterPetitPlanet Logo" />
</p>

# BetterPetitPlanet (`refactor` 重构分支)

<p align="center">
  <a href="https://bpp.hodaru.com"><strong>官方网站</strong></a> ·
  <a href="https://bpp.hodaru.com/docs">使用文档</a> ·
  <a href="https://bpp.hodaru.com/docs?space=kb">游戏知识库</a> ·
  <a href="https://bpp.hodaru.com/models">模型对比与在线测试</a> ·
  <a href="https://bpp.hodaru.com/flows">执行流程图</a> ·
  <a href="https://github.com/Sonder9999/better-petit-planet/releases/latest">最新下载</a>
</p>

> [!IMPORTANT]
> **项目暂停维护公告 & 分支说明（2026-12-24）**
>
> 由于个人时间与精力有限（后续需专注毕业设计等学业安排），加之本项目在适配与实机调试上投入了大量时间，经综合考虑，**BetterPetitPlanet 现已暂停维护与更新**。当然，若后续时间充裕，也可能会继续进行开发。感谢一直以来关注、使用并提出建议的各位朋友。
>
> **关于本分支（`refactor`）**：本分支是项目暂停前完成的最后一次全面模块化重构版本。尽管目前仍存在部分 Bug 尚未完全收尾，但整体分层架构更清晰，代码可读性与可维护性相较 [`master` 分支](https://github.com/Sonder9999/better-petit-planet/tree/master) 有明显提升，**推荐希望接力维护或二次开发的开发者直接 Fork 本分支作为起点**（普通玩家若需直接运行打包版本，仍可参考 `master` 分支或 [Releases 页面](https://github.com/Sonder9999/better-petit-planet/releases)）。
>
> 为回馈开源社区，本项目积累的技术文档、训练模型与代码均开放给社区继续参考与使用：
>
> - **测试数据与经验沉淀**：开发期间整理的游戏机制分析、实机测试数据与踩坑经验已归档至 [游戏知识库](https://bpp.hodaru.com/docs/?doc=kb-overview&space=kb)，希望能为社区开发者提供帮助。
> - **开源视觉模型（自由使用）**：本项目基于 **6,800+ 张**（6,000+ 基础样本 + 800+ 补充场景样本）实机标注数据训练的鱼影检测模型 `fishing_v5` 及其他配套 ONNX 模型（可在 [模型对比与在线测试](https://bpp.hodaru.com/models) 与 [better-petit-planet-assets](https://github.com/Sonder9999/better-petit-planet-assets) 获取），均欢迎自由使用与二次开发，仅希望在项目致谢中注明来源 **BetterPetitPlanet**。

> [!CAUTION]
> **重要风险提示（2026-12-23 更新）**
>
> **2026 年 12 月 23 日 20:00 左右，已有大量玩家在游戏内邮件收到官方安全警告。**
>
> **BetterPetitPlanet 采用完全基于屏幕视觉识别与标准系统输入模拟的纯本地只读方案，不读取或写入游戏内存，不注入进程，也不修改任何游戏客户端文件。** 但即便如此，**任何第三方自动化辅助工具均可能触发官方检测机制并违反游戏用户协议，依然存在收到警告、功能限制乃至账号封禁的风险。**
>
> 请在充分了解上述风险的前提下谨慎评估是否使用。**使用本项目产生的一切账号风险与后果均需由使用者本人自行承担**，开发者不对任何账号处罚负责。

---

## 本分支重构亮点

针对游戏《星布谷地》（Petit Planet）开发的免费开源桌面辅助工具箱，基于纯原生 **.NET 8 + WPF + DirectComposition + OpenCV + DirectML ONNX** 构建。`refactor` 分支将原单体工程彻底解耦为清晰的分层多项目架构：

- **分层工程结构（`src/`）**：
  - `BetterPetitPlanet.Core`：配置持久化、路径解析、进程窗口监控、三语本地化（中/英/日）、每日待办存储。
  - `BetterPetitPlanet.Capture`：共享帧采集中心（`CaptureHub`），支持 `WGC HDR → WGC SDR → PrintWindow` 自动降级。
  - `BetterPetitPlanet.Input`：租约制输入仲裁器（`InputArbiter`）、全局 `F12` 急停、退出键鼠零残留释放保障，支持前台 `SendInput` 与后台 `PostMessage` 鼠标点击。
  - `BetterPetitPlanet.Perception`：共享感知总线（`PerceptionBus`）、DirectML 多卡回退与 manifest 驱动的 YOLO11 / PP-OCRv3 推理引擎、统一场景/对话/工具轮/张力线检测。
  - `BetterPetitPlanet.Automation`：统一宿主调度（`AutomationHost`）、场景/体力/工具轮/对话守卫、岛屿缓存会话（`BTID`/`NVDB`/`UBLK`）、Nav V2 导航引擎与各自动化业务模块。
  - `BetterPetitPlanet.AutoInstrument` & `BetterPetitPlanet.AutoInstrument.GPUOverlay`：MIDI/JSON 自动演奏协调器、4K 动态主题皮肤包加载与 DirectComposition 硬件加速悬浮谱面。
  - `BetterPetitPlanet.Integrations` / `Updater` / `Launcher` / `App`：好星友市集扫码登录、Gameta 四大百科、Schema v2 增量更新器与暖色/深可可双主题 WPF 壳层。

---

## 当前已集成功能

- **自动钓鱼（YOLO11 V5 + SpotTour）**：内置可插拔 ONNX 模型自动发现与类别映射（默认 `fishing_v5.onnx`）、6 套参数化收杆张力算法、黄昏 R 通道 Top-Hat 控线、瞄准鱼影重捕获、SpotTour 海岸/内陆闭环巡逻、码头脱困与 60fps 悬浮雷达。
- **自动演奏与 GPU 悬浮谱面**：支持键盘前台与鼠标 `PostMessage` 后台点击（不抢占物理鼠标光标，关闭失焦暂停后支持窗口后台续播）、多乐器配置、MIDI 自动解析与 DirectComposition 原生悬浮谱面。
- **自动拾取与日常辅助**：共享 PP-OCRv3 识别与黄色长按进度条分析（Smart / SingleTap / AlwaysHold 模式、黑白名单）、自动对话、快捉辅助与每日待办。
- **岛屿缓存、蓝图施工与地图扫描**：只读解析本地地形缓存、Litematica 风格分层蓝图比对与迷你悬浮窗、大地图自动拼接与 PetitMaker v3 导出、离线背包图标/OCR 扫描、音游助手（WASAPI 进程回环）。
- **好星友市集与四大百科**：原生米哈游扫码登录、菜市看板与星空码一键复制；菜谱、友邻、星海地图、鲜花杂交百科与解锁记录。
- **资源解耦与增量更新**：静态资产已解耦至 `better-petit-planet-assets`，支持按需下载与 Schema v2 增量更新。

---

## 开发者构建指南（源码编译）

本项目基于纯原生 **.NET 8.0 (`net8.0-windows10.0.22621.0`)** 开发，不依赖 Node.js。

### 1. 拉取开发所需模型与静态资产

```powershell
powershell -ExecutionPolicy Bypass -File .\tools\setup_dev_assets.ps1 -UseMirror
```

### 2. 编译解决方案

```powershell
dotnet build .\BetterPetitPlanet.slnx -c Release
```

> **提示**：运行模拟键鼠输入功能时，请以**管理员身份**启动编译后的程序，否则 Windows UIPI 会拦截发送给游戏窗口的输入事件。

---

## 免责声明与使用礼仪

### 1. 请尊重手弹玩家

本工具的自动演奏功能初衷只是图一乐。**请不要拿着程序自动弹出来的视频或现场演示，去跳脸、炫耀甚至拉踩那些一个按键一个按键手敲练习的手弹玩家。** 请对手动玩家保持尊重。

### 2. 免责声明

- 本项目完全免费且开源，仅供个人学习 .NET / WPF / 计算机视觉技术与交流使用，严禁用于任何商业牟利或倒卖。
- 本工具完全基于 Windows 系统级屏幕画面捕获（WGC / PrintWindow）与常规键盘/鼠标模拟实现，**不涉及任何读取、注入、篡改游戏进程内存或修改游戏客户端文件的行为**。
- 在网络游戏中使用任何第三方辅助程序仍可能违反游戏服务条款并存在未知账号风险，是否使用由用户自行决定，由此产生的一切后果由使用者本人承担，项目作者不承担任何责任。

---

## 致谢

- **[BetterGI (Better Genshin Impact)](https://github.com/babalae/better-genshin-impact)**：UI 架构设计、图像捕获框架与实时触发器思路参考。
- **[Starward](https://github.com/Scighost/Starward)**：紧凑启动器布局、动态封面与登录态交互参考。
- **[Gameta.gg（星布谷地百科）](https://gameta.gg/petit-planet/zh-hans/)**、**米哈游官方「好星友市集」**、**[谷地工坊（PetitMaker）](https://petitmaker.com.cn/)**、**[@指尖灬旋律丿](https://space.bilibili.com/76052941)**：数据规范、视觉参考与改编测试谱面来源。
- 感谢 **PaddleOCR (PP-OCRv3)**、**Ultralytics YOLO11**、**ONNX Runtime (DirectML)**、**OpenCvSharp4**、**Vortice.Windows**、**Melanchall.DryWetMidi** 等开源项目与社区生态。

---

## 开源协议

本项目基于 [GPL-3.0 License](LICENSE) 开源协议发布。
