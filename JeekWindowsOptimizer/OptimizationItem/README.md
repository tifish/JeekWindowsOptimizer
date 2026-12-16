# OptimizationItem 架构说明

`OptimizationItem` 是优化项体系的核心抽象。每个优化项负责描述一个可检测、可切换的系统设置，并向 UI 暴露名称、描述、当前状态和执行入口。

## 目录结构

- `Core`：定义公共抽象和通用执行流程。
- `BuiltIn`：手写优化项，用于实现复杂或需要定制交互的系统行为。
- `DataDriven`：数据驱动优化项，从 `bin\Data\*.tab` 加载配置并生成优化项实例。

## 核心模型

`OptimizationItem` 提供所有优化项共有的行为：

- 通过 `GroupNameKey`、`NameKey`、`DescriptionKey` 接入本地化文本。
- 通过 `Initialize()` 检测当前系统状态，并设置 `IsOptimized`。
- 通过 `SetIsOptimized(bool value)` 统一切换优化状态。
- 由子类实现 `IsOptimizedChanging(bool value)` 完成实际系统修改。
- 通过 `Category` 决定显示在哪个页签。
- 通过 `ShouldUpdateGroupPolicy`、`ShouldRestartExplorer`、`ShouldReboot` 等标志声明后处理需求。

`SetIsOptimized` 是优化项的标准执行入口。它先处理必要的前置条件，例如关闭 Defender 篡改防护或实时保护，然后调用子类的修改逻辑，成功后再按标志执行组策略更新、Explorer 重启或重启提示。

## 加载与分组

`MainViewModel` 负责创建和组织所有优化项：

1. 加载 `RegistryItemManager`、`DriverItemManager`、`ServiceItemManager`、`ScheduledTaskItemManager`、`MicrosoftStoreItemManager` 生成的数据驱动项。
2. 手动注册 `BuiltIn` 下的内置优化项。
3. 按 `OptimizationItemCategory` 分配到不同页签。
4. 按 `GroupNameKey` 合并为 `OptimizationGroup`。
5. 逐项调用 `Initialize()`，并更新页签中的已优化数量。

UI 只绑定分组、名称、描述、勾选状态和优化状态，不直接关心具体系统修改逻辑。

## 批量优化流程

批量执行由 `MainViewModel.OptimizeCheckedItems()` 统一调度：

1. 进入批处理模式，避免每个优化项重复触发全局前置和后处理。
2. 扫描选中且未优化的项目，统一处理 Defender 相关前置条件。
3. 逐项调用 `SetIsOptimized(true)` 执行优化。
4. 汇总各项声明的后处理需求。
5. 统一执行组策略更新、Explorer 重启和重启提示。

这种设计减少了重复弹窗和重复系统操作，也让单项优化与批量优化共用同一套执行入口。

## 数据驱动项

数据驱动项适合结构固定、只需配置参数的优化：

- `RegistryItem`：修改一个或多个注册表值。
- `ServiceItem`：将 Windows 服务切换为目标启动类型（如 `Disabled` 或 `Manual`）并停止或恢复；服务名以 `*` 结尾时按前缀匹配（如 `CDPUserSvc*`）。
- `ScheduledTaskItem`：禁用或恢复一个或多个计划任务（`bin\Data\ScheduledTaskItems.tab`）。
- `DriverItem`：按驱动路径或 Windows 服务检测第三方杀软/EDR；优化时尝试删除特征文件/目录，失败时引导用户手动卸载。
- `MicrosoftStoreItem`：卸载指定 Microsoft Store 包。

新增简单优化项时，优先考虑修改 `bin\Data` 下对应的 `.tab` 文件，而不是新增代码类。

取舍与检测成本（Win10 和 Win11 都要考虑）：

- 只收录对性能或体验有实际收益的项。商店卸载项只保留会常驻后台或开机自启的应用；平时不运行的按需服务、很少触发的计划任务不收录。
- 商店项的检测读取 `MicrosoftStore.Initialize()` 拍下的已安装包快照：通过 `PowerShellService` 一次性只取包名，避免每项单独调用 `Get-AppxPackage`（每次约 0.2 秒）；快照拿不到时退回逐项查询。卸载后的校验仍然实时查询。
- 商店项的检测和卸载都只针对当前用户，两边范围一致。不用 `-AllUsers`：它还会列出卸载后 Windows 留给新账户的暂存副本（系统账户 S-1-5-18、状态 Staged），卸载后重启仍会显示需要卸载；其他账户和预配副本也不替用户处理。已知限制：以另一个管理员账户提权运行时，“当前用户”是那个管理员。Debug MCP `store_package_probe` 可查看单个包的检测结果和各账户状态。
- 服务是否存在直接查注册表和服务控制管理器（SCM），避免旧版 WMI 查询的高延迟。
- `ShouldUpdateGroupPolicy`（`gpupdate /force`，常常要 10–30 秒）只给真正需要刷新策略的项（Defender、电源策略）。直接写入 `Policies` 键、由组件自己读取的项不需要。
- 启动检测并行执行：6 个数据表并行加载，服务 / 计划任务的存在性检查并行，所有项的 `Initialize()` 通过 `Task.WhenAll` 一起跑。商店快照在 `App` 创建主窗口前就开始，和窗口布局、其他检测重叠；商店项检测时等待快照完成。
- `Initialize()` 只读，默认用 `Background`。`ExclusiveBackground` 是一把全局锁，只留给修改系统的操作和使用共享 `PowerShellService`（非线程安全）的代码；只读检测占用它会让其他检测排队等商店快照。
- PUA 防护按“组策略 → 旧版 MpEngine 策略 → 本地设置”的顺序读注册表，都没有时才调用 `Get-MpPreference`（要好几秒）。
- Debug MCP `optimization_init_timings` 列出启动检测的总耗时、数据加载 / 电池检查 / 检测阶段耗时、商店快照耗时和等待时间，以及各项耗时。

## 内置项

`BuiltIn` 适合以下场景：

- 需要调用 PowerShell、外部程序或系统 API。
- 需要多步骤判断或特殊恢复逻辑。
- 需要与用户交互，例如提示、打开系统设置页。
- 不能用固定表格字段表达。

内置项应继承 `OptimizationItem`，实现 `Initialize()` 和 `IsOptimizedChanging(bool value)`，并按需设置后处理标志。

## 扩展建议

- 简单注册表、服务、驱动、Microsoft Store 卸载项优先走数据驱动。
- 复杂逻辑才新增 `BuiltIn` 优化项。
- `Initialize()` 只负责读取状态，不应修改系统。
- `IsOptimizedChanging()` 只负责当前优化项的实际切换逻辑。
- 需要影响全局系统状态时，通过 `Should*` 标志声明，让外层统一处理。
- 新增本地化文本时，保持 `NameKey` 和 `DescriptionKey` 与现有命名规则一致。
