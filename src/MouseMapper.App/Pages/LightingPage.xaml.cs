using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using MouseMapper.Core.Lighting;
using MouseMapper.Platform.Lighting;

namespace MouseMapper.App.Pages
{
    public sealed class LightingCard
    {
        public LightingDevice Device { get; set; }
        public string Name { get; set; }
        public string Kind { get; set; }
        public string Details { get; set; }
        public string Badge { get; set; }
        public Brush BadgeBrush { get; set; }
    }

    public partial class LightingPage : UserControl, IPage
    {
        private static readonly string[] Presets =
        {
            "#FF0000", "#FF6A00", "#FFD000", "#7CFF00", "#00E05A", "#00E5C8", "#00AAFF", "#0044FF",
            "#7A2BFF", "#D000FF", "#FF00A0", "#FF4D6D", "#FFFFFF", "#FFB070", "#140028", "#000000"
        };

        private readonly App _app = (App)Application.Current;
        private readonly DispatcherTimer _previewTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(40) };
        private readonly DispatcherTimer _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        private readonly List<SolidColorBrush> _lampBrushes = new List<SolidColorBrush>();
        private string _selectedKey, _previewKey;
        private bool _loading;

        public LightingPage()
        {
            InitializeComponent();
            BuildPresets(Color1Presets, 1);
            BuildPresets(Color2Presets, 2);
            _previewTimer.Tick += (s, e) => UpdatePreview();
            _saveTimer.Tick += (s, e) => { _saveTimer.Stop(); _app.LightingProfiles.Save(); };
            Loaded += (s, e) => _previewTimer.Start();
            Unloaded += (s, e) =>
            {
                _previewTimer.Stop();
                if (_saveTimer.IsEnabled) { _saveTimer.Stop(); _app.LightingProfiles.Save(); }
            };
        }

        private LightingCard Selected => DeviceList.SelectedItem as LightingCard;
        private LightingProfile Profile => Selected == null ? null : _app.LightingProfiles.GetOrCreate(Selected.Device.Key, Selected.Name);
        private Brush Res(string key) => (Brush)FindResource(key);

        private void BuildPresets(Panel panel, int which)
        {
            foreach (var hex in Presets)
            {
                Rgb c = Rgb.Parse(hex, Rgb.Black);
                var swatch = new Border
                {
                    Width = 20, Height = 20, CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 5, 0), Cursor = Cursors.Hand,
                    Background = new SolidColorBrush(Color.FromRgb(c.R, c.G, c.B)), BorderThickness = new Thickness(1), ToolTip = hex, Tag = hex
                };
                swatch.SetResourceReference(Border.BorderBrushProperty, "ControlBorderBrush");
                swatch.MouseLeftButtonUp += (s, e) => SetColor(which, c);
                panel.Children.Add(swatch);
            }
        }

        public void RefreshView()
        {
            _loading = true;
            var all = _app.Lighting.Devices;
            var devices = all.Where(d => !_app.IsLightingHidden(d)).ToList();
            var keyboards = all.Where(_app.IsLightingHidden).Select(d => new KeyValuePair<string, string>(d.Key, _app.LightingName(d) + " is not shown: it is a keyboard. ")).ToList();
            HiddenList.ItemsSource = keyboards;
            HiddenList.Visibility = keyboards.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            var cards = devices.Select(d =>
            {
                var profile = _app.LightingProfiles.Find(d.Key);
                var effect = profile?.Effect ?? LightEffect.Unchanged;
                return new LightingCard
                {
                    Device = d,
                    Name = _app.LightingName(d),
                    Kind = d.KindName,
                    Details = d.LampCount + (d.LampCount == 1 ? " light" : " lights") + (d.FullColor ? " · " + Math.Round(d.Width) + " × " + Math.Round(d.Height) + " mm" : " · one colour, brightness only"),
                    Badge = effect == LightEffect.Unchanged ? "left as it is" : LightEffectInfo.Name(effect),
                    BadgeBrush = effect == LightEffect.Unchanged ? Res("MutedBrush") : Res("OkBrush")
                };
            }).ToList();
            DeviceList.ItemsSource = cards;
            var select = cards.FirstOrDefault(c => string.Equals(c.Device.Key, _selectedKey, StringComparison.OrdinalIgnoreCase)) ?? cards.FirstOrDefault();
            DeviceList.SelectedItem = select;
            _selectedKey = select?.Device.Key;
            _loading = false;

            DevicePanel.Visibility = select != null ? Visibility.Visible : Visibility.Collapsed;
            StatusText.Text = cards.Count == 0
                ? "No device with controllable lights was found. Plug one in and click \"Detect again\". Only devices that follow the lighting standard can be controlled; see \"Good to know\" below."
                : cards.Count == 1 ? "1 device with controllable lights found." : cards.Count + " devices with controllable lights found.";

            // Mice that are connected but have no standard lighting, so nobody wonders where they are.
            var lit = new HashSet<string>(all.Select(d => d.Key), StringComparer.OrdinalIgnoreCase);
            var without = _app.Engine.Devices.Where(d => !lit.Contains(d.Key)).Select(d => _app.DisplayName(d)).Distinct().ToList();
            OtherDevicesText.Visibility = without.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            OtherDevicesText.Text = "Connected without standard lighting: " + string.Join(", ", without) + ".";
            LoadSelected();
        }

        private void LoadSelected()
        {
            var card = Selected;
            if (card == null) return;
            _loading = true;
            var profile = Profile;
            bool colour = card.Device.FullColor;
            if (!colour && !LightEffectInfo.WorksWithoutColor(profile.Effect)) profile.Effect = LightEffect.Unchanged;
            EffectBox.Items.Clear();
            foreach (var effect in LightEffectInfo.All.Where(x => colour || LightEffectInfo.WorksWithoutColor(x)))
                EffectBox.Items.Add(new ComboBoxItem { Content = !colour && effect == LightEffect.Static ? "Steady light" : LightEffectInfo.Name(effect), Tag = effect });
            foreach (ComboBoxItem item in EffectBox.Items)
                if ((LightEffect)item.Tag == profile.Effect) EffectBox.SelectedItem = item;
            SpeedSlider.Value = profile.Speed;
            BrightnessSlider.Value = profile.Brightness;
            ShowColor(1, profile.Color1);
            ShowColor(2, profile.Color2);
            _loading = false;
            UpdateEffectControls();

            var d = card.Device;
            int keys = d.Lamps.Count(l => (l.Purposes & 1) != 0), fullColour = d.Lamps.Count(l => l.FullColor);
            AboutText.Text = d.Name + " · " + d.KindName + " · id " + d.Key + "\n" +
                             d.LampCount + " lights" + (keys > 0 && keys < d.LampCount ? " (" + keys + " under keys or buttons, " + (d.LampCount - keys) + " decorative)" : string.Empty) +
                             ", " + (!d.FullColor ? "one fixed colour: only the brightness can be set" : fullColour == d.LampCount ? "all of them full colour" : fullColour + " of them full colour") + ".\n" +
                             (d.FullColor ? "Lit area " + Math.Round(d.Width) + " × " + Math.Round(d.Height) + " mm." : "Indicator lights (DPI, battery) are left alone. The mouse cannot be asked for its own stored lighting: when mouse-mapper lets go, it is left breathing slowly at full brightness, and replugging it brings its own setting back.");
            BuildPreview(d);
        }

        private void UpdateEffectControls()
        {
            var profile = Profile;
            if (profile == null) return;
            var effect = profile.Effect;
            bool colour = Selected?.Device.FullColor != false;
            EffectNote.Text = colour ? LightEffectInfo.Describe(effect) : DescribeWithoutColor(effect);
            Color1Panel.Visibility = colour && LightEffectInfo.UsesColor1(effect) ? Visibility.Visible : Visibility.Collapsed;
            Color2Panel.Visibility = colour && LightEffectInfo.UsesColor2(effect) ? Visibility.Visible : Visibility.Collapsed;
            SpeedPanel.Visibility = LightEffectInfo.UsesSpeed(effect) ? Visibility.Visible : Visibility.Collapsed;
            BrightnessPanel.Visibility = effect == LightEffect.Unchanged || effect == LightEffect.Off ? Visibility.Collapsed : Visibility.Visible;
            Color1Label.Text = effect == LightEffect.Reactive ? "Ring colour" : effect == LightEffect.Sparkle ? "Sparkle colour" : LightEffectInfo.UsesColor2(effect) ? "First colour" : "Colour";
            Color2Label.Text = effect == LightEffect.Reactive || effect == LightEffect.Sparkle ? "Background colour" : "Second colour";
            SpeedText.Text = "one round in " + LightEffects.Period(profile.Speed).ToString("0.#") + " s";
            BrightnessText.Text = profile.Brightness + " %";
            PreviewNote.Text = effect == LightEffect.Unchanged
                ? "mouse-mapper is not touching this device. Choose an effect below to start."
                : "Live picture of what mouse-mapper is sending to the device right now.";
        }

        private static string DescribeWithoutColor(LightEffect effect)
        {
            switch (effect)
            {
                case LightEffect.Static: return "The light stays on at the brightness below. Its colour is fixed by the device.";
                case LightEffect.Breathing: return "The light fades in and out. The mouse does the fading itself, so it stays smooth.";
                default: return LightEffectInfo.Describe(effect);
            }
        }

        // ---- changes -------------------------------------------------------------------------------------------

        private void Apply()
        {
            _app.ApplyLighting();
            _saveTimer.Stop();
            _saveTimer.Start();
            UpdateEffectControls();
        }

        private void EffectBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loading || Profile == null || !(EffectBox.SelectedItem is ComboBoxItem item)) return;
            Profile.Effect = (LightEffect)item.Tag;
            Apply();
            _app.LightingProfiles.Save();
            RefreshView();
        }

        private void Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_loading || Profile == null) return;
            Profile.Speed = (int)Math.Round(SpeedSlider.Value);
            Profile.Brightness = (int)Math.Round(BrightnessSlider.Value);
            Apply();
        }

        private void Hue_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_loading) return;
            SetColor(sender == Color1Hue ? 1 : 2, Rgb.FromHsv(e.NewValue / 360.0, 1, 1));
        }

        private void Hex_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) Hex_LostFocus(sender, null);
        }

        private void Hex_LostFocus(object sender, RoutedEventArgs e)
        {
            if (_loading || Profile == null) return;
            int which = sender == Color1Hex ? 1 : 2;
            Rgb color;
            if (Rgb.TryParse(((TextBox)sender).Text, out color)) SetColor(which, color);
            else ShowColor(which, which == 1 ? Profile.Color1 : Profile.Color2);   // not a colour: put the old one back
        }

        private void SetColor(int which, Rgb color)
        {
            var profile = Profile;
            if (profile == null) return;
            if (which == 1) profile.Color1 = color; else profile.Color2 = color;
            _loading = true;
            ShowColor(which, color);
            _loading = false;
            Apply();
        }

        private void ShowColor(int which, Rgb color)
        {
            var brush = new SolidColorBrush(Color.FromRgb(color.R, color.G, color.B));
            (which == 1 ? Color1Swatch : Color2Swatch).Background = brush;
            (which == 1 ? Color1Hex : Color2Hex).Text = color.ToHex();
            var wpf = System.Drawing.Color.FromArgb(color.R, color.G, color.B);
            // Greys have no hue: leave the slider where it is.
            if (wpf.GetSaturation() > 0.05) (which == 1 ? Color1Hue : Color2Hue).Value = wpf.GetHue() % 360;
        }

        private void DeviceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loading) return;
            _selectedKey = Selected?.Device.Key;
            LoadSelected();
        }

        /// <summary>The user wants this device listed although it is a keyboard.</summary>
        private void ShowDevice_Click(object sender, RoutedEventArgs e)
        {
            if (!((sender as FrameworkContentElement)?.DataContext is KeyValuePair<string, string> item)) return;
            _app.ConfirmMouse(item.Key);
            _selectedKey = item.Key;
            _app.ApplyMappings();
        }

        private void Refresh_Click(object sender, RoutedEventArgs e)
        {
            _app.Lighting.Rescan();
            RefreshView();
        }

        // ---- preview -------------------------------------------------------------------------------------------

        private void BuildPreview(LightingDevice device)
        {
            _previewKey = device.Key;
            PreviewCanvas.Children.Clear();
            _lampBrushes.Clear();
            double width = Math.Max(20, device.Width), height = Math.Max(10, device.Height);
            // Lamp size: a bit smaller than the usual distance between neighbours.
            double size = Math.Max(3, Math.Min(15, Math.Sqrt(width * height / Math.Max(1, device.LampCount)) * 0.8));
            PreviewCanvas.Width = width + size;
            PreviewCanvas.Height = height + size;
            foreach (var lamp in device.Lamps)
            {
                var brush = new SolidColorBrush(Color.FromRgb(40, 44, 54));
                var shape = new Rectangle { Width = size, Height = size, RadiusX = size * 0.22, RadiusY = size * 0.22, Fill = brush };
                Canvas.SetLeft(shape, lamp.X);
                Canvas.SetTop(shape, lamp.Y);
                PreviewCanvas.Children.Add(shape);
                _lampBrushes.Add(brush);
            }
            UpdatePreview();
        }

        private void UpdatePreview()
        {
            if (_previewKey == null || _lampBrushes.Count == 0) return;
            var frame = _app.Lighting.CurrentFrame(_previewKey);
            for (int i = 0; i < _lampBrushes.Count; i++)
            {
                Color color = frame != null && i < frame.Length
                    ? Color.FromRgb(Lift(frame[i].R), Lift(frame[i].G), Lift(frame[i].B))
                    : Color.FromRgb(40, 44, 54);
                if (_lampBrushes[i].Color != color) _lampBrushes[i].Color = color;
            }
        }

        /// <summary>Dark lamps stay visible as lamps on the dark preview.</summary>
        private static byte Lift(byte value) => (byte)(26 + value * 229 / 255);
    }
}
