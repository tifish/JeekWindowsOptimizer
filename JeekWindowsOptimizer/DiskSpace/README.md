# DiskSpace 架构说明

`DiskSpace` 目录实现“磁盘空间”页签：系统盘空间不足时，先扫描出可释放的空间并清理，再把大文件夹和页面文件迁移到其他磁盘。

## 为什么不用 OptimizationItem

`OptimizationItem` 的契约是“状态可检测、可来回切换”。清理动作没有持久状态，也不可逆；迁移动作需要选择目标盘并确认。两者都不适合 toggle 模型，所以这里用独立的模型和页签，`OptimizationItem` 和 `Tools` 不再承载清理类功能。

## 核心模型

- `DiskSpaceItem`：页签中一行的抽象。提供本地化文本、`State`（未扫描 / 扫描中 / 已扫描 / 执行中 / 完成 / 失败）、`SizeBytes`、`IsAvailable` 和状态文本。`RefreshAsync()` 重新测量，重入安全。系统自带必然存在的项默认 `IsAvailable = true`；第三方应用、显卡安装包、升级备份、开发工具缓存与 AI CLI 等可选/条件项初始 `IsAvailable = false`，扫描后仅当本机实际发现目标时显示，未发现则自动隐藏，空分组随之自动隐藏（迁移项中 WSL / Docker / 开发缓存同样按本机存在动态发现，重新扫描自动同步）。
- `DiskSpaceCleanupItem`：可释放空间项。`ScanCore()` 返回可释放字节数，`CleanCore()` 执行清理，`CleanAsync()` 清理后自动重扫并记录 `FreedBytes`。有 `IsChecked` 参与批量清理，耗时项标记 `IsSlow`。默认勾选的标准是“清理后 Windows 能自己重建”：缓存和日志默认勾选，会失去某种恢复能力的默认不勾选（`DefaultChecked => false`）。`AutoCheckAfterScan` 让项在首次扫描拿到信息后修正一次勾选状态，只生效一次，之后不覆盖用户的选择；这种由扫描推导出的勾选不算用户选择（`HasExplicitCheckedChoice`），不写进设置，每次运行重新推导。清理后 Windows 仍保留一部分内容的项（卷影副本、pnpm）用 `IsReclaimableUpperBound` 标记，汇总里整体标成“最多 X”。执行结果统一按“测得多少算多少”：只要拿到执行前后两次测量，即使清理中途失败也记录已释放量并更新剩余大小；缺任一次测量才把大小和释放量置为未知。
- `DiskSpaceRelocationItem`：迁移项。记录 `CurrentLocation`、可选目标盘 `TargetDrives`（默认是除系统盘和当前所在盘之外的 NTFS 固定盘，所以能换到另一块数据盘；回系统盘走“恢复默认位置”，落在用户配置目录而不是盘根。虚拟磁盘类项目用 `AllowSystemDriveTarget` 打开系统盘作为普通目标），`GetTargetPath()` 给出目标路径，`CheckAsync()` 做本地校验，`MoveAsync()` 执行迁移，`RestoreDefaultAsync()` 恢复 Windows 默认位置（用户目录回到 `%USERPROFILE%`，页面文件回到自动管理）。`IsChecked` 参与“移动选中项”批量操作，默认不勾选。需要重启生效的项（页面文件）通过 `RequiresReboot` 不重扫。目标盘下拉框标注 SSD / HDD（`Disk.IsSSD`），帮助用户在速度和空间之间取舍。
- `DiskSpaceGroup` / `GroupNavItem.FromDiskSpaceGroup`：与优化页、工具页一致的分组和左侧导航。
- `DiskSpaceItemManager`：创建全部项、枚举 NTFS 固定盘（含系统盘，附带 SSD 判断）、读取系统盘用量。

所有成员在 UI 线程使用；重活在实现内部派发到线程池。`MainViewModel.DiskSpace.cs` 持有集合、扫描 / 清理 / 迁移入口、确认对话框和汇总文本。

## 现有项

清理（`Cleanup/`）：回收站、临时文件、Windows Update 下载缓存、传递优化缓存、崩溃转储、系统日志与错误报告、上一个 Windows 版本（走 cleanmgr 处理器；默认不勾选，但用 Windows.old 创建时间和回滚期天数判断，回滚期已过或只剩升级残留时首次扫描后自动勾选，回滚期读 `HKLM\SYSTEM\Setup\Uninstall` 的 `UninstallWindow`，缺省 10 天）、浏览器缓存、应用崩溃转储、显卡安装残留、累积更新 LCU 暂存、Windows Installer 基线缓存、驱动库旧驱动、卷影副本、Windows 保留存储（`fsutil storagereserve query` 扫描，`Dism /Online /Set-ReservedStorageState /State:Disabled` 关闭）、Windows 搜索索引库（`WSearch` 服务禁用时首次扫描后自动勾选，运行时经 `ServiceCacheCleanup` 停删启重建索引）、休眠文件，以及单独成组的开发工具缓存（NuGet、pip、uv、Conda、npm、npx、pnpm、Yarn、Bun、Gradle、Maven、Cargo、Go、Pub、Playwright、Hugging Face、Azure Functions Tools、JetBrains、Visual Studio、VS Code、Electron AI 编辑器、Package Cache、Scoop/Chocolatey、AI CLI 历史版本、Docker 构建缓存、WSL / Docker 虚拟磁盘压缩）。行的先后按“日常缓存 → 安装残留与更新缓存 → 修复/回滚数据与系统功能 → 开发工具缓存”排列；开发缓存的行序在 `CreateItems()` 里逐条写死，不切 `DeveloperCachePaths.Kinds`。

命令驱动的清理（pnputil、vssadmin）逐项执行：单项失败只记为“未完成”，不丢弃已经删掉的部分，也不放弃后面的项目。子进程输出按控制台代码页解码（`CleanupCommand.Decode`），否则中文系统上的分隔符会在 UTF-8 解码里被吞掉，解析随之错位。

`FixedDirectoryCleanupItem` 只清单个固定目录：拒绝盘根，也拒绝 Windows / Program Files / ProgramData / 用户目录这些根本身（厂商缓存是它们的子目录，仍然允许）。显卡残留另外要求 msiexec / setup 没有在跑。

迁移（`Relocation/`）：页面文件（WMI `Win32_PageFileSetting`，重启生效）、WSL 2 发行版、Docker Desktop 磁盘数据、桌面 / 文档 / 下载 / 图片 / 音乐 / 视频（`IKnownFolderManager::Redirect`，与资源管理器“位置”页签相同的调用）以及 18 项开发/AI/游戏引擎缓存迁移（含 Hugging Face、Ollama、LM Studio 仅联接模式、Android AVD、NuGet、Gradle、Maven、Go、Playwright、Pub、uv、pip、npm、Yarn、Bun、Unreal Engine DDC/Zen）。除页面文件固定在盘根 `pagefile.sys` 外，所有迁移项统一通过 `DiskSpaceRelocationItem.MapPathToDrive` 映射目标路径：把 `%USERPROFILE%\<相对路径>`（或已迁移的 `<盘>:\UserProfile\<相对路径>`）映射到 `<目标盘>:\UserProfile\<相对路径>`（如 `D:\UserProfile\Documents`、`D:\UserProfile\.gradle`、`D:\UserProfile\AppData\Local\Docker\wsl\disk`），既与原路径 1:1 镜像、又不依赖 Windows 用户名（重装换用户名与中文/空格用户名均不受影响），也不污染目标盘根目录；位于 `%USERPROFILE%` 之外的自定义路径则直接保留原相对路径仅替换盘符。目标已存在且非空时确认框会提示合并（用户目录）或拒绝覆盖（虚拟磁盘/开发缓存）。批量移动按各行自己选的目标盘执行，用户目录在前、页面文件最后（重启提示只弹一次），开始前按目标盘汇总校验剩余空间。“恢复默认位置”只做单项，不进批量；恢复用户目录后会顺手删掉 Windows 11 给 `Local*` 双胞胎留下的显式覆盖项（`KnownFolders.ClearLocalTwinOverride`）。

## 系统访问层

底层调用都在 `SystemAccess`：`NtfsMftScanner`（管理员权限下顺序直读 NTFS 卷 `$MFT`、解析 `FILE` 记录/USA fixup/扩展记录/WOF 与重解析点/硬链接并做自底向上子树汇总，一次扫描覆盖全盘全部目录；非 NTFS 或读取失败时自动回退到 Win32 遍历）、`FastFileOperations`（原生 Win32 高速并行引擎：使用 `\\?\` 长路径前缀绕过 `MAX_PATH` 与路径规范化开销、`FindFirstFileExW(FindExInfoBasic | FIND_FIRST_EX_LARGE_FETCH)` 64 KiB 大缓冲零分配遍历、`FILE_DISPOSITION_INFO_EX` POSIX 忽略只读快速删除、按 SSD/HDD 自适应并发度的工作窃取并行删树与按深度自底向上并行删空目录、按文件体积分层的高速并行复制——小/中文件用线程本地 512 KiB 缓冲+`CreateFileW` 内联属性+句柄级 `SetFileTime` 省去冗余元数据系统调用，大文件用 4 MiB 双缓冲读写流水线+`FileEndOfFileInfo` 预分配）、`FileSystemCleaner`（不跟随重解析点的测量与删除；全量扫描优先命中 `$MFT` 索引，回退测量与目录/文件删除全部走 `FastFileOperations` 并行引擎）、`RecycleBin`、`WindowsUpdateCache`、`DeliveryOptimizationCache`、`DiskCleanupTool`（直接通过 `IEmptyVolumeCache2` / `IEmptyVolumeCache` COM 接口只调用指定处理器、只扫系统盘，不拉起 cleanmgr 窗口也不改写 VolumeCaches 注册表；对 `setupcln.dll` 支持跳过 `GetSpaceUsed` 直接 `Purge`）、`PagingFile`、`KnownFolders`、`CleanupCommand`（System32 下的控制台工具，按控制台代码页解码、非零退出即报错、可取消）、`DriverStoreCleanup`、`ShadowCopyStorage`、`WindowsServicingState`、`DeveloperCachePaths`、`NuGetCache`、`PnpmStore`、`WslStorage`、`DockerDiskStorage`（4 MiB 双缓冲流式复制与源盘 SHA256 边读边算消除二次读源盘，预分配 NTFS 空间并双缓冲流水线校验目标盘 SHA256）。

`KnownFolders.Redirect` 的注意事项：

- `KF_REDIRECT_FLAGS` 中 `USER_EXCLUSIVE` 是 0x1、`CHECK_ONLY` 是 0x10、`WITH_UI` 是 0x20，写错就会把“试运行”变成真实迁移。
- 不能加 `EXCLUDE_ALL_KNOWN_SUBFOLDERS`：Windows 11 上音乐 / 图片等各有一个解析到同一目录的 `Local*` 已知文件夹，排除它会让整个调用失败。
- 没有可靠的试运行；用 `ValidateRedirectTarget` 做本地校验。
- 失败文本可能只有 “Unexpected error from PerformRedirection”（中文系统为 “PerformRedirection 发生意外错误”），真正原因只在 HRESULT 里，所以错误信息总是另起一行写出错误码及其系统说明（`KnownFolders.DescribeHResult`）。
- 失败时界面上的状态文字可选中复制，包含系统与回退两条路径各自的错误、源/目标、文件夹当前实际位置和日志文件路径。日志里每次迁移都有一条现场记录（`User folder move starting`：注册表原始值、`Local*` 双胞胎、目标是否已存在及条目数、目标盘、Windows 版本与是否提权），外加系统调用的 HRESULT/原文/耗时、回退各阶段（失败阶段与堆栈、跳过的链接、删不掉的源文件）。
- 用户目录迁移直接通过 `KnownFolderManualMove` + `FastFileOperations` 高速并行复制（跳过重解析点，保留 desktop.ini、时间戳与只读/隐藏/系统属性，目标里大小与时间相同的文件视为上次已复制，提供精确字节进度、传输速率与随时取消）→ 调用 `IKnownFolderManager::Redirect`（`flags = 0`，仅切换壳层路径/库/固定项与 `Local*` 双胞胎，不触发壳层慢速单线程 `IFileOperation` 复制删除；失败时回退到 `SHSetKnownFolderPath` + `FollowLocalTwin`）→ 并行尽力删除源文件。切换前出错或取消，并行回滚本次新建的条目，不影响源目录与目标已有文件。Debug MCP 的 `user_folder_redirect_probe` 用临时注册的已知文件夹验证高速复制+壳层元数据切换、回退路径、文件被占用和取消，`disk_space_cleanup_probe(scenario=fast_file_ops)` 验证高速并行删除与复制引擎的正确性与吞吐。
- 调用不报告进度，也不弹复制对话框。别再尝试用 `IFileOperation` 去拿系统自带的复制窗口：同样的调用在独立进程里能正常弹出 `OperationStatusWindow`，但在本进程的工作线程里，一旦 shell 需要显示 UI 就会永久卡死（没有消息泵），只有在对话框出现前就完成的小操作才会成功。
- 迁移进度：迁移行卡片、顶部进度横幅与工具栏均展示进度条。用户目录在 `KnownFolderManualMove` + `FastFileOperations` 并行复制阶段直接上报精确已复制字节数与 0%–95% 确定进度条；复制完成后删除源文件阶段切回不定长滚动条并提示“正在清理源文件…”；Docker 虚拟磁盘在 4 MiB 双缓冲流式复制（0%–60%）与分块 SHA256 校验（60%–98%）阶段上报精确百分比；WSL 2 发行版在 `wsl --manage --move` 期间每 500 ms 读取目标目录已写入体积估算 0%–95% 进度（无法读取时保持滚动条）；页面文件显示不定长滚动条。

## 扩展建议

- 新增清理项：继承 `DiskSpaceCleanupItem`，实现 `ScanCore` / `CleanCore`，在 `DiskSpaceItemManager.CreateItems()` 注册，并在 `Languages.tab` 增加 `*Name` / `*Description`。
- 新增迁移项：继承 `DiskSpaceRelocationItem`，实现 `RefreshCoreAsync` / `GetTargetPath` / `MoveCoreAsync`。
- 调试：Debug MCP 提供 `disk_space_items`、`disk_space_scan`、`disk_space_clean`、`disk_space_enqueue`、`disk_space_relocation_check`、`disk_space_relocate`、`disk_space_restore_default`、`disk_space_move_checked`，以及只跑隔离样本的 `disk_space_cleanup_probe`、`user_folder_redirect_probe`、`group_navigation_probe`、`virtual_disk_migration_probe`、`wsl_native_migration_probe`。会真实改动系统的接口只在 Debug 面向开发者暴露。

扫描状态与清理 / 迁移的忙碌状态独立：逐项更新汇总，已完成扫描的项目可以立即操作，无需等待耗时项。扫描期间禁止重复全量扫描，清理只包含已完成扫描且不忙碌的项目；汇总会提示仍在扫描。Debug MCP 的 `disk_space_items` 同时返回扫描状态与命令可用性。

清理结果：已完成扫描的项在清理前直接复用已扫描的大小结果（不设时间上限，除非用户再次刷新重新扫描），避免再次遍历整个大目录；未扫描或上次非取消失败后重试时先重新测量。对清理过程中按字节上报释放量的项（文件系统类清理与 `PreviousInstallationCleanupItem`），用户中途停止时直接按 `CleanupProgressTracker` 已记录的释放字节数扣减得出剩余空间，不再触发耗时重扫；且该剩余大小继续保留可复用，再次点击清理直接沿用剩余大小继续执行，不再重新扫描。上一个 Windows 版本（`PreviousInstallationCleanupItem`）扫描阶段走 `NtfsMftScanner`（扣除与当前系统共享的外部硬链接，非 NTFS 时回退到 `FileSystemCleaner`），不再调用慢速的 COM `GetSpaceUsed`；清理阶段先做自底向上的安全预清理（逐项响应 `PauseGate` 与取消、立即上报字节进度并顺手删空目录，跳过 `$WINDOWS.~BT`、重解析点、带多硬链接的只读文件与 `TrustedInstaller` 保护项），再通过 `DiskCleanupTool.RunDirectPurgeAsync`（接续已释放字节数）调用 `setupcln.dll` 的 `Purge` 善后收尾，避免 `setupcln.dll` 遍历大量历史空目录时出现数十秒无进度且无法立即取消的盲区。清理完成后通过 `MeasureRemainingCore` 复测剩余空间（NuGet / pnpm 直接测量已解析目录，不再额外拉起 CLI 查询路径；上一个 Windows 版本在相关目录已删除时直接返回 0）。`IsFreedBytesKnown` 表示本次是否完成前后测量；取消、执行异常或重扫失败时不沿用上次释放量，也不把未知剩余空间当作零。批量汇总提示失败项目。Debug MCP 的 `disk_space_cleanup_probe`（`scenario=accuracy` / `previous_installation` / `mft`）可在进程内验证 `$MFT` 解析与全盘索引准确性、扫描结果复用、安全预清理与直接 `Purge` 交接、停止时即时扣减与续清零重扫与所有异常分支，不接触真实文件。

浏览器缓存：Edge / Chrome 分别注册，扫描标准 User Data 下 Default、Profile N 和 Guest Profile 的 Cache / Code Cache。运行中拒绝清理，不结束浏览器进程。跳过带重解析点的配置与缓存路径，保留 Cookie、密码、历史和网站存储；占用文件残留时显示未完成。Debug MCP `disk_space_cleanup_probe` 的 `browser` 场景用独立样本验证多配置、运行检查、锁定文件、数据保留和链接跳过。

NuGet：下载缓存与已解压全局包分开显示；全局包默认不勾选。通过安装在 Program Files 下的 dotnet 调用 `nuget locals <kind> --list/--clear --force-english-output`，尊重用户配置及环境变量，只处理系统盘位置；清理前再次验证并固定路径。含链接或指向受保护目录时拒绝清理。CLI 非零退出明确报错，子进程有超时并可取消。Debug MCP `nuget` 场景仅向子进程传入临时缓存位置，运行真实官方命令验证扫描、两类缓存隔离、文件占用及重试。

应用崩溃转储：新增独立行，仅清理系统盘上当前用户 `%LOCALAPPDATA%\CrashDumps` 的顶层 `*.dmp`，不递归、不扩展到应用自定义目录。默认勾选，跳过链接，文件占用时报告未完成。Debug MCP `user_dumps` 场景验证后缀范围、只读/占用文件、保留其他文件、重试、链接与目录不存在。

清理与迁移队列：每行提供独立操作按钮；单项清理、批量清理、单项移动、批量移动和恢复默认位置都进入 `DiskSpaceOperationQueue`，确认后按入队顺序串行执行。每行独立按钮（`CleanDiskSpaceItemCommand` 等）允许继续接收其他行的请求，同一项执行中或排队中不重复入队；顶部“清理选中项”（`CleanCheckedDiskSpaceItemsCommand`）在无可清理已选项、确认框打开期间、或队列中存在正在执行/排队/已暂停的清理项时禁用，防止重复触发批量清理。`QueuePosition` 显示等待顺序，并锁定该行的目标盘和操作。清理过程支持通过 `PauseGate` 协作式暂停/继续（队列项之间以及文件/驱动/快照/COM 回调循环内部响应暂停，服务停启区间通过 `PauseGate.Suppress()` 抑制暂停以免长时间保持系统服务停止），并支持停止清理（点击停止后立即进入 `IsCancelling` 态、在行与状态栏显示“正在停止…”并禁用暂停/停止按钮，移除队列中尚未开始的清理项而不影响已排队的迁移项，同时取消当前清理项并在结束后统计已释放量）；同时通过 `CleanupProgress` 提供实时进度上报（包含安全校验 / 停服务 / 枚举驱动与快照 / COM 预扫描等 `Preparing` 阶段，以及按字节/文件、按步骤数、COM `PurgeProgress`、回收站/NuGet 轻轮询与不可测项的实时耗时），在清理行、顶部独立进度横幅（全宽进度条，集中展示当前任务标题/目标路径、批次序号或扫描项数、已释放体积/文件数/速率/耗时统计、百分比以及实时阶段详情与排队提示）和状态栏同步展示状态、确定进度条与百分比，暂停时冻结当前进度；开发工具缓存、NuGet 与 pnpm 在扫描时将链接校验与测算合并为单次遍历，清理前去除重复全树校验，递归删目录复用已校验祖先路径以减少冗余属性查询。队列运行中（包括清理执行中、已暂停或迁移执行中）关闭主窗口时，拦截关闭并弹出确认对话框（默认聚焦“继续清理 / 留在此处”，不阻止系统关机或应用更新退出），用户确认“停止并退出”后先取消清理并短暂等待当前项完成善后（重启曾停止的系统服务、结束子进程）再退出。批量移动仍先排用户目录、再排页面文件；用户后续点击的项目追加到末尾。执行前重新扫描源位置、校验移动目标并读取目标盘当前可用空间；源位置变化或校验失败时跳过该项并继续队列。队列结束统一汇总成功/失败/取消及清理释放量，需重启时提示一次。队列仅保存在本次进程内。

Debug MCP：`disk_space_enqueue` 接受单个 `item`、`action=clean|move|restore` 和移动时可选的 `drive`，立即返回；`disk_space_cleanup_control` 支持 `pause | resume | toggle_pause | cancel` 控制进行中的清理；`disk_space_items` 包含当前项、等待数量、暂停状态、每行队列位置、进度及按钮可用性。原来的常规等待式清理/移动/恢复接口也经过同一队列；Debug 专用 target_path 直接重定向仍供底层调试使用。`disk_space_cleanup_probe` 的 `queue`、`pause`、`progress` 与 `exit_guard` 场景通过真实 ViewModel、窗口控件与模拟清理/迁移项验证混合 FIFO、批量顺序、批量清理按钮防重入、项内与项间暂停/继续、暂停时取消并重测已释放量、服务停启暂停安全、字节/步骤/COM/耗时进度上报及进度条渲染、清理中关闭窗口确认与安全取消退出，以及执行前空间/源位置检查；不移动用户目录或清理用户文件。

休眠文件：`HibernationDiskSpaceItem` 既不是清理项也不是迁移项（没有勾选框，不进批量清理，也不计入总可释放量），提供缩减 / 关闭 / 恢复三个按钮，走 powercfg（缩减前先 `/h /size 0` 复位自定义大小）。当前模式只看 hiberfil.sys 是否存在加上 `HiberFileType`（1 为缩减，其余按完整算），所以执行后一定能判定是否生效，不会因为读不到注册表值把成功报成失败。

卷影副本：只处理系统盘上客户端可见的快照，保留最新一个，其余逐个 `vssadmin delete shadows`；不关闭系统还原。大小取卷影存储已用量，是上限而不是保证释放量。

驱动库：`pnputil /enum-drivers` 枚举后按 INF 原始名、厂商、类别、架构分组，只删同组中版本较低且没有设备在用的包（设备占用交给 pnputil 自己兜底）。执行时只枚举一次，逐个删除，失败的包不影响其他包。

LCU：清理 `Windows\servicing\LCU`。待重启、更新维护进行中、目录内有本次启动之后新增或修改的文件时都不允许清理；这三项在开始清理前校验一次，删除过程中只复查“维护是否正在运行”——删除本身会更新残留目录的时间戳，逐条复查会把自己的动作当成新的暂存。

开发工具缓存：`DeveloperCachePaths` 是固定白名单加显式的环境变量 / 配置覆盖（npm 只读 `.npmrc` 的 cache 项，Maven 只读 settings.xml 的 localRepository），解析出的路径必须是绝对路径、在系统盘上、不是盘根、不在安装或系统目录里、不覆盖用户目录本身、不含链接、目录里没有项目标志文件。清理前后都重新解析并比对，路径变了就中止。pnpm 走 `pnpm store path` / `store prune`，把元数据缓存钉在临时目录，只影响被测量的 store。分组内低风险残留与纯下载/运行缓存（6 个 AI CLI 历史版本与更新残留、AI/Electron 编辑器运行缓存、VS Code 运行缓存、NuGet 下载缓存、Scoop/Chocolatey 安装包缓存、Cargo 已下载 crate 压缩包、pnpm 未引用冗余包）默认勾选（其中 VS Code 与 AI/Electron 编辑器运行缓存遇占用文件自动跳过不失败），其余高重建/重下代价或有离线风险的项默认不勾选。

AI CLI / 开发工具历史版本与更新残留：`AiToolVersionCleanup` / `AiToolVersionCleanupItem` 归入开发工具缓存组（默认勾选），覆盖 Codex CLI 独立版与沙盒运行器、Claude Code、Grok CLI（按前缀保留下载包与按活跃时间/锁保护保留运行时）、Antigravity CLI 旧备份与更新安装器、T3 Code 无头浏览器与更新器缓存（保留 `current.blockmap`）。多版本目录/文件优先保护 `current` 联接目标或与当前二进制一致的版本，否则按语义版本号/修改时间仅保留最新 1 个；不跟随重解析点；扫描与清理共用同一目标规划逻辑，清理遇到被占用的文件或运行时直接跳过且不把整项标为失败。Debug MCP 的 `disk_space_cleanup_probe` `ai_tools` 场景在隔离临时目录验证全部 6 项。

应用、着色器与通用更新器缓存：`ElectronUpdaterCleanupItem` 自动扫描 `%LOCALAPPDATA%\*-updater` 的 `installer.exe` 与 `pending\`（保留 `current.blockmap` 并跳过已有独立 AI 工具项管理的目录以避免重复计入）；`AppCacheCleanupItem` / `AppCachePaths` 提供 DirectX/NVIDIA/AMD/Intel 着色器缓存、RDP 位图缓存、Steam/Epic Games 网页缓存、Discord/Spotify 缓存、微信更新与日志（不碰聊天记录）以及 Cursor/Windsurf/Trae/T3 Code 运行缓存，全部不跟随重解析点且遇到占用文件直接跳过不失败。`DeveloperCachePaths` 同步扩展 uv、Bun、Go 模块缓存、Dart/Flutter Pub、Playwright、Hugging Face Hub（保留 `token`）、Azure Functions Core Tools、JetBrains IDE 缓存与 Scoop/Chocolatey 下载缓存。Debug MCP 的 `app_caches` 与 `developer` 场景提供隔离验证。

选择与持久化：每个分组有“全选 / 全不选”，作用于当前显示的行（搜索过滤后同样只作用于可见行），跳过忙碌行，迁移项还要有可用目标盘；当分组内可选项目不超过 1 项时隐藏组标题栏的“全选 / 全不选”，迁移项不超过 1 项时同时隐藏组级“目标盘”下拉框以避免冗余。全选不区分风险等级，确认框会逐条列出待清理项。迁移项按用途分为 4 组：用户文件夹迁移（`DiskSpaceUserFolderRelocation`：桌面/文档/下载/图片/音乐/视频）、系统文件迁移（`DiskSpaceSystemRelocation`：页面文件）、开发环境与缓存迁移（`DiskSpaceDeveloperRelocation`：WSL 2 发行版、Docker Desktop 托管虚拟磁盘与 16 项开发缓存）和游戏引擎（`DiskSpaceGameEngineRelocation`：Unreal Engine 派生数据缓存 DDC 与 Unreal Engine Zen 存储数据两项独立迁移，均按本机实际存在动态发现）。多于 1 项的迁移分组标题栏提供统一的“目标盘”下拉框，切换后同步应用到本组所有可见且空闲的迁移行（跳过已在该盘上的项），并按分组名保存在本机 `MachineSettings.DiskSpaceGroupTargetDrives`（不随漫游同步）；所有迁移分组无历史记录时均优先推荐可用空间最大的 SSD。清理项的勾选状态按 `NameKey` 存进 `RoamingSettings.DiskSpaceCleanupSelections`，在窗口失焦和关闭时写盘。

WSL / Docker 迁移：归入“开发环境与缓存迁移”组（`DiskSpaceDeveloperRelocation`），均动态发现（未检测到 Docker 托管磁盘时不显示该项）。WSL 2 发行版用 WSL 自己的 `--manage --move`（先 `--terminate`，迁移后不自动启动，避免拉起用户的服务），目标路径通过 `MapPathToDrive` 映射到 `<盘>:\UserProfile\<原相对路径>`；旧版 Docker 数据以 `docker-desktop-data` 发行版的形式出现，`docker-desktop` 不显示。Docker 托管磁盘（`DockerDiskStorage`）离线复制 `docker_data.vhdx`：全程要求 Docker 已退出，复制后按 SHA256 校验，再用目录联接把原路径指向新位置，Docker 自己的配置不动；切换前后有备份目录和领占目录，切换成功后不再回滚，只在清理残留失败时提示人工处理。恢复默认位置把数据搬回联接前的原路径。

开发与游戏引擎缓存迁移：`DeveloperCacheRelocationStorage` / `DeveloperCacheRelocationItem` 按分组动态发现本机已存在目录或已配置环境变量/Maven 路径/联接的项：其中 16 项开发缓存（Hugging Face、Ollama、LM Studio、Android AVD、NuGet、Gradle、Maven、Go 模块与构建缓存、Playwright、Dart/Flutter Pub、uv、pip、npm、Yarn、Bun）与 WSL / Docker 同属“开发环境与缓存迁移”组（`DiskSpaceDeveloperRelocation`），Unreal Engine 派生数据缓存（DDC，`UE-LocalDataCachePath`）与 Unreal Engine Zen 存储数据（`Zen\Data`，`UE-ZenDataPath`，保留 `Zen\Install` 可执行程序）作为独立两项归入“游戏引擎”组（`DiskSpaceGameEngineRelocation`）；统一通过 `MapPathToDrive` 迁往 `<盘>:\UserProfile\<原相对路径>`，环境变量/Maven 项采用“官方环境变量 / Maven `settings.xml` 为主 + 原默认路径兼容 NTFS 目录联接（Junction）兜底”双保险方案，LM Studio 采用仅目录联接模式（无环境变量，强制要求原默认路径可创建联接；初次迁移原子替换为联接、二次迁移同步重指联接、恢复默认位置先复制到暂存目录再原子替换回真实目录；在磁盘空间分析树中对兼容联接执行还原或再迁移时自动路由到对应专用迁移项保持同步），单次或批量队列全部迁移完成后统一弹出一次汇总与重启提示。迁移和恢复前扫描实际占用目录的进程，可在弹窗中结束进程或重新检测。复制或切换失败时，提示占用进程、PID 和路径。

Debug MCP 提供 `developer_cache_migration_probe` 在隔离临时目录与内存环境变量存储中验证发现、搬迁、兼容联接、仅联接模式往返、二次迁移、恢复、符号链接、只读文件、Maven XML、文件句柄和工作目录占用归因、取消回滚与统一完成提示。

分组导航：左侧导航点击（包括再次点击当前项）和回车 / 空格都会重新定位，把该分组标题对齐到视口顶部；折叠的分组先展开。为最后一个很短的分组补的尾部空白按本次目标实际需要计算，不需要就清零，避免留下一屏滚不到内容的空白。
