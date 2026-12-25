using System;

namespace Ampli.Audio
{
    /// <summary>
    /// Gain + look-ahead limiter. It looks a few milliseconds ahead and lowers the volume just
    /// before each peak, so the signal never goes over the ceiling and never clips.
    ///
    /// Loud mode (optional): before the limiter it compresses the sound and adds extra drive, to bring up
    /// the quiet parts too, and it rounds off peaks instead of turning everything down because of them.
    /// When it is off, the audio follows exactly the plain path.
    /// </summary>
    internal sealed unsafe class Limiter
    {
        public const float Ceiling = 0.97f;

        // --- Loud mode settings ---
        private const float Threshold = -4f;        // level in dB where compression starts
        private const float Slope = 0.75f;          // 4:1
        private const float KneeWidth = 8f;         // width of the soft knee in dB
        private const float ClipRatio = 1.25f;      // how much peak (2 dB) the soft clipper absorbs
        private const int ControlStep = 16;         // samples between compression updates

        private readonly int channels;
        private readonly int look;
        private readonly float[] delay;
        private readonly int delayFrames;
        private int delayPos;

        // Sliding minimum (monotonic queue) over "look" samples.
        private readonly float[] minValue;
        private readonly long[] minIndex;
        private int minHead, minCount;
        private long clock;

        private readonly float[] average;
        private int averagePos;
        private double averageSum;

        private float envelope = 1f;
        private readonly float releaseCoef;
        private readonly float gainCoef;
        private float gain;

        private float power;                        // 0 = off, 1 = loud (with a smooth transition)
        private float drive = 1f;                   // extra drive
        private float level;                        // average energy seen by the compressor
        private float compressor = 1f, compressorTarget = 1f;
        private int controlCount;
        private readonly float[] rumble;            // deep bass, so it doesn't take over the compressor
        private readonly float powerCoef, levelCoef, attackCoef, recoverCoef, rumbleCoef, fastReleaseCoef;

        /// <summary>Gain the volume glides towards, without jumps.</summary>
        public float TargetGain;

        /// <summary>Turns loud mode on. The change fades in over a few tenths of a second, without clicks.</summary>
        public bool Powerful;

        /// <summary>Extra drive of loud mode (see <see cref="ExtraDrive"/>).</summary>
        public float TargetDrive = 1f;

        /// <summary>Output peak and largest reduction of the last block.</summary>
        public float BlockPeak;
        public float BlockReduction = 1f;

        public Limiter(int rate, int channelCount)
        {
            channels = channelCount;
            look = Math.Max(16, rate * 6 / 1000);
            delayFrames = look - 1;
            delay = new float[delayFrames * channels];
            minValue = new float[look + 1];
            minIndex = new long[look + 1];
            average = new float[look];
            for (int i = 0; i < look; i++) average[i] = 1f;
            averageSum = look;
            releaseCoef = Coef(0.120, rate);
            gainCoef = Coef(0.012, rate);
            rumble = new float[channels];
            powerCoef = Coef(0.040, rate);
            levelCoef = Coef(0.010, rate);
            attackCoef = Coef(0.004, rate);
            recoverCoef = Coef(0.090, rate);
            fastReleaseCoef = Coef(0.030, rate);
            rumbleCoef = 1f - (float)Math.Exp(-2 * Math.PI * 90 / rate);
        }

        private static float Coef(double seconds, int rate) { return 1f - (float)Math.Exp(-1.0 / (seconds * rate)); }

        /// <summary>
        /// Drive based on the boost: half the requested dB, up to +6. That way there is no jump near 100%
        /// and it adds the most at 500%.
        /// </summary>
        public static float ExtraDrive(float boost)
        {
            return boost <= 1f ? 1f : Math.Min(2f, (float)Math.Sqrt(boost));
        }

        public int DelayFrames { get { return delayFrames; } }

        public void SnapGain(float value) { gain = value; }

        public void Process(float* x, int frames)
        {
            if (!Powerful && power == 0f) ProcessPlain(x, frames);
            else ProcessPowerful(x, frames);
        }

        private void ProcessPlain(float* x, int frames)
        {
            float blockPeak = 0f, blockMin = 1f, target = TargetGain;
            for (int f = 0; f < frames; f++, x += channels)
            {
                gain += (target - gain) * gainCoef;

                float peak = 0f;
                for (int c = 0; c < channels; c++)
                {
                    float v = x[c] * gain;
                    x[c] = v;
                    if (v < 0f) v = -v;
                    if (v > peak) peak = v;
                }

                float g = Reduction(peak > Ceiling ? Ceiling / peak : 1f, releaseCoef);
                if (g < blockMin) blockMin = g;

                int d = delayPos * channels;
                for (int c = 0; c < channels; c++)
                {
                    float o = delay[d + c] * g;
                    delay[d + c] = x[c];
                    if (o > 1f) o = 1f; else if (o < -1f) o = -1f;
                    x[c] = o;
                    if (o < 0f) o = -o;
                    if (o > blockPeak) blockPeak = o;
                }
                if (++delayPos == delayFrames) delayPos = 0;
            }
            BlockPeak = blockPeak;
            BlockReduction = blockMin;
        }

        private void ProcessPowerful(float* x, int frames)
        {
            float blockPeak = 0f, blockMin = 1f, target = TargetGain;
            float powerTarget = Powerful ? 1f : 0f, driveTarget = TargetDrive;
            for (int f = 0; f < frames; f++, x += channels)
            {
                gain += (target - gain) * gainCoef;
                drive += (driveTarget - drive) * gainCoef;
                power += (powerTarget - power) * powerCoef;
                float push = gain * (1f + (drive - 1f) * power);

                float loudest = 0f;
                for (int c = 0; c < channels; c++)
                {
                    float v = x[c] * push;
                    x[c] = v;
                    rumble[c] += (v - rumble[c]) * rumbleCoef;
                    float body = v - rumble[c];
                    body *= body;
                    if (body > loudest) loudest = body;
                }

                // Compressor: follows the average energy (the same for every channel, so the stereo image stays put).
                level += (loudest - level) * levelCoef;
                if (--controlCount <= 0) { controlCount = ControlStep; compressorTarget = Compression(level, Math.Min(1f, drive - 1f)); }
                compressor += (compressorTarget - compressor) * (compressorTarget < compressor ? attackCoef : recoverCoef);
                float squeeze = 1f + (compressor - 1f) * power;

                float peak = 0f;
                for (int c = 0; c < channels; c++)
                {
                    float v = x[c] * squeeze;
                    x[c] = v;
                    if (v < 0f) v = -v;
                    if (v > peak) peak = v;
                }

                // The limiter lets slightly higher peaks through; SoftClip rounds off that excess at the end.
                float ratio = 1f + (ClipRatio - 1f) * power;
                float limit = Ceiling * ratio;
                float g = Reduction(peak > limit ? limit / peak : 1f, releaseCoef + (fastReleaseCoef - releaseCoef) * power);
                if (g < blockMin) blockMin = g;

                int d = delayPos * channels;
                for (int c = 0; c < channels; c++)
                {
                    float o = SoftClip(delay[d + c] * g, ratio);
                    delay[d + c] = x[c];
                    x[c] = o;
                    if (o < 0f) o = -o;
                    if (o > blockPeak) blockPeak = o;
                }
                if (++delayPos == delayFrames) delayPos = 0;
            }

            if (!Powerful && power < 1e-4f)
            {
                // Fully off: back to the plain path, with no trace of the mode.
                power = 0f; level = 0f; compressor = 1f; compressorTarget = 1f;
                Array.Clear(rumble, 0, rumble.Length);
            }
            BlockPeak = blockPeak;
            BlockReduction = blockMin;
        }

        /// <summary>Reduction to apply now so that no nearby peak goes over the ceiling.</summary>
        private float Reduction(float wanted, float release)
        {
            int cap = minValue.Length;
            while (minCount > 0 && minValue[(minHead + minCount - 1) % cap] >= wanted) minCount--;
            int tail = (minHead + minCount) % cap;
            minValue[tail] = wanted;
            minIndex[tail] = clock;
            minCount++;
            if (minIndex[minHead] <= clock - look) { minHead = (minHead + 1) % cap; minCount--; }
            clock++;
            float held = minValue[minHead];

            if (held < envelope) envelope = held;
            else envelope += (held - envelope) * release;

            averageSum += envelope - average[averagePos];
            average[averagePos] = envelope;
            if (++averagePos == look) averagePos = 0;
            return (float)(averageSum / look);
        }

        private static float Compression(float energy, float strength)
        {
            if (energy < 1e-9f) return 1f;
            float over = 10f * (float)Math.Log10(energy) - Threshold;
            if (over <= -KneeWidth / 2f) return 1f;
            float cut = over >= KneeWidth / 2f ? over : (over + KneeWidth / 2f) * (over + KneeWidth / 2f) / (2f * KneeWidth);
            return (float)Math.Pow(10.0, -cut * Slope * strength / 20.0);
        }

        /// <summary>
        /// Straight line up to near the ceiling and a smooth curve from there: "ratio" times the ceiling comes out exactly at the ceiling.
        /// With ratio 1 it changes nothing.
        /// </summary>
        private static float SoftClip(float v, float ratio)
        {
            float u = (v < 0f ? -v : v) / Ceiling;
            float start = 2f - ratio;
            if (u <= start) return v;
            float t = (u - start) / Math.Max(1e-6f, ratio - start);
            float y = t >= 1f ? 1f : start + (1f - start) * t * (2f - t);
            return (v < 0f ? -y : y) * Ceiling;
        }
    }
}
