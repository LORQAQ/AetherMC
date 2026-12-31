# AetherMC

轻量、高速、精致的原生 Windows Minecraft 启动器（.NET 8 WPF），单文件仅约 **2.6 MB**，免安装开箱即用。

- 下载最新单文件版：[GitHub Releases (`AetherMC.exe`)](https://github.com/LORQAQ/AetherMC/releases/latest)
- 观看 1080p 宣传视频：[`docs/media/AetherMC_Promo_1080p.mp4`](docs/media/AetherMC_Promo_1080p.mp4)

![AetherMC 主界面](docs/screenshots/01_home_dark.png)

## 核心特性

- **原生轻量架构**：基于 .NET 8 WPF 构建，无 Electron 壳、无常驻后台，支持启动后最小化并自动收缩内存占用。
- **沉浸式视觉与主题**：内置 5 套原画主题（黑曜霜夜 / 绯樱庭院 / 末地暮影 / 海底神殿 / 原生云母），支持深浅双色一键切换、自定义壁纸与实时 360° 可拖拽 3D 角色预览。
- **多 `.minecraft` 目录管理**：支持维护多个独立游戏目录（自定义别名、自动统计版本数、父目录自动识别 `.minecraft`），首页「启动游戏」旁、版本页与下载页均可一键切换。
- **国内全链路高速下载**：
  - 游戏核心与资源默认优先 **BMCLAPI**，模组与整合包默认优先 **MCIM**（Modrinth / CurseForge 双源），便携 Java 8/17/21/25 自动走 **清华 TUNA / 中科大** 镜像，官方源自动兜底。
  - 64 线程并发下载 + 12 路大文件分片断点续传 + 单节点慢速快速切换。
  - 下载游戏版本时可直接勾选附带模组、光影（Complementary / BSL）与资源包；支持一键导入 Modrinth `.mrpack`、CurseForge、MCBBS、MultiMC/Prism 与国内 `.minecraft` 整合包。
- **国内低延迟好友联机**：
  - 内置 **国内 P2P（EasyTier 零管理员打洞）**、**IPv6 直连** 与 **公网中转** 三引擎，自动发现游戏内局域网端口，粘贴 `AE-` 邀请码即可一键进房。
  - 支持正版与离线好友互通（一键安装局域网离线验证辅助组件），并对离线中文名进行联机合规拦截与一键修复。
- **全能账号体系**：支持微软正版（零配置浏览器验证码登录 + 内置窗口直登）、离线登录与外置皮肤站（Yggdrasil / LittleSkin 等），凭证使用 Windows DPAPI 本地加密保护。

## 界面预览

| 浅色主题（绯樱庭院） | 版本下载与附带光影模组 |
| :---: | :---: |
| ![浅色主题](docs/screenshots/07_home_sakura_light.png) | ![下载中心](docs/screenshots/02_downloads_bundler.png) |

| 国内 P2P 好友联机大厅 | 多游戏目录列表管理 |
| :---: | :---: |
| ![好友联机](docs/screenshots/03_multiplayer_p2p.png) | ![多目录管理](docs/screenshots/05_settings_dirs.png) |

| 版本管理与快捷切目录 | 3D 角色与皮肤工坊 |
| :---: | :---: |
| ![版本管理](docs/screenshots/04_versions_dirs.png) | ![3D角色工坊](docs/screenshots/06_character_studio.png) |

## 编译与运行

需要 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（Windows x64）：

```powershell
# 调试运行
dotnet run --project AetherMC.csproj -c Release

# 运行全部 33 项自动化测试
dotnet run --project tests/AetherMC.Tests.csproj -c Release

# 打包单文件可执行程序（约 2.6 MB，依赖本机 .NET 8 Desktop Runtime）
dotnet publish AetherMC.csproj -c Release -r win-x64 --self-contained false `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:DebugType=none -p:DebugSymbols=false -o publish
```

## 开源协议

基于 [MIT License](LICENSE) 开源。
