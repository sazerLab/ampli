using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Ampli.Interop;

namespace Ampli.Audio
{
    /// <summary>
    /// Boosts one app: captures its audio (which the service keeps attenuated at 1%), multiplies it
    /// in floating point, runs it through the limiter and plays it on the same output.
    /// </summary>
    internal sealed unsafe class BoostEngine
    {
        /// <summary>Level the original sound is held at while the boosted copy plays (-40 dB).</summary>
        public const float Attenuation = 0.01f;

        // If the capture goes above this, the original is NOT attenuated: mute the copy to avoid a loud blast.
        private const float GuardLevel = Attenuation * 3f;

        private readonly int pid;
        private readonly string deviceId;
        private readonly Thread thread;
        private readonly ManualResetEvent stopEvent = new ManualResetEvent(false);

        private volatile bool ready, failed, armed, powerful;
        private volatile float boost = 1f;
        private volatile float peak;
        private volatile float reduction = 1f;
        private volatile float worstWait;
        private volatile int queuedMs;
        public int QueuedMs { get { return queuedMs; } }
        private volatile int underruns, trims, guards;

        public string Error { get; private set; }
        public bool Ready { get { return ready; } }
        public bool Failed { get { return failed; } }
        public int Underruns { get { return underruns; } }
        public int Trims { get { return trims; } }
        public int Guards { get { return guards; } }
        /// <summary>Longest pause of the audio thread since the last read, in ms.</summary>
        public float TakeWorstWait() { float w = worstWait; worstWait = 0f; return w; }
        public string DeviceId { get { return deviceId; } }
        public int Pid { get { return pid; } }

        public BoostEngine(int targetPid, string outputDeviceId)
        {
            pid = targetPid;
            deviceId = outputDeviceId;
            thread = new Thread(Run);
            thread.IsBackground = true;
            thread.Name = "Ampli engine " + targetPid;
            thread.Priority = ThreadPriority.Highest;
            thread.SetApartmentState(ApartmentState.MTA);
        }

        public void Start() { thread.Start(); }
        public void SetBoost(float value) { boost = value; }
        public void SetPowerful(bool value) { powerful = value; }
        public void Arm() { armed = true; }
        public void Disarm() { armed = false; }
        public void Stop() { stopEvent.Set(); }
        public void Join(int ms) { if (thread.IsAlive) thread.Join(ms); }

        public float TakePeak() { float p = peak; peak = 0f; return p; }
        public float TakeReduction() { float r = reduction; reduction = 1f; return r; }

        private void Run()
        {
            int task = 0;
            IntPtr mm = Core.AvSetMmThreadCharacteristics("Pro Audio", ref task);
            IAudioClient cap = null, ren = null;
            IAudioCaptureClient capture = null;
            IAudioRenderClient render = null;
            IntPtr mix = IntPtr.Zero, format = IntPtr.Zero, capFormat = IntPtr.Zero;
            AutoResetEvent capEvent = new AutoResetEvent(false), renEvent = new AutoResetEvent(false);
            try
            {
                IMMDeviceEnumerator en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                IMMDevice device;
                Core.Check(en.GetDevice(deviceId, out device), "GetDevice");
                ren = Core.Activate<IAudioClient>(device);
                if (ren == null) throw new InvalidOperationException("The audio output is not available");

                Core.Check(ren.GetMixFormat(out mix), "GetMixFormat");
                int channels = Marshal.ReadInt16(mix, 2);
                int rate = Marshal.ReadInt32(mix, 4);
                bool extensible = (ushort)Marshal.ReadInt16(mix, 0) == 0xFFFE;
                int mask = extensible ? Marshal.ReadInt32(mix, 20) : (channels == 1 ? 4 : 3);
                format = Core.FloatFormat(rate, channels, mask);

                int flags = Core.StreamEventCallback | Core.StreamAutoConvert | Core.StreamSrcQuality;
                Core.Check(ren.Initialize(0, flags, 400000, 0, format, IntPtr.Zero), "Initialize output");
                Core.Check(ren.SetEventHandle(renEvent.SafeWaitHandle.DangerousGetHandle()), "SetEventHandle");
                int bufferFrames;
                Core.Check(ren.GetBufferSize(out bufferFrames), "GetBufferSize");
                render = Core.Service<IAudioRenderClient>(ren);
                PrepareOwnSession(ren);

                int capChannels = channels;
                capFormat = Core.FloatFormat(rate, channels, mask);
                cap = Core.ActivateProcessLoopback(pid);
                int hr = cap.Initialize(0, flags | Core.StreamLoopback, 0, 0, capFormat, IntPtr.Zero);
                if (hr < 0 && channels > 2)
                {
                    Core.Release(cap);
                    Marshal.FreeCoTaskMem(capFormat);
                    capChannels = 2;
                    capFormat = Core.FloatFormat(rate, 2, 3);
                    cap = Core.ActivateProcessLoopback(pid);
                    hr = cap.Initialize(0, flags | Core.StreamLoopback, 0, 0, capFormat, IntPtr.Zero);
                }
                Core.Check(hr, "Initialize capture");
                Core.Check(cap.SetEventHandle(capEvent.SafeWaitHandle.DangerousGetHandle()), "SetEventHandle");
                capture = Core.Service<IAudioCaptureClient>(cap);

                Loop(ren, render, renEvent, bufferFrames, cap, capture, capEvent, rate, channels, capChannels);
            }
            catch (Exception ex)
            {
                Error = ex.Message;
                failed = true;
            }
            finally
            {
                try { if (cap != null) cap.Stop(); } catch { }
                try { if (ren != null) ren.Stop(); } catch { }
                Core.Release(capture); Core.Release(render); Core.Release(cap); Core.Release(ren);
                if (mix != IntPtr.Zero) Marshal.FreeCoTaskMem(mix);
                if (format != IntPtr.Zero) Marshal.FreeCoTaskMem(format);
                if (capFormat != IntPtr.Zero) Marshal.FreeCoTaskMem(capFormat);
                capEvent.Dispose(); renEvent.Dispose();
                if (mm != IntPtr.Zero) Core.AvRevertMmThreadCharacteristics(mm);
            }
        }

        // Our own session must stay at 100% and not be ducked when a call comes in.
        private static void PrepareOwnSession(IAudioClient client)
        {
            try
            {
                Guid context = AudioService.EventContext;
                ISimpleAudioVolume own = Core.Service<ISimpleAudioVolume>(client);
                own.SetMasterVolume(1f, ref context);
                own.SetMute(false, ref context);
                IAudioSessionControl2 control = own as IAudioSessionControl2;
                if (control != null)
                {
                    control.SetDisplayName("Ampli", IntPtr.Zero);
                    control.SetDuckingPreference(true);
                }
            }
            catch { }
        }

        private void Loop(IAudioClient ren, IAudioRenderClient render, AutoResetEvent renEvent, int bufferFrames,
                          IAudioClient cap, IAudioCaptureClient capture, AutoResetEvent capEvent,
                          int rate, int channels, int capChannels)
        {
            Limiter limiter = new Limiter(rate, channels);
            int ringFrames = rate;
            float[] ring = new float[ringFrames * channels];
            int ringRead = 0, ringCount = 0;
            float[] work = new float[rate / 10 * channels];

            int prime = rate * 25 / 1000;                       // initial cushion
            int fillLimit = Math.Min(bufferFrames, rate * 30 / 1000);
            bool primed = false, renderRunning = true;
            long silent = 0, armedFrames = 0;
            int guard = 0;
            int windowFrames = 0, windowMin = int.MaxValue;     // shortest queue in the last second
            int fade = rate * 5 / 1000;
            long lastTicks = Stopwatch.GetTimestamp();

            WaitHandle[] handles = new WaitHandle[] { stopEvent, capEvent, renEvent };
            Core.Check(cap.Start(), "Start capture");
            Core.Check(ren.Start(), "Start output");
            ready = true;

            while (true)
            {
                if (WaitHandle.WaitAny(handles, 200) == 0) return;
                long nowTicks = Stopwatch.GetTimestamp();
                float waited = (nowTicks - lastTicks) * 1000f / Stopwatch.Frequency;
                lastTicks = nowTicks;
                if (waited > worstWait) worstWait = waited;

                // --- Capture and processing ---
                int next;
                while (true)
                {
                    Core.Check(capture.GetNextPacketSize(out next), "Capture");
                    if (next <= 0) break;
                    IntPtr data; int frames, bufferFlags; long pos, qpc;
                    Core.Check(capture.GetBuffer(out data, out frames, out bufferFlags, out pos, out qpc), "Capture");
                    if (frames <= 0) break;
                    if (work.Length < frames * channels) work = new float[frames * channels];

                    float inPeak = 0f;
                    fixed (float* w = work)
                    {
                        if ((bufferFlags & Core.BufferFlagSilent) != 0) Array.Clear(work, 0, frames * channels);
                        else inPeak = CopyInput((float*)data, w, frames, capChannels, channels);
                        capture.ReleaseBuffer(frames);

                        if (inPeak > GuardLevel) { guard = rate * 30 / 1000; guards++; }
                        if (armed) armedFrames += frames; else armedFrames = 0;

                        if (guard > 0)
                        {
                            guard -= frames;
                            Array.Clear(work, 0, frames * channels);
                            limiter.SnapGain(0f);
                            limiter.TargetGain = 0f;
                        }
                        else limiter.TargetGain = armedFrames > rate * 40 / 1000 ? boost / Attenuation : 0f;

                        limiter.Powerful = powerful;
                        limiter.TargetDrive = Limiter.ExtraDrive(boost);
                        limiter.Process(w, frames);
                    }
                    if (limiter.BlockPeak > peak) peak = limiter.BlockPeak;
                    if (limiter.BlockReduction < reduction) reduction = limiter.BlockReduction;

                    // After a long silence the output is stopped, so it doesn't keep the PC from going to sleep.
                    if (inPeak < 1e-7f) silent += frames; else silent = 0;
                    if (silent > rate * 10L)
                    {
                        if (renderRunning) { ren.Stop(); ren.Reset(); renderRunning = false; ringCount = 0; primed = false; }
                        continue;
                    }
                    if (!renderRunning) { Core.Check(ren.Start(), "Resume output"); renderRunning = true; }

                    int room = ringFrames - ringCount;
                    if (frames > room) { int drop = frames - room; ringRead = (ringRead + drop) % ringFrames; ringCount -= drop; }
                    int write = (ringRead + ringCount) % ringFrames;
                    int first = Math.Min(frames, ringFrames - write);
                    Array.Copy(work, 0, ring, write * channels, first * channels);
                    if (first < frames) Array.Copy(work, first * channels, ring, 0, (frames - first) * channels);
                    ringCount += frames;
                }

                if (!renderRunning) continue;

                // --- Output ---
                int padding;
                Core.Check(ren.GetCurrentPadding(out padding), "Output");
                if (!primed)
                {
                    if (ringCount + padding < prime) continue;
                    primed = true; windowFrames = 0; windowMin = int.MaxValue;
                }
                else if (ringCount == 0 && padding == 0)
                {
                    primed = false;
                    underruns++;
                    prime = Math.Min(prime + rate * 5 / 1000, rate * 60 / 1000);
                    continue;
                }

                int queued = ringCount + padding;
                queuedMs = queued * 1000 / rate;
                if (queued < windowMin) windowMin = queued;

                // If the output stalled (common with Bluetooth), delay builds up: trim it with a short crossfade.
                if (windowFrames >= rate)
                {
                    int excess = windowMin - prime;
                    if (excess > rate * 8 / 1000 && ringCount >= fade + 1)
                    {
                        int drop = Math.Min(excess, ringCount - fade);
                        Crossfade(ring, ringFrames, channels, ringRead, drop, fade);
                        ringRead = (ringRead + drop) % ringFrames;
                        ringCount -= drop;
                        trims++;
                    }
                    windowFrames = 0; windowMin = int.MaxValue;
                }

                int free = Math.Min(fillLimit - padding, ringCount);
                if (free <= 0) continue;
                IntPtr target;
                Core.Check(render.GetBuffer(free, out target), "Output");
                int part = Math.Min(free, ringFrames - ringRead);
                Marshal.Copy(ring, ringRead * channels, target, part * channels);
                if (part < free) Marshal.Copy(ring, 0, new IntPtr(target.ToInt64() + (long)part * channels * 4), (free - part) * channels);
                Core.Check(render.ReleaseBuffer(free, 0), "Output");
                ringRead = (ringRead + free) % ringFrames;
                ringCount -= free;
                windowFrames += free;
            }
        }

        private static float CopyInput(float* src, float* dst, int frames, int srcCh, int dstCh)
        {
            float peak = 0f;
            for (int f = 0; f < frames; f++, src += srcCh, dst += dstCh)
                for (int c = 0; c < dstCh; c++)
                {
                    float v = c < srcCh ? src[c] : 0f;
                    dst[c] = v;
                    if (v < 0f) v = -v;
                    if (v > peak) peak = v;
                }
            return peak;
        }

        private static void Crossfade(float[] ring, int size, int channels, int read, int drop, int fade)
        {
            for (int i = 0; i < fade; i++)
            {
                float t = (i + 1f) / (fade + 1f);
                int a = (read + i) % size * channels, b = (read + drop + i) % size * channels;
                for (int c = 0; c < channels; c++) ring[b + c] = ring[a + c] * (1f - t) + ring[b + c] * t;
            }
        }
    }
}
