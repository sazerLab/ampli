using System;

namespace Ampli.Audio
{
    /// <summary>
    /// Ganancia + limitador con anticipación. Mira unos milisegundos por delante y baja el volumen justo
    /// antes de cada pico, de modo que la señal nunca supera el techo y no se recorta (no "peta").
    ///
    /// Modo Potente (opcional): antes del limitador comprime el sonido y le da un empujón extra, para subir
    /// también las partes suaves, y redondea los picos en vez de bajar todo el volumen por ellos.
    /// Apagado, el audio sigue exactamente el camino de siempre.
    /// </summary>
    internal sealed unsafe class Limiter
    {
        public const float Ceiling = 0.97f;

        // --- Ajustes del modo Potente ---
        private const float Threshold = -4f;        // dB a partir de los que comprime
        private const float Slope = 0.75f;          // 4:1
        private const float KneeWidth = 8f;         // dB de transición suave
        private const float ClipRatio = 1.25f;      // cuánto pico (2 dB) absorbe el redondeo
        private const int ControlStep = 16;         // cada cuántas muestras se recalcula la compresión

        private readonly int channels;
        private readonly int look;
        private readonly float[] delay;
        private readonly int delayFrames;
        private int delayPos;

        // Mínimo deslizante (cola monótona) sobre "look" muestras.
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

        private float power;                        // 0 = apagado, 1 = Potente (con transición suave)
        private float drive = 1f;                   // empujón extra
        private float level;                        // energía media que ve el compresor
        private float compressor = 1f, compressorTarget = 1f;
        private int controlCount;
        private readonly float[] rumble;            // graves profundos, para que no manden ellos solos
        private readonly float powerCoef, levelCoef, attackCoef, recoverCoef, rumbleCoef, fastReleaseCoef;

        /// <summary>Ganancia hacia la que se desliza el volumen, sin saltos.</summary>
        public float TargetGain;

        /// <summary>Activa el modo Potente. El cambio se funde en unas décimas, sin chasquido.</summary>
        public bool Powerful;

        /// <summary>Empujón extra del modo Potente (ver <see cref="ExtraDrive"/>).</summary>
        public float TargetDrive = 1f;

        /// <summary>Pico de salida y reducción máxima del último bloque.</summary>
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
        /// Empujón según lo amplificado: la mitad de los dB pedidos, hasta +6. Así, cerca del 100 % no hay
        /// salto y al 500 % aporta el máximo.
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

                // Compresor: escucha la energía media (igual para todos los canales, para no mover el estéreo).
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

                // El limitador deja pasar un poco más de pico; ese exceso lo redondea SoftClip al final.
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
                // Apagado del todo: se vuelve al camino normal, sin rastro del modo.
                power = 0f; level = 0f; compressor = 1f; compressorTarget = 1f;
                Array.Clear(rumble, 0, rumble.Length);
            }
            BlockPeak = blockPeak;
            BlockReduction = blockMin;
        }

        /// <summary>Reducción que toca aplicar ahora para que ningún pico cercano pase del techo.</summary>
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
        /// Recta hasta cerca del techo y curva suave a partir de ahí: "ratio" veces el techo sale justo en el techo.
        /// Con ratio 1 no toca nada.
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
