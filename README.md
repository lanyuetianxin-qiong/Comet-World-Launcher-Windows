# Comet World Launcher-Windows (彗星世界启动器)

> 面向 Windows 的新一代Minecraft Java 版第三方启动器。动态视频背景、液态玻璃界面（透明卡片 + 渐变反光边）、自绘标题栏与 SAO 风格下滑菜单。

![License](https://img.shields.io/badge/license-Apache--2.0-blue.svg)
![Platform](https://img.shields.io/badge/platform-Windows%20x64-lightgrey.svg)

<img src="./screenshots/preview.png" width="700" alt="主界面预览">
<img src="./screenshots/menu.png" width="700" alt="菜单界面">

## 关于这个项目

Comet World Launcher 是一个把版本管理、模组下载、账号登录、存档与原理图整理收拢到一处的 Minecraft 启动器。原本散落在多个工具里的操作——装版本、换加载器、找模组、看原理图、开画质增强——现在在同一个窗口里就能完成。

界面走的是「游戏化」路线：首页是动态视频背景，按住鼠标左键下滑可打开默认菜单，启动时有过场动画和音效，让启动游戏这件事本身也有点氛围。

## 功能

**实例与版本管理**
- 每个实例拥有独立的 `mods` / `config` / `saves` / `natives`，共享 `libraries` / `assets`，互不干扰
- 实例可新建、复制、重命名、删除；支持拖拽文件直接安装

**版本与加载器**
- 官方版本清单在线安装
- Fabric / Quilt 通过生成 profile 安装
- Forge / NeoForge 调用安装器子进程
- OptiFine 经 BMCLAPI 镜像，作为 Forge 模组装入

**下载中心**
- 模组、光影、资源包、地图、整合包，数据来自 Modrinth 与 CurseForge
- 下载源可在「官方 / BMCLAPI 镜像」之间切换，镜像被限速时自动回退官方源

**账户**
启动器支持微软账户,皮肤站,彗星账户登陆

**原理图管理**
- 解析 `.litematic` / `.schem` / `.schematic`
- 显示尺寸、作者、材料清单（含潜影盒折算）
- 支持方块替换、等轴测 3D 预览、重复文件检测

**画质增强（可选）**
- ReShade 捕获 OpenGL / Vulkan 帧，OptiScaler 提供 DLSS / FSR / XeSS 超分，DLSS5-Feeder 供给深度与运动矢量
- 注入前自动备份、退出时还原、崩溃后自愈

**插件系统 Jigsaw**
- 插件是独立编译的 .NET 类库，与启动器同进程运行
- 可接管界面、菜单等
- 支持 `.jigpack` 加密插件包

**其他细节**
- 硬件占用实时显示、深色模式、内存清理、皮肤预览

## 使用说明

下载 `CometWorld.exe` 或 MSI 安装包后直接运行，系统要求 Windows 10 1809+ / Windows 11，x64。



## 需要注意的地方

1. **画质增强是在游戏端注入渲染，不要在带反作弊的服务器上开启**，有封号风险。
2. 启动器内置的微软 Client ID 是公开的，基于本项目开发的启动器可以直接使用本Client ID；长期使用建议注册自己的 Azure 应用。
3. 插件与启动器**同进程、同权限**，能读写文件、联网、启动进程。只装你信任来源的插件；排查问题时按住 **Shift** 启动（或加参数 `--no-plugins`）进入安全模式，不加载任何插件。
4. 本软件按「现状」提供，不附带任何明示或默示担保。

## 第三方组件与素材

部分数据与资源来自第三方，权利归各自作者：BMCLAPI（下载镜像）、Modrinth / CurseForge（模组与整合包数据）、Terracotta 陶瓦联机（AGPL-3.0-or-later）、SAO-UI（界面与音效素材）、OptiScaler / ReShade / DLSS5-Feeder（画质增强运行时）、方正 FW 筑紫 A 圆 D 与 SAO UI 字体。

仓库不包含上述项目的二进制，也不包含 NVIDIA 闭源库（如 `nvngx.dll`）。再分发前请自行确认素材授权。

## 许可证

本项目基于 [Apache License 2.0](LICENSE) 开源。第三方组件与素材遵循各自许可证，详见 [NOTICE](NOTICE)。
使用了本项目的代码或者基于本项目做二次开发需要说明原项目来源
