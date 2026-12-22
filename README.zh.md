# Jeek Windows Optimizer

[English](README.md) | 简体中文

克制、透明、可逐项核查的 **Windows 系统优化与维护工具**：把经过实战筛选的性能/稳定性/易用性调优、安全软件检测、C 盘空间清理与 WSL/Docker 目录迁移、白名单式开机启动项治理和常用系统诊断工具箱集中到一个清爽的 Fluent 界面中。

**下载**：[Windows 一键安装 (install.cmd)](https://cnb.cool/tifish-dev/JeekWindowsOptimizer/-/releases/download/latest/install.cmd) | [Windows 便携版 (zip)](https://cnb.cool/tifish-dev/JeekWindowsOptimizer/-/releases/download/latest/JeekWindowsOptimizer-win-x64.zip)

## 核心特色

### 分层透明的系统优化（绝不黑箱乱改）
- **三类清晰分级**：
  - **推荐优化**：兼顾流畅度、稳定性与简洁体验的高性价比调优（服务、计划任务、资源管理器、任务栏、开始菜单、隐私与内置冗余组件；所有电源方案调整仅在插电时生效，不损笔记本续航）。
  - **防病毒专项**：识别已安装的第三方安全软件并提示手动卸载；支持透明说明代价的 Windows Defender 实时扫描/样本提交控制，自动检测“篡改防护”状态并引导处理。
  - **个性化选项**：休眠、硬盘停转、任务栏布局、Xbox 服务等因人而异的项目，由你逐项勾选决定。
- **实时状态检测与批量一键执行**：每项清晰标注“已优化 / 未优化”与副作用说明，支持搜索、仅看未优化项、排除指定项后一键优化。

### C 盘空间清理与目录无损迁移
- **大空间占用一眼定位**：直观扫描并高亮显示系统盘大体积目录与缓存（Windows Update 缓存、卷影副本、服务缓存、回收站等）。
- **用户目录、WSL 与 Docker 一键搬家**：支持安全迁移常见用户目录、WSL 发行版与 Docker 数据到非系统盘，彻底缓解 C 盘爆红。

### 白名单式开机启动治理
- **全来源统一巡检**：同时扫描注册表启动项、启动文件夹、计划任务、系统服务与资源管理器 Shell 扩展，以白名单思路快速识别并禁用多余自启。

### 内置系统诊断与维护工具箱
- **随手即用的精选工具**：集成 CrystalDiskInfo、CrystalDiskMark、WinDirStat、Geek Uninstaller、Sysinternals（Autoruns、Process Explorer、TCPView）、Hotkey Detective，以及重启资源管理器、刷新图标缓存、SFC/DISM 修复、Winsock/TCP-IP 重置、Hosts 编辑等常用系统维护入口。

### 绿色 Native AOT、双语主题与内置 MCP
- **免装运行库、零注册表残留**：Native AOT 独立发布，不写卸载注册表，支持便携/默认存储切换、深色/浅色主题、中英文界面、腾讯 CNB / GitHub 双源测速自更新，并内置 `JeekWindowsOptimizerMcp.exe` 命名管道 MCP 接口。

## 开发与许可

需要 .NET 11 SDK，运行 `Run.cmd` 启动 Debug 版，`Build.cmd` 用于 Release 打包。

许可证：[Apache-2.0](LICENSE)
