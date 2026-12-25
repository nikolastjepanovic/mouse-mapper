using System.Collections.Generic;
using System.Linq;
using MouseMapper.Core.Lighting;
using Xunit;

namespace MouseMapper.Tests
{
    public class LightingTests
    {
        private static readonly LampPoint[] Row = Enumerable.Range(0, 11).Select(i => new LampPoint(i / 10.0, 0.5)).ToArray();

        private static Rgb[] Render(LightingProfile profile, double time, IList<double> pulses = null)
        {
            var output = new Rgb[Row.Length];
            LightEffects.Render(profile, Row, time, pulses, output);
            return output;
        }

        [Fact]
        public void Colours_parse_and_print_as_hex()
        {
            Rgb c;
            Assert.True(Rgb.TryParse("#00aaff", out c));
            Assert.Equal(new Rgb(0, 170, 255), c);
            Assert.True(Rgb.TryParse("f80", out c));
            Assert.Equal("#FF8800", c.ToHex());
            Assert.False(Rgb.TryParse("#12345", out c));
            Assert.False(Rgb.TryParse("red", out c));
        }

        [Fact]
        public void Hsv_gives_the_primary_colours()
        {
            Assert.Equal(new Rgb(255, 0, 0), Rgb.FromHsv(0, 1, 1));
            Assert.Equal(new Rgb(0, 255, 0), Rgb.FromHsv(1 / 3.0, 1, 1));
            Assert.Equal(new Rgb(0, 0, 255), Rgb.FromHsv(2 / 3.0, 1, 1));
            Assert.Equal(new Rgb(255, 0, 0), Rgb.FromHsv(-1, 1, 1));
            Assert.Equal(Rgb.White, Rgb.FromHsv(0.4, 0, 1));
        }

        [Fact]
        public void Static_shows_the_colour_scaled_by_brightness()
        {
            var p = new LightingProfile { Effect = LightEffect.Static, Color1 = new Rgb(200, 100, 0), Brightness = 50 };
            Assert.All(Render(p, 3.7), c => Assert.Equal(new Rgb(100, 50, 0), c));
            p.Effect = LightEffect.Off;
            Assert.All(Render(p, 3.7), c => Assert.Equal(Rgb.Black, c));
        }

        [Fact]
        public void Breathing_goes_from_dark_to_full_and_back()
        {
            var p = new LightingProfile { Effect = LightEffect.Breathing, Color1 = new Rgb(255, 255, 255), Speed = 5 };
            double period = LightEffects.Period(5);
            Assert.True(Render(p, 0)[0].R < 20);
            Assert.Equal(255, Render(p, period / 2)[0].R);
            Assert.True(Render(p, period)[0].R < 20);
        }

        [Fact]
        public void Faster_speed_means_a_shorter_round()
        {
            for (int speed = 1; speed < 10; speed++)
                Assert.True(LightEffects.Period(speed + 1) < LightEffects.Period(speed));
            Assert.Equal(LightEffects.Period(1), LightEffects.Period(-4));
            Assert.Equal(LightEffects.Period(10), LightEffects.Period(99));
        }

        [Fact]
        public void Rainbow_differs_across_the_device_and_moves()
        {
            var p = new LightingProfile { Effect = LightEffect.RainbowWave };
            var now = Render(p, 0);
            Assert.True(now.Distinct().Count() > 8);
            Assert.NotEqual(now[5], Render(p, 1)[5]);
            p.Effect = LightEffect.ColorCycle;
            Assert.Single(Render(p, 2).Distinct());
        }

        [Fact]
        public void Reactive_is_background_until_a_press_sends_a_ring()
        {
            var p = new LightingProfile { Effect = LightEffect.Reactive, Color1 = new Rgb(255, 0, 0), Color2 = new Rgb(0, 0, 40) };
            Assert.All(Render(p, 1), c => Assert.Equal(new Rgb(0, 0, 40), c));
            var early = Render(p, 1, new List<double> { 0.05 });
            Assert.True(early[5].R > 150);          // the ring starts in the middle
            Assert.Equal(new Rgb(0, 0, 40), early[0]);   // and has not reached the edge yet
            var later = Render(p, 1, new List<double> { 0.6 });
            Assert.True(later[5].R < early[5].R);
            Assert.All(Render(p, 1, new List<double> { LightEffects.PulseLifetime + 0.1 }), c => Assert.Equal(new Rgb(0, 0, 40), c));
        }

        [Fact]
        public void Sparkle_lights_only_some_lamps_and_changes_over_time()
        {
            var p = new LightingProfile { Effect = LightEffect.Sparkle, Color1 = Rgb.White, Color2 = Rgb.Black, Speed = 5 };
            var lamps = Enumerable.Range(0, 200).Select(i => new LampPoint(i / 199.0, 0)).ToArray();
            var a = new Rgb[200];
            var b = new Rgb[200];
            LightEffects.Render(p, lamps, 10, null, a);
            LightEffects.Render(p, lamps, 14, null, b);
            int lit = a.Count(c => c.R > 0);
            Assert.InRange(lit, 1, 120);
            Assert.False(a.SequenceEqual(b));
        }

        [Fact]
        public void Profiles_survive_a_json_round_trip()
        {
            var store = new LightingStore();
            var p = store.GetOrCreate("VID_1532&PID_0287", "Keyboard");
            p.Effect = LightEffect.Gradient;
            p.Color1 = new Rgb(1, 2, 3);
            p.Color2 = new Rgb(250, 251, 252);
            p.Speed = 9;
            p.Brightness = 35;
            var back = LightingStore.FromJson(MouseMapper.Core.Json.Json.ParseObject(MouseMapper.Core.Json.Json.Serialize(store.ToJson()))).Find("vid_1532&pid_0287");
            Assert.NotNull(back);
            Assert.Equal(LightEffect.Gradient, back.Effect);
            Assert.Equal(new Rgb(1, 2, 3), back.Color1);
            Assert.Equal(new Rgb(250, 251, 252), back.Color2);
            Assert.Equal(9, back.Speed);
            Assert.Equal(35, back.Brightness);
            Assert.Equal("Keyboard", back.DeviceName);
        }

        [Fact]
        public void Unknown_or_broken_values_fall_back_to_safe_defaults()
        {
            var o = MouseMapper.Core.Json.Json.ParseObject("{\"device\":\"X\",\"effect\":\"Disco\",\"color1\":\"nope\",\"speed\":400,\"brightness\":-3}");
            var p = LightingProfile.FromJson(o);
            Assert.Equal(LightEffect.Unchanged, p.Effect);
            Assert.Equal(new LightingProfile().Color1, p.Color1);
            Assert.Equal(10, p.Speed);
            Assert.Equal(0, p.Brightness);
            Assert.Null(LightingProfile.FromJson(MouseMapper.Core.Json.Json.ParseObject("{\"effect\":\"Static\"}")));
        }
    }
}
