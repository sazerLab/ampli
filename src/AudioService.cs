using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Ampli.Interop;

namespace Ampli.Audio
{
    // ---- Fotografía del estado que consume la interfaz (solo lectura) ----

    public sealed class DeviceState
    {
        public string Id, Name, Detail;
        public int Kind;
        public bool IsDefault, Mute;
        public float Level;     // 0..5  (1 = 100 %)
        public float Peak;
        public float Reduction = 1f;
    }

    public sealed class AppState
    {
        public string Key, Name, Path, Output, Note;
        public float Level;     // 0..5
        public bool Mute, Active, IsSystem, CanBoost, Boosting;
        public float Peak;
        public float Reduction = 1f;
    }

    public sealed class Snapshot
    {
        public DeviceState[] Devices = new DeviceState[0];
        public AppState[] Apps = new AppState[0];
        public string Error;
    }

    /// <summary>
    /// Gestiona salidas, programas y motores de amplificación en un único hilo propio.
    /// La interfaz le deja peticiones y lee <see cref="Current"/>.
    /// </summary>
    public sealed class AudioService
    {
        public const float MaxLevel = 5f;
        private const float MaxTotalBoost = 10f;                // tope al combinar salida x programa
        internal static Guid EventContext = new Guid("6B1F2A51-0D1C-4B7E-9C0B-5A7A4D50A3E1");

        private sealed class Session
        {
            public DeviceEntry Device;
            public IAudioSessionControl2 Control;
            public ISimpleAudioVolume Volume;
            public IChannelAudioVolume Channels;
            public IAudioMeterInformation Meter;
            public string InstanceId;
            public int Pid;
            public AppEntry App;
            public float[] Original;                            // volumen de canales sin atenuar
            public float Factor = 1f;                           // atenuación aplicada
            public float LastMaster;
            public bool Active;
        }

        private sealed class AppEntry
        {
            public string Key, Name, Path, Note;
            public bool IsSystem, Mute;
            public float Level;
            public List<Session> Sessions = new List<Session>();
            public int Order;
        }

        private sealed class DeviceEntry
        {
            public string Id, Name, Detail;
            public int Kind;
            public bool IsDefault, Mute;
            public IAudioEndpointVolume Volume;
            public IAudioMeterInformation Meter;
            public IAudioSessionManager2 Manager;
            public SessionWatcher Watcher;
            public float Boost = 1f, LastScalar;
            public long OwnChange;
        }

        private sealed class EngineEntry
        {
            public BoostEngine Engine;
            public int Root;
            public float Boost;
            public Dictionary<Session, float> Bundle = new Dictionary<Session, float>();
            public bool Attenuate;
            public long IdleSince = -1, ClosingSince = -1, ReadyAt = -1;
            public float Peak, Reduction = 1f;
        }

        private sealed class Failure { public int Count; public long NextTry; }

        [ComVisible(true)]
        private sealed class SessionWatcher : IAudioSessionNotification, IAgileObject
        {
            private readonly AudioService owner;
            public SessionWatcher(AudioService o) { owner = o; }
            public int OnSessionCreated(IntPtr session) { owner.sessionsDirty = true; owner.wake.Set(); return 0; }
        }

        [ComVisible(true)]
        private sealed class DeviceWatcher : IMMNotificationClient, IAgileObject
        {
            private readonly AudioService owner;
            public DeviceWatcher(AudioService o) { owner = o; }
            private int Dirty() { owner.devicesDirty = true; owner.wake.Set(); return 0; }
            public int OnDeviceStateChanged(string id, int state) { return Dirty(); }
            public int OnDeviceAdded(string id) { return Dirty(); }
            public int OnDeviceRemoved(string id) { return Dirty(); }
            public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string id) { return Dirty(); }
            public int OnPropertyValueChanged(string id, PropertyKey key) { return 0; }
        }

        private readonly Thread thread;
        private readonly AutoResetEvent wake = new AutoResetEvent(false);
        private readonly ConcurrentQueue<Action> commands = new ConcurrentQueue<Action>();
        private readonly Dictionary<string, float> pendingDevices = new Dictionary<string, float>();
        private readonly Dictionary<string, float> pendingApps = new Dictionary<string, float>();
        private readonly Settings settings;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private volatile bool stopping, devicesDirty = true, sessionsDirty = true;
        private volatile Snapshot current = new Snapshot();

        private IMMDeviceEnumerator enumerator;
        private DeviceWatcher deviceWatcher;
        private List<DeviceEntry> devices = new List<DeviceEntry>();
        private readonly List<Session> sessions = new List<Session>();
        private readonly Dictionary<string, AppEntry> apps = new Dictionary<string, AppEntry>();
        private readonly List<EngineEntry> engines = new List<EngineEntry>();
        private readonly Dictionary<int, Failure> failures = new Dictionary<int, Failure>();
        private Dictionary<int, int> parents = new Dictionary<int, int>();
        private long parentsAt = -10000;
        private int nextOrder;
        private readonly int ownPid = Process.GetCurrentProcess().Id;
        private string lastError;
        private bool guardianStarted;

        public AudioService(Settings s)
        {
            settings = s;
            thread = new Thread(Run);
            thread.Name = "Ampli servicio";
            thread.IsBackground = true;
            thread.SetApartmentState(ApartmentState.MTA);
        }

        public Snapshot Current { get { return current; } }

        /// <summary>Modo Potente: afecta a todo lo que esté por encima del 100 %.</summary>
        public bool Powerful
        {
            get { return settings.Powerful; }
            set { settings.Powerful = value; wake.Set(); }
        }

        public void Start() { thread.Start(); }

        /// <summary>Para todo y devuelve a cada programa su volumen original.</summary>
        public void Stop()
        {
            if (stopping) return;
            stopping = true;
            wake.Set();
            if (thread.IsAlive) thread.Join(4000);
        }

        // ---- Peticiones desde la interfaz ----

        public void SetDeviceLevel(string id, float level)
        {
            lock (pendingDevices) pendingDevices[id] = level;
            wake.Set();
        }

        public void SetAppLevel(string key, float level)
        {
            lock (pendingApps) pendingApps[key] = level;
            wake.Set();
        }

        public void SetDeviceMute(string id, bool mute)
        {
            Post(delegate
            {
                DeviceEntry d = devices.Find(delegate(DeviceEntry x) { return x.Id == id; });
                if (d == null) return;
                Guid c = EventContext;
                d.Volume.SetMute(mute, ref c);
                d.Mute = mute;
            });
        }

        public void SetAppMute(string key, bool mute)
        {
            Post(delegate
            {
                AppEntry a;
                if (!apps.TryGetValue(key, out a)) return;
                Guid c = EventContext;
                foreach (Session s in a.Sessions) s.Volume.SetMute(mute, ref c);
                a.Mute = mute;
            });
        }

        public void SetDefaultDevice(string id)
        {
            Post(delegate
            {
                IPolicyConfig policy = (IPolicyConfig)new PolicyConfigCom();
                int hr = policy.SetDefaultEndpoint(id, ERole.Console);
                if (hr >= 0) policy.SetDefaultEndpoint(id, ERole.Multimedia);
                Core.Release(policy);
                if (hr < 0) lastError = "Windows no ha permitido cambiar la salida predeterminada.";
                devicesDirty = true;
            });
        }

        /// <summary>Vuelve a poner al 100 % todo lo que estuviera amplificado.</summary>
        public void ResetBoosts()
        {
            Post(delegate
            {
                foreach (DeviceEntry d in devices) if (d.Boost > 1f) ApplyDevice(d, 1f);
                foreach (AppEntry a in apps.Values) if (a.Level > 1f) ApplyApp(a, 1f);
            });
        }

        private void Post(Action action) { commands.Enqueue(action); wake.Set(); }
        private long Now { get { return clock.ElapsedMilliseconds; } }

        // ---- Hilo del servicio ----

        private void Run()
        {
            try
            {
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                deviceWatcher = new DeviceWatcher(this);
                enumerator.RegisterEndpointNotificationCallback(deviceWatcher);
                long nextPoll = 0, nextSessions = 0, nextSnapshot = 0;
                while (!stopping)
                {
                    wake.WaitOne(20);
                    try
                    {
                        if (devicesDirty) { devicesDirty = false; RefreshDevices(); sessionsDirty = true; }
                        if (sessionsDirty || Now >= nextSessions) { sessionsDirty = false; RefreshSessions(); nextSessions = Now + 2000; }
                        DrainCommands();
                        if (Now >= nextPoll) { PollVolumes(); nextPoll = Now + 80; }
                        UpdateEngines();
                        if (Now >= nextSnapshot) { Publish(); nextSnapshot = Now + 30; }
                        settings.SaveIfDue();
                    }
                    catch (Exception ex)
                    {
                        // Un dispositivo que desaparece a mitad de una llamada no debe tumbar el servicio.
                        lastError = ex.Message;
                        devicesDirty = true;
                        Thread.Sleep(250);
                    }
                }
            }
            catch (Exception ex)
            {
                Snapshot s = new Snapshot();
                s.Error = "No se puede acceder al audio de Windows: " + ex.Message;
                current = s;
            }
            finally { Shutdown(); }
        }

        private void Shutdown()
        {
            foreach (EngineEntry e in engines) e.Engine.Disarm();
            if (engines.Count > 0) Thread.Sleep(60);
            foreach (Session s in sessions) { try { SetFactor(s, 1f); } catch { } }
            foreach (EngineEntry e in engines) e.Engine.Stop();
            foreach (EngineEntry e in engines) e.Engine.Join(500);
            foreach (Session s in sessions) Marshal.FinalReleaseComObject(s.Control);
            try { if (enumerator != null) enumerator.UnregisterEndpointNotificationCallback(deviceWatcher); } catch { }
            settings.Save();
        }

        private void DrainCommands()
        {
            KeyValuePair<string, float>[] dev, app;
            lock (pendingDevices) { dev = ToArray(pendingDevices); pendingDevices.Clear(); }
            lock (pendingApps) { app = ToArray(pendingApps); pendingApps.Clear(); }
            foreach (KeyValuePair<string, float> p in dev)
            {
                DeviceEntry d = devices.Find(delegate(DeviceEntry x) { return x.Id == p.Key; });
                if (d != null) ApplyDevice(d, p.Value);
            }
            foreach (KeyValuePair<string, float> p in app)
            {
                AppEntry a;
                if (apps.TryGetValue(p.Key, out a)) ApplyApp(a, p.Value);
            }
            Action action;
            while (commands.TryDequeue(out action)) action();
        }

        private static KeyValuePair<string, float>[] ToArray(Dictionary<string, float> d)
        {
            KeyValuePair<string, float>[] r = new KeyValuePair<string, float>[d.Count];
            int i = 0;
            foreach (KeyValuePair<string, float> p in d) r[i++] = p;
            return r;
        }

        private static float Clamp(float v, float min, float max) { return v < min ? min : (v > max ? max : v); }

        private void ApplyDevice(DeviceEntry d, float level)
        {
            level = Clamp(level, 0f, MaxLevel);
            Guid c = EventContext;
            d.Boost = Math.Max(1f, level);
            d.Volume.SetMasterVolumeLevelScalar(Math.Min(1f, level), ref c);
            d.LastScalar = Math.Min(1f, level);
            d.OwnChange = Now;
            settings.SetDevice(d.Id, d.Boost);
        }

        private void ApplyApp(AppEntry a, float level)
        {
            level = Clamp(level, 0f, a.IsSystem ? 1f : MaxLevel);
            a.Level = level;
            foreach (Session s in a.Sessions) SetMaster(s, Math.Min(1f, level));
            settings.SetApp(a.Key, level);
        }

        private static void SetMaster(Session s, float value)
        {
            Guid c = EventContext;
            s.Volume.SetMasterVolume(value, ref c);
            s.LastMaster = value;
        }

        // ---- Salidas ----

        private void RefreshDevices()
        {
            string defaultId = null;
            IMMDevice def;
            if (enumerator.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Multimedia, out def) == 0 && def != null)
            {
                def.GetId(out defaultId);
                Core.Release(def);
            }

            IMMDeviceCollection list;
            Core.Check(enumerator.EnumAudioEndpoints(EDataFlow.Render, Core.DeviceStateActive, out list), "Enumerar salidas");
            int count;
            list.GetCount(out count);
            List<DeviceEntry> updated = new List<DeviceEntry>();
            for (int i = 0; i < count; i++)
            {
                IMMDevice dev;
                if (list.Item(i, out dev) != 0) continue;
                string id;
                dev.GetId(out id);
                DeviceEntry entry = devices.Find(delegate(DeviceEntry x) { return x.Id == id; });
                if (entry == null) entry = OpenDevice(dev, id);
                Core.Release(dev);
                if (entry == null) continue;
                entry.IsDefault = id == defaultId;
                updated.Add(entry);
            }
            Core.Release(list);

            foreach (DeviceEntry old in devices)
            {
                if (updated.Contains(old)) continue;
                try { old.Manager.UnregisterSessionNotification(old.Watcher); } catch { }
                foreach (Session s in sessions.FindAll(delegate(Session x) { return x.Device == old; })) RemoveSession(s);
                Core.Release(old.Volume); Core.Release(old.Meter); Core.Release(old.Manager);
            }
            devices = updated;
        }

        private DeviceEntry OpenDevice(IMMDevice dev, string id)
        {
            DeviceEntry d = new DeviceEntry();
            d.Id = id;
            d.Volume = Core.Activate<IAudioEndpointVolume>(dev);
            d.Meter = Core.Activate<IAudioMeterInformation>(dev);
            d.Manager = Core.Activate<IAudioSessionManager2>(dev);
            if (d.Volume == null || d.Meter == null || d.Manager == null) return null;

            IPropertyStore store;
            if (dev.OpenPropertyStore(0, out store) == 0)
            {
                d.Name = Core.ReadString(store, Core.KeyDeviceDesc);
                d.Detail = Core.ReadString(store, Core.KeyInterfaceName);
                d.Kind = Core.ReadInt(store, Core.KeyFormFactor, 1);
                if (d.Name == null) d.Name = Core.ReadString(store, Core.KeyFriendlyName);
                Core.Release(store);
            }
            if (d.Name == null) d.Name = "Salida de audio";
            if (d.Detail == null) d.Detail = "";

            d.Volume.GetMasterVolumeLevelScalar(out d.LastScalar);
            d.Volume.GetMute(out d.Mute);
            // El refuerzo guardado solo se recupera si la salida sigue a tope, como se dejó.
            if (d.LastScalar > 0.99f) d.Boost = Clamp(settings.GetDevice(id), 1f, MaxLevel);
            d.Watcher = new SessionWatcher(this);
            d.Manager.RegisterSessionNotification(d.Watcher);
            return d;
        }

        // ---- Programas ----

        private void RefreshSessions()
        {
            foreach (Session s in sessions.ToArray())
            {
                int state;
                if (s.Control.GetState(out state) != 0 || state == SessionState.Expired) RemoveSession(s);
                else s.Active = state == SessionState.Active;
            }

            foreach (DeviceEntry d in devices)
            {
                IAudioSessionEnumerator list;
                if (d.Manager.GetSessionEnumerator(out list) != 0) continue;
                int count;
                list.GetCount(out count);
                for (int i = 0; i < count; i++)
                {
                    IAudioSessionControl2 control;
                    if (list.GetSession(i, out control) != 0 || control == null) continue;
                    if (!TryAdopt(d, control)) Core.Release(control);
                }
                Core.Release(list);
            }
        }

        private bool TryAdopt(DeviceEntry d, IAudioSessionControl2 control)
        {
            int state, pid;
            if (control.GetState(out state) != 0 || state == SessionState.Expired) return false;
            control.GetProcessId(out pid);
            if (pid == ownPid) return false;
            string instance;
            if (control.GetSessionInstanceIdentifier(out instance) != 0) return false;
            if (sessions.Exists(delegate(Session x) { return x.InstanceId == instance && x.Device == d; })) return false;

            Session s = new Session();
            s.Device = d;
            s.Control = control;
            s.Volume = control as ISimpleAudioVolume;
            s.Channels = control as IChannelAudioVolume;
            s.Meter = control as IAudioMeterInformation;
            if (s.Volume == null) return false;
            s.InstanceId = instance;
            s.Pid = pid;
            s.Active = state == SessionState.Active;
            bool system = control.IsSystemSoundsSession() == 0;

            ReadOriginalChannels(s);
            s.Volume.GetMasterVolume(out s.LastMaster);

            string path = system ? null : Processes.PathOf(pid);
            string key = system ? "sistema" : (path != null ? path.ToLowerInvariant() : "pid" + pid);
            AppEntry app;
            if (!apps.TryGetValue(key, out app))
            {
                app = new AppEntry();
                app.Key = key;
                app.Path = path;
                app.IsSystem = system;
                app.Name = system ? "Sonidos del sistema" : Processes.NameOf(pid, path);
                app.Order = nextOrder++;
                app.Level = s.LastMaster;
                float saved = settings.GetApp(key);
                if (!system && saved > 1f && s.LastMaster > 0.99f) app.Level = Clamp(saved, 1f, MaxLevel);
                s.Volume.GetMute(out app.Mute);
                apps[key] = app;
            }
            else if (app.Sessions.Count > 0)
            {
                // El programa ya tiene fader (p. ej. acaba de cambiar de salida): manda lo que marca el fader.
                Guid c = EventContext;
                SetMaster(s, Math.Min(1f, app.Level));
                s.Volume.SetMute(app.Mute, ref c);
            }
            s.App = app;
            app.Sessions.Add(s);
            sessions.Add(s);
            return true;
        }

        private void ReadOriginalChannels(Session s)
        {
            int n;
            if (s.Channels == null || s.Channels.GetChannelCount(out n) != 0 || n <= 0) { s.Channels = null; return; }
            float[] v = new float[n];
            if (s.Channels.GetAllVolumes(n, v) != 0) { s.Channels = null; return; }
            if (LooksAttenuated(v))
            {
                // Quedó atenuado por un cierre brusco anterior: se cura solo.
                for (int i = 0; i < n; i++) v[i] = 1f;
                Guid c = EventContext;
                s.Channels.SetAllVolumes(n, v, ref c);
            }
            s.Original = v;
        }

        private static bool LooksAttenuated(float[] v)
        {
            bool any = false;
            foreach (float f in v)
            {
                if (f > BoostEngine.Attenuation * 1.05f) return false;
                if (f > 0f) any = true;
            }
            return any;
        }

        private void RemoveSession(Session s)
        {
            // Restaurar y soltar la sesión caducada hace que Windows guarde el volumen bueno para la próxima vez.
            try { SetFactor(s, 1f); } catch { }
            sessions.Remove(s);
            s.App.Sessions.Remove(s);
            if (s.App.Sessions.Count == 0) apps.Remove(s.App.Key);
            foreach (EngineEntry e in engines) e.Bundle.Remove(s);
            try { Marshal.FinalReleaseComObject(s.Control); } catch { }
        }

        private void SetFactor(Session s, float factor)
        {
            if (s.Channels == null || s.Factor == factor) return;
            WriteFactor(s, factor);
        }

        private static void WriteFactor(Session s, float factor)
        {
            float[] v = new float[s.Original.Length];
            for (int i = 0; i < v.Length; i++) v[i] = s.Original[i] * factor;
            Guid c = EventContext;
            s.Channels.SetAllVolumes(v.Length, v, ref c);
            s.Factor = factor;
        }

        // ---- Cambios hechos desde fuera (teclado, mezclador de Windows, el propio programa) ----

        private void PollVolumes()
        {
            foreach (DeviceEntry d in devices)
            {
                float v;
                if (d.Volume.GetMasterVolumeLevelScalar(out v) != 0) { devicesDirty = true; continue; }
                d.Volume.GetMute(out d.Mute);
                if (Math.Abs(v - d.LastScalar) <= 0.004f) continue;
                float drop = d.LastScalar - v;
                d.LastScalar = v;
                if (Now - d.OwnChange < 700 || d.Boost <= 1f) continue;    // eco de nuestro propio cambio
                // Con refuerzo activo, "bajar volumen" del teclado baja primero el refuerzo, poco a poco.
                if (drop > 0f && drop <= 0.12f) ApplyDevice(d, Math.Max(1f, d.Boost - Math.Max(0.1f, drop * 5f)));
                else { d.Boost = 1f; settings.SetDevice(d.Id, 1f); }
            }

            bool expired = false;
            foreach (Session s in sessions)
            {
                int state;
                if (s.Control.GetState(out state) != 0 || state == SessionState.Expired) { expired = true; continue; }
                s.Active = state == SessionState.Active;

                float v;
                if (s.Volume.GetMasterVolume(out v) == 0 && Math.Abs(v - s.LastMaster) > 0.002f)
                {
                    s.LastMaster = v;
                    if (s.App.Level <= 1f || v < 0.995f) { s.App.Level = v; settings.SetApp(s.App.Key, v); }
                }
                if (s.Factor != 1f && s.Channels != null)
                {
                    float now;
                    if (s.Channels.GetChannelVolume(0, out now) == 0 && Math.Abs(now - s.Original[0] * s.Factor) > 0.0005f)
                        WriteFactor(s, s.Factor);
                }
            }
            foreach (AppEntry a in apps.Values)
            {
                bool all = a.Sessions.Count > 0;
                foreach (Session s in a.Sessions)
                {
                    bool m;
                    s.Volume.GetMute(out m);
                    if (!m) all = false;
                }
                a.Mute = all;
            }
            if (expired) sessionsDirty = true;
        }

        // ---- Motores de amplificación ----

        private static float BoostOf(Session s)
        {
            if (s.App.IsSystem || s.Channels == null) return 1f;
            return Math.Min(MaxTotalBoost, Math.Max(1f, s.App.Level) * s.Device.Boost);
        }

        private void UpdateEngines()
        {
            Dictionary<int, float> wanted = new Dictionary<int, float>();
            foreach (Session s in sessions)
            {
                float g = BoostOf(s);
                if (g <= 1.0005f) continue;
                float old;
                if (!wanted.TryGetValue(s.Pid, out old) || g > old) wanted[s.Pid] = g;
            }

            if (wanted.Count > 0 && Now - parentsAt > 1000) { parents = Processes.Parents(); parentsAt = Now; descendantCache.Clear(); }

            // La captura de un proceso incluye a sus hijos: si padre e hijo se amplifican, basta el motor del padre.
            List<int> roots = new List<int>();
            foreach (int pid in wanted.Keys)
            {
                bool covered = false;
                foreach (int other in wanted.Keys) if (other != pid && Descends(pid, other)) { covered = true; break; }
                if (!covered) roots.Add(pid);
            }

            foreach (int root in roots)
            {
                Session main = null;
                float max = 1f;
                Dictionary<Session, float> bundle = new Dictionary<Session, float>();
                foreach (Session s in sessions)
                {
                    if (s.Pid != root && !(s.Pid != 0 && Descends(s.Pid, root))) continue;
                    float g = BoostOf(s);
                    bundle[s] = g;
                    if (g > max) max = g;
                    if (s.Pid == root && (main == null || (s.Active && !main.Active))) main = s;
                }
                if (main == null) continue;

                EngineEntry e = engines.Find(delegate(EngineEntry x) { return x.Root == root && x.ClosingSince < 0; });
                if (e != null && e.Engine.DeviceId != main.Device.Id && main.Active) { Drop(e); e = null; }
                if (e == null)
                {
                    Failure f;
                    if (failures.TryGetValue(root, out f) && (f.Count >= 3 || Now < f.NextTry)) continue;
                    e = new EngineEntry();
                    e.Root = root;
                    e.Engine = new BoostEngine(root, main.Device.Id);
                    e.Engine.Start();
                    engines.Add(e);
                    StartGuardian();
                }
                e.IdleSince = -1;
                e.Bundle = bundle;
                e.Boost = max;
            }

            foreach (EngineEntry e in engines.ToArray())
            {
                if (e.Engine.Failed) { OnEngineFailed(e); continue; }

                bool needed = roots.Contains(e.Root);
                if (!needed && e.ClosingSince < 0)
                {
                    bool gone = !sessions.Exists(delegate(Session s) { return s.Pid == e.Root; });
                    bool overlapped = false;
                    foreach (EngineEntry o in engines) if (o != e && o.ClosingSince < 0 && Descends(e.Root, o.Root)) overlapped = true;
                    if (gone || overlapped) { Drop(e); continue; }
                    // Se espera un poco antes de apagarlo, para no dar cortes mientras se arrastra el control.
                    foreach (Session s in new List<Session>(e.Bundle.Keys)) e.Bundle[s] = 1f;
                    e.Boost = 1f;
                    if (e.IdleSince < 0) e.IdleSince = Now;
                    else if (Now - e.IdleSince > 1500) { e.ClosingSince = Now; e.Engine.Disarm(); }
                }
                if (e.ClosingSince >= 0)
                {
                    long t = Now - e.ClosingSince;
                    if (t > 60) e.Attenuate = false;
                    if (t > 140) { Drop(e); continue; }
                }
                else if (e.Engine.Ready && !e.Attenuate)
                {
                    e.Attenuate = true;
                    e.ReadyAt = Now;
                }
                e.Engine.SetBoost(e.Boost);
                e.Engine.SetPowerful(settings.Powerful);
            }

            foreach (Session s in sessions)
            {
                float factor = 1f;
                foreach (EngineEntry e in engines)
                {
                    float g;
                    if (e.Attenuate && e.Bundle.TryGetValue(s, out g)) factor = BoostEngine.Attenuation * g / e.Boost;
                }
                SetFactor(s, factor);
            }
            foreach (EngineEntry e in engines) if (e.Attenuate && e.ClosingSince < 0) e.Engine.Arm();
        }

        private readonly Dictionary<long, bool> descendantCache = new Dictionary<long, bool>();

        private bool Descends(int pid, int ancestor)
        {
            if (pid == ancestor || pid == 0 || ancestor == 0) return false;
            long key = ((long)pid << 32) | (uint)ancestor;
            bool r;
            if (!descendantCache.TryGetValue(key, out r))
            {
                r = Processes.IsDescendant(parents, pid, ancestor);
                descendantCache[key] = r;
            }
            return r;
        }

        private void Drop(EngineEntry e)
        {
            e.Engine.Stop();
            engines.Remove(e);
        }

        private void OnEngineFailed(EngineEntry e)
        {
            engines.Remove(e);
            Failure f;
            if (!failures.TryGetValue(e.Root, out f)) { f = new Failure(); failures[e.Root] = f; }
            // Si llevaba rato funcionando (p. ej. se desconectó la salida) no cuenta como programa imposible.
            if (e.ReadyAt >= 0 && Now - e.ReadyAt > 5000) f.Count = 0;
            f.Count++;
            f.NextTry = Now + 1200;
            if (f.Count >= 3)
                foreach (Session s in sessions)
                    if (s.Pid == e.Root) s.App.Note = "Windows no deja amplificar este programa (" + e.Engine.Error + ")";
            devicesDirty = true;
        }

        /// <summary>
        /// Proceso vigilante: si Ampli muere de golpe, devuelve el volumen a los programas que estuvieran atenuados.
        /// </summary>
        private void StartGuardian()
        {
            if (guardianStarted) return;
            guardianStarted = true;
            try
            {
                ProcessStartInfo info = new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, "--vigilante " + ownPid);
                info.UseShellExecute = false;
                info.CreateNoWindow = true;
                using (Process p = Process.Start(info)) { }
            }
            catch { }
        }

        internal static void RunGuardian(int parentPid)
        {
            try { using (Process p = Process.GetProcessById(parentPid)) p.WaitForExit(); } catch { }
            Thread.Sleep(300);
            // Si ya hay otro Ampli en marcha, él mismo se ocupa de curar las sesiones.
            Mutex other;
            if (Mutex.TryOpenExisting(Program.MutexName, out other)) { other.Dispose(); return; }

            IMMDeviceEnumerator en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            IMMDeviceCollection list;
            if (en.EnumAudioEndpoints(EDataFlow.Render, Core.DeviceStateActive, out list) != 0) return;
            int n;
            list.GetCount(out n);
            for (int i = 0; i < n; i++)
            {
                IMMDevice dev;
                if (list.Item(i, out dev) != 0) continue;
                IAudioSessionManager2 m = Core.Activate<IAudioSessionManager2>(dev);
                IAudioSessionEnumerator se;
                if (m == null || m.GetSessionEnumerator(out se) != 0) continue;
                int c;
                se.GetCount(out c);
                for (int k = 0; k < c; k++)
                {
                    IAudioSessionControl2 control;
                    if (se.GetSession(k, out control) != 0) continue;
                    IChannelAudioVolume ch = control as IChannelAudioVolume;
                    int channels;
                    if (ch != null && ch.GetChannelCount(out channels) == 0 && channels > 0)
                    {
                        float[] v = new float[channels];
                        if (ch.GetAllVolumes(channels, v) == 0 && LooksAttenuated(v))
                        {
                            for (int j = 0; j < channels; j++) v[j] = 1f;
                            Guid g = EventContext;
                            ch.SetAllVolumes(channels, v, ref g);
                        }
                    }
                    Marshal.FinalReleaseComObject(control);
                }
            }
        }

        /// <summary>Resumen de los motores en marcha, para diagnóstico.</summary>
        internal string DebugInfo()
        {
            string s = engines.Count + " motores";
            foreach (EngineEntry e in engines.ToArray())
                s += " [pid " + e.Root + ", x" + e.Boost + ", cortes " + e.Engine.Underruns + ", recortes " + e.Engine.Trims + ", guardia " + e.Engine.Guards + ", cola " + e.Engine.QueuedMs + " ms, peor espera " + e.Engine.TakeWorstWait().ToString("F0") + " ms]";
            return s;
        }

        // ---- Fotografía para la interfaz ----

        private void Publish()
        {
            Snapshot snap = new Snapshot();
            foreach (EngineEntry e in engines) { e.Peak = e.Engine.TakePeak(); e.Reduction = e.Engine.TakeReduction(); }

            snap.Devices = new DeviceState[devices.Count];
            for (int i = 0; i < devices.Count; i++)
            {
                DeviceEntry d = devices[i];
                DeviceState s = new DeviceState();
                s.Id = d.Id; s.Name = d.Name; s.Detail = d.Detail; s.Kind = d.Kind;
                s.IsDefault = d.IsDefault; s.Mute = d.Mute;
                s.Level = d.Boost > 1f ? d.Boost : d.LastScalar;
                d.Meter.GetPeakValue(out s.Peak);
                foreach (EngineEntry e in engines) if (e.Engine.DeviceId == d.Id && e.Reduction < s.Reduction) s.Reduction = e.Reduction;
                snap.Devices[i] = s;
            }

            List<AppEntry> ordered = new List<AppEntry>(apps.Values);
            ordered.Sort(delegate(AppEntry a, AppEntry b)
            {
                if (a.IsSystem != b.IsSystem) return a.IsSystem ? 1 : -1;
                return a.Order.CompareTo(b.Order);
            });
            snap.Apps = new AppState[ordered.Count];
            for (int i = 0; i < ordered.Count; i++)
            {
                AppEntry a = ordered[i];
                AppState s = new AppState();
                s.Key = a.Key; s.Name = a.Name; s.Path = a.Path; s.Note = a.Note;
                s.Level = a.Level; s.Mute = a.Mute; s.IsSystem = a.IsSystem;
                s.CanBoost = !a.IsSystem && a.Note == null;
                foreach (Session x in a.Sessions)
                {
                    if (x.Active) s.Active = true;
                    if (s.Output == null || x.Active) s.Output = x.Device.Name + (x.Device.Detail.Length > 0 ? " · " + x.Device.Detail : "");
                    float p = 0f;
                    EngineEntry owner = null;
                    foreach (EngineEntry e in engines) if (e.Attenuate && e.Bundle.ContainsKey(x)) owner = e;
                    if (owner != null)
                    {
                        s.Boosting = true;
                        p = owner.Peak;
                        if (owner.Reduction < s.Reduction) s.Reduction = owner.Reduction;
                    }
                    else if (x.Meter != null) x.Meter.GetPeakValue(out p);
                    if (p > s.Peak) s.Peak = p;
                }
                snap.Apps[i] = s;
            }
            snap.Error = lastError;
            lastError = null;
            current = snap;
        }
    }
}
