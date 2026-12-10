using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SourceGit.Models
{
    public enum RemoteHostState
    {
        Unknown,
        Connecting,
        Online,
        Offline,
    }

    public enum RemoteAgentStatus
    {
        Unknown,
        Missing,
        Outdated,
        Ready,
        Unsupported,
    }

    /// <summary>
    ///     An SSH host used by remote repositories. Persisted fields (Name, Enabled, DefaultDir, WakeCommand) live in
    ///     preferences; the rest is runtime connection state. All runtime property changes are raised on the UI thread.
    /// </summary>
    public partial class RemoteHost : ObservableObject
    {
        public const int SLOTS = 3;
        public const string AGENT_DIR = ".sourcegit-remote";

        public string Name
        {
            get => _name;
            set => SetProperty(ref _name, value);
        }

        public bool Enabled
        {
            get => _enabled;
            set => SetProperty(ref _enabled, value);
        }

        /// <summary>Absolute folder on the host used as default for open/scan/clone, e.g. `/home/me/repo`.</summary>
        public string DefaultDir
        {
            get => _defaultDir;
            set => SetProperty(ref _defaultDir, value);
        }

        /// <summary>Optional local shell command that wakes the host, e.g. `az vm start -g RG -n vm`.</summary>
        public string WakeCommand
        {
            get => _wakeCommand;
            set => SetProperty(ref _wakeCommand, value);
        }

        [JsonIgnore]
        public RemoteHostState State
        {
            get => _state;
            private set
            {
                if (SetProperty(ref _state, value))
                {
                    OnPropertyChanged(nameof(IsOnline));
                    OnPropertyChanged(nameof(IsOffline));
                    OnPropertyChanged(nameof(IsConnecting));
                    OnPropertyChanged(nameof(StatusText));
                }
            }
        }

        [JsonIgnore]
        public bool IsOnline => _state == RemoteHostState.Online;

        [JsonIgnore]
        public bool IsOffline => _state == RemoteHostState.Offline;

        [JsonIgnore]
        public bool IsConnecting => _state == RemoteHostState.Connecting;

        [JsonIgnore]
        public string LastError
        {
            get => _lastError;
            private set => SetProperty(ref _lastError, value);
        }

        [JsonIgnore]
        public DateTime LastChecked
        {
            get => _lastCheckedUI;
            private set => SetProperty(ref _lastCheckedUI, value);
        }

        [JsonIgnore]
        public int LatencyMs
        {
            get => _latencyMs;
            private set
            {
                if (SetProperty(ref _latencyMs, value))
                    OnPropertyChanged(nameof(StatusText));
            }
        }

        [JsonIgnore]
        public RemoteAgentStatus AgentStatus
        {
            get => _agentStatus;
            private set
            {
                if (SetProperty(ref _agentStatus, value))
                {
                    OnPropertyChanged(nameof(AgentText));
                    OnPropertyChanged(nameof(NeedsAgentInstall));
                }
            }
        }

        [JsonIgnore]
        public string AgentVersion
        {
            get => _agentVersion;
            private set
            {
                if (SetProperty(ref _agentVersion, value))
                {
                    OnPropertyChanged(nameof(AgentText));
                    OnPropertyChanged(nameof(NeedsAgentInstall));
                }
            }
        }

        [JsonIgnore]
        // A copied agent that fails to start can be repaired by reinstalling; a wrong CPU architecture cannot.
        public bool NeedsAgentInstall => _agentStatus is RemoteAgentStatus.Missing or RemoteAgentStatus.Outdated ||
            (_agentStatus == RemoteAgentStatus.Unsupported && _agentVersion != null && _agentVersion.StartsWith("agent failed", StringComparison.Ordinal));

        [JsonIgnore]
        public bool IsBusy
        {
            get => _isBusyUI;
            private set => SetProperty(ref _isBusyUI, value);
        }

        [JsonIgnore]
        public string BusyText
        {
            get => _busyText;
            private set => SetProperty(ref _busyText, value);
        }

        [JsonIgnore]
        public double BusyProgress
        {
            get => _busyProgress;
            private set => SetProperty(ref _busyProgress, value);
        }

        [JsonIgnore]
        public string StatusText => _state switch
        {
            RemoteHostState.Online => _latencyMs > 0 ? $"Online · {_latencyMs} ms" : "Online",
            RemoteHostState.Offline => "Offline",
            RemoteHostState.Connecting => "Connecting…",
            _ => "Not connected",
        };

        [JsonIgnore]
        public string AgentText => _agentStatus switch
        {
            RemoteAgentStatus.Ready => $"Watch agent ready ({_agentVersion})",
            RemoteAgentStatus.Missing => "Watch agent not installed — polling for changes",
            RemoteAgentStatus.Outdated => $"Watch agent outdated ({_agentVersion}) — polling for changes",
            RemoteAgentStatus.Unsupported => $"Watch agent unsupported on this host ({_agentVersion}) — polling for changes",
            _ => "Watch agent status unknown",
        };

        /// <summary>Raised on the UI thread when State or AgentStatus changes.</summary>
        public event Action<RemoteHost> StatusChanged;

        #region Registry
        public static RemoteHost Get(string name)
        {
            return _registry.GetOrAdd(name, n =>
            {
                var host = new RemoteHost() { _name = n, _enabled = true };
                Dispatcher.UIThread.Post(() =>
                {
                    var list = ViewModels.Preferences.Instance.RemoteHosts;
                    if (list.All(h => h.Name != n))
                        list.Add(host);
                });
                return host;
            });
        }

        /// <summary>Registers hosts loaded from preferences, so runtime lookups return the persisted instances.</summary>
        public static void RegisterLoaded(IEnumerable<RemoteHost> hosts)
        {
            foreach (var h in hosts)
            {
                if (!string.IsNullOrWhiteSpace(h.Name))
                    _registry.TryAdd(h.Name, h);
            }
        }

        public static IEnumerable<RemoteHost> All => _registry.Values;
        #endregion

        #region Usage (hosts with users are kept connected / reconnected)
        public void Acquire()
        {
            Interlocked.Increment(ref _users);
            EnsureHeartbeat();
        }

        public void Release()
        {
            Interlocked.Decrement(ref _users);
        }
        #endregion

        #region Connection
        public string ControlPath(int slot)
        {
            var dir = Path.Combine(Native.OS.DataDir, "ssh");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, $"{SafeName(_name)}-{slot}");
        }

        /// <summary>
        ///     Fast synchronous gate used before every remote command. Returns false immediately while the host is known
        ///     to be offline (re-probed at most every 15 seconds), so callers fail fast instead of waiting on SSH.
        /// </summary>
        public bool EnsureConnected()
        {
            if (_stateRaw == RemoteHostState.Online)
                return true;

            if (_stateRaw == RemoteHostState.Offline && DateTime.Now - _lastCheckedRaw < TimeSpan.FromSeconds(15))
                return false;

            return ConnectAsync().GetAwaiter().GetResult();
        }

        public Task<bool> ConnectAsync(bool force = false)
        {
            lock (_connectLock)
            {
                if (_connecting != null)
                    return _connecting;

                if (!force && _stateRaw == RemoteHostState.Online)
                    return Task.FromResult(true);

                if (!force && _stateRaw == RemoteHostState.Offline && DateTime.Now - _lastCheckedRaw < TimeSpan.FromSeconds(5))
                    return Task.FromResult(false);

                var task = Task.Run(DoConnect);
                _connecting = task;
                task.ContinueWith(_ =>
                {
                    lock (_connectLock)
                        _connecting = null;
                });
                return task;
            }
        }

        /// <summary>Called when a remote command exited with SSH's failure code 255; verifies the connection soon.</summary>
        public void ReportPossibleFailure()
        {
            if (_stateRaw == RemoteHostState.Online)
                Task.Run(CheckMasters);
        }

        /// <summary>Common SSH options. The caller appends the host and the remote command.</summary>
        public void AddSshOptions(IList<string> list, int slot, bool noStdin)
        {
            list.Add("-o");
            list.Add("ControlMaster=auto");
            list.Add("-o");
            list.Add($"ControlPath={ControlPath(slot)}");
            list.Add("-o");
            list.Add("ControlPersist=600");
            foreach (var o in CommonOptions)
                list.Add(o);
            list.Add("-T");
            if (noStdin)
                list.Add("-n");
        }

        public int NextSlot()
        {
            return (int)((uint)Interlocked.Increment(ref _nextSlot) % SLOTS);
        }

        private bool DoConnect()
        {
            // Retries of an offline host stay "Offline" until one succeeds; flipping to "Connecting" on every
            // background attempt makes the offline UI flicker.
            if (_stateRaw != RemoteHostState.Offline)
                SetState(RemoteHostState.Connecting, null);

            var results = new bool[SLOTS];
            var errors = new string[SLOTS];
            Parallel.For(0, SLOTS, i => results[i] = StartMaster(i, out errors[i]));

            if (!results.Any(r => r))
            {
                var err = errors.FirstOrDefault(e => !string.IsNullOrWhiteSpace(e)) ?? "Unable to connect.";
                SetState(RemoteHostState.Offline, err.Trim());
                return false;
            }

            // Latency of one round-trip over an existing master connection. Masters left over from an earlier run
            // pass `-O check` even when the host has just gone away, so a probe that hangs means a dead link.
            var watch = Stopwatch.StartNew();
            var probe = RemoteRepo.RunShellOn(this, "uname -m", null, true, 6000);
            watch.Stop();
            if (probe.ExitCode == 255)
            {
                ExitMasters();
                SetState(RemoteHostState.Offline, string.IsNullOrWhiteSpace(probe.StdErr) ? "Host did not respond." : probe.StdErr.Trim());
                return false;
            }
            var latency = (int)watch.ElapsedMilliseconds;

            DetectAgent(probe.ExitCode == 0 ? Encoding.UTF8.GetString(probe.StdOut).Trim() : string.Empty);

            Dispatcher.UIThread.Post(() => LatencyMs = latency);
            SetState(RemoteHostState.Online, null);
            EnsureHeartbeat();
            return true;
        }

        private bool StartMaster(int slot, out string error)
        {
            error = null;
            var controlPath = ControlPath(slot);
            if (CheckMaster(slot))
                return true;

            var logFile = controlPath + ".log";
            try
            {
                File.Delete(logFile);
            }
            catch
            {
                // Ignore
            }

            var start = new ProcessStartInfo("ssh") { UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in new[] { "-o", "ControlMaster=yes", "-o", $"ControlPath={controlPath}", "-o", "ControlPersist=600", "-E", logFile })
                start.ArgumentList.Add(a);
            foreach (var o in CommonOptions)
                start.ArgumentList.Add(o);
            start.ArgumentList.Add("-f");
            start.ArgumentList.Add("-N");
            start.ArgumentList.Add(_name);

            try
            {
                using var proc = Process.Start(start)!;
                if (!proc.WaitForExit(15000))
                {
                    proc.Kill();
                    error = "Connection timed out.";
                    return false;
                }

                if (proc.ExitCode == 0)
                    return true;
            }
            catch (Exception e)
            {
                error = e.Message;
                return false;
            }

            try
            {
                error = File.Exists(logFile) ? File.ReadAllText(logFile) : $"ssh exited with an error.";
            }
            catch
            {
                error = "ssh exited with an error.";
            }

            return false;
        }

        // Closes this host's master connections (e.g. stale ones over a dead link), so the next connect starts fresh.
        private void ExitMasters()
        {
            Parallel.For(0, SLOTS, slot =>
            {
                var controlPath = ControlPath(slot);
                if (!File.Exists(controlPath))
                    return;

                var start = new ProcessStartInfo("ssh") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
                foreach (var a in new[] { "-o", $"ControlPath={controlPath}", "-O", "exit", _name })
                    start.ArgumentList.Add(a);

                try
                {
                    using var proc = Process.Start(start)!;
                    if (!proc.WaitForExit(3000))
                        proc.Kill();
                    File.Delete(controlPath);
                }
                catch
                {
                    // Ignore: worst case the socket is reused and fails again.
                }
            });
        }

        private bool CheckMaster(int slot)
        {
            var controlPath = ControlPath(slot);
            if (!File.Exists(controlPath))
                return false;

            var start = new ProcessStartInfo("ssh")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var a in new[] { "-o", $"ControlPath={controlPath}", "-O", "check", _name })
                start.ArgumentList.Add(a);

            try
            {
                using var proc = Process.Start(start)!;
                proc.StandardOutput.ReadToEnd();
                proc.StandardError.ReadToEnd();
                if (!proc.WaitForExit(3000))
                {
                    proc.Kill();
                    return false;
                }

                return proc.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        }

        private void CheckMasters()
        {
            if (Interlocked.Exchange(ref _checking, 1) == 1)
                return;

            try
            {
                if (_stateRaw != RemoteHostState.Online)
                    return;

                var alive = false;
                for (var i = 0; i < SLOTS && !alive; i++)
                    alive = CheckMaster(i);

                if (!alive)
                {
                    SetState(RemoteHostState.Offline, "Connection lost.");
                    _backoff = TimeSpan.FromSeconds(2);
                    _nextRetry = DateTime.Now + _backoff;
                }
            }
            finally
            {
                Interlocked.Exchange(ref _checking, 0);
            }
        }

        private static void EnsureHeartbeat()
        {
            lock (_heartbeatLock)
            {
                _heartbeat ??= new Timer(_ => HeartbeatTick(), null, 5000, 5000);
            }
        }

        // Every 5s: verify masters of online hosts; reconnect offline hosts that are in use, with backoff.
        private static void HeartbeatTick()
        {
            foreach (var host in _registry.Values)
            {
                if (Interlocked.CompareExchange(ref host._users, 0, 0) <= 0)
                    continue;

                if (host._stateRaw == RemoteHostState.Online)
                {
                    host.CheckMasters();
                }
                else if (host._stateRaw == RemoteHostState.Offline && DateTime.Now >= host._nextRetry && host._connecting == null)
                {
                    host.ConnectAsync(true).ContinueWith(t =>
                    {
                        if (!t.Result)
                        {
                            host._backoff = TimeSpan.FromSeconds(Math.Min(20, Math.Max(5, host._backoff.TotalSeconds * 2)));
                            host._nextRetry = DateTime.Now + host._backoff;
                        }
                    });
                }
            }
        }

        private void SetState(RemoteHostState state, string error)
        {
            var changed = _stateRaw != state;
            _stateRaw = state;
            if (state != RemoteHostState.Connecting)
                _lastCheckedRaw = DateTime.Now;

            var checkedAt = _lastCheckedRaw;
            Dispatcher.UIThread.Post(() =>
            {
                State = state;
                if (state == RemoteHostState.Offline)
                    LastError = error;
                else if (state == RemoteHostState.Online)
                    LastError = null;
                LastChecked = checkedAt;
                if (changed)
                    StatusChanged?.Invoke(this);
            });
        }
        #endregion

        #region Watch agent
        public static string AgentCommand
        {
            get
            {
                var custom = Environment.GetEnvironmentVariable("SOURCEGIT_REMOTE_AGENT");
                return string.IsNullOrEmpty(custom) ? $"\"$HOME/{AGENT_DIR}/sourcegit\"" : custom;
            }
        }

        public bool IsAgentReady => _agentStatusRaw == RemoteAgentStatus.Ready;

        public void RefreshAgentStatus()
        {
            Task.Run(() =>
            {
                var probe = RemoteRepo.RunShellOn(this, "uname -m", null, true);
                DetectAgent(probe.ExitCode == 0 ? Encoding.UTF8.GetString(probe.StdOut).Trim() : string.Empty);
            });
        }

        private void DetectAgent(string arch)
        {
            RemoteAgentStatus status;
            string version = null;

            if (!string.IsNullOrEmpty(arch) && !arch.Equals("x86_64", StringComparison.Ordinal))
            {
                status = RemoteAgentStatus.Unsupported;
                version = arch;
            }
            else
            {
                var rs = RemoteRepo.RunShellOn(this, $"out=$({AgentCommand} --remote-watch --version 2>&1); rc=$?; printf '%s\\n' \"$out\" | tail -n 3; echo \"rc=$rc\"", null, true);
                var output = Encoding.UTF8.GetString(rs.StdOut);
                var match = REG_AGENT_VERSION().Match(output);
                if (match.Success)
                {
                    version = match.Groups[1].Value;
                    status = match.Groups[2].Value.Equals(RemoteWatchAgent.BuildId, StringComparison.Ordinal)
                        ? RemoteAgentStatus.Ready
                        : RemoteAgentStatus.Outdated;
                    if (status == RemoteAgentStatus.Outdated)
                        version = $"{version}, different build";
                }
                else if (output.Contains("rc=127", StringComparison.Ordinal) || output.Contains("rc=126", StringComparison.Ordinal))
                {
                    status = RemoteAgentStatus.Missing;
                }
                else if (output.Contains("usage:", StringComparison.Ordinal))
                {
                    // Builds before the version handshake print their usage for `--version`.
                    status = RemoteAgentStatus.Outdated;
                    version = "older build";
                }
                else if (output.Contains("libicu", StringComparison.Ordinal))
                {
                    // .NET needs ICU on the host; most distributions ship it, minimal images may not.
                    status = RemoteAgentStatus.Unsupported;
                    version = "agent failed to start: install libicu on the host";
                }
                else if (rs.ExitCode == 0)
                {
                    var rc = REG_AGENT_RC().Match(output);
                    status = RemoteAgentStatus.Unsupported;
                    version = rc.Success ? $"agent failed to start, exit code {rc.Groups[1].Value}" : "agent failed to start";
                }
                else
                {
                    status = RemoteAgentStatus.Unknown;
                }
            }

            var changed = _agentStatusRaw != status;
            _agentStatusRaw = status;
            Dispatcher.UIThread.Post(() =>
            {
                AgentVersion = version;
                AgentStatus = status;
                if (changed)
                    StatusChanged?.Invoke(this);
            });
        }

        /// <summary>
        ///     Copies the running build to `~/.sourcegit-remote/app` on the host and links the agent command.
        /// </summary>
        public async Task<bool> InstallAgentAsync()
        {
            if (_isBusy)
                return false;

            SetBusy(true, "Connecting…", 0);
            try
            {
                if (!await ConnectAsync(_stateRaw != RemoteHostState.Online))
                {
                    Notify($"Cannot install the watch agent: {_name} is offline.", true);
                    return false;
                }

                var arch = await Task.Run(() => RemoteRepo.RunShellOn(this, "uname -m", null, true));
                var archName = arch.ExitCode == 0 ? Encoding.UTF8.GetString(arch.StdOut).Trim() : string.Empty;
                if (!archName.Equals("x86_64", StringComparison.Ordinal))
                {
                    Notify($"The watch agent is only built for x86_64 hosts ({_name} is {(archName.Length > 0 ? archName : "unknown")}).", true);
                    return false;
                }

                var source = AppContext.BaseDirectory.TrimEnd('/') + "/";
                var exeName = Path.GetFileName(Environment.ProcessPath) ?? "SourceGit";

                var prep = await Task.Run(() => RemoteRepo.RunShellOn(this, $"mkdir -p ~/{AGENT_DIR}/app && command -v rsync >/dev/null && echo has-rsync; true", null, true));
                var remoteHasRsync = Encoding.UTF8.GetString(prep.StdOut).Contains("has-rsync", StringComparison.Ordinal);
                var localHasRsync = File.Exists("/usr/bin/rsync") || File.Exists("/bin/rsync");

                SetBusy(true, "Copying files…", 0);
                bool copied;
                if (remoteHasRsync && localHasRsync)
                    copied = await Task.Run(() => CopyWithRsync(source));
                else
                    copied = await Task.Run(() => CopyWithTar(source));

                if (!copied)
                    return false;

                SetBusy(true, "Verifying…", 1);

                var link = $"ln -sfn ~/{AGENT_DIR}/app/{RemoteRepo.Quote(exeName)} ~/{AGENT_DIR}/sourcegit";
                await Task.Run(() => RemoteRepo.RunShellOn(this, link, null, true));
                await Task.Run(() => DetectAgent(string.Empty));

                if (_agentStatusRaw != RemoteAgentStatus.Ready)
                {
                    Notify(_agentVersion is { } reason && reason.StartsWith("agent failed", StringComparison.Ordinal)
                        ? $"The watch agent was copied to {_name}, but {reason}."
                        : $"The watch agent was copied to {_name} but does not respond as expected.", true);
                    return false;
                }

                Notify($"Watch agent installed on {_name}.", false);
                return true;
            }
            finally
            {
                SetBusy(false, null, 0);
            }
        }

        public async Task TestConnectionAsync()
        {
            await ConnectAsync(true);
        }

        public async Task InstallOrUpdateAgentAsync()
        {
            await InstallAgentAsync();
        }

        public async Task UninstallAgentAsync()
        {
            if (_isBusy)
                return;

            SetBusy(true, "Removing…", 0);
            try
            {
                if (!await ConnectAsync())
                {
                    Notify($"Cannot uninstall the watch agent: {_name} is offline.", true);
                    return;
                }

                await Task.Run(() => RemoteRepo.RunShellOn(this, $"pkill -f -- '{AGENT_DIR}/.*--remote-watch' ; rm -rf ~/{AGENT_DIR}", null, true));
                await Task.Run(() => DetectAgent(string.Empty));
            }
            finally
            {
                SetBusy(false, null, 0);
            }
        }

        private bool CopyWithRsync(string source)
        {
            var start = new ProcessStartInfo("rsync")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            var ssh = new StringBuilder("ssh");
            var opts = new List<string>();
            AddSshOptions(opts, 0, false);
            foreach (var o in opts)
                ssh.Append(' ').Append(RemoteRepo.Quote(o));

            foreach (var a in new[] { "-a", "--delete", "--info=progress2", "--no-inc-recursive", "-e", ssh.ToString(), source, $"{_name}:{AGENT_DIR}/app/" })
                start.ArgumentList.Add(a);

            try
            {
                using var proc = Process.Start(start)!;
                var errTask = proc.StandardError.ReadToEndAsync();
                var buffer = new char[256];
                var line = new StringBuilder();
                int read;
                while ((read = proc.StandardOutput.Read(buffer, 0, buffer.Length)) > 0)
                {
                    for (var i = 0; i < read; i++)
                    {
                        var c = buffer[i];
                        if (c is '\r' or '\n')
                        {
                            var m = REG_RSYNC_PROGRESS().Match(line.ToString());
                            if (m.Success && int.TryParse(m.Groups[1].Value, out var pct))
                                SetBusy(true, $"Copying files… {pct}%", pct / 100.0);
                            line.Clear();
                        }
                        else
                        {
                            line.Append(c);
                        }
                    }
                }

                proc.WaitForExit();
                if (proc.ExitCode != 0)
                {
                    Notify($"Failed to copy the watch agent to {_name}: {errTask.Result}", true);
                    return false;
                }

                return true;
            }
            catch (Exception e)
            {
                Notify($"Failed to run rsync: {e.Message}", true);
                return false;
            }
        }

        private bool CopyWithTar(string source)
        {
            var opts = new List<string>();
            AddSshOptions(opts, 0, false);
            var ssh = new StringBuilder("ssh");
            foreach (var o in opts)
                ssh.Append(' ').Append(RemoteRepo.Quote(o));
            ssh.Append(' ').Append(RemoteRepo.Quote(_name)).Append(' ')
                .Append(RemoteRepo.Quote($"rm -rf ~/{AGENT_DIR}/app && mkdir -p ~/{AGENT_DIR}/app && tar -xzf - -C ~/{AGENT_DIR}/app"));

            var script = $"tar -C {RemoteRepo.Quote(source)} -czf - . | {ssh}";
            var start = new ProcessStartInfo("sh")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(script);

            try
            {
                using var proc = Process.Start(start)!;
                var err = proc.StandardError.ReadToEnd();
                proc.WaitForExit();
                if (proc.ExitCode != 0)
                {
                    Notify($"Failed to copy the watch agent to {_name}: {err}", true);
                    return false;
                }

                return true;
            }
            catch (Exception e)
            {
                Notify($"Failed to copy the watch agent: {e.Message}", true);
                return false;
            }
        }
        #endregion

        #region Wake
        /// <summary>Runs the configured wake command locally, then keeps trying to connect for up to 5 minutes.</summary>
        public async Task WakeAsync()
        {
            if (string.IsNullOrWhiteSpace(_wakeCommand) || _isBusy)
                return;

            SetBusy(true, "Running wake command…", 0);
            try
            {
                var (code, output) = await Task.Run(() =>
                {
                    var start = new ProcessStartInfo("sh")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                    };
                    start.ArgumentList.Add("-c");
                    start.ArgumentList.Add(_wakeCommand);
                    using var proc = Process.Start(start)!;
                    var err = proc.StandardError.ReadToEndAsync();
                    var outp = proc.StandardOutput.ReadToEnd();
                    proc.WaitForExit();
                    return (proc.ExitCode, outp + err.Result);
                });

                if (code != 0)
                {
                    Notify($"Wake command for {_name} failed:\n{output.Trim()}", true);
                    return;
                }

                var until = DateTime.Now.AddMinutes(5);
                while (DateTime.Now < until)
                {
                    SetBusy(true, "Waiting for the host to come online…", 0);
                    if (await ConnectAsync(true))
                        return;
                    await Task.Delay(5000);
                }

                Notify($"{_name} did not come online within 5 minutes after the wake command.", true);
            }
            finally
            {
                SetBusy(false, null, 0);
            }
        }
        #endregion

        public static string SafeName(string s)
        {
            var safe = new StringBuilder();
            foreach (var c in s)
                safe.Append(char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_');
            return safe.ToString();
        }

        private void SetBusy(bool busy, string text, double progress)
        {
            Dispatcher.UIThread.Post(() =>
            {
                IsBusy = busy;
                BusyText = text;
                BusyProgress = progress;
            });
            _isBusy = busy;
        }

        private static void Notify(string message, bool isError)
        {
            Notification.Send(null, message, isError);
        }

        private static readonly string[] CommonOptions =
        [
            "-o", "BatchMode=yes",
            "-o", "ConnectTimeout=5",
            "-o", "ServerAliveInterval=5",
            "-o", "ServerAliveCountMax=3",
        ];

        [GeneratedRegex(@"sourcegit-agent\s+(\S+)\s+(\S+)")]
        private static partial Regex REG_AGENT_VERSION();

        [GeneratedRegex(@"rc=(\d+)")]
        private static partial Regex REG_AGENT_RC();

        [GeneratedRegex(@"\s(\d{1,3})%\s")]
        private static partial Regex REG_RSYNC_PROGRESS();

        private static readonly ConcurrentDictionary<string, RemoteHost> _registry = new();
        private static readonly object _heartbeatLock = new();
        private static Timer _heartbeat;

        private string _name = string.Empty;
        private bool _enabled = true;
        private string _defaultDir = string.Empty;
        private string _wakeCommand = string.Empty;

        private RemoteHostState _state = RemoteHostState.Unknown;
        private volatile RemoteHostState _stateRaw = RemoteHostState.Unknown;
        private string _lastError;
        private DateTime _lastCheckedUI;
        private DateTime _lastCheckedRaw = DateTime.MinValue;
        private int _latencyMs;
        private RemoteAgentStatus _agentStatus = RemoteAgentStatus.Unknown;
        private volatile RemoteAgentStatus _agentStatusRaw = RemoteAgentStatus.Unknown;
        private string _agentVersion;
        private volatile bool _isBusy;
        private bool _isBusyUI;
        private string _busyText;
        private double _busyProgress;

        private readonly object _connectLock = new();
        private Task<bool> _connecting;
        private int _nextSlot = -1;
        private int _users;
        private int _checking;
        private TimeSpan _backoff = TimeSpan.FromSeconds(5);
        private DateTime _nextRetry = DateTime.MinValue;
    }
}
