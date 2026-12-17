using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace Octus
{
    // Retain one local UIA subscription while armed. A foreground change discards it.
    // No speech, desktop text or images leave this class during warm-up.
    internal sealed class Foreground : IDisposable
    {
        delegate void WinEvent(IntPtr hook, uint evt, IntPtr hwnd, int obj, int child, uint thread, uint time);
        [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint first, uint last,
            IntPtr module, WinEvent callback, uint process, uint thread, uint flags);
        [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr hook);
        readonly Dispatcher ui = Dispatcher.CurrentDispatcher;
        readonly DispatcherTimer idle = new() { Interval = TimeSpan.FromMilliseconds(120) };
        readonly WinEvent callback;
        readonly Func<IntPtr, TargetKind?> identify;
        readonly Action cancel;
        IntPtr hook, window;
        CancellationTokenSource lifetime;
        UiaPlatform platform;
        bool busy, warming;
        int queued;

        public Foreground(Func<IntPtr, TargetKind?> identify, Action cancel)
        {
            this.identify = identify;
            this.cancel = cancel;
            idle.Tick += (s, e) => { idle.Stop(); Warm(); };
            callback = (h, evt, hwnd, obj, child, thread, time) =>
            {
                if (hook == IntPtr.Zero) return;
                ui.BeginInvoke(new Action(() =>
                {
                    if (hook != IntPtr.Zero) Track(Native.GetForegroundWindow());
                }));
            };
            hook = SetWinEventHook(3, 3, IntPtr.Zero, callback, 0, 0, 0); // EVENT_SYSTEM_FOREGROUND
            Track(Native.GetForegroundWindow());
        }

        void Track(IntPtr next)
        {
            if (window == next) return;
            if (busy) cancel();
            Reset();
            if (next == IntPtr.Zero) return;
            var kind = identify(next);
            if (!kind.HasValue) return;
            try
            {
                platform = new UiaPlatform(next, kind.Value);
                window = next;
                lifetime = new CancellationTokenSource();
                platform.Changed += Changed;
                Warm();
            }
            catch (OctusException) { Reset(); }
        }

        void Changed(long revision)
        {
            if (Interlocked.Exchange(ref queued, 1) != 0 || ui.HasShutdownStarted) return;
            ui.BeginInvoke(new Action(() =>
            {
                Interlocked.Exchange(ref queued, 0);
                if (!busy && !warming && platform != null && !idle.IsEnabled) idle.Start();
            }));
        }

        async void Warm()
        {
            if (platform == null || warming || busy) return;
            var focus = platform;
            warming = true;
            try { await focus.GetTreeAsync(lifetime.Token); }
            catch (Exception) { /* command-time validation reports persistent failures */ }
            finally { if (focus == platform) warming = false; }
        }

        public UiaPlatform Acquire(IntPtr hwnd)
        {
            if (Native.GetForegroundWindow() != hwnd) throw Native.LostFocus();
            Track(hwnd);
            if (platform == null) throw Native.LostFocus();
            busy = true;
            idle.Stop();
            return platform;
        }

        public void Release()
        {
            busy = false;
            if (platform != null) idle.Start();
        }

        void Reset()
        {
            idle.Stop();
            window = IntPtr.Zero;
            lifetime?.Cancel();
            lifetime?.Dispose();
            lifetime = null;
            if (platform != null) platform.Changed -= Changed;
            platform?.Dispose();
            platform = null;
            busy = warming = false;
        }

        public void Dispose()
        {
            if (hook != IntPtr.Zero) UnhookWinEvent(hook);
            hook = IntPtr.Zero;
            Reset();
        }
    }
}
