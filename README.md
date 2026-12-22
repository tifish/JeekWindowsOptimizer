# Jeek Windows Optimizer

English | [简体中文](README.zh.md)

A restrained, transparent **Windows optimization and maintenance tool**: combines curated performance, stability, and usability tweaks, antivirus detection, system-drive cleanup and WSL/Docker relocation, whitelist-based startup governance, and a built-in diagnostics toolbox in a clean Fluent UI.

**Download**: [Windows Installer (install.cmd)](https://github.com/tifish/JeekWindowsOptimizer/releases/download/latest/install.cmd) | [Windows Portable (zip)](https://github.com/tifish/JeekWindowsOptimizer/releases/download/latest/JeekWindowsOptimizer-win-x64.zip)

## Key Features

### Transparent, Tiered System Optimization (No Black-Box Tweaks)
- **Three Clear Categories**:
  - **Recommended Optimizations**: High-value performance, stability, and cleanliness tweaks across services, scheduled tasks, Explorer, Taskbar, Start Menu, privacy, and preinstalled clutter. Power-plan tweaks apply only on AC power without hurting battery life.
  - **Antivirus**: Detects installed third-party security suites for manual review/removal, and provides clearly explained Windows Defender real-time scanning & sample-submission controls with automatic Tamper Protection detection.
  - **Personal Preferences**: Habit-dependent tweaks (hibernation, disk spin-down, taskbar layout, Xbox services) left for you to toggle individually.
- **Live Status & Batch Apply**: Every tweak shows its live *Optimized / Not optimized* state and exact trade-offs, with search, *not optimized only* filtering, per-item exclusions, and one-click batch apply.

### System-Drive Cleanup & WSL / Docker Relocation
- **Spot Large Disk Consumers Fast**: Highlights large C-drive caches and directories (Windows Update cache, Shadow Copy storage, service caches, Recycle Bin, etc.).
- **Safe Relocation**: Move user folders, WSL distros, and Docker storage off the system drive cleanly.

### Whitelist-Based Startup Management
- **Full Startup Audit**: Inspects registry Run entries, Startup folders, scheduled tasks, Windows services, and Explorer shell extensions together so unwanted startup items stand out immediately.

### Built-in Diagnostics & Repair Toolbox
- **Curated Utilities Ready to Run**: Bundles CrystalDiskInfo, CrystalDiskMark, WinDirStat, Geek Uninstaller, Sysinternals (Autoruns, Process Explorer, TCPView), and Hotkey Detective alongside one-click system actions (Restart Explorer, Refresh Icon Cache, SFC/DISM health repair, Winsock/TCP-IP reset, Hosts editor, and more).

### Portable Native AOT, Bilingual UI & Native MCP
- **No Runtime Setup, Zero Registry Clutter**: Shipped as a self-contained Native AOT binary with portable/default storage switching, light/dark themes, English/Chinese UI, CNB/GitHub dual-mirror auto-updates, and a built-in `JeekWindowsOptimizerMcp.exe` MCP interface.

## Development & License

Requires the .NET 11 SDK. Run `Run.cmd` for Debug builds or `Build.cmd` for Release packaging.

License: [Apache-2.0](LICENSE)
