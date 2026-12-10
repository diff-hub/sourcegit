using Avalonia.Controls;
using Avalonia.Input;

namespace SourceGit.Views
{
    public partial class RemoteFolderBrowser : UserControl
    {
        public RemoteFolderBrowser()
        {
            InitializeComponent();
        }

        private async void OnEntryDoubleTapped(object sender, TappedEventArgs e)
        {
            if (DataContext is ViewModels.RemoteFolderBrowser browser)
                await browser.OpenSelectedAsync();
            e.Handled = true;
        }
    }
}
