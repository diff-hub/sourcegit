using System;
using System.Collections.Generic;
using System.Text;

using Avalonia.Input;

namespace SourceGit.Models
{
    public enum HotkeyScope
    {
        Global,
        Repository,
    }

    /// <summary>
    ///     A key combination. Stored in preferences as text like `Ctrl+Shift+P` (modifiers, then the `Key` enum name).
    /// </summary>
    public sealed record Hotkey(Key Key, KeyModifiers Modifiers)
    {
        public static Hotkey Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return null;

            var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 0 || !Enum.TryParse<Key>(parts[^1], true, out var key) || key == Key.None)
                return null;

            var modifiers = KeyModifiers.None;
            for (var i = 0; i < parts.Length - 1; i++)
            {
                switch (parts[i].ToLowerInvariant())
                {
                    case "cmd":
                        modifiers |= OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
                        break;
                    case "ctrl":
                        modifiers |= KeyModifiers.Control;
                        break;
                    case "shift":
                        modifiers |= KeyModifiers.Shift;
                        break;
                    case "alt":
                        modifiers |= KeyModifiers.Alt;
                        break;
                    case "meta":
                        modifiers |= KeyModifiers.Meta;
                        break;
                    default:
                        return null;
                }
            }

            return new Hotkey(key, modifiers);
        }

        public static bool IsModifierKey(Key key)
        {
            return key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or
                Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin or Key.System;
        }

        public bool Matches(KeyEventArgs e)
        {
            if (e.KeyModifiers != Modifiers)
                return false;

            if (e.Key == Key)
                return true;

            // Number row and numeric keypad are treated as the same key.
            if (Key is >= Key.D0 and <= Key.D9)
                return e.Key == Key.NumPad0 + (Key - Key.D0);

            return false;
        }

        public KeyGesture ToGesture()
        {
            return new KeyGesture(Key, Modifiers);
        }

        public string ToStorageString()
        {
            var builder = new StringBuilder();
            if (Modifiers.HasFlag(KeyModifiers.Control))
                builder.Append("Ctrl+");
            if (Modifiers.HasFlag(KeyModifiers.Meta))
                builder.Append("Meta+");
            if (Modifiers.HasFlag(KeyModifiers.Alt))
                builder.Append("Alt+");
            if (Modifiers.HasFlag(KeyModifiers.Shift))
                builder.Append("Shift+");
            builder.Append(Key.ToString());
            return builder.ToString();
        }

        public string ToDisplayString()
        {
            var isMacOS = OperatingSystem.IsMacOS();
            var builder = new StringBuilder();
            if (Modifiers.HasFlag(KeyModifiers.Control))
                builder.Append(isMacOS ? "⌃+" : "Ctrl+");
            if (Modifiers.HasFlag(KeyModifiers.Meta))
                builder.Append(isMacOS ? "⌘+" : "Meta+");
            if (Modifiers.HasFlag(KeyModifiers.Alt))
                builder.Append(isMacOS ? "⌥+" : "Alt+");
            if (Modifiers.HasFlag(KeyModifiers.Shift))
                builder.Append(isMacOS ? "⇧+" : "Shift+");
            builder.Append(KeyName(Key));
            return builder.ToString();
        }

        private static string KeyName(Key key)
        {
            return key switch
            {
                >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
                >= Key.NumPad0 and <= Key.NumPad9 => $"Num{key - Key.NumPad0}",
                Key.OemComma => ",",
                Key.OemPeriod => ".",
                Key.OemPlus => "=",
                Key.OemMinus => "-",
                Key.OemTilde => "`",
                Key.OemQuestion => "/",
                Key.OemSemicolon => ";",
                Key.OemQuotes => "'",
                Key.OemOpenBrackets => "[",
                Key.OemCloseBrackets => "]",
                Key.OemPipe or Key.OemBackslash => "\\",
                Key.Return => "Enter",
                Key.Back => "Backspace",
                Key.Space => OperatingSystem.IsMacOS() ? "␣" : "Space",
                _ => key.ToString(),
            };
        }
    }

    /// <summary>
    ///     A command that can be triggered by a customizable keyboard shortcut.
    /// </summary>
    public class HotkeyCommand
    {
        public string Id { get; }
        public string LabelKey { get; }
        public HotkeyScope Scope { get; }
        public Hotkey Default { get; }

        public HotkeyCommand(string id, string labelKey, HotkeyScope scope, string defaultMac, string defaultOthers = null)
        {
            Id = id;
            LabelKey = labelKey;
            Scope = scope;
            Default = Hotkey.Parse(OperatingSystem.IsMacOS() || defaultOthers == null ? defaultMac : defaultOthers);
        }
    }

    public static class HotkeyCommands
    {
        // Global
        public const string OpenPreferences = "OpenPreferences";
        public const string ShowHotkeys = "ShowHotkeys";
        public const string Quit = "Quit";
        public const string NewTab = "NewTab";
        public const string CloseTab = "CloseTab";
        public const string GotoPrevTab = "GotoPrevTab";
        public const string GotoNextTab = "GotoNextTab";
        public const string Clone = "Clone";
        public const string OpenLocalRepository = "OpenLocalRepository";
        public const string ShowWorkspaceMenu = "ShowWorkspaceMenu";
        public const string SwitchTab = "SwitchTab";
        public const string ZoomIn = "ZoomIn";
        public const string ZoomOut = "ZoomOut";
        public const string OpenTerminal = "OpenTerminal";

        // Repository
        public const string ViewHistories = "ViewHistories";
        public const string ViewChanges = "ViewChanges";
        public const string ViewStashes = "ViewStashes";
        public const string ToggleSearchCommits = "ToggleSearchCommits";
        public const string OpenCommandPalette = "OpenCommandPalette";
        public const string OpenInFileManager = "OpenInFileManager";
        public const string Refresh = "Refresh";
        public const string Fetch = "Fetch";
        public const string Pull = "Pull";
        public const string Push = "Push";
        public const string CreateBranch = "CreateBranch";
        public const string CreateBranchFromSelectedCommit = "CreateBranchFromSelectedCommit";
        public const string CreateTagFromSelectedCommit = "CreateTagFromSelectedCommit";
        public const string GoToParent = "GoToParent";
        public const string GoToChild = "GoToChild";
        public const string ToggleCommitDetailPanel = "ToggleCommitDetailPanel";
        public const string OpenCommitDetailsInWindow = "OpenCommitDetailsInWindow";
        public const string StageAll = "StageAll";
        public const string UnstageAll = "UnstageAll";
        public const string Commit = "Commit";
        public const string CommitWithAutoStage = "CommitWithAutoStage";
        public const string CommitAndPush = "CommitAndPush";

        public static readonly List<HotkeyCommand> All =
        [
            new(OpenPreferences, "Text.Hotkeys.Global.OpenPreferences", HotkeyScope.Global, "Cmd+OemComma"),
            new(ShowHotkeys, "Text.Hotkeys", HotkeyScope.Global, "F1"),
            new(Quit, "Text.Quit", HotkeyScope.Global, "Cmd+Q"),
            new(NewTab, "Text.Hotkeys.Global.NewTab", HotkeyScope.Global, "Cmd+T"),
            new(CloseTab, "Text.Hotkeys.Global.CloseTab", HotkeyScope.Global, "Cmd+W"),
            new(GotoPrevTab, "Text.Hotkeys.Global.GotoPrevTab", HotkeyScope.Global, "Cmd+Alt+Left", "Ctrl+Shift+Tab"),
            new(GotoNextTab, "Text.Hotkeys.Global.GotoNextTab", HotkeyScope.Global, "Cmd+Alt+Right", "Ctrl+Tab"),
            new(Clone, "Text.Hotkeys.Global.Clone", HotkeyScope.Global, "Cmd+R"),
            new(OpenLocalRepository, "Text.Hotkeys.Global.OpenLocalRepository", HotkeyScope.Global, "Cmd+L"),
            new(ShowWorkspaceMenu, "Text.Hotkeys.Global.ShowWorkspaceDropdownMenu", HotkeyScope.Global, "Cmd+Alt+P"),
            new(SwitchTab, "Text.Hotkeys.Global.SwitchTab", HotkeyScope.Global, "Cmd+P"),
            new(ZoomIn, "Text.Hotkeys.Global.ZoomIn", HotkeyScope.Global, "Cmd+OemPlus"),
            new(ZoomOut, "Text.Hotkeys.Global.ZoomOut", HotkeyScope.Global, "Cmd+OemMinus"),
            new(OpenTerminal, "Text.Welcome.OpenTerminal", HotkeyScope.Global, "Ctrl+OemTilde"),

            new(ViewHistories, "Text.Hotkeys.Repo.ViewDashboard", HotkeyScope.Repository, "Cmd+D1"),
            new(ViewChanges, "Text.Hotkeys.Repo.ViewChanges", HotkeyScope.Repository, "Cmd+D2"),
            new(ViewStashes, "Text.Hotkeys.Repo.ViewStashes", HotkeyScope.Repository, "Cmd+D3"),
            new(ToggleSearchCommits, "Text.Hotkeys.Repo.ToggleSearchCommits", HotkeyScope.Repository, "Cmd+Shift+F"),
            new(OpenCommandPalette, "Text.Hotkeys.Repo.OpenCommandPalette", HotkeyScope.Repository, "Cmd+Shift+P"),
            new(OpenInFileManager, "Text.Repository.Explore", HotkeyScope.Repository, "Cmd+E"),
            new(Refresh, "Text.Hotkeys.Repo.Refresh", HotkeyScope.Repository, "F5"),
            new(Fetch, "Text.Hotkeys.Repo.Fetch", HotkeyScope.Repository, "Cmd+Down"),
            new(Pull, "Text.Hotkeys.Repo.Pull", HotkeyScope.Repository, "Cmd+Shift+Down"),
            new(Push, "Text.Hotkeys.Repo.Push", HotkeyScope.Repository, "Cmd+Shift+Up"),
            new(CreateBranch, "Text.Hotkeys.Repo.CreateBranch", HotkeyScope.Repository, "Cmd+B"),
            new(CreateBranchFromSelectedCommit, "Text.Hotkeys.Repo.CreateBranchFromSelectedCommit", HotkeyScope.Repository, "Cmd+Shift+B"),
            new(CreateTagFromSelectedCommit, "Text.Hotkeys.Repo.CreateTagFromSelectedCommit", HotkeyScope.Repository, "Cmd+Shift+T"),
            new(GoToParent, "Text.Hotkeys.Repo.GoToParent", HotkeyScope.Repository, "Alt+Down"),
            new(GoToChild, "Text.Hotkeys.Repo.GoToChild", HotkeyScope.Repository, "Alt+Up"),
            new(ToggleCommitDetailPanel, "Text.Hotkeys.Repo.ToggleCommitDetailPanel", HotkeyScope.Repository, "Cmd+J"),
            new(OpenCommitDetailsInWindow, "Text.HistoriesDetailsStandalone", HotkeyScope.Repository, "Cmd+N"),
            new(StageAll, "Text.Hotkeys.Repo.StageAll", HotkeyScope.Repository, "Cmd+Shift+S"),
            new(UnstageAll, "Text.Hotkeys.Repo.UnstageAll", HotkeyScope.Repository, "Cmd+Shift+U"),
            new(Commit, "Text.Hotkeys.Repo.Commit", HotkeyScope.Repository, "Cmd+Return"),
            new(CommitWithAutoStage, "Text.Hotkeys.Repo.CommitWithAutoStage", HotkeyScope.Repository, "Cmd+Shift+Return"),
            new(CommitAndPush, "Text.Hotkeys.Repo.CommitAndPush", HotkeyScope.Repository, "Cmd+Alt+Return"),
        ];

        /// <summary>
        ///     Raised after the user changed any shortcut.
        /// </summary>
        public static event Action Changed;

        public static HotkeyCommand Find(string id)
        {
            return All.Find(x => x.Id.Equals(id, StringComparison.Ordinal));
        }

        /// <summary>
        ///     The active shortcut of a command, or null if the user removed it.
        /// </summary>
        public static Hotkey Get(string id)
        {
            var cmd = Find(id);
            if (cmd == null)
                return null;

            var overrides = ViewModels.Preferences.Instance.CustomHotkeys;
            if (overrides != null && overrides.TryGetValue(id, out var custom))
                return Hotkey.Parse(custom);

            return cmd.Default;
        }

        public static bool Matches(string id, KeyEventArgs e)
        {
            return Get(id)?.Matches(e) ?? false;
        }

        public static string GetDisplayString(string id)
        {
            return Get(id)?.ToDisplayString() ?? string.Empty;
        }

        /// <summary>
        ///     Sets a custom shortcut. Pass null to remove the shortcut. A value equal to the default clears the override.
        /// </summary>
        public static void Set(string id, Hotkey hotkey)
        {
            var cmd = Find(id);
            if (cmd == null)
                return;

            var pref = ViewModels.Preferences.Instance;
            pref.CustomHotkeys ??= new Dictionary<string, string>();

            if (hotkey == cmd.Default)
                pref.CustomHotkeys.Remove(id);
            else
                pref.CustomHotkeys[id] = hotkey?.ToStorageString() ?? string.Empty;

            pref.Save();
            Changed?.Invoke();
        }

        public static void ResetAll()
        {
            ViewModels.Preferences.Instance.CustomHotkeys?.Clear();
            ViewModels.Preferences.Instance.Save();
            Changed?.Invoke();
        }

        /// <summary>
        ///     Other commands that would fire on the same keys. Global shortcuts conflict with everything.
        /// </summary>
        public static List<HotkeyCommand> FindConflicts(string id, Hotkey hotkey)
        {
            var conflicts = new List<HotkeyCommand>();
            var cmd = Find(id);
            if (cmd == null || hotkey == null)
                return conflicts;

            foreach (var other in All)
            {
                if (other.Id == id)
                    continue;

                if (cmd.Scope != other.Scope && cmd.Scope != HotkeyScope.Global && other.Scope != HotkeyScope.Global)
                    continue;

                if (Get(other.Id) == hotkey)
                    conflicts.Add(other);
            }

            return conflicts;
        }
    }
}
