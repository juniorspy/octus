using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Octus
{
    // WinMM in event mode. No unmanaged callback can outlive a buffer. A held command gets
    // a fresh device handle, closed on release, endpoint, cancellation, or time limit. Hands-free
    // listening keeps one handle until it is paused.
    internal sealed class Microphone : IDisposable
    {
        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        struct Format
        {
            public ushort FormatTag, Channels;
            public uint SampleRate, ByteRate;
            public ushort BlockAlign, Bits, Extra;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct Header
        {
            public IntPtr Data;
            public uint Length, Recorded;
            public IntPtr User;
            public uint Flags, Loops;
            public IntPtr Next, Reserved;
        }

        [DllImport("winmm.dll")] static extern int waveInOpen(out IntPtr handle, uint id, ref Format f, IntPtr signal, IntPtr user, uint flags);
        [DllImport("winmm.dll")] static extern int waveInStart(IntPtr handle);
        [DllImport("winmm.dll")] static extern int waveInPrepareHeader(IntPtr handle, IntPtr p, int size);
        [DllImport("winmm.dll")] static extern int waveInAddBuffer(IntPtr handle, IntPtr p, int size);
        [DllImport("winmm.dll")] static extern int waveInUnprepareHeader(IntPtr handle, IntPtr p, int size);
        [DllImport("winmm.dll")] static extern int waveInReset(IntPtr handle);
        [DllImport("winmm.dll")] static extern int waveInClose(IntPtr handle);
        [DllImport("winmm.dll")] public static extern int waveInGetNumDevs();

        readonly ManualResetEvent stop = new(false);
        readonly IAudioSink pcm;
        readonly Task recording;
        readonly object sync = new();
        bool disposed;
        static readonly int Size = Marshal.SizeOf(typeof(Header));

        static void Check(int code)
        {
            if (code != 0) throw new OctusException("microphone", "Can’t use the default microphone. Check Windows microphone access and the selected input (" + code + ").");
        }

        public Microphone(IAudioSink pcm, CancellationToken token)
        {
            this.pcm = pcm;
            recording = Task.Factory.StartNew(() => Record(token), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        public void Release() { lock (sync) if (!disposed) stop.Set(); }

        void Record(CancellationToken token)
        {
            using var signal = new AutoResetEvent(false);
            var wait = new WaitHandle[] { stop, signal, token.WaitHandle };
            var blocks = new List<IntPtr>();
            var format = new Format { FormatTag = 1, Channels = 1, SampleRate = Pcm.SampleRate,
                ByteRate = Pcm.SampleRate * 2, BlockAlign = 2, Bits = 16 };
            IntPtr device = IntPtr.Zero;
            try
            {
                Check(waveInOpen(out device, 0xffffffff, ref format, signal.SafeWaitHandle.DangerousGetHandle(),
                    IntPtr.Zero, 0x50000)); // CALLBACK_EVENT
                for (int i = 0; i < 10; i++)
                {
                    var pointer = Marshal.AllocHGlobal(Size + Pcm.FrameBytes);
                    blocks.Add(pointer);
                    var head = new Header { Data = IntPtr.Add(pointer, Size), Length = Pcm.FrameBytes };
                    Marshal.StructureToPtr(head, pointer, false);
                    Check(waveInPrepareHeader(device, pointer, Size));
                    Check(waveInAddBuffer(device, pointer, Size));
                }
                int index = 0;
                pcm.Begin(Time.Now);
                Check(waveInStart(device));
                while (!pcm.Closed)
                {
                    int reason = WaitHandle.WaitAny(wait, 2500);
                    if (reason == WaitHandle.WaitTimeout)
                        throw new OctusException("mic_stalled", "The microphone stopped delivering audio.");
                    if (reason == 2) break;
                    bool finishing = reason == 0;
                    if (finishing) Check(waveInReset(device));
                    for (int i = 0; i < blocks.Count; i++)
                    {
                        IntPtr pointer = blocks[index];
                        var h = Marshal.PtrToStructure<Header>(pointer);
                        if ((h.Flags & 1) == 0) break; // WHDR_DONE
                        if (h.Recorded > 0 && h.Recorded <= Pcm.FrameBytes)
                        {
                            var buffer = new byte[h.Recorded];
                            Marshal.Copy(h.Data, buffer, 0, buffer.Length);
                            pcm.Push(buffer);
                        }
                        if (!finishing) Check(waveInAddBuffer(device, pointer, Size));
                        index = (index + 1) % blocks.Count;
                    }
                    if (finishing) break;
                }
            }
            catch (Exception e) { pcm.End(e); }
            finally
            {
                pcm.End();
                if (device != IntPtr.Zero)
                {
                    waveInReset(device);
                    foreach (IntPtr p in blocks) waveInUnprepareHeader(device, p, Size);
                    waveInClose(device);
                }
                foreach (IntPtr p in blocks) Marshal.FreeHGlobal(p);
            }
        }

        public void Dispose()
        {
            lock (sync)
            {
                if (disposed) return;
                disposed = true;
                stop.Set();
            }
            // The capture thread owns all device memory until waveInReset returns.
            recording.ContinueWith(_ => stop.Dispose(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
}
