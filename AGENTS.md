# AGENTS.md

- JeekWindowsOptimizer is a Windows system optimization tool.

## Rules

- After finishing a feature or fixing a bug
  - Register required test tools in `DebugMcpServer` and `DebugMcpContract`.
  - Automatically build and launch the program.
    - If the program from the current worktree is already running, kill only the process whose executable path matches this worktree, then run it again. Leave Debug instances from other worktrees running.
  - Verify the change through `JeekWindowsOptimizerDebugMcp.cmd` at the current worktree's root. Fix any issues and retest until verification passes.
- When reading code, logs and the Debug MCP are not enough to locate a problem, use a debugger:
  - Use netcoredbg on the Debug build to set breakpoints, step, and inspect variables; feed it a command script via stdin, and drive the program to the breakpoint through the Debug MCP.
  - Use dotnet-dump to analyze hangs and crashes.
  - Only attach to the current worktree's process, run the session with a timeout, and always detach when done.
- Do not copy runtime files from the source directory; keep and version-control them directly under the bin directory.
- When changing the format of `Data\*.tab` files, there is no need to keep backward compatibility with the old format; just keep the code and data in sync.

## MCP

Agents talk to a running instance over a Windows named pipe, never a TCP port. There is no loopback HTTP listener, so nothing to allocate or collide over.

- **Stable adapter path.** Agents launch `%LocalAppData%\JeekWindowsOptimizer\Mcp\JeekWindowsOptimizerMcp.exe` (product configs) or this worktree's root `JeekWindowsOptimizerDebugMcp.cmd` (Debug only; keep it out of `bin\`), not `bin\Runtime\JeekWindowsOptimizerMcp.exe`. The file under `bin\Runtime\` is only the build output the app copies to the fixed path on startup; a running agent must not lock it, or rebuilds fail. Do not install the fixed adapter during the build step.
- **Debug routing.** The debug launcher starts the fixed per-user adapter with `--surface debug --app <this worktree\bin\JeekWindowsOptimizer.exe>`. The adapter derives the instance ID from the app directory or HKCU registration, forwards stdio to that worktree's named pipe, and reconnects automatically when the app restarts.
- **Single unified AOT-safe surface.** Both Debug and Release builds expose the exact same MCP tool surface over `JeekWindowsOptimizer.Mcp` (instance-scoped in Debug, bare pipe name in Release). No reflection-based object-graph tools (`get_value`/`set_value`/`invoke`/`list_members`).
- **Register a tool in two places**: the handler on the host, and its schema in the surface's contract class. A tool missing from the contract is invisible to clients.
- **Secrets are write-only.** No tool returns a password, a passphrase, or an encrypted blob — only `hasPassword`-style booleans. Build responses from an explicit field whitelist, never by serializing a model, so a field added later cannot leak.
- **Anything that needs the user happens in the GUI.** Secrets the user must type are entered there, never as tool arguments; destructive actions are confirmed there. Activate the window and return a status the agent can poll (`awaiting_user`) rather than blocking a tool call indefinitely.
- Tool work that touches UI state runs on the UI thread through the host's invoker.
