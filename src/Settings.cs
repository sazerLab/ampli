using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Win32;

namespace Ampli.Audio
{
    /// <summary>Recuerda los refuerzos por encima del 100 % (lo demás ya lo guarda Windows).</summary>
    public sealed class Settings
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private readonly string file;
        private readonly object sync = new object();
        private readonly Dictionary<string, float> apps = new Dictionary<string, float>();
        private readonly Dictionary<string, float> devices = new Dictionary<string, float>();
        private volatile bool trayNoticeShown, powerful;
        private DateTime due = DateTime.MaxValue;

        public Settings()
        {
            file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Ampli", "ajustes.txt");
            try
            {
                if (!File.Exists(file)) return;
                foreach (string line in File.ReadAllLines(file, Encoding.UTF8))
                {
                    string[] p = line.Split('\t');
                    if (p.Length == 2 && p[0] == "aviso") { trayNoticeShown = p[1] == "1"; continue; }
                    if (p.Length == 2 && p[0] == "potente") { powerful = p[1] == "1"; continue; }
                    float v;
                    if (p.Length != 3 || !float.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out v)) continue;
                    if (float.IsNaN(v) || v <= 1f || v > AudioService.MaxLevel) continue;
                    if (p[0] == "programa") apps[p[1]] = v;
                    else if (p[0] == "salida") devices[p[1]] = v;
                }
            }
            catch { }
        }

        public float GetApp(string key) { lock (sync) return Get(apps, key); }
        public float GetDevice(string id) { lock (sync) return Get(devices, id); }
        public void SetApp(string key, float level) { lock (sync) Set(apps, key, level); }
        public void SetDevice(string id, float level) { lock (sync) Set(devices, id, level); }

        public bool TrayNoticeShown
        {
            get { return trayNoticeShown; }
            set { lock (sync) { trayNoticeShown = value; due = DateTime.UtcNow; } }
        }

        public bool Powerful
        {
            get { return powerful; }
            set { lock (sync) { if (powerful == value) return; powerful = value; due = DateTime.UtcNow; } }
        }

        private static float Get(Dictionary<string, float> d, string key)
        {
            float v;
            return d.TryGetValue(key, out v) ? v : 1f;
        }

        private void Set(Dictionary<string, float> d, string key, float level)
        {
            if (level > 1f) { if (Get(d, key) == level) return; d[key] = level; }
            else if (!d.Remove(key)) return;
            due = DateTime.UtcNow.AddSeconds(1);
        }

        public void SaveIfDue()
        {
            lock (sync) if (DateTime.UtcNow < due) return;
            Save();
        }

        public void Save()
        {
            lock (sync)
            {
                if (due == DateTime.MaxValue) return;
                due = DateTime.MaxValue;
                StringBuilder sb = new StringBuilder();
                sb.Append("aviso\t").Append(trayNoticeShown ? "1" : "0").AppendLine();
                sb.Append("potente\t").Append(powerful ? "1" : "0").AppendLine();
                foreach (KeyValuePair<string, float> p in devices) Line(sb, "salida", p);
                foreach (KeyValuePair<string, float> p in apps) Line(sb, "programa", p);
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file));
                    File.WriteAllText(file, sb.ToString(), Encoding.UTF8);
                }
                catch { }
            }
        }

        private static void Line(StringBuilder sb, string kind, KeyValuePair<string, float> p)
        {
            sb.Append(kind).Append('\t').Append(p.Key).Append('\t').Append(p.Value.ToString("0.###", CultureInfo.InvariantCulture)).AppendLine();
        }

        // ---- Arranque con Windows (solo si el usuario lo activa) ----

        public static bool StartsWithWindows
        {
            get
            {
                try { using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue("Ampli") != null; }
                catch { return false; }
            }
            set
            {
                try
                {
                    using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                    {
                        if (value) k.SetValue("Ampli", "\"" + System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName + "\" --bandeja");
                        else k.DeleteValue("Ampli", false);
                    }
                }
                catch { }
            }
        }
    }
}
