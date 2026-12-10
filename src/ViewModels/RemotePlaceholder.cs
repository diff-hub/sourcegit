using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SourceGit.ViewModels
{
    /// <summary>
    ///     Page content for a remote repository tab that is not (yet) open: shown while connecting, while the host is
    ///     offline, or when the repository could not be opened. It retries automatically when the host comes online.
    /// </summary>
    public class RemotePlaceholder : ObservableObject, IDisposable
    {
        public RepositoryNode Node { get; }

        public Models.RemoteHost Host { get; }

        public string DisplayPath => Models.RemoteRepo.ToDisplay(Node.Id);

        public bool IsOpening
        {
            get => _isOpening;
            set
            {
                if (SetProperty(ref _isOpening, value))
                    OnPropertyChanged(nameof(Title));
            }
        }

        /// <summary>Error that is not about the connection, e.g. the folder is not a git repository.</summary>
        public string OpenError
        {
            get => _openError;
            set
            {
                if (SetProperty(ref _openError, value))
                    OnPropertyChanged(nameof(Title));
            }
        }

        public bool HasWakeCommand => !string.IsNullOrWhiteSpace(Host.WakeCommand);

        public string Title
        {
            get
            {
                if (!string.IsNullOrEmpty(_openError))
                    return "Unable to open this repository";
                if (Host.IsOffline)
                    return $"{Host.Name} is offline";
                return $"Connecting to {Host.Name}…";
            }
        }

        public RemotePlaceholder(RepositoryNode node, Func<RemotePlaceholder, Task> opener)
        {
            Node = node;
            Host = Models.RemoteRepo.HostOf(node.Id);
            _opener = opener;
            Host.Acquire();
            Host.StatusChanged += OnHostStatusChanged;
            Host.PropertyChanged += OnHostPropertyChanged;
        }

        public Task RetryAsync()
        {
            return _opener(this);
        }

        public async Task WakeAsync()
        {
            await Host.WakeAsync();
            if (Host.IsOnline && !_disposed)
                await _opener(this);
        }

        public void OpenHostSettings()
        {
            App.ShowRemoteHostsSettings();
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            Host.StatusChanged -= OnHostStatusChanged;
            Host.PropertyChanged -= OnHostPropertyChanged;
            Host.Release();
        }

        private void OnHostStatusChanged(Models.RemoteHost host)
        {
            OnPropertyChanged(nameof(Title));
            if (host.IsOnline && !_isOpening && !_disposed && string.IsNullOrEmpty(_openError))
                _ = _opener(this);
        }

        private void OnHostPropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(Models.RemoteHost.WakeCommand))
                OnPropertyChanged(nameof(HasWakeCommand));
        }

        private readonly Func<RemotePlaceholder, Task> _opener;
        private bool _isOpening;
        private string _openError;
        private bool _disposed;
    }
}
