using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace SourceGit.Models
{
    public interface IAvatarHost
    {
        void OnAvatarResourceChanged(string email, Bitmap image);
    }

    public partial class AvatarManager
    {
        public static AvatarManager Instance
        {
            get
            {
                return _instance ??= new AvatarManager();
            }
        }

        private static AvatarManager _instance = null;

        [GeneratedRegex(@"^(?:(\d+)\+)?(.+?)@.+\.github\.com$")]
        private static partial Regex REG_GITHUB_USER_EMAIL();

        private const int MAX_CONCURRENT_LOADS = 4;
        private static readonly HttpClient _client = new HttpClient() { Timeout = TimeSpan.FromSeconds(2) };

        private readonly Lock _synclock = new();
        private readonly Channel<string> _queue = Channel.CreateUnbounded<string>();
        private string _storePath;
        private List<IAvatarHost> _avatars = new List<IAvatarHost>();
        private Dictionary<string, Bitmap> _resources = new Dictionary<string, Bitmap>();
        private HashSet<string> _requesting = new HashSet<string>();
        private HashSet<string> _defaultAvatars = new HashSet<string>();

        public void Start()
        {
            _storePath = Path.Combine(Native.OS.DataDir, "avatars");
            if (!Directory.Exists(_storePath))
                Directory.CreateDirectory(_storePath);

            LoadDefaultAvatar("noreply@github.com", "github.png");
            LoadDefaultAvatar("unrealbot@epicgames.com", "unreal.png");

            for (int i = 0; i < MAX_CONCURRENT_LOADS; i++)
                Task.Run(ProcessQueueAsync);
        }

        public void Subscribe(IAvatarHost host)
        {
            _avatars.Add(host);
        }

        public void Unsubscribe(IAvatarHost host)
        {
            _avatars.Remove(host);
        }

        public Bitmap Request(string email, bool forceRefetch)
        {
            if (forceRefetch)
            {
                if (_defaultAvatars.Contains(email))
                    return null;

                _resources.Remove(email);

                var localFile = Path.Combine(_storePath, GetEmailHash(email));
                if (File.Exists(localFile))
                    File.Delete(localFile);

                NotifyResourceChanged(email, null);
            }
            else if (_resources.TryGetValue(email, out var value))
            {
                return value;
            }

            lock (_synclock)
            {
                if (!_requesting.Add(email))
                    return null;
            }

            _queue.Writer.TryWrite(email);
            return null;
        }

        public void SetFromLocal(string email, string file)
        {
            try
            {
                Bitmap image;

                using (var stream = File.OpenRead(file))
                {
                    image = Bitmap.DecodeToWidth(stream, 128);
                }

                _resources[email] = image;

                lock (_synclock)
                {
                    _requesting.Remove(email);
                }

                var store = Path.Combine(_storePath, GetEmailHash(email));
                File.Copy(file, store, true);
                NotifyResourceChanged(email, image);
            }
            catch
            {
                // ignore
            }
        }

        private async Task ProcessQueueAsync()
        {
            await foreach (var email in _queue.Reader.ReadAllAsync())
            {
                var img = await LoadAsync(email);

                Dispatcher.UIThread.Post(() =>
                {
                    lock (_synclock)
                    {
                        // Already removed by SetFromLocal: don't overwrite its result.
                        if (!_requesting.Remove(email))
                            return;
                    }

                    _resources[email] = img;
                    NotifyResourceChanged(email, img);
                });
            }
        }

        private async Task<Bitmap> LoadAsync(string email)
        {
            var md5 = GetEmailHash(email);
            var localFile = Path.Combine(_storePath, md5);
            if (File.Exists(localFile))
            {
                try
                {
                    using (var stream = File.OpenRead(localFile))
                    {
                        return Bitmap.DecodeToWidth(stream, 128);
                    }
                }
                catch
                {
                    // ignore and fetch it again
                }
            }

            var matchGitHubUser = REG_GITHUB_USER_EMAIL().Match(email);
            var url = $"https://www.gravatar.com/avatar/{md5}?d=404";
            if (matchGitHubUser.Success)
            {
                var githubUser = matchGitHubUser.Groups[2].Value;
                if (githubUser.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase))
                    githubUser = githubUser.Substring(0, githubUser.Length - 5);

                url = $"https://avatars.githubusercontent.com/{githubUser}";
            }

            try
            {
                using var rsp = await _client.GetAsync(url);
                if (rsp.IsSuccessStatusCode)
                {
                    using (var stream = await rsp.Content.ReadAsStreamAsync())
                    {
                        using (var writer = File.Create(localFile))
                        {
                            await stream.CopyToAsync(writer);
                        }
                    }

                    using (var reader = File.OpenRead(localFile))
                    {
                        return Bitmap.DecodeToWidth(reader, 128);
                    }
                }
            }
            catch
            {
                // ignored
            }

            return null;
        }

        private void LoadDefaultAvatar(string key, string img)
        {
            var icon = AssetLoader.Open(new Uri($"avares://SourceGit/Resources/Images/{img}", UriKind.RelativeOrAbsolute));
            _resources.Add(key, new Bitmap(icon));
            _defaultAvatars.Add(key);
        }

        private string GetEmailHash(string email)
        {
            var lowered = email.ToLower(CultureInfo.CurrentCulture).Trim();
            var hash = MD5.HashData(Encoding.Default.GetBytes(lowered));
            var builder = new StringBuilder(hash.Length * 2);
            foreach (var c in hash)
                builder.Append(c.ToString("x2"));
            return builder.ToString();
        }

        private void NotifyResourceChanged(string email, Bitmap image)
        {
            foreach (var avatar in _avatars)
                avatar.OnAvatarResourceChanged(email, image);
        }
    }
}
