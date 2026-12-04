using System;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace SourceGit.Views
{
    public partial class Launcher : ChromelessWindow
    {
        public static readonly DirectProperty<Launcher, GridLength> CaptionHeightProperty =
            AvaloniaProperty.RegisterDirect<Launcher, GridLength>(
                nameof(CaptionHeight),
                static o => o.CaptionHeight);

        public GridLength CaptionHeight
        {
            get => _captionHeight;
            set => SetAndRaise(CaptionHeightProperty, ref _captionHeight, value);
        }

        public bool HasRightCaptionButton
        {
            get
            {
                if (OperatingSystem.IsLinux())
                    return !Native.OS.UseSystemWindowFrame;

                return OperatingSystem.IsWindows();
            }
        }

        public Launcher()
        {
            if (OperatingSystem.IsMacOS())
                CaptionHeight = new GridLength(34);
            else if (UseSystemWindowFrame)
                CaptionHeight = new GridLength(30);
            else
                CaptionHeight = new GridLength(38);

            InitializeComponent();
            PositionChanged += OnPositionChanged;

            var layout = ViewModels.Preferences.Instance.Layout;
            Width = layout.LauncherWidth;
            Height = layout.LauncherHeight;

            var x = layout.LauncherPositionX;
            var y = layout.LauncherPositionY;
            if (x != int.MinValue && y != int.MinValue && Screens is { } screens)
            {
                var position = new PixelPoint(x, y);
                var size = new PixelSize((int)layout.LauncherWidth, (int)layout.LauncherHeight);
                var desiredRect = new PixelRect(position, size);
                for (var i = 0; i < screens.ScreenCount; i++)
                {
                    var screen = screens.All[i];
                    if (screen.WorkingArea.Contains(desiredRect))
                    {
                        Position = position;
                        return;
                    }
                }
            }

            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        public void BringToTop()
        {
            if (WindowState == WindowState.Minimized)
                WindowState = _lastWindowState;
            else
                Activate();
        }

        protected override void OnOpened(EventArgs e)
        {
            base.OnOpened(e);

            var preferences = ViewModels.Preferences.Instance;
            WindowState = preferences.Layout.LauncherWindowState;
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);

            if (change.Property == WindowStateProperty)
            {
                var state = (WindowState)change.NewValue!;
                _lastWindowState = (WindowState)change.OldValue!;

                if (!OperatingSystem.IsMacOS() && !UseSystemWindowFrame)
                    CaptionHeight = new GridLength(state == WindowState.Maximized ? 30 : 38);

                ViewModels.Preferences.Instance.Layout.LauncherWindowState = state;
            }
            else if (change.Property == IsActiveProperty)
            {
                if (!IsActive && DataContext is ViewModels.Launcher { CommandPalette: { } } vm)
                    vm.CommandPalette = null;
            }

            if (OperatingSystem.IsMacOS() && WindowState != WindowState.FullScreen)
            {
                if (change.Property == WindowStateProperty ||
                    change.Property == BoundsProperty ||
                    change.Property == TitleProperty)
                    Native.MacOSUtilities.AdjustTrafficLightsForThickTitleBar(this);
            }
        }

        protected override void OnSizeChanged(SizeChangedEventArgs e)
        {
            base.OnSizeChanged(e);

            if (WindowState == WindowState.Normal)
            {
                var layout = ViewModels.Preferences.Instance.Layout;
                layout.LauncherWidth = Width;
                layout.LauncherHeight = Height;
            }
        }

        protected override async void OnKeyDown(KeyEventArgs e)
        {
            if (DataContext is not ViewModels.Launcher vm)
                return;

            // Shortcuts are matched exactly (including modifiers), so AltGr (reported as Ctrl+Alt) only
            // triggers a command when the user explicitly bound a Ctrl+Alt shortcut to it.
            var page = vm.ActivePage;
            var repo = page?.Data as ViewModels.Repository;

            // Register hotkeys for Windows/Linux (macOS has registered these keys in system menu bar)
            if (!OperatingSystem.IsMacOS())
            {
                if (Models.HotkeyCommands.Matches(Models.HotkeyCommands.OpenPreferences, e))
                {
                    e.Handled = true;
                    await this.ShowDialogAsync(new Preferences());
                    return;
                }

                if (Models.HotkeyCommands.Matches(Models.HotkeyCommands.ShowHotkeys, e))
                {
                    e.Handled = true;
                    await this.ShowDialogAsync(new Hotkeys());
                    return;
                }

                if (Models.HotkeyCommands.Matches(Models.HotkeyCommands.Quit, e))
                {
                    App.Quit(0);
                    return;
                }
            }

            if (Models.HotkeyCommands.Matches(Models.HotkeyCommands.OpenTerminal, e))
            {
                if (repo != null)
                    Native.OS.OpenTerminal(repo.FullPath);
                else
                    ViewModels.Welcome.Instance.OpenTerminal();

                e.Handled = true;
                return;
            }

            if (vm.CommandPalette != null)
            {
                if (e.Key == Key.Escape)
                {
                    vm.CommandPalette = null;
                    e.Handled = true;
                }
                else if (repo != null
                    && vm.CommandPalette is ViewModels.LauncherPagesCommandPalette
                    && Models.HotkeyCommands.Matches(Models.HotkeyCommands.OpenCommandPalette, e))
                {
                    vm.CommandPalette = new ViewModels.RepositoryCommandPalette(repo);
                    e.Handled = true;
                }

                return;
            }

            if (Models.HotkeyCommands.Matches(Models.HotkeyCommands.CloseTab, e))
            {
                vm.CloseTab(null);
                e.Handled = true;
                return;
            }

            if (Models.HotkeyCommands.Matches(Models.HotkeyCommands.Clone, e))
            {
                if (page?.Data is not ViewModels.Welcome)
                    vm.AddNewTab();

                ViewModels.Welcome.Instance.Clone();
                e.Handled = true;
                return;
            }

            if (Models.HotkeyCommands.Matches(Models.HotkeyCommands.OpenLocalRepository, e))
            {
                if (page?.Data is not ViewModels.Welcome)
                    vm.AddNewTab();

                ViewModels.Welcome.Instance.OpenLocalRepository();
                e.Handled = true;
                return;
            }

            if (Models.HotkeyCommands.Matches(Models.HotkeyCommands.NewTab, e))
            {
                vm.AddNewTab();
                e.Handled = true;
                return;
            }

            if (Models.HotkeyCommands.Matches(Models.HotkeyCommands.GotoNextTab, e))
            {
                vm.GotoNextTab();
                e.Handled = true;
                return;
            }

            if (Models.HotkeyCommands.Matches(Models.HotkeyCommands.GotoPrevTab, e))
            {
                vm.GotoPrevTab();
                e.Handled = true;
                return;
            }

            if (repo != null)
            {
                if (Models.HotkeyCommands.Matches(Models.HotkeyCommands.ViewHistories, e))
                {
                    repo.SelectedViewIndex = 0;
                    e.Handled = true;
                    return;
                }

                if (Models.HotkeyCommands.Matches(Models.HotkeyCommands.ViewChanges, e))
                {
                    repo.SelectedViewIndex = 1;
                    e.Handled = true;
                    return;
                }

                if (Models.HotkeyCommands.Matches(Models.HotkeyCommands.ViewStashes, e))
                {
                    repo.SelectedViewIndex = 2;
                    e.Handled = true;
                    return;
                }

                if (Models.HotkeyCommands.Matches(Models.HotkeyCommands.OpenCommandPalette, e))
                {
                    vm.CommandPalette = new ViewModels.RepositoryCommandPalette(repo);
                    e.Handled = true;
                    return;
                }

                if (Models.HotkeyCommands.Matches(Models.HotkeyCommands.ToggleSearchCommits, e))
                {
                    repo.Histories.IsSearchingCommits = !repo.Histories.IsSearchingCommits;
                    e.Handled = true;
                    return;
                }

                if (Models.HotkeyCommands.Matches(Models.HotkeyCommands.CreateBranchFromSelectedCommit, e))
                {
                    if (repo.CanCreatePopup() && repo.GetSelectedCommitInHistory() is { } bc)
                        repo.ShowPopup(new ViewModels.CreateBranch(repo, bc));
                    e.Handled = true;
                    return;
                }

                if (Models.HotkeyCommands.Matches(Models.HotkeyCommands.CreateTagFromSelectedCommit, e))
                {
                    if (repo.CanCreatePopup() && repo.GetSelectedCommitInHistory() is { } tc)
                        repo.ShowPopup(new ViewModels.CreateTag(repo, tc));
                    e.Handled = true;
                    return;
                }

                if (Models.HotkeyCommands.Matches(Models.HotkeyCommands.OpenInFileManager, e))
                {
                    Native.OS.OpenInFileManager(repo.FullPath);
                    e.Handled = true;
                    return;
                }
            }

            if (Models.HotkeyCommands.Matches(Models.HotkeyCommands.Refresh, e))
            {
                if (repo != null)
                {
                    repo.RefreshAll();
                    e.Handled = true;
                    return;
                }
                else if (page?.Data is ViewModels.Welcome welcome)
                {
                    e.Handled = true;
                    await welcome.UpdateStatusAsync(true, null);
                    return;
                }
            }

            if (e.Key == Key.Escape)
            {
                vm.ActivePage.CancelPopup();
                vm.ActivePage.Notifications.Clear();
                e.Handled = true;
                return;
            }

            base.OnKeyDown(e);
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);

            if (!e.Handled)
            {
                if (e.Properties.PointerUpdateKind == PointerUpdateKind.XButton1Pressed)
                    (DataContext as ViewModels.Launcher)?.GotoPrevTab();
                else if (e.Properties.PointerUpdateKind == PointerUpdateKind.XButton2Pressed)
                    (DataContext as ViewModels.Launcher)?.GotoNextTab();
            }
        }

        protected override void OnClosing(WindowClosingEventArgs e)
        {
            base.OnClosing(e);

            if (!Design.IsDesignMode && DataContext is ViewModels.Launcher launcher)
                launcher.CloseAll();
        }

        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);

            if (!Design.IsDesignMode)
                ViewModels.Preferences.Instance.Save();

            App.Quit(0);
        }

        private void OnPositionChanged(object sender, PixelPointEventArgs e)
        {
            if (WindowState == WindowState.Normal)
            {
                var layout = ViewModels.Preferences.Instance.Layout;
                layout.LauncherPositionX = Position.X;
                layout.LauncherPositionY = Position.Y;
            }
        }

        private void OnOpenWorkspaceMenu(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && DataContext is ViewModels.Launcher launcher)
            {
                if (launcher.CommandPalette != null)
                    launcher.CommandPalette = null;

                var pref = ViewModels.Preferences.Instance;
                var menu = new ContextMenu();
                menu.Placement = PlacementMode.BottomEdgeAlignedLeft;
                menu.VerticalOffset = -6;

                var groupHeader = new TextBlock()
                {
                    Text = App.Text("Launcher.Workspaces"),
                    FontWeight = FontWeight.Bold,
                };

                var workspaces = new MenuItem();
                workspaces.Header = groupHeader;
                workspaces.IsEnabled = false;
                menu.Items.Add(workspaces);

                for (var i = 0; i < pref.Workspaces.Count; i++)
                {
                    var workspace = pref.Workspaces[i];

                    var icon = this.CreateMenuIcon(workspace.IsActive ? "Icons.Check" : "Icons.Workspace");
                    icon.Fill = workspace.Brush;

                    var item = new MenuItem();
                    item.Header = workspace.Name;
                    item.Icon = icon;
                    if (i < 9)
                        item.InputGesture = new KeyGesture(Key.D1 + i);
                    item.Click += (_, ev) =>
                    {
                        if (!workspace.IsActive)
                            launcher.SwitchWorkspace(workspace);

                        ev.Handled = true;
                    };

                    menu.Items.Add(item);
                }

                menu.Items.Add(new MenuItem() { Header = "-" });

                var configure = new MenuItem();
                configure.Header = App.Text("Workspace.Configure");
                configure.InputGesture = new KeyGesture(Key.D0);
                configure.Click += async (_, ev) =>
                {
                    await this.ShowDialogAsync(new ViewModels.ConfigureWorkspace());
                    ev.Handled = true;
                };
                menu.Items.Add(configure);

                menu.KeyDown += async (_, ev) =>
                {
                    if (ev.KeyModifiers != KeyModifiers.None)
                        return;

                    var index = ev.Key switch
                    {
                        >= Key.D1 and <= Key.D9 => ev.Key - Key.D1,
                        >= Key.NumPad1 and <= Key.NumPad9 => ev.Key - Key.NumPad1,
                        _ => -1,
                    };

                    if (index >= 0 && index < pref.Workspaces.Count)
                    {
                        var target = pref.Workspaces[index];
                        if (!target.IsActive)
                            launcher.SwitchWorkspace(target);

                        menu.Close();
                        ev.Handled = true;
                    }
                    else if (ev.Key is Key.D0 or Key.NumPad0)
                    {
                        menu.Close();
                        await this.ShowDialogAsync(new ViewModels.ConfigureWorkspace());
                        ev.Handled = true;
                    }
                };

                menu.Open(btn);
            }

            e.Handled = true;
        }

        private void OnOpenPagesCommandPalette(object sender, RoutedEventArgs e)
        {
            if (DataContext is ViewModels.Launcher vm)
                vm.CommandPalette = new ViewModels.LauncherPagesCommandPalette(vm);
            e.Handled = true;
        }

        private void OnCloseCommandPalette(object sender, PointerPressedEventArgs e)
        {
            if (e.Source == sender && DataContext is ViewModels.Launcher vm)
                vm.CommandPalette = null;
            e.Handled = true;
        }

        private async void OnShowNewVersion(object sender, RoutedEventArgs e)
        {
            if (DataContext is ViewModels.Launcher { NewVersion: { } ver } vm)
            {
                vm.NewVersion = null;

                var ctx = new ViewModels.SelfUpdate { Data = ver };
                var dialog = new SelfUpdate() { DataContext = ctx };
                await dialog.ShowDialog(this);
            }

            e.Handled = true;
        }

        private GridLength _captionHeight = new(32);
        private WindowState _lastWindowState = WindowState.Normal;
    }
}

