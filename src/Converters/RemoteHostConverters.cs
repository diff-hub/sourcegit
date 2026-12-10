using Avalonia.Data.Converters;
using Avalonia.Media;

namespace SourceGit.Converters
{
    public static class RemoteHostConverters
    {
        private static readonly IBrush Online = new SolidColorBrush(Color.FromRgb(0x3A, 0x8E, 0xE6));
        private static readonly IBrush Connecting = new SolidColorBrush(Color.FromRgb(0xE0, 0xA0, 0x30));
        private static readonly IBrush Offline = new SolidColorBrush(Color.FromRgb(0x8A, 0x8A, 0x8A));

        public static readonly FuncValueConverter<Models.RemoteHostState, IBrush> ToBrush =
            new FuncValueConverter<Models.RemoteHostState, IBrush>(v => v switch
            {
                Models.RemoteHostState.Online => Online,
                Models.RemoteHostState.Connecting => Connecting,
                _ => Offline,
            });

        public static readonly FuncValueConverter<Models.RemoteHostState, double> ToOpacity =
            new FuncValueConverter<Models.RemoteHostState, double>(v => v == Models.RemoteHostState.Offline ? 0.55 : 1.0);
    }
}
