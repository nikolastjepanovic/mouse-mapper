using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using MouseMapper.Core.Json;
using MouseMapper.Core.Storage;

namespace MouseMapper.Core.Lighting
{
    public struct Rgb : IEquatable<Rgb>
    {
        public byte R, G, B;

        public Rgb(byte r, byte g, byte b) { R = r; G = g; B = b; }

        public static readonly Rgb Black = new Rgb(0, 0, 0);
        public static readonly Rgb White = new Rgb(255, 255, 255);

        public string ToHex() => "#" + R.ToString("X2") + G.ToString("X2") + B.ToString("X2");

        /// <summary>Accepts "#RRGGBB", "RRGGBB" and the short "#RGB".</summary>
        public static bool TryParse(string text, out Rgb color)
        {
            color = Black;
            if (string.IsNullOrWhiteSpace(text)) return false;
            var s = text.Trim().TrimStart('#');
            if (s.Length == 3) s = new string(new[] { s[0], s[0], s[1], s[1], s[2], s[2] });
            int value;
            if (s.Length != 6 || !int.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value)) return false;
            color = new Rgb((byte)(value >> 16), (byte)(value >> 8), (byte)value);
            return true;
        }

        public static Rgb Parse(string text, Rgb fallback)
        {
            Rgb c;
            return TryParse(text, out c) ? c : fallback;
        }

        public Rgb Scale(double factor)
        {
            if (factor <= 0) return Black;
            if (factor >= 1) return this;
            return new Rgb((byte)Math.Round(R * factor), (byte)Math.Round(G * factor), (byte)Math.Round(B * factor));
        }

        public static Rgb Lerp(Rgb a, Rgb b, double t)
        {
            if (t <= 0) return a;
            if (t >= 1) return b;
            return new Rgb((byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));
        }

        /// <summary>Hue in turns (0..1, wraps), saturation and value 0..1.</summary>
        public static Rgb FromHsv(double hue, double saturation, double value)
        {
            hue -= Math.Floor(hue);
            double h = hue * 6;
            int sector = (int)Math.Floor(h) % 6;
            double f = h - Math.Floor(h);
            double p = value * (1 - saturation), q = value * (1 - f * saturation), t = value * (1 - (1 - f) * saturation);
            double r, g, b;
            switch (sector)
            {
                case 0: r = value; g = t; b = p; break;
                case 1: r = q; g = value; b = p; break;
                case 2: r = p; g = value; b = t; break;
                case 3: r = p; g = q; b = value; break;
                case 4: r = t; g = p; b = value; break;
                default: r = value; g = p; b = q; break;
            }
            return new Rgb((byte)Math.Round(r * 255), (byte)Math.Round(g * 255), (byte)Math.Round(b * 255));
        }

        public bool Equals(Rgb other) => R == other.R && G == other.G && B == other.B;
        public override bool Equals(object obj) => obj is Rgb other && Equals(other);
        public override int GetHashCode() => (R << 16) | (G << 8) | B;
        public override string ToString() => ToHex();
    }

    public enum LightEffect
    {
        /// <summary>mouse-mapper leaves the lights alone (the device or Windows decides).</summary>
        Unchanged,
        Off,
        Static,
        Breathing,
        ColorCycle,
        RainbowWave,
        Gradient,
        Sparkle,
        Reactive
    }

    public static class LightEffectInfo
    {
        public static readonly LightEffect[] All =
        {
            LightEffect.Unchanged, LightEffect.Off, LightEffect.Static, LightEffect.Breathing, LightEffect.ColorCycle,
            LightEffect.RainbowWave, LightEffect.Gradient, LightEffect.Sparkle, LightEffect.Reactive
        };

        public static string Name(LightEffect effect)
        {
            switch (effect)
            {
                case LightEffect.Unchanged: return "Leave as it is";
                case LightEffect.Off: return "Off";
                case LightEffect.Static: return "One colour";
                case LightEffect.Breathing: return "Breathing";
                case LightEffect.ColorCycle: return "Colour cycle";
                case LightEffect.RainbowWave: return "Rainbow wave";
                case LightEffect.Gradient: return "Two-colour wave";
                case LightEffect.Sparkle: return "Sparkle";
                case LightEffect.Reactive: return "React to clicks and keys";
                default: return effect.ToString();
            }
        }

        public static string Describe(LightEffect effect)
        {
            switch (effect)
            {
                case LightEffect.Unchanged: return "mouse-mapper does not touch the lights of this device.";
                case LightEffect.Off: return "All lights off.";
                case LightEffect.Static: return "Every light shows the first colour.";
                case LightEffect.Breathing: return "The first colour fades in and out.";
                case LightEffect.ColorCycle: return "All lights move through the whole colour wheel together.";
                case LightEffect.RainbowWave: return "A rainbow travels across the device from left to right.";
                case LightEffect.Gradient: return "The first and second colour travel across the device as a soft wave.";
                case LightEffect.Sparkle: return "Lights twinkle at random in the first colour over the second colour.";
                case LightEffect.Reactive: return "The second colour is the background; every click or key press sends a ring of the first colour outwards.";
                default: return string.Empty;
            }
        }

        /// <summary>Effects that still make sense when only the brightness of a light can change.</summary>
        public static bool WorksWithoutColor(LightEffect e) => e == LightEffect.Unchanged || e == LightEffect.Off || e == LightEffect.Static || e == LightEffect.Breathing;

        public static bool UsesColor1(LightEffect e) => e == LightEffect.Static || e == LightEffect.Breathing || e == LightEffect.Gradient || e == LightEffect.Sparkle || e == LightEffect.Reactive;
        public static bool UsesColor2(LightEffect e) => e == LightEffect.Gradient || e == LightEffect.Sparkle || e == LightEffect.Reactive;
        public static bool UsesSpeed(LightEffect e) => e != LightEffect.Unchanged && e != LightEffect.Off && e != LightEffect.Static;
        public static bool IsAnimated(LightEffect e) => UsesSpeed(e);
    }

    /// <summary>What one lighting device should show.</summary>
    public sealed class LightingProfile
    {
        public string DeviceKey { get; set; }
        public string DeviceName { get; set; }
        public LightEffect Effect { get; set; } = LightEffect.Unchanged;
        public Rgb Color1 { get; set; } = new Rgb(0, 170, 255);
        public Rgb Color2 { get; set; } = new Rgb(20, 0, 60);
        /// <summary>1 (slow) .. 10 (fast).</summary>
        public int Speed { get; set; } = 5;
        /// <summary>0 .. 100 percent.</summary>
        public int Brightness { get; set; } = 100;

        public JsonObject ToJson()
        {
            var o = new JsonObject();
            o["device"] = DeviceKey;
            o["name"] = DeviceName;
            o["effect"] = Effect.ToString();
            o["color1"] = Color1.ToHex();
            o["color2"] = Color2.ToHex();
            o["speed"] = (double)Speed;
            o["brightness"] = (double)Brightness;
            return o;
        }

        public static LightingProfile FromJson(JsonObject o)
        {
            var key = o?.GetString("device");
            if (string.IsNullOrWhiteSpace(key)) return null;
            var p = new LightingProfile { DeviceKey = key, DeviceName = o.GetString("name") };
            LightEffect effect;
            if (Enum.TryParse(o.GetString("effect", string.Empty), true, out effect) && Enum.IsDefined(typeof(LightEffect), effect)) p.Effect = effect;
            p.Color1 = Rgb.Parse(o.GetString("color1"), p.Color1);
            p.Color2 = Rgb.Parse(o.GetString("color2"), p.Color2);
            p.Speed = Math.Max(1, Math.Min(10, o.GetInt("speed", p.Speed)));
            p.Brightness = Math.Max(0, Math.Min(100, o.GetInt("brightness", p.Brightness)));
            return p;
        }

        public LightingProfile Clone() => FromJson(ToJson());
    }

    /// <summary>All lighting profiles, in one JSON file next to the other settings.</summary>
    public sealed class LightingStore
    {
        private readonly Dictionary<string, LightingProfile> _profiles = new Dictionary<string, LightingProfile>(StringComparer.OrdinalIgnoreCase);

        public static string FilePath => System.IO.Path.Combine(AppPaths.DataDirectory, "lighting.json");

        public IEnumerable<LightingProfile> All => _profiles.Values;

        public LightingProfile Find(string deviceKey)
        {
            LightingProfile p;
            return deviceKey != null && _profiles.TryGetValue(deviceKey, out p) ? p : null;
        }

        public LightingProfile GetOrCreate(string deviceKey, string deviceName)
        {
            var p = Find(deviceKey);
            if (p == null)
            {
                p = new LightingProfile { DeviceKey = deviceKey };
                _profiles[deviceKey] = p;
            }
            if (!string.IsNullOrEmpty(deviceName)) p.DeviceName = deviceName;
            return p;
        }

        public static LightingStore Load()
        {
            var text = SafeFile.TryRead(FilePath);
            if (string.IsNullOrWhiteSpace(text)) return new LightingStore();
            try { return FromJson(Json.Json.ParseObject(text)); }
            catch (Exception ex)
            {
                Log.Error("Reading lighting", ex);
                return new LightingStore();
            }
        }

        public void Save()
        {
            try { SafeFile.WriteAllText(FilePath, Json.Json.Serialize(ToJson())); }
            catch (Exception ex) { Log.Error("Saving lighting", ex); }
        }

        public JsonObject ToJson()
        {
            var o = new JsonObject();
            o["version"] = 1.0;
            o["devices"] = _profiles.Values.OrderBy(p => p.DeviceKey, StringComparer.OrdinalIgnoreCase).Select(p => (object)p.ToJson()).ToList();
            return o;
        }

        public static LightingStore FromJson(JsonObject o)
        {
            var store = new LightingStore();
            foreach (var item in o?.GetArray("devices") ?? new List<object>())
            {
                var p = LightingProfile.FromJson(item as JsonObject);
                if (p != null) store._profiles[p.DeviceKey] = p;
            }
            return store;
        }
    }

    /// <summary>Where a lamp sits on its device, 0..1 from the left / top edge.</summary>
    public struct LampPoint
    {
        public double X, Y;
        public LampPoint(double x, double y) { X = x; Y = y; }
    }

    /// <summary>Turns a profile and a moment in time into one colour per lamp. Pure maths: no hardware.</summary>
    public static class LightEffects
    {
        /// <summary>How long a ring started by a click stays visible, in seconds.</summary>
        public const double PulseLifetime = 1.2;

        /// <summary>Seconds one full animation cycle takes at the given speed (1 = slow, 10 = fast).</summary>
        public static double Period(int speed)
        {
            speed = Math.Max(1, Math.Min(10, speed));
            return 12.0 / (1 + (speed - 1) * 1.6);   // 12 s .. 0.78 s
        }

        /// <param name="time">Seconds since the effect started.</param>
        /// <param name="pulseAges">Seconds since each recent click or key press (Reactive only); may be null.</param>
        public static void Render(LightingProfile profile, IList<LampPoint> lamps, double time, IList<double> pulseAges, Rgb[] output)
        {
            int count = Math.Min(lamps.Count, output.Length);
            double brightness = Math.Max(0, Math.Min(100, profile.Brightness)) / 100.0;
            double phase = time / Period(profile.Speed);
            for (int i = 0; i < count; i++)
            {
                Rgb c;
                switch (profile.Effect)
                {
                    case LightEffect.Static:
                        c = profile.Color1;
                        break;
                    case LightEffect.Breathing:
                        c = profile.Color1.Scale(0.04 + 0.96 * (0.5 - 0.5 * Math.Cos(phase * 2 * Math.PI)));
                        break;
                    case LightEffect.ColorCycle:
                        c = Rgb.FromHsv(phase, 1, 1);
                        break;
                    case LightEffect.RainbowWave:
                        c = Rgb.FromHsv(lamps[i].X * 0.9 - phase, 1, 1);
                        break;
                    case LightEffect.Gradient:
                        c = Rgb.Lerp(profile.Color1, profile.Color2, 0.5 - 0.5 * Math.Cos((lamps[i].X * 1.2 - phase) * 2 * Math.PI));
                        break;
                    case LightEffect.Sparkle:
                        c = Rgb.Lerp(profile.Color2, profile.Color1, Twinkle(i, phase * 4));
                        break;
                    case LightEffect.Reactive:
                        c = Rgb.Lerp(profile.Color2, profile.Color1, RingStrength(lamps[i], pulseAges));
                        break;
                    default:
                        c = Rgb.Black;
                        break;
                }
                output[i] = c.Scale(brightness);
            }
        }

        /// <summary>Each lamp flashes briefly at its own random moments: 0 most of the time, a short peak now and then.</summary>
        private static double Twinkle(int lamp, double slotTime)
        {
            double best = 0;
            long slot = (long)Math.Floor(slotTime);
            // A flash started in the previous slot may still be fading.
            for (long s = slot - 1; s <= slot; s++)
            {
                uint h = Hash((uint)lamp * 2654435761u ^ (uint)s * 40503u);
                if ((h & 7) != 0) continue;                       // one lamp in eight flashes per slot
                double start = s + ((h >> 8) & 0xFF) / 255.0;     // at a random moment inside the slot
                double age = slotTime - start;
                if (age < 0 || age > 1) continue;
                double v = age < 0.15 ? age / 0.15 : 1 - (age - 0.15) / 0.85;
                if (v > best) best = v;
            }
            return best;
        }

        /// <summary>Rings grow from the middle of the device and fade while they travel.</summary>
        private static double RingStrength(LampPoint lamp, IList<double> pulseAges)
        {
            if (pulseAges == null || pulseAges.Count == 0) return 0;
            double dx = lamp.X - 0.5, dy = (lamp.Y - 0.5) * 0.35;   // devices are much wider than tall
            double distance = Math.Sqrt(dx * dx + dy * dy);
            double best = 0;
            for (int i = 0; i < pulseAges.Count; i++)
            {
                double age = pulseAges[i];
                if (age < 0 || age > PulseLifetime) continue;
                double radius = age / PulseLifetime * 0.75;
                double v = (1 - Math.Abs(distance - radius) / 0.12) * (1 - age / PulseLifetime);
                if (v > best) best = v;
            }
            return Math.Max(0, Math.Min(1, best));
        }

        private static uint Hash(uint x)
        {
            x ^= x >> 16; x *= 0x7FEB352Du;
            x ^= x >> 15; x *= 0x846CA68Bu;
            x ^= x >> 16;
            return x;
        }
    }
}
