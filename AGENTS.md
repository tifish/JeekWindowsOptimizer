# AGENTS.md

- JeekWindowsOptimizer is a Windows system optimization tool.

## Project Conventions

- Daily development & launch: run `Run.cmd` (Debug build into `bin\`, kills only this worktree's running instance).
- Release packaging: run `Build.cmd` (Native AOT publish into `publish\`, strips PDBs/LIBs).
- MCP verification: register tools in `DebugMcpServer` and `DebugMcpContract`; connect via `JeekWindowsOptimizerDebugMcp.cmd` at the repo root.
- When changing the format of `Data\*.tab` files, there is no need to keep backward compatibility with the old format; keep code and data in sync.
