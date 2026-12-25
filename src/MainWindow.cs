using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using Ampli.Audio;

namespace Ampli.UI
{
    public sealed class MainWindow : Window
    {
        private const string GlyphSound = "\uE767", GlyphMuted = "\uE74F";

        private readonly AudioService service;
        private readonly FrameworkElement root;
        private readonly Dial dial;
        private readonly Button mainMute, maxButton;
        private readonly TextBlock mainName, mainDetail, status;
        private readonly Panel outputs, strips;
        private readonly FrameworkElement empty;
        private readonly CheckBox autoStart;
        private readonly Dictionary<string, OutputRow> rows = new Dictionary<string, OutputRow>();
        private readonly Dictionary<string, Strip> channels = new Dictionary<string, Strip>();
        private readonly DispatcherTimer timer;
        private string mainId;
        private bool mainMuted;
        private string error;
        private int errorUntil;

        /// <summary>Si es falso, cerrar la ventana solo la esconde junto al reloj.</summary>
        public bool ReallyClose;
        public event Action HiddenToTray;

        public MainWindow(AudioService audio)
        {
            service = audio;
            Title = "Ampli";
            MinWidth = 820; MinHeight = 656;
            Width = Math.Min(1120, SystemParameters.WorkArea.Width);
            Height = Math.Min(846, SystemParameters.WorkArea.Height);
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = Theme.Solid(Theme.Ink0);
            WindowChrome chrome = new WindowChrome();
            chrome.CaptionHeight = 42;
            chrome.ResizeBorderThickness = new Thickness(6);
            chrome.GlassFrameThickness = new Thickness(0, 0, 0, 1);
            chrome.CornerRadius = new CornerRadius(0);
            chrome.UseAeroCaptionButtons = false;
            WindowChrome.SetWindowChrome(this, chrome);

            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("MainWindow.xaml"))
                root = (FrameworkElement)XamlReader.Load(s);
            Content = root;

            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("ampli.ico"))
            {
                IconBitmapDecoder d = new IconBitmapDecoder(s, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                BitmapFrame big = d.Frames[0];
                foreach (BitmapFrame f in d.Frames) if (f.PixelWidth > big.PixelWidth) big = f;
                Icon = big;
                Find<Image>("Logo").Source = big;
            }

            dial = Find<Dial>("MainDial");
            mainMute = Find<Button>("MainMute");
            maxButton = Find<Button>("MaxButton");
            mainName = Find<TextBlock>("MainName");
            mainDetail = Find<TextBlock>("MainDetail");
            status = Find<TextBlock>("Status");
            outputs = Find<Panel>("Outputs");
            strips = Find<Panel>("Strips");
            empty = Find<FrameworkElement>("Empty");
            autoStart = Find<CheckBox>("AutoStart");

            dial.LevelChanged += delegate(float v) { if (mainId != null) service.SetDeviceLevel(mainId, v); };
            mainMute.Click += delegate { if (mainId != null) service.SetDeviceMute(mainId, !mainMuted); };
            Preset("Preset100", 1f); Preset("Preset200", 2f); Preset("Preset300", 3f); Preset("Preset500", 5f);
            Find<Button>("ResetButton").Click += delegate { service.ResetBoosts(); };
            Find<Button>("CloseButton").Click += delegate { Close(); };
            Find<Button>("MinButton").Click += delegate { WindowState = WindowState.Minimized; };
            maxButton.Click += delegate { WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized; };
            CheckBox power = Find<CheckBox>("Power");
            power.IsChecked = service.Powerful;
            // Checked/Unchecked y no Click: así responde también a lectores de pantalla.
            RoutedEventHandler powerChanged = delegate { service.Powerful = power.IsChecked == true; };
            power.Checked += powerChanged; power.Unchecked += powerChanged;
            autoStart.IsChecked = Settings.StartsWithWindows;
            RoutedEventHandler autoStartChanged = delegate { if (Settings.StartsWithWindows != (autoStart.IsChecked == true)) Settings.StartsWithWindows = autoStart.IsChecked == true; };
            autoStart.Checked += autoStartChanged; autoStart.Unchecked += autoStartChanged;

            // La rueda sobre la mesa (fuera de un fader) la desplaza en horizontal.
            ScrollViewer scroll = Find<ScrollViewer>("StripScroll");
            scroll.PreviewMouseWheel += delegate(object o, MouseWheelEventArgs e)
            {
                if (e.OriginalSource is LevelControl && Keyboard.Modifiers != ModifierKeys.Shift) return;
                scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset - e.Delta);
                e.Handled = true;
            };

            timer = new DispatcherTimer(DispatcherPriority.Render);
            timer.Interval = TimeSpan.FromMilliseconds(33);
            timer.Tick += delegate { Refresh(); };
            IsVisibleChanged += delegate { UpdateTimer(); };
            StateChanged += delegate
            {
                bool max = WindowState == WindowState.Maximized;
                root.Margin = max ? new Thickness(7) : new Thickness(0);
                maxButton.Content = max ? "\uE923" : "\uE922";
                AutomationProperties.SetName(maxButton, max ? "Restaurar" : "Maximizar");
                UpdateTimer();
            };
            Closing += delegate(object o, System.ComponentModel.CancelEventArgs e)
            {
                if (ReallyClose) return;
                e.Cancel = true;
                Hide();
                if (HiddenToTray != null) HiddenToTray();
            };
        }

        private T Find<T>(string name) where T : class { return (T)root.FindName(name); }

        private void Preset(string name, float level)
        {
            Find<Button>(name).Click += delegate { dial.Edit(level, false); };
        }

        private void UpdateTimer()
        {
            if (IsVisible && WindowState != WindowState.Minimized) { autoStart.IsChecked = Settings.StartsWithWindows; Refresh(); timer.Start(); }
            else timer.Stop();
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            IntPtr h = new WindowInteropHelper(this).Handle;
            int dark = 1, round = 2;
            DwmSetWindowAttribute(h, 20, ref dark, 4);
            DwmSetWindowAttribute(h, 33, ref round, 4);
        }

        private void Refresh()
        {
            Snapshot s = service.Current;
            RefreshMain(s);
            RefreshOutputs(s);
            RefreshStrips(s);
        }

        private void RefreshMain(Snapshot s)
        {
            DeviceState main = null;
            foreach (DeviceState d in s.Devices) if (d.IsDefault) main = d;
            if (s.Error != null) { error = s.Error; errorUntil = Environment.TickCount + 5000; }
            bool showError = error != null && errorUntil - Environment.TickCount > 0;

            dial.IsEnabled = mainMute.IsEnabled = main != null;
            if (main == null)
            {
                mainId = null;
                SetText(mainName, "Sin salida de audio");
                SetText(mainDetail, "Conecta unos altavoces o auriculares");
                SetText(status, showError ? error : "");
                dial.SetPeak(0);
                return;
            }
            mainId = main.Id;
            mainMuted = main.Mute;
            SetText(mainName, main.Name);
            SetText(mainDetail, main.Detail);
            dial.Muted = main.Mute;
            dial.Sync(main.Level);
            dial.SetPeak(main.Peak);
            dial.Reduction = main.Reduction;
            SetGlyph(mainMute, main.Mute);
            string text = "";
            if (showError) text = error;
            else if (dial.Level > 2.01f && !main.Mute) text = "Volumen muy alto: cuida tus oídos y altavoces";
            SetText(status, text);
        }

        private void RefreshOutputs(Snapshot s)
        {
            HashSet<string> seen = new HashSet<string>();
            int index = 0;
            foreach (DeviceState d in s.Devices)
            {
                seen.Add(d.Id);
                OutputRow row;
                if (!rows.TryGetValue(d.Id, out row))
                {
                    row = new OutputRow(this, d.Id);
                    rows[d.Id] = row;
                    outputs.Children.Insert(Math.Min(index, outputs.Children.Count), row.View);
                }
                row.Update(d);
                index++;
            }
            if (rows.Count == seen.Count) return;
            foreach (string id in new List<string>(rows.Keys))
                if (!seen.Contains(id)) { outputs.Children.Remove(rows[id].View); rows.Remove(id); }
        }

        private void RefreshStrips(Snapshot s)
        {
            HashSet<string> seen = new HashSet<string>();
            int index = 0;
            foreach (AppState a in s.Apps)
            {
                seen.Add(a.Key);
                Strip strip;
                if (!channels.TryGetValue(a.Key, out strip))
                {
                    strip = new Strip(this, a);
                    channels[a.Key] = strip;
                    strips.Children.Insert(Math.Min(index, strips.Children.Count), strip.View);
                }
                strip.Update(a);
                index++;
            }
            if (channels.Count != seen.Count)
                foreach (string key in new List<string>(channels.Keys))
                    if (!seen.Contains(key)) { strips.Children.Remove(channels[key].View); channels.Remove(key); }
            empty.Visibility = s.Apps.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private static void SetText(TextBlock t, string text) { if (t.Text != text) t.Text = text; }

        private static void SetGlyph(Button b, bool muted)
        {
            string g = muted ? GlyphMuted : GlyphSound;
            if ((string)b.Content == g) return;
            b.Content = g;
            b.Foreground = muted ? Theme.CoralBrush : Theme.TextBrush;
        }

        private static TextBlock Label(double size, Brush brush)
        {
            TextBlock t = new TextBlock();
            t.FontSize = size;
            t.Foreground = brush;
            t.TextTrimming = TextTrimming.CharacterEllipsis;
            return t;
        }

        private Button MuteButton(string what)
        {
            Button b = new Button();
            b.Style = (Style)root.FindResource("Icon");
            b.Content = GlyphSound;
            b.ToolTip = "Silenciar";
            AutomationProperties.SetName(b, "Silenciar " + what);
            return b;
        }

        /// <summary>Un canal de la mesa: icono, nombre, valor, fader con medidor y silencio.</summary>
        private sealed class Strip
        {
            public readonly Border View = new Border();
            private readonly LevelSlider fader = new LevelSlider();
            private readonly TextBlock name, value, note;
            private readonly Button mute;
            private bool muted;

            public Strip(MainWindow owner, AppState a)
            {
                string key = a.Key;
                View.Width = 118;
                View.Margin = new Thickness(0, 0, 10, 0);
                View.Padding = new Thickness(8, 14, 8, 12);
                View.CornerRadius = new CornerRadius(12);
                View.Background = Theme.Solid(Color.FromRgb(0x1F, 0x23, 0x30));

                Grid g = new Grid();
                for (int i = 0; i < 6; i++) { RowDefinition r = new RowDefinition(); r.Height = i == 4 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto; g.RowDefinitions.Add(r); }
                Add(g, Picture(a), 0);

                name = Label(12.5, Theme.TextBrush);
                name.HorizontalAlignment = HorizontalAlignment.Center;
                name.Margin = new Thickness(0, 8, 0, 0);
                Add(g, name, 1);

                value = Label(20, Theme.TextBrush);
                value.FontFamily = Theme.Digits;
                value.HorizontalAlignment = HorizontalAlignment.Center;
                value.Margin = new Thickness(0, 4, 0, 0);
                Add(g, value, 2);

                note = Label(11, Theme.DimBrush);
                note.HorizontalAlignment = HorizontalAlignment.Center;
                note.Height = 16;
                Add(g, note, 3);

                fader.Orientation = Orientation.Vertical;
                fader.Margin = new Thickness(0, 6, 0, 10);
                fader.MinHeight = 150;
                fader.LevelChanged += delegate(float v) { value.Text = Theme.Percent(v); owner.service.SetAppLevel(key, v); };
                AutomationProperties.SetName(fader, "Volumen de " + a.Name);
                Add(g, fader, 4);

                mute = owner.MuteButton(a.Name);
                mute.Width = 60;
                mute.Click += delegate { owner.service.SetAppMute(key, !muted); };
                Add(g, mute, 5);
                View.Child = g;
            }

            private static void Add(Grid g, UIElement e, int row) { Grid.SetRow(e, row); g.Children.Add(e); }

            private static UIElement Picture(AppState a)
            {
                ImageSource icon = a.IsSystem ? null : Theme.IconOf(a.Path);
                if (icon != null)
                {
                    Image image = new Image();
                    image.Source = icon;
                    image.Width = image.Height = 36;
                    RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
                    return image;
                }
                Border tile = new Border();
                tile.Width = tile.Height = 36;
                tile.CornerRadius = new CornerRadius(9);
                tile.Background = Theme.Ink3Brush;
                TextBlock t = Label(18, Theme.TextBrush);
                t.Text = a.IsSystem ? "\uE7F8" : a.Name.Substring(0, 1).ToUpper();
                if (a.IsSystem) t.FontFamily = Theme.Icons;
                t.HorizontalAlignment = HorizontalAlignment.Center;
                t.VerticalAlignment = VerticalAlignment.Center;
                tile.Child = t;
                return tile;
            }

            public void Update(AppState a)
            {
                muted = a.Mute;
                fader.Max = a.CanBoost ? AudioService.MaxLevel : 1f;
                fader.Muted = a.Mute;
                fader.Sync(Math.Min(a.Level, fader.Max));
                fader.SetPeak(a.Peak);
                SetText(name, a.Name);
                SetText(value, Theme.Percent(fader.Level));
                Brush color = a.Mute ? Theme.DimBrush : (fader.Level > 1f ? Theme.LevelBrush(fader.Level) : Theme.TextBrush);
                if (value.Foreground != color) value.Foreground = color;

                bool limiting = a.Boosting && a.Reduction < 0.89f && !a.Mute;
                SetText(note, a.Mute ? "silenciado" : (a.Note != null ? "máx. 100 %" : (limiting ? "limitando" : (a.Active ? "" : "en pausa"))));
                Brush noteColor = limiting ? Theme.AmberBrush : Theme.DimBrush;
                if (note.Foreground != noteColor) note.Foreground = noteColor;
                SetGlyph(mute, a.Mute);

                string tip = a.Name + "\n" + a.Output + (a.Note != null ? "\n" + a.Note : "");
                if ((string)name.ToolTip != tip) name.ToolTip = tip;
            }
        }

        /// <summary>Una salida (altavoces, auriculares, monitor...) con su volumen y el botón para usarla.</summary>
        private sealed class OutputRow
        {
            public readonly Border View = new Border();
            private readonly LevelSlider slider = new LevelSlider();
            private readonly TextBlock name, detail, value;
            private readonly Button mute, use;
            private readonly TextBlock inUse, glyph;
            private bool muted;

            public OutputRow(MainWindow owner, string id)
            {
                View.CornerRadius = new CornerRadius(10);
                View.Padding = new Thickness(12, 10, 10, 8);
                View.Margin = new Thickness(0, 0, 0, 8);

                Grid g = new Grid();
                g.ColumnDefinitions.Add(new ColumnDefinition()); g.ColumnDefinitions[0].Width = GridLength.Auto;
                g.ColumnDefinitions.Add(new ColumnDefinition());
                g.ColumnDefinitions.Add(new ColumnDefinition()); g.ColumnDefinitions[2].Width = GridLength.Auto;
                g.RowDefinitions.Add(new RowDefinition()); g.RowDefinitions.Add(new RowDefinition());

                glyph = Label(18, Theme.DimBrush);
                glyph.FontFamily = Theme.Icons;
                glyph.Margin = new Thickness(0, 0, 12, 0);
                glyph.VerticalAlignment = VerticalAlignment.Center;
                g.Children.Add(glyph);

                StackPanel names = new StackPanel();
                name = Label(13, Theme.TextBrush);
                detail = Label(11.5, Theme.DimBrush);
                names.Children.Add(name); names.Children.Add(detail);
                Grid.SetColumn(names, 1);
                g.Children.Add(names);

                use = new Button();
                use.Style = (Style)owner.root.FindResource("Pill");
                use.Content = "Usar";
                use.FontSize = 12;
                use.Padding = new Thickness(12, 4, 12, 5);
                use.VerticalAlignment = VerticalAlignment.Center;
                use.Margin = new Thickness(8, 0, 0, 0);
                use.Background = Theme.Ink3Brush;
                use.ToolTip = "Enviar el sonido de Windows por aquí";
                use.Click += delegate { owner.service.SetDefaultDevice(id); };
                Grid.SetColumn(use, 2);
                g.Children.Add(use);
                inUse = Label(12, Theme.MintBrush);
                inUse.Text = "En uso";
                inUse.VerticalAlignment = VerticalAlignment.Center;
                inUse.Margin = new Thickness(8, 0, 4, 0);
                Grid.SetColumn(inUse, 2);
                g.Children.Add(inUse);

                DockPanel line = new DockPanel();
                line.Margin = new Thickness(-6, 6, 0, 0);
                mute = owner.MuteButton("salida");
                mute.Width = 30; mute.Height = 26; mute.FontSize = 13;
                mute.Background = Brushes.Transparent;
                mute.Click += delegate { owner.service.SetDeviceMute(id, !muted); };
                line.Children.Add(mute);
                value = Label(13, Theme.TextBrush);
                value.FontFamily = Theme.Digits;
                value.Width = 48;
                value.TextAlignment = TextAlignment.Right;
                value.VerticalAlignment = VerticalAlignment.Center;
                DockPanel.SetDock(value, Dock.Right);
                line.Children.Add(value);
                slider.Orientation = Orientation.Horizontal;
                slider.Height = 24;
                slider.Margin = new Thickness(4, 0, 0, 0);
                slider.LevelChanged += delegate(float v) { value.Text = Theme.Percent(v); owner.service.SetDeviceLevel(id, v); };
                line.Children.Add(slider);
                Grid.SetRow(line, 1);
                Grid.SetColumnSpan(line, 3);
                g.Children.Add(line);
                View.Child = g;
            }

            public void Update(DeviceState d)
            {
                muted = d.Mute;
                SetText(name, d.Name);
                SetText(detail, d.Detail);
                SetText(glyph, d.Kind == 3 || d.Kind == 5 ? "\uE7F6" : (d.Kind == 9 || d.Kind == 8 ? "\uE7F4" : "\uE7F5"));
                slider.Muted = d.Mute;
                slider.Sync(d.Level);
                SetText(value, Theme.Percent(slider.Level));
                Brush color = d.Mute ? Theme.DimBrush : (slider.Level > 1f ? Theme.LevelBrush(slider.Level) : Theme.TextBrush);
                if (value.Foreground != color) value.Foreground = color;
                SetGlyph(mute, d.Mute);
                View.Background = d.IsDefault ? Theme.Ink2Brush : Brushes.Transparent;
                use.Visibility = d.IsDefault ? Visibility.Collapsed : Visibility.Visible;
                inUse.Visibility = d.IsDefault ? Visibility.Visible : Visibility.Collapsed;
                string label = "Volumen de " + d.Name + " " + d.Detail;
                if (AutomationProperties.GetName(slider) != label) AutomationProperties.SetName(slider, label);
            }
        }
    }
}
