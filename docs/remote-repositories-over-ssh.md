# Remote repositories over SSH: design, status and plan

Follow-up to the remote-repos pilot (branch `feat/remote-repos-pilot`). This work happens on `feat/remote-repos-ux` in its own worktree, starting from a snapshot of the pilot's uncommitted changes. The pilot itself is not modified.

## Where the pilot stands

- Remote repos use virtual paths `/ssh:<host>/abs/path`. Git runs on the host through 3 multiplexed SSH masters, and a `--remote-watch` agent streams file events.
- Verified on `devbox`: history, branches, tags, staging and diffs work, at about 90 ms per git call over the internet.
- The only way to add a remote repo is to type `/ssh:host/path` into "Open Local Repository" or pass it on the command line.

## Findings that drive the plan

1. **Offline host freezes startup.** `Launcher` reopens the workspace's repos synchronously on the UI thread (`ViewModels/Launcher.cs` constructor → `OpenRepositoryInTab`). For a remote repo that runs `RepoFS.DirectoryExists`, then `EnsureMaster`, which waits up to 20 s for each of 3 slots, then the command's own SSH attempt. SSH has no `ConnectTimeout`, so a deallocated VM can block the window for minutes.
2. **No connection state exists.** Every failed command raises its own error popup. The watcher falls back to polling forever, and nothing reconnects when the host comes back. The Welcome page keeps spawning SSH status probes for unreachable hosts.
3. **Synchronous SSH round-trips on the UI thread.** `UpdateInProgressState`, `IsLFSEnabled`, the `Repository` constructor (`commondir`), `LoadCommitMessageFromFile` and `OpenRepositoryInTab` each cost one round-trip (about 90 ms to Azure).
4. **Repo-file reads and writes that bypass `RepoFS`** (they silently fail or throw for remote repos):
   - Built-in merge conflict editor: `ViewModels/MergeConflictEditor.cs` reads and writes the working file locally.
   - Add to `.gitignore` / `info/exclude`: `ViewModels/AddToIgnore.cs`.
   - Cherry-pick message: `ViewModels/CherryPick.cs` writes `MERGE_MSG` locally.
   - Submodule detection: `ViewModels/Conflict.cs`, `ViewModels/DiffContext.cs:294`, `Models/DiffResult.cs:611`.
   - Bare repo detection: `Commands/IsBareRepository.cs`, so remote bare repos aren't recognised.
   - Patch apply: `ViewModels/Apply.cs` passes a local patch file that's outside the temp dir, so it isn't uploaded.
   - LFS context-menu checks in views use local `File.Exists`, so those menu items are hidden for remote repos.
5. **Adding repos assumes local folders.** Open, Clone and Scan all use local folder pickers and `Directory.Exists` validation (`OpenLocalRepository`, `Clone.ValidateParentFolder`, `ScanRepositories.Sure`).
6. **Scan ("watch a folder") walks the local disk** with `DirectoryInfo.GetDirectories`, recursively up to depth 5. Over SSH that would be hundreds of round-trips. A remote scan needs one `find` call on the host.
7. **No visual marker** for remote repos in tabs, the Welcome tree, or the repository toolbar. Paths show as `/ssh:host/...`.

## Implementation status (2026-12-10)

Built into `out/sourcegit-remote-ux/` and tested against a throwaway sshd container driven on an isolated Xvfb display.

- Platforms: Linux only; the remote UI is hidden on Windows and macOS (see Decisions).
- Done and verified: remote icon in tabs and the Welcome tree (blue online, orange connecting, gray dimmed offline); host badge with flyout (status, latency, agent state, Reconnect, Install agent); offline banner inside an open repo with automatic reconnect and refresh; tabs restored at startup while the host is offline show an offline page and open on their own when the host returns; Open Remote Repository (host list from `~/.ssh/config`, inline folder browser, Init when the folder is not a repository); remote Scan Repositories (one `find`, grouped under the host name); Clone onto a host (`host:/path` parent folder); Remote Hosts tab in Preferences (enable, default folder, wake command, test connection, install, update, uninstall agent); agent install and update from the UI with a version handshake on every connect; live refresh through the agent; Add to .gitignore on a remote repo.
- Done, compiled, not exercised in the GUI: merge conflict editor, cherry-pick MERGE_MSG, conflict submodule check, submodule diff checks, bare-repo check, in-progress state probing moved off the UI thread, terminal over `ssh -t` (needs a desktop terminal), VS Code / Cursor / Zed opening over SSH, wake command.
- Not done: custom actions on the host (not needed in v1), askpass/editor bridge (deferred), orphan agent cleanup, LFS cache refresh on demand (the LFS flag is read once when a remote tab opens; reopen the tab after `git lfs install`).
- Follow-up to check (orphan agents): agents exit when their SSH session closes, but if the connection vanishes silently (laptop sleep, Wi-Fi drop) the host's sshd may keep the session, and its agent, alive until TCP gives up. Not fixed in v1. After a few laptop sleeps, check the host with `pgrep -af remote-watch`; if leftovers pile up, either kill stale agents on connect or have the agent ping every ~30 s so dead sessions close sooner.
- Found while testing: the agent needs `libicu` on the host (the trimmed build bakes globalization in, so it cannot be switched off at run time); the UI now says so instead of reporting an "outdated" agent. Stale SSH masters from a previous run are detected with a 6 s probe instead of hanging until keep-alives expire. Background reconnects keep an offline host "offline" instead of flickering to "connecting", and back off to at most 20 s.

## Plan

### Phase 1: Connection model and offline handling (do first)

- [ ] `Models/RemoteHost.cs`: one object per host. It holds the state (`Unknown`, `Connecting`, `Online`, `Offline`), the last error, the last check time and a `StateChanged` event. It owns the SSH masters.
- [ ] SSH options: `ConnectTimeout=5`, `ServerAliveInterval=10`, `ServerAliveCountMax=2`. Start masters in parallel, not one after another. The host counts as online when the first master is up.
- [ ] Fail fast while offline: `Adapt` rewrites the command to a local `sh -c 'echo "<host> is offline" >&2; exit 255'`, and `RunShell` returns immediately. Re-probe at most every 15 s, plus on demand (Retry).
- [ ] Detect disconnects: exit code 255 with an SSH-style stderr message marks the host `Offline` and starts a background reconnect loop with backoff (5 s → 60 s).
- [ ] Non-blocking open: `OpenRepositoryInTab` for a remote node adds the tab at once, showing a `RemoteConnecting` page (spinner, "Connecting to devbox…"). On success it swaps in the `Repository`. On failure it shows a `RemoteOffline` page with the error, **Retry**, **Close tab** and **Remove from list**. Workspace restore at startup goes through this path, so the window appears instantly.
- [ ] While a repo is open: when its host goes offline, show a banner in the repository page ("devbox is offline — reconnecting…"). Pause the watcher, auto-fetch and refreshes, and suppress per-command error popups (one notification per outage). When the host is back, restart the watcher agent and run `RefreshAll()`.
- [ ] Watcher: when the agent process exits while the host is online, restart it with backoff before falling back to polling. Show the polling fallback in the banner or tooltip, not as a popup on every open.
- [ ] Welcome page: skip status probes for offline hosts and show them as offline.

### Phase 2: Visibility

- [ ] `RepositoryNode.IsRemote`, `RemoteHostName` and `RemoteState` properties, bindable and updated from `RemoteHost.StateChanged`.
- [ ] Tab bar (`Views/LauncherTabBar.axaml`): a small remote icon before the name (reuse `Icons.Remote`), tinted by state: normal when online, animated or dimmed while connecting, **gray when offline**. The tooltip shows `host:/path` and the state.
- [ ] Offline tabs stay in the tab bar (workspace layout preserved). Clicking one shows the offline page: "devbox is offline", the last error, when it was last checked, and **Retry**.
- [ ] Welcome tree: the same icon on remote nodes, gray and with a dimmed name when the host is offline.
- [ ] Repository toolbar: a host badge (`devbox`, with a state dot). Clicking it shows the latency of the last command, whether the agent or polling is in use, and a Reconnect button.
- [ ] Display paths as `devbox:/home/me/repo/x` everywhere a path is shown (tooltips, Welcome, notifications). Keep `/ssh:` only as the internal id.

### Phase 3: Adding remote repos

- [ ] SSH host list: parse `Host` entries from `~/.ssh/config`, following `Include` and skipping wildcards. The user can also type `user@host`.
- [ ] New **Open Remote Repository** popup, next to "Open Local Repository" in the Welcome toolbar and the `+` tab menu. It has a host combobox, a remote path field, and a **Browse** button that opens a simple remote folder browser (one `ls`-style call per folder, with repos marked). Validation runs asynchronously (`rev-parse --show-toplevel`). If the folder isn't a repo, offer **Init** (the `Init` popup with a remote path).
- [ ] **Scan remote folder** ("watch"): extend `ScanRepositories` with a target of local or remote host + root path. The remote scan is a single SSH `find` (depth ≤ 5, skipping hidden folders and `node_modules`, detecting `.git` dirs/files and bare repos). Results land in the same Welcome groups as local scans.
- [ ] Per-workspace remote default folder (for example `devbox:/home/me/repo`), used by the scan button and as the default for Clone/Open.
- [ ] **Clone on remote host**: in the Clone popup, a "Clone to: local | <host>" switch with a remote parent path. Validation and the folder check go through `RepoFS`. The clone runs on the host with its own credentials.
- [ ] Add Worktree: allow a remote path, with the browse button using the remote folder browser.

### Phase 4: Correctness gaps (finding 4)

- [ ] Merge conflict editor: read and write the working file through `RepoFS`.
- [ ] Add to ignore: read, append and write through `RepoFS`.
- [ ] Cherry-pick `MERGE_MSG`: write through `RepoFS`.
- [ ] Submodule and bare-repo detection: route through `RepoFS` (one batched `WhichExist`).
- [ ] Generalise uploads in `Adapt`: any argument that is an existing local absolute file outside the repo (patch files for `apply`/`am`) gets uploaded to a remote temp path and the argument rewritten.
- [ ] LFS menu checks: use `RepoFS` or skip the existence check for remote repos.

### Phase 5: Responsiveness

- [ ] Move the UI-thread `RepoFS` calls from finding 3 onto background tasks, or fold them into an existing git call. For example, in-progress state can come from one batched `WhichExist` that runs with the working-copy refresh.
- [ ] Cache `IsLFSEnabled` per repo and refresh it on watcher events for `hooks/`.
- [ ] Measure a full `RefreshAll` against `devbox`: number of SSH channels and wall time. Raise the slot count if `MaxSessions` throttling shows up.

### Phase 6: Remote hosts management and agent install

- [ ] **Remote Hosts** page (Preferences tab, also reachable from the host badge and the offline page). It lists hosts from `~/.ssh/config` plus manually added ones. Each row shows: enabled or not, connection state, latency, agent version (or "not installed"), and the remote default folder.
- [ ] **Enable host** = test the connection, then install the agent from the UI: copy the running build to `<host>:~/.sourcegit-remote/` (rsync, about 63 MB, falling back to `scp`), with a progress bar and a final `--remote-watch --version` check. **Update** and **Uninstall** buttons per host.
- [ ] Open Remote Repository and Scan only offer enabled hosts, with a "Manage hosts…" link.
- [ ] Every connection checks the agent version with a `--remote-watch --version` handshake. It's essentially free because the connection is open anyway. It never installs on its own. If the agent is missing or outdated on an enabled host, the repo still works using polling, and the host badge shows "Agent missing/outdated — Update" (one click opens the install for that host). No modal prompts.
- [ ] Clean up stale agents: the agent already exits on channel close. Add a startup check that kills orphaned `--remote-watch` processes for the same repo.

### Phase 7: Nice to have (later)

- [ ] "Open in terminal" for remote repos: the configured terminal runs `ssh -t host 'cd <path> && exec $SHELL -l'`.
- [ ] "Open in VS Code": `code --remote ssh-remote+<host> <path>`.
- [ ] Custom actions executed on the host.
- [ ] Per-host "wake command" (for example `az vm start -g my-rg -n devbox`), offered on the offline page.
- [ ] Editor/askpass bridge (interactive rebase, credential prompts). Deferred, as agreed.

## Testing

- Keep a scripted test harness: a disposable `sshd` container with a seeded repo, plus a scratch SSH config (as used in the pilot).
- Offline cases to cover:
  - The host is down at app start (container stopped, unreachable IP).
  - The host drops while a repo is open (`docker pause`).
  - The host comes back.
  - A slow link (`tc netem` delay in the container).
- Manual pass against `devbox` at the end.

## Decisions

- A remote repo that is offline at startup stays as a tab, with the remote icon in gray. Clicking it shows the offline page with host info and Retry.
- The agent is installed explicitly from the Remote Hosts UI ("enable host"). The version is checked on every connection, but the app never installs or prompts on its own. A missing or outdated agent shows up as a one-click Update on the host badge.
- Remote repositories are Linux-only in v1 (Linux client, Linux x86_64 host). On Windows and macOS the remote UI is hidden: the Open Remote Repository and Remote Hosts buttons on the Welcome page, the Remote Hosts tab in Preferences, and the `host:/path` hint in Clone. `host:/path` input is treated as a normal path there. The switch is `Models.RemoteRepo.IsSupported`.
  - Windows: the design depends on OpenSSH connection sharing (`ControlMaster`/`ControlPath`/`ControlPersist`), which the Windows OpenSSH client does not implement (it needs Unix domain sockets). Without it every git call would open a new SSH connection with a full handshake, which costs hundreds of milliseconds per call and makes the UI unusable. A Windows port would need its own transport, for example one long-lived SSH session running a command broker on the host, plus a Windows-specific terminal launch. The watch agent itself is unaffected because it runs on the Linux host.
  - macOS: OpenSSH on macOS supports connection sharing, so the transport would likely work, but it is untested. Terminal launching (`ssh -t` through the configured terminal) and editor integration would need macOS-specific handling. Hidden until someone tests it.
