using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Ampli.Audio
{
    /// <summary>Datos de los procesos: ruta, nombre visible y parentesco.</summary>
    internal static class Processes
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry
        {
            public int Size, Usage, Pid;
            public IntPtr HeapId;
            public int ModuleId, Threads, ParentPid, Priority, Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Exe;
        }

        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(int flags, int pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry entry);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry entry);
        [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(int access, bool inherit, int pid);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll")] private static extern bool GetProcessTimes(IntPtr h, out long creation, out long exit, out long kernel, out long user);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageNameW(IntPtr h, int flags, StringBuilder name, ref int size);

        private const int QueryLimited = 0x1000;

        public static string PathOf(int pid)
        {
            IntPtr h = OpenProcess(QueryLimited, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                StringBuilder sb = new StringBuilder(1024);
                int size = sb.Capacity;
                return QueryFullProcessImageNameW(h, 0, sb, ref size) ? sb.ToString() : null;
            }
            finally { CloseHandle(h); }
        }

        public static string NameOf(int pid, string path)
        {
            if (path != null)
            {
                try
                {
                    FileVersionInfo info = FileVersionInfo.GetVersionInfo(path);
                    string text = info.FileDescription;
                    if (string.IsNullOrWhiteSpace(text)) text = info.ProductName;
                    if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
                }
                catch { }
                return Path.GetFileNameWithoutExtension(path);
            }
            try { using (Process p = Process.GetProcessById(pid)) return p.ProcessName; }
            catch { return "Programa " + pid; }
        }

        private static long CreationTime(int pid)
        {
            IntPtr h = OpenProcess(QueryLimited, false, pid);
            if (h == IntPtr.Zero) return 0;
            long creation, a, b, c;
            bool ok = GetProcessTimes(h, out creation, out a, out b, out c);
            CloseHandle(h);
            return ok ? creation : 0;
        }

        public static Dictionary<int, int> Parents()
        {
            Dictionary<int, int> map = new Dictionary<int, int>();
            IntPtr snap = CreateToolhelp32Snapshot(2, 0);
            if (snap == new IntPtr(-1)) return map;
            try
            {
                ProcessEntry e = new ProcessEntry();
                e.Size = Marshal.SizeOf(typeof(ProcessEntry));
                if (Process32FirstW(snap, ref e))
                    do { map[e.Pid] = e.ParentPid; } while (Process32NextW(snap, ref e));
            }
            finally { CloseHandle(snap); }
            return map;
        }

        /// <summary>
        /// Indica si un proceso desciende de otro. Compara las fechas de creación porque Windows
        /// reutiliza los números de proceso y el "padre" anotado puede ser otro programa distinto.
        /// </summary>
        public static bool IsDescendant(Dictionary<int, int> parents, int pid, int ancestor)
        {
            int current = pid;
            for (int depth = 0; depth < 32; depth++)
            {
                int parent;
                if (!parents.TryGetValue(current, out parent) || parent == 0 || parent == current) return false;
                long childTime = CreationTime(current), parentTime = CreationTime(parent);
                if (childTime == 0 || parentTime == 0 || parentTime > childTime) return false;
                if (parent == ancestor) return true;
                current = parent;
            }
            return false;
        }
    }
}
