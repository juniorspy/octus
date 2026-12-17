using System;
using System.Collections.Generic;

namespace Octus
{
    internal interface IAudioSink
    {
        bool Closed { get; }
        void Begin(double at);
        void Push(byte[] data);
        void End(Exception ex = null);
    }

    // Hands-free listening. Audio stays in this short local buffer until someone speaks. Each
    // utterance then gets its own Pcm, so nothing is streamed or billed during silence.
    internal sealed class Gate : IAudioSink
    {
        const int FrameMs = 20, LeadFrames = 25, StartFrames = 5;
        readonly Queue<byte[]> lead = new();
        readonly int silenceMs;
        Pcm current;
        double floor = 0.003;
        int loud, quiet;
        volatile bool closed;
        public event Action<Pcm> Speech;
        public event Action<Exception> Failed;
        public bool Closed => closed;

        // Soniox normally ends the utterance first. The local limit covers noise and local Whisper.
        public Gate(int silenceMs) { this.silenceMs = silenceMs; }
        public void Begin(double at) { }

        public void Push(byte[] data)
        {
            if (closed || data.Length == 0) return;
            double rms = Pcm.Rms(data);
            bool voiced = rms > Math.Max(0.009, Math.Min(0.08, floor * 3));
            // Follows a steady fan or hum slowly, and recovers quickly once it stops.
            floor += (rms - floor) * (rms < floor ? 0.1 : 0.002);
            if (current != null)
            {
                current.Push(data);
                quiet = voiced ? 0 : quiet + FrameMs;
                if (quiet >= silenceMs) current.End();
                if (current.Closed) { current = null; loud = 0; lead.Clear(); }
                return;
            }
            lead.Enqueue(data);
            if (lead.Count > LeadFrames) lead.Dequeue();
            loud = voiced ? loud + 1 : Math.Max(0, loud - 1);
            if (loud < StartFrames) return;
            // Include the moment before detection, so the first word is not clipped.
            var pcm = new Pcm();
            pcm.Begin(Time.Now - lead.Count * FrameMs);
            foreach (var frame in lead) pcm.Push(frame);
            lead.Clear();
            quiet = 0;
            current = pcm;
            Speech?.Invoke(pcm);
        }

        public void End(Exception ex = null)
        {
            if (closed) return;
            closed = true;
            current?.End();
            current = null;
            if (ex != null) Failed?.Invoke(ex);
        }
    }
}
