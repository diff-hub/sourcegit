using System.Collections.Generic;

using CommunityToolkit.Mvvm.ComponentModel;

namespace SourceGit.ViewModels
{
    /// <summary>
    ///     One row in the shortcut editor (Preferences) and the shortcut reference (F1).
    /// </summary>
    public class HotkeySetting : ObservableObject
    {
        public Models.HotkeyCommand Command { get; }

        public string Label => App.Text(Command.LabelKey);

        public string Display
        {
            get
            {
                if (_isRecording)
                    return App.Text("Text.Preferences.Shortcuts.Recording");

                var display = Models.HotkeyCommands.GetDisplayString(Command.Id);
                return string.IsNullOrEmpty(display) ? App.Text("Text.Preferences.Shortcuts.None") : display;
            }
        }

        public bool IsCustomized => Preferences.Instance.CustomHotkeys?.ContainsKey(Command.Id) ?? false;

        public string Conflicts
        {
            get
            {
                var conflicts = Models.HotkeyCommands.FindConflicts(Command.Id, Models.HotkeyCommands.Get(Command.Id));
                if (conflicts.Count == 0)
                    return string.Empty;

                var names = new List<string>();
                foreach (var c in conflicts)
                    names.Add(App.Text(c.LabelKey));

                return App.Text("Text.Preferences.Shortcuts.Conflict", string.Join(", ", names));
            }
        }

        public bool HasConflicts => !string.IsNullOrEmpty(Conflicts);

        public bool IsRecording
        {
            get => _isRecording;
            set
            {
                if (SetProperty(ref _isRecording, value))
                    OnPropertyChanged(nameof(Display));
            }
        }

        public HotkeySetting(Models.HotkeyCommand command)
        {
            Command = command;
        }

        public static List<HotkeySetting> Create(Models.HotkeyScope scope)
        {
            var settings = new List<HotkeySetting>();
            foreach (var cmd in Models.HotkeyCommands.All)
            {
                if (cmd.Scope == scope)
                    settings.Add(new HotkeySetting(cmd));
            }

            return settings;
        }

        public void ResetToDefault()
        {
            Models.HotkeyCommands.Set(Command.Id, Command.Default);
        }

        public void Refresh()
        {
            OnPropertyChanged(nameof(Display));
            OnPropertyChanged(nameof(IsCustomized));
            OnPropertyChanged(nameof(Conflicts));
            OnPropertyChanged(nameof(HasConflicts));
        }

        private bool _isRecording = false;
    }
}
