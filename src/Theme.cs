using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Ampli.UI
{
    /// <summary>Paleta, tipografía y conversiones entre volumen, posición, color y texto.</summary>
    public static class Theme
    {
        public static readonly Color Ink0 = Rgb(0x12141C);
        public static readonly Color Ink1 = Rgb(0x1A1D28);
        public static readonly Color Ink2 = Rgb(0x262B3A);
        public static readonly Color Ink3 = Rgb(0x353B50);
        public static readonly Color TextMain = Rgb(0xEEF0F7);
        public static readonly Color TextDim = Rgb(0x98A0B8);
        public static readonly Color Mint = Rgb(0x57E0B5);
        public static readonly Color Amber = Rgb(0xFFC247);
        public static readonly Color Coral = Rgb(0xFF6B57);
        public static readonly Color Hot = Rgb(0xFF3D71);

        public static readonly Brush Ink1Brush = Solid(Ink1);
        public static readonly Brush Ink2Brush = Solid(Ink2);
        public static readonly Brush Ink3Brush = Solid(Ink3);
        public static readonly Brush TextBrush = Solid(TextMain);
        public static readonly Brush DimBrush = Solid(TextDim);
        public static readonly Brush MintBrush = Solid(Mint);
        public static readonly Brush AmberBrush = Solid(Amber);
        public static readonly Brush CoralBrush = Solid(Coral);

        public static readonly FontFamily Digits = new FontFamily("Bahnschrift, Segoe UI");
        public static readonly FontFamily Body = new FontFamily("Segoe UI Variable Text, Segoe UI");
        public static readonly FontFamily Icons = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        public static readonly Typeface DigitFace = new Typeface(Digits, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        public static readonly Typeface DigitBold = new Typeface(Digits, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

        private const float Knee = 0.42f;   // parte del recorrido dedicada a 0-100 %
        private static readonly Dictionary<int, SolidColorBrush> levelBrushes = new Dictionary<int, SolidColorBrush>();

        private static Color Rgb(int v) { return Color.FromRgb((byte)(v >> 16), (byte)(v >> 8), (byte)v); }

        public static SolidColorBrush Solid(Color c) { SolidColorBrush b = new SolidColorBrush(c); b.Freeze(); return b; }

        public static Color Mix(Color a, Color b, double t)
        {
            t = Math.Max(0, Math.Min(1, t));
            return Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
        }

        /// <summary>Volumen (1 = 100 %) a posición 0..1 del control.</summary>
        public static float ToPosition(float level, float max)
        {
            if (max <= 1f) return Math.Max(0f, Math.Min(1f, level));
            float p = level <= 1f ? level * Knee : Knee + (level - 1f) / (max - 1f) * (1f - Knee);
            return Math.Max(0f, Math.Min(1f, p));
        }

        public static float ToLevel(float position, float max)
        {
            position = Math.Max(0f, Math.Min(1f, position));
            if (max <= 1f) return position;
            return position <= Knee ? position / Knee : 1f + (position - Knee) / (1f - Knee) * (max - 1f);
        }

        public static Color LevelColor(float level)
        {
            if (level <= 1f) return Mint;
            if (level <= 2f) return Mix(Mint, Amber, level - 1f);
            if (level <= 3.5f) return Mix(Amber, Coral, (level - 2f) / 1.5f);
            return Mix(Coral, Hot, (level - 3.5f) / 1.5f);
        }

        public static SolidColorBrush LevelBrush(float level)
        {
            int k = (int)Math.Round(level * 50f);
            SolidColorBrush b;
            if (!levelBrushes.TryGetValue(k, out b)) { b = Solid(LevelColor(k / 50f)); levelBrushes[k] = b; }
            return b;
        }

        public static string Percent(float level) { return Math.Round(level * 100f).ToString(CultureInfo.CurrentCulture) + " %"; }

        public static string Decibels(float level)
        {
            if (level <= 0.0005f) return "silencio";
            double db = 20 * Math.Log10(level);
            if (Math.Abs(db) < 0.05) return "0 dB";
            return (db > 0 ? "+" : "−") + Math.Abs(db).ToString("0.0", CultureInfo.CurrentCulture) + " dB";
        }

        /// <summary>Pico lineal a posición 0..1 del medidor (de -48 a 0 dB).</summary>
        public static float Meter(float peak)
        {
            if (peak <= 0.004f) return 0f;
            return (float)Math.Max(0, Math.Min(1, 1 + 20 * Math.Log10(peak) / 48));
        }

        public static FormattedText Text(Visual owner, string text, Typeface face, double size, Brush brush)
        {
            return new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face, size, brush, VisualTreeHelper.GetDpi(owner).PixelsPerDip);
        }

        // ---- Iconos de los programas ----

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int PrivateExtractIconsW(string file, int index, int cx, int cy, IntPtr[] icons, int[] ids, int count, int flags);
        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
        private static readonly Dictionary<string, ImageSource> iconCache = new Dictionary<string, ImageSource>();

        public static ImageSource IconOf(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            ImageSource image;
            if (iconCache.TryGetValue(path, out image)) return image;
            try
            {
                IntPtr[] icons = new IntPtr[1];
                int[] ids = new int[1];
                if (PrivateExtractIconsW(path, 0, 64, 64, icons, ids, 1, 0) > 0 && icons[0] != IntPtr.Zero)
                {
                    image = Imaging.CreateBitmapSourceFromHIcon(icons[0], Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    image.Freeze();
                    DestroyIcon(icons[0]);
                }
            }
            catch { image = null; }
            iconCache[path] = image;
            return image;
        }
    }
}
