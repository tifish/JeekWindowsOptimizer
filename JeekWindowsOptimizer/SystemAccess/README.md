# SystemAccess 简介

`SystemAccess` 目录封装了应用需要访问的 Windows 系统能力（涵盖优化项、磁盘空间与启动项模块）。这里的类型不负责 UI 展示，也不直接管理业务生命周期，而是为 `OptimizationItem`、`DiskSpace`、`Startup` 和 `MainViewModel` 提供可复用的底层操作。

## 设计定位

- 隔离 WMI、PowerShell、注册表、Win32 API 等系统调用细节。
- 为优化项提供更小、更明确的接口，避免业务类直接拼装底层调用。
- 保持工具类无状态或弱状态，方便多个优化项复用。
- 将失败处理留给调用方，工具类只在必要时记录日志或返回结果。

## 工具类概览

- `AntiVirus`：通过 `SecurityCenter2` 查询防病毒产品；识别 Microsoft Defender 时兼容常见英文产品名，查询失败时安全回退。第三方杀软卸载项的存在性检测见 `DriverItem`（驱动路径或服务）。
- `Battery`：通过 Win32 `GetSystemPowerStatus` 判断当前设备是否有电池。
- `MicrosoftStore`：通过 `PowerShellService` 调用 `Get-AppxPackage` / `Remove-AppxPackage`，检查和卸载 Microsoft Store 包。
- `PowerShellService`：封装带超时控制的 `powershell.exe` 子进程执行，供需要调用 PowerShell 命令的模块复用。
- `WindowsService`：通过注册表与 Win32 服务控制管理器（SCM）控制 Windows 服务的启动、停止、删除和启动类型。
- `WindowsVisualEffects`：通过注册表和 `SystemParametersInfo` 读写 Windows 视觉效果设置。

## 与优化项的关系

优化项通过这些工具类完成实际系统操作：

- 数据驱动的 `ServiceItem` 使用 `WindowsService` 禁用或恢复服务。
- 数据驱动的 `MicrosoftStoreItem` 使用 `MicrosoftStore` 检查和卸载包。
- 内置的视觉效果相关优化项使用 `WindowsVisualEffects` 切换动画、缩略图和阴影等设置。
- Defender 相关逻辑使用 `AntiVirus` 判断是否存在第三方杀毒软件。
- `MainViewModel` 使用 `Battery` 判断是否展示电源模式优化项。

## 扩展建议

- 新增系统能力时，优先在 `SystemAccess` 中封装底层调用，再由优化项调用。
- 工具类应聚焦单一系统领域，例如服务、商店应用、硬件状态或显示效果。
- 不要在工具类中处理 UI 状态、本地化文本或优化项分组。
- 涉及注册表和系统服务的工具应保持接口语义明确，让调用方决定何时初始化、回滚或提示用户。
