using System.Collections.Generic;

namespace SourceGit.Views
{
    public partial class Hotkeys : ChromelessWindow
    {
        public List<ViewModels.HotkeySetting> GlobalHotkeys { get; } = ViewModels.HotkeySetting.Create(Models.HotkeyScope.Global);

        public List<ViewModels.HotkeySetting> RepositoryHotkeys { get; } = ViewModels.HotkeySetting.Create(Models.HotkeyScope.Repository);

        public Hotkeys()
        {
            CloseOnESC = true;
            InitializeComponent();
        }
    }
}
