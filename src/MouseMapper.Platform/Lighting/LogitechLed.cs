using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using MouseMapper.Core.Lighting;

namespace MouseMapper.Platform.Lighting
{
    /// <summary>What the lighting engine needs from a device, whatever protocol it speaks.</summary>
    internal interface ILampTarget : IDisposable
    {
        string Path { get; }
        string Key { get; }
        string Name { get; }
        string KindName { get; }
        bool IsKeyboard { get; }
        /// <summary>false: the lights have one fixed colour and only their brightness can be set.</summary>
        bool FullColor { get; }
        double Width { get; }
        double Height { get; }
        double MinUpdateIntervalMs { get; }
        IReadOnlyList<LampDescription> Lamps { get; }
        bool SetAutonomous(bool autonomous);
        bool Update(Rgb[] colors);
        /// <summary>true when the device runs the effect of this profile by itself and needs no frames.</summary>
        bool ApplyNative(LightingProfile profile);
        string Describe();
    }

    /// <summary>
    /// Single-colour LEDs of Logitech mice that speak HID++ 2.0 and have the "LED software control" feature (0x1300),
    /// for example the logo of a G402. Only the brightness can be set; the colour is fixed by the hardware.
    /// Indicator LEDs (DPI, battery, profile) are left alone.
    /// </summary>
    internal sealed class LogitechLed : ILampTarget
    {
        private const ushort FeatureLed = 0x1300;
        private const ushort ModeBreathing = 0x80;
        private const byte TypeLogo = 4, TypeCosmetic = 5;
        private const byte SoftwareId = 0x0B;

        private sealed class Led
        {
            public byte Index;
            public ushort Caps;
            public int Last = -1;
        }

        private readonly object _gate = new object();
        private readonly List<Led> _leds = new List<Led>();
        private SafeFileHandle _handle;
        private FileStream _stream;
        private byte _feature;
        private System.Threading.Tasks.Task<int> _pending;
        private byte[] _pendingBuffer;

        public string Path { get; private set; }
        public string Key { get; private set; }
        public string Name { get; private set; }
        public string KindName => "Mouse";
        public bool IsKeyboard => false;
        public bool FullColor => false;
        public double Width => 60;
        public double Height => 120;
        public double MinUpdateIntervalMs => 60;
        public IReadOnlyList<LampDescription> Lamps { get; private set; }

        /// <summary>The long-report HID++ collections of connected Logitech devices.</summary>
        public static List<string> FindPaths()
        {
            var result = new List<string>();
            foreach (var path in HidLampArray.AllHidPaths())
            {
                if (path.IndexOf("vid_046d", StringComparison.OrdinalIgnoreCase) < 0) continue;
                using (var handle = HidNative.CreateFile(path, 0, HidNative.ShareReadWrite, IntPtr.Zero, HidNative.OpenExisting, 0, IntPtr.Zero))
                {
                    IntPtr preparsed;
                    if (handle.IsInvalid || !HidNative.HidD_GetPreparsedData(handle, out preparsed)) continue;
                    try
                    {
                        HidNative.HIDP_CAPS caps;
                        if (HidNative.HidP_GetCaps(preparsed, out caps) == HidNative.Success && caps.UsagePage == 0xFF00 && caps.OutputReportByteLength == 20 && caps.InputReportByteLength == 20)
                            result.Add(path);
                    }
                    finally { HidNative.HidD_FreePreparsedData(preparsed); }
                }
            }
            return result;
        }

        public static LogitechLed Open(string path, out string error)
        {
            var device = new LogitechLed { Path = path };
            try
            {
                error = device.Initialize();
                if (error == null) return device;
            }
            catch (Exception ex) { error = ex.Message; }
            device.Dispose();
            return null;
        }

        private string Initialize()
        {
            _handle = HidNative.CreateFile(Path, HidNative.GenericRead | HidNative.GenericWrite, HidNative.ShareReadWrite, IntPtr.Zero, HidNative.OpenExisting, HidNative.Overlapped, IntPtr.Zero);
            if (_handle.IsInvalid) return "Windows did not allow opening the device (error " + Marshal.GetLastWin32Error() + ").";
            _stream = new FileStream(_handle, FileAccess.ReadWrite, 20, true);

            var match = Regex.Match(Path, @"VID_([0-9A-F]{4})&PID_([0-9A-F]{4})", RegexOptions.IgnoreCase);
            Key = match.Success ? ("VID_" + match.Groups[1].Value + "&PID_" + match.Groups[2].Value).ToUpperInvariant() : Path.ToUpperInvariant();
            var text = new byte[512];
            Name = HidNative.HidD_GetProductString(_handle, text, text.Length) ? Encoding.Unicode.GetString(text).Split('\0')[0].Trim() : null;
            if (string.IsNullOrWhiteSpace(Name)) Name = "Logitech mouse";

            // Ask the device where its LED feature is (feature 0 is the directory).
            var reply = Ask(0, 0, (byte)(FeatureLed >> 8), (byte)(FeatureLed & 0xFF));
            if (reply == null) return "The device does not answer HID++ 2.0 requests.";
            _feature = reply[4];
            if (_feature == 0) return "The device has no software-controlled LEDs.";
            reply = Ask(_feature, 0);
            int count = reply == null ? 0 : reply[4];
            var lamps = new List<LampDescription>();
            for (int i = 0; i < count && i < 16; i++)
            {
                reply = Ask(_feature, 1, (byte)i);
                if (reply == null) continue;
                byte type = reply[5];
                ushort caps = (ushort)((reply[7] << 8) | reply[8]);
                if (type != TypeLogo && type != TypeCosmetic) continue;               // indicators keep their meaning
                if ((caps & ModeBreathing) == 0) continue;                                 // the only mode with a brightness
                _leds.Add(new Led { Index = reply[4], Caps = caps });
                lamps.Add(new LampDescription
                {
                    Index = lamps.Count, X = 30, Y = type == TypeLogo ? 85 : 40 + 15 * lamps.Count, Purposes = type == TypeLogo ? 4 : 2,
                    RedLevels = 1, GreenLevels = 1, BlueLevels = 1, IntensityLevels = 256
                });
            }
            if (_leds.Count == 0) return "The device has no logo or decorative LED that software can set.";
            Lamps = lamps;
            return null;
        }

        /// <summary>false = this app sets the LEDs; true = the mouse runs its own stored lighting again.</summary>
        public bool SetAutonomous(bool autonomous)
        {
            lock (_gate)
            {
                foreach (var led in _leds)
                {
                    led.Last = -1;
                    // The mouse cannot be asked for its stored setting and keeps the last one it was sent,
                    // so it is left with the usual one: a slow breath at full brightness. Replugging restores its own.
                    if (autonomous) Ask(_feature, 5, led.Index, 0x00, (byte)ModeBreathing, 0x00, 0xFF, 0x0F, 0xA0, 0x00, 0x00);
                }
                return Ask(_feature, 3, autonomous ? (byte)0 : (byte)1) != null;
            }
        }

        /// <summary>Not used: this device runs its effects itself, see <see cref="ApplyNative"/>.</summary>
        public bool Update(Rgb[] colors) => true;

        /// <summary>
        /// The mouse fades its LED by itself, so the effect is handed to it once instead of being sent frame by frame:
        /// a brightness (0..255) and how long one breath takes in milliseconds (0 = steady light).
        /// </summary>
        public bool ApplyNative(LightingProfile profile)
        {
            int brightness = (int)Math.Round(Math.Max(0, Math.Min(100, profile.Brightness)) * 255 / 100.0);
            int period = 0;
            if (profile.Effect == LightEffect.Off) brightness = 0;
            else if (profile.Effect == LightEffect.Breathing) period = (int)Math.Max(400, Math.Min(60000, Math.Round(LightEffects.Period(profile.Speed) * 1000)));
            int wanted = (brightness << 16) | period;
            lock (_gate)
            {
                if (_stream == null) return false;
                bool ok = true;
                foreach (var led in _leds)
                {
                    if (led.Last == wanted) continue;
                    var reply = Ask(_feature, 5, led.Index, 0x00, (byte)ModeBreathing, 0x00, (byte)brightness, (byte)(period >> 8), (byte)(period & 0xFF), 0x00, 0x00);
                    if (reply != null) led.Last = wanted; else ok = false;
                }
                return ok;
            }
        }

        /// <summary>What the device says its LED is doing: mode and brightness, for the log.</summary>
        public string ReadState()
        {
            lock (_gate)
            {
                var parts = new List<string>();
                var control = Ask(_feature, 2);
                parts.Add("software control=" + (control == null ? "?" : control[4].ToString()));
                foreach (var led in _leds)
                {
                    var reply = Ask(_feature, 4, led.Index);
                    parts.Add("led " + led.Index + ": " + (reply == null ? "no answer" : "mode 0x" + ((reply[5] << 8) | reply[6]).ToString("X2") + " brightness " + ((reply[7] << 8) | reply[8])));
                }
                return string.Join(", ", parts);
            }
        }

        /// <summary>Sends one HID++ 2.0 request and waits for its answer. Returns null on error or timeout.</summary>
        private byte[] Ask(byte feature, byte function, params byte[] args)
        {
            if (_stream == null) return null;
            var request = new byte[20];
            request[0] = 0x11;
            request[1] = 0xFF;   // the device itself (wired)
            request[2] = feature;
            request[3] = (byte)((function << 4) | SoftwareId);
            Array.Copy(args, 0, request, 4, Math.Min(args.Length, 16));
            try
            {
                _stream.Write(request, 0, request.Length);
                _stream.Flush();
                for (int tries = 0; tries < 10; tries++)
                {
                    var buffer = ReadNext(400);
                    if (buffer == null) return null;
                    if (buffer[0] != 0x11) continue;
                    if (buffer[2] == 0xFF && buffer[3] == feature && buffer[4] == request[3]) return null;   // the device refused
                    if (buffer[2] == feature && buffer[3] == request[3]) return buffer;
                }
            }
            catch (IOException) { }
            catch (AggregateException) { }
            catch (ObjectDisposedException) { }
            return null;
        }

        /// <summary>A read that timed out stays pending and is picked up by the next call, so no answer is lost.</summary>
        private byte[] ReadNext(int timeoutMs)
        {
            if (_pending == null)
            {
                _pendingBuffer = new byte[20];
                _pending = _stream.ReadAsync(_pendingBuffer, 0, _pendingBuffer.Length);
            }
            if (!_pending.Wait(timeoutMs)) return null;
            var buffer = _pendingBuffer;
            _pending = null;
            return buffer;
        }

        public string Describe() => Name + " [" + Key + "] Logitech HID++ LEDs: " + _leds.Count + " (" + string.Join(", ", _leds.Select(l => "led " + l.Index + " caps 0x" + l.Caps.ToString("X2"))) + ")";

        public void Dispose()
        {
            lock (_gate)
            {
                try { _stream?.Dispose(); } catch { }
                _stream = null;
                _handle?.Dispose();
                _handle = null;
            }
        }
    }
}
