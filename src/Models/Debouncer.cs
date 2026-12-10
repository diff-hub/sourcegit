using System;
using Avalonia.Threading;

namespace SourceGit.Models
{
    /// <summary>
    ///     Runs an action on the UI thread once calls to Run stop arriving for the given delay.
    ///     Used to avoid rebuilding large lists on every key press of a filter box.
    /// </summary>
    public class Debouncer
    {
        public bool IsPending => _timer is { IsEnabled: true };

        public Debouncer(Action action, int delayMs = 150)
        {
            _action = action;
            _delay = TimeSpan.FromMilliseconds(delayMs);
        }

        public void Run()
        {
            if (_timer == null)
            {
                _timer = new DispatcherTimer { Interval = _delay };
                _timer.Tick += (_, _) =>
                {
                    _timer.Stop();
                    _action();
                };
            }

            _timer.Stop();
            _timer.Start();
        }

        public void RunNow()
        {
            _timer?.Stop();
            _action();
        }

        public void Flush()
        {
            if (IsPending)
            {
                _timer.Stop();
                _action();
            }
        }

        public void Cancel()
        {
            _timer?.Stop();
        }

        private readonly Action _action;
        private readonly TimeSpan _delay;
        private DispatcherTimer _timer = null;
    }
}
