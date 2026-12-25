using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using MouseMapper.Core.Lighting;
using MouseMapper.Core.Storage;

namespace MouseMapper.Platform.Lighting
{
    /// <summary>A connected device whose lights can be set, as the pages see it.</summary>
    public sealed class LightingDevice
    {
        internal ILampTarget Hid;
        internal bool Controlled;
        internal int Failures;
        internal long LastSentMs = long.MinValue;
        internal Rgb[] Frame, Sent;
        internal double EffectStart;
        internal LightEffect LastEffect;

        public string Key { get; internal set; }
        public string Name { get; internal set; }
        public string KindName { get; internal set; }
        /// <summary>The device describes itself as a keyboard.</summary>
        public bool IsKeyboard { get; internal set; }
        /// <summary>false: one fixed colour, only the brightness can be set.</summary>
        public bool FullColor { get; internal set; }
        public int LampCount { get; internal set; }
        /// <summary>Size of the lit area in millimetres.</summary>
        public double Width { get; internal set; }
        public double Height { get; internal set; }
        public IReadOnlyList<LampDescription> Lamps { get; internal set; }
        /// <summary>Lamp positions scaled to 0..1, in the order of <see cref="Lamps"/>.</summary>
        public LampPoint[] Points { get; internal set; }
    }

    /// <summary>
    /// Finds lighting devices and keeps sending them the colours of their profile from a background thread.
    /// Devices whose profile says "leave as it is" are never written to.
    /// </summary>
    public sealed class LightingEngine : IDisposable
    {
        private const int FrameMs = 33, StaticRefreshMs = 2000, RescanMs = 5000;

        private readonly object _gate = new object();
        private readonly List<LightingDevice> _devices = new List<LightingDevice>();
        private readonly HashSet<string> _failedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, LightingProfile> _profiles = new Dictionary<string, LightingProfile>(StringComparer.OrdinalIgnoreCase);
        private readonly List<long> _pulses = new List<long>();
        private readonly bool[] _keyDown = new bool[256];
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private Thread _thread;
        private volatile bool _stop, _rescan = true;

        /// <summary>Raised on the lighting thread when a device appeared or went away.</summary>
        public event Action DevicesChanged;

        public IReadOnlyList<LightingDevice> Devices
        {
            get { lock (_gate) return _devices.ToList(); }
        }

        public void Start()
        {
            if (_thread != null) return;
            _thread = new Thread(Run) { IsBackground = true, Name = "Lighting" };
            _thread.Start();
        }

        /// <summary>Look for devices again soon (call when something was plugged in or out).</summary>
        public void Rescan()
        {
            lock (_gate) _failedPaths.Clear();
            _rescan = true;
        }

        public void SetProfiles(IEnumerable<LightingProfile> profiles)
        {
            var map = new Dictionary<string, LightingProfile>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in profiles ?? Enumerable.Empty<LightingProfile>())
                if (p?.DeviceKey != null) map[p.DeviceKey] = p.Clone();
            lock (_gate) _profiles = map;
        }

        /// <summary>The colours last calculated for a device (for the on-screen preview), or null when it is left alone.</summary>
        public Rgb[] CurrentFrame(string deviceKey)
        {
            lock (_gate)
            {
                var device = _devices.FirstOrDefault(d => string.Equals(d.Key, deviceKey, StringComparison.OrdinalIgnoreCase));
                return device?.Controlled == true && device.Frame != null ? (Rgb[])device.Frame.Clone() : null;
            }
        }

        private void Run()
        {
            long lastScan = long.MinValue;
            while (!_stop)
            {
                long now = _clock.ElapsedMilliseconds;
                try
                {
                    if (_rescan || now - lastScan >= RescanMs)
                    {
                        _rescan = false;
                        lastScan = now;
                        Scan();
                    }
                    Tick(now);
                }
                catch (Exception ex) { Log.Error("Lighting", ex); }
                int spent = (int)(_clock.ElapsedMilliseconds - now);
                Thread.Sleep(Math.Max(5, FrameMs - spent));
            }
            HandBack();
        }

        private void Scan()
        {
            List<string> paths, logitech;
            try
            {
                paths = HidLampArray.FindPaths();
                logitech = LogitechLed.FindPaths();
                paths.AddRange(logitech);
            }
            catch (Exception ex) { Log.Error("Looking for lighting devices", ex); return; }
            bool changed = false;
            lock (_gate)
            {
                for (int i = _devices.Count - 1; i >= 0; i--)
                {
                    if (paths.Contains(_devices[i].Hid.Path, StringComparer.OrdinalIgnoreCase) && _devices[i].Failures < 10) continue;
                    Log.Write("Lighting device gone: " + _devices[i].Name);
                    _devices[i].Hid.Dispose();
                    _devices.RemoveAt(i);
                    changed = true;
                }
                foreach (var path in paths)
                {
                    if (_failedPaths.Contains(path) || _devices.Any(d => string.Equals(d.Hid.Path, path, StringComparison.OrdinalIgnoreCase))) continue;
                    string error;
                    ILampTarget hid = logitech.Contains(path) ? (ILampTarget)LogitechLed.Open(path, out error) : HidLampArray.Open(path, out error);
                    if (hid == null)
                    {
                        _failedPaths.Add(path);
                        Log.Write("Lighting device not usable (" + path + "): " + error);
                        continue;
                    }
                    Log.Write("Lighting device: " + hid.Describe());
                    _devices.Add(Wrap(hid));
                    changed = true;
                }
            }
            if (changed) DevicesChanged?.Invoke();
        }

        private static LightingDevice Wrap(ILampTarget hid)
        {
            double minX = hid.Lamps.Min(l => l.X), maxX = hid.Lamps.Max(l => l.X), minY = hid.Lamps.Min(l => l.Y), maxY = hid.Lamps.Max(l => l.Y);
            double spanX = Math.Max(1, maxX - minX), spanY = Math.Max(1, maxY - minY);
            return new LightingDevice
            {
                Hid = hid, Key = hid.Key, Name = hid.Name, KindName = hid.KindName, IsKeyboard = hid.IsKeyboard, FullColor = hid.FullColor, LampCount = hid.Lamps.Count,
                Width = Math.Max(hid.Width, maxX), Height = Math.Max(hid.Height, maxY), Lamps = hid.Lamps,
                Points = hid.Lamps.Count == 1 ? new[] { new LampPoint(0.5, 0.5) }
                    : hid.Lamps.Select(l => new LampPoint((l.X - minX) / spanX, (l.Y - minY) / spanY)).ToArray(),
                Frame = new Rgb[hid.Lamps.Count]
            };
        }

        private void Tick(long now)
        {
            List<LightingDevice> devices;
            Dictionary<string, LightingProfile> profiles;
            lock (_gate) { devices = _devices.ToList(); profiles = _profiles; }
            if (devices.Count == 0) return;

            bool reactive = false;
            foreach (var d in devices)
            {
                LightingProfile p;
                if (profiles.TryGetValue(d.Key, out p) && p.Effect == LightEffect.Reactive) reactive = true;
            }
            List<double> ages = reactive ? ReadPulses(now) : null;

            foreach (var device in devices)
            {
                LightingProfile profile;
                if (!profiles.TryGetValue(device.Key, out profile) || profile.Effect == LightEffect.Unchanged)
                {
                    if (device.Controlled)
                    {
                        device.Hid.SetAutonomous(true);
                        lock (_gate) device.Controlled = false;
                        device.Sent = null;
                    }
                    continue;
                }
                if (!device.Controlled)
                {
                    if (!device.Hid.SetAutonomous(false)) { device.Failures++; continue; }
                    lock (_gate) device.Controlled = true;
                    device.Sent = null;
                }
                if (device.LastEffect != profile.Effect)
                {
                    device.LastEffect = profile.Effect;
                    device.EffectStart = now / 1000.0;
                }

                var frame = new Rgb[device.Points.Length];
                var original = profile;
                if (!device.FullColor)
                {
                    // One fixed colour: effects are drawn in white on black and only the brightness is sent.
                    profile = profile.Clone();
                    profile.Color1 = Rgb.White;
                    profile.Color2 = Rgb.Black;
                }
                LightEffects.Render(profile, device.Points, now / 1000.0 - device.EffectStart, ages, frame);
                lock (_gate) device.Frame = frame;

                if (!device.FullColor)
                {
                    // The device fades by itself: it is told the effect once, the frame above is only the on-screen picture.
                    if (device.Hid.ApplyNative(original)) device.Failures = 0;
                    else if (++device.Failures >= 10) _rescan = true;
                    continue;
                }

                // Unchanged pictures are sent again only now and then, in case something else wrote to the device.
                bool same = device.Sent != null && device.Sent.Length == frame.Length;
                for (int i = 0; same && i < frame.Length; i++) same = frame[i].Equals(device.Sent[i]);
                if (same && now - device.LastSentMs < StaticRefreshMs) continue;
                if (now - device.LastSentMs < device.Hid.MinUpdateIntervalMs) continue;

                if (device.Hid.Update(frame))
                {
                    device.Sent = frame;
                    device.LastSentMs = now;
                    device.Failures = 0;
                }
                else if (++device.Failures >= 10) _rescan = true;
            }
        }

        /// <summary>Notices new key and mouse-button presses and returns the age in seconds of the recent ones. Which key it was is not kept.</summary>
        private List<double> ReadPulses(long now)
        {
            for (int vk = 1; vk < 255; vk++)
            {
                bool down = (GetAsyncKeyState(vk) & 0x8000) != 0;
                if (down && !_keyDown[vk] && _pulses.Count < 24) _pulses.Add(now);
                _keyDown[vk] = down;
            }
            _pulses.RemoveAll(t => now - t > LightEffects.PulseLifetime * 1000);
            return _pulses.Select(t => (now - t) / 1000.0).ToList();
        }

        private void HandBack()
        {
            lock (_gate)
            {
                foreach (var device in _devices)
                {
                    try { if (device.Controlled) device.Hid.SetAutonomous(true); } catch { }
                    device.Hid.Dispose();
                }
                _devices.Clear();
            }
        }

        public void Dispose()
        {
            _stop = true;
            var thread = _thread;
            if (thread != null && thread != Thread.CurrentThread) thread.Join(1500);
        }

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vk);
    }
}
