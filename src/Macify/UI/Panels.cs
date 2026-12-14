using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Macify.Core;
using Windows.Devices.Radios;

namespace Macify.UI;

/// <summary>Base for drop-down panels (Control Centre, Notification Centre): blurred, rounded, closes when focus leaves.</summary>
public abstract class PanelWindow : Window
{
    protected readonly Border Frame;
    DateTime _closedAt = DateTime.MinValue;
    readonly double _baseWidth;

    /// <summary>Tablet mode: panels are drawn larger so every control is finger-sized.</summary>
    public static bool Touch;

    protected PanelWindow(double width, double radius = 16)
    {
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Width = _baseWidth = width;
        SizeToContent = SizeToContent.Height;
        WinChrome.MakeShellWindow(this, noActivate: false);
        Frame = new Border { CornerRadius = new CornerRadius(radius), BorderThickness = new Thickness(0.8), Padding = new Thickness(10) };
        Frame.SetResourceReference(Border.BackgroundProperty, "PanelBg");
        Frame.SetResourceReference(Border.BorderBrushProperty, "PanelBorder");
        Frame.SetResourceReference(TextElement.FontFamilyProperty, "MacFont");
        Frame.SetResourceReference(TextElement.ForegroundProperty, "Fg");
        Content = Frame;
        Deactivated += (_, _) => HidePanel();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) HidePanel(); };
    }

    /// <summary>Toggle; a click on the menu bar icon right after the panel closed (focus loss) shouldn't reopen it.</summary>
    public void Toggle()
    {
        if (IsVisible) { HidePanel(); return; }
        if ((DateTime.Now - _closedAt).TotalMilliseconds < 250) return;
        ShowPanel();
    }

    public virtual void ShowPanel()
    {
        OnOpening();
        var (b, _, scale) = Native.PrimaryMonitor();
        double k = Touch ? Math.Min(1.35, (b.Width / scale - 24) / _baseWidth) : 1;
        Frame.LayoutTransform = k == 1 ? Transform.Identity : new ScaleTransform(k, k);
        Width = _baseWidth * k;
        Left = b.Right / scale - Width - 8;
        Top = b.Top / scale + MenuBar.HeightDip + 6;
        BeginAnimation(OpacityProperty, null);
        Opacity = 0;
        Show();
        Activate();
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120));
        Timeline.SetDesiredFrameRate(fade, 60);
        BeginAnimation(OpacityProperty, fade);
    }

    public void HidePanel()
    {
        if (!IsVisible) return;
        _closedAt = DateTime.Now;
        Hide();
        OnClosed();
    }

    protected virtual void OnOpening() { }
    protected virtual void OnClosed() { }
}

/// <summary>Control Centre: Wi-Fi, Bluetooth, Focus, Dark Mode, Screen Mirroring, display & sound sliders, Now Playing.</summary>
public sealed class ControlCenterWindow : PanelWindow
{
    readonly Shell _shell;
    readonly Border _wifiIcon, _btIcon, _focusTile, _darkTile;
    readonly TextBlock _wifiSub, _btSub, _focusSub;
    readonly Slider _brightness, _volume;
    readonly TextBlock _brightnessNote;
    readonly TextBlock _npTitle, _npArtist;
    readonly Image _npArt;
    readonly Button _npPlay;
    readonly DispatcherTimer _mediaTimer;
    bool _loading;
    DateTime _lastBrightnessSet;

    public ControlCenterWindow(Shell shell) : base(320)
    {
        _shell = shell;
        Title = "Control Centre";
        var root = new StackPanel();
        Frame.Child = root;

        // --- row 1: connectivity tile (left) + focus/dark tiles (right)
        var row1 = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        row1.ColumnDefinitions.Add(new ColumnDefinition());
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        row1.ColumnDefinitions.Add(new ColumnDefinition());

        var conn = new StackPanel();
        (var wifiRow, _wifiIcon, _wifiSub) = ToggleRow("", "Wi-Fi", () => ToggleRadio(RadioKind.WiFi));
        (var btRow, _btIcon, _btSub) = ToggleRow("", "Bluetooth", () => ToggleRadio(RadioKind.Bluetooth));
        (var castRow, _, _) = ToggleRow("", "Screen Mirroring", () => { HidePanel(); Native.Chord(0x5B, 0x4B); });
        conn.Children.Add(wifiRow); conn.Children.Add(btRow); conn.Children.Add(castRow);
        var connCard = Ui.Card(conn, padding: new Thickness(10, 8, 10, 8));
        row1.Children.Add(connCard);

        var rightCol = new StackPanel();
        Grid.SetColumn(rightCol, 2);
        (_focusTile, _focusSub) = SmallTile("", "Focus", ToggleFocus);
        (_darkTile, _) = SmallTile("", "Dark Mode", ToggleDark);
        _darkTile.Margin = new Thickness(0, 10, 0, 0);
        rightCol.Children.Add(_focusTile);
        rightCol.Children.Add(_darkTile);
        row1.Children.Add(rightCol);
        root.Children.Add(row1);

        // --- display
        var disp = new StackPanel();
        disp.Children.Add(Ui.Text("Display", 13, FontWeights.SemiBold));
        _brightness = SliderWithIcon(disp, "", v =>
        {
            if (_loading) return;
            int val = (int)v;
            _lastBrightnessSet = DateTime.Now;
            Task.Run(async () =>
            {
                await Task.Delay(60);
                if ((DateTime.Now - _lastBrightnessSet).TotalMilliseconds >= 55) Brightness.Set(val);
            });
        });
        _brightnessNote = Ui.Text("This display can't be dimmed from Windows.", 11, null, "FgDim");
        _brightnessNote.Visibility = Visibility.Collapsed;
        disp.Children.Add(_brightnessNote);
        var dispCard = Ui.Card(disp);
        dispCard.Margin = new Thickness(0, 0, 0, 10);
        root.Children.Add(dispCard);

        // --- sound
        var snd = new StackPanel();
        var sndHeader = new DockPanel();
        sndHeader.Children.Add(Ui.Text("Sound", 13, FontWeights.SemiBold));
        var outBtn = Ui.Plain(Ui.Glyph("", 11), () => { HidePanel(); AppCatalog.Open("ms-settings:sound"); }, new Thickness(4));
        outBtn.HorizontalAlignment = HorizontalAlignment.Right;
        outBtn.ToolTip = "Sound settings";
        sndHeader.Children.Add(outBtn);
        snd.Children.Add(sndHeader);
        _volume = SliderWithIcon(snd, "", v => { if (!_loading) Volume.Set((float)(v / 100.0)); });
        var sndCard = Ui.Card(snd);
        sndCard.Margin = new Thickness(0, 0, 0, 10);
        root.Children.Add(sndCard);

        // --- now playing
        var np = new Grid();
        np.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        np.ColumnDefinitions.Add(new ColumnDefinition());
        np.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _npArt = new Image { Width = 40, Height = 40, Stretch = Stretch.UniformToFill, Margin = new Thickness(0, 0, 10, 0) };
        var artClip = new Border { CornerRadius = new CornerRadius(6), Child = _npArt, ClipToBounds = true };
        np.Children.Add(artClip);
        var txt = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(txt, 1);
        _npTitle = Ui.Text("Not Playing", 13, FontWeights.SemiBold);
        _npArtist = Ui.Text("", 12, null, "FgDim");
        txt.Children.Add(_npTitle); txt.Children.Add(_npArtist);
        np.Children.Add(txt);
        var ctl = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(ctl, 2);
        ctl.Children.Add(Ui.Plain(Ui.Glyph("", 14), async () => { await Media.Previous(); await RefreshMedia(); }, new Thickness(6)));
        _npPlay = Ui.Plain(Ui.Glyph("", 16), async () => { await Media.PlayPause(); await Task.Delay(250); await RefreshMedia(); }, new Thickness(6));
        ctl.Children.Add(_npPlay);
        ctl.Children.Add(Ui.Plain(Ui.Glyph("", 14), async () => { await Media.Next(); await Task.Delay(400); await RefreshMedia(); }, new Thickness(6)));
        np.Children.Add(ctl);
        root.Children.Add(Ui.Card(np, padding: new Thickness(10)));

        _mediaTimer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, async (_, _) => await RefreshMedia(), Dispatcher);
    }

    static (Border row, Border icon, TextBlock sub) ToggleRow(string glyph, string title, Action click)
    {
        var g = new Grid { Margin = new Thickness(0, 3, 0, 3), Background = Brushes.Transparent, Cursor = Cursors.Hand };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        var icon = Ui.Circle(glyph, false, 28);
        g.Children.Add(icon);
        var sp = new StackPanel { Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(sp, 1);
        sp.Children.Add(Ui.Text(title, 12.5, FontWeights.SemiBold));
        var sub = Ui.Text("", 11, null, "FgDim");
        sp.Children.Add(sub);
        g.Children.Add(sp);
        g.MouseLeftButtonUp += (_, _) => click();
        var wrap = new Border { Child = g };
        return (wrap, icon, sub);
    }

    static (Border tile, TextBlock sub) SmallTile(string glyph, string title, Action click)
    {
        var g = new Grid { Cursor = Cursors.Hand, Background = Brushes.Transparent };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        var icon = Ui.Circle(glyph, false, 28);
        icon.Name = "Icon";
        g.Children.Add(icon);
        var sp = new StackPanel { Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(sp, 1);
        sp.Children.Add(Ui.Text(title, 12.5, FontWeights.SemiBold));
        var sub = Ui.Text("", 11, null, "FgDim");
        sp.Children.Add(sub);
        g.Children.Add(sp);
        g.MouseLeftButtonUp += (_, _) => click();
        var card = Ui.Card(g, padding: new Thickness(10, 9, 10, 9));
        return (card, sub);
    }

    static void SetCircle(Border circle, bool on)
    {
        circle.SetResourceReference(Border.BackgroundProperty, on ? "Accent" : "HoverBg");
        if (circle.Child is TextBlock t) t.SetResourceReference(TextBlock.ForegroundProperty, on ? "AccentFg" : "Fg");
    }

    static Border TileIcon(Border tile) => (Border)((Grid)tile.Child).Children[0];

    static Slider SliderWithIcon(Panel parent, string glyph, Action<double> changed)
    {
        var g = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        var slider = Ui.Slider("MacSlider", 0, 100, 50, changed);
        g.Children.Add(slider);
        var icon = Ui.Glyph(glyph, 11);
        icon.HorizontalAlignment = HorizontalAlignment.Left;
        icon.Margin = new Thickness(7, 0, 0, 0);
        icon.IsHitTestVisible = false;
        icon.Foreground = new SolidColorBrush(Color.FromArgb(0xB0, 0x40, 0x40, 0x40));
        g.Children.Add(icon);
        parent.Children.Add(g);
        return slider;
    }

    protected override async void OnOpening()
    {
        _loading = true;
        float vol = Volume.Get();
        _volume.IsEnabled = vol >= 0;
        _volume.Value = vol < 0 ? 0 : (Volume.IsMuted() ? 0 : vol * 100);
        SetCircle(TileIcon(_focusTile), Settings.Current.FocusMode);
        _focusSub.Text = Settings.Current.FocusMode ? "On" : "";
        SetCircle(TileIcon(_darkTile), Theme.IsDark);
        _loading = false;
        _mediaTimer.Start();

        var bTask = Task.Run(Brightness.Get);
        var wifi = await Radios.IsOn(RadioKind.WiFi);
        var bt = await Radios.IsOn(RadioKind.Bluetooth);
        SetCircle(_wifiIcon, wifi == true);
        var (kind, name, _) = NetStatus.Get();
        _wifiSub.Text = wifi == null ? (kind == NetStatus.Kind.Ethernet ? "Ethernet" : "Unavailable") : wifi == true ? (kind == NetStatus.Kind.WiFi ? name : "On") : "Off";
        SetCircle(_btIcon, bt == true);
        _btSub.Text = bt == null ? "Unavailable" : bt == true ? "On" : "Off";
        int br = await bTask;
        _loading = true;
        _brightness.IsEnabled = br >= 0;
        _brightness.Value = Math.Max(br, 0);
        _brightnessNote.Visibility = br >= 0 ? Visibility.Collapsed : Visibility.Visible;
        _loading = false;
        await RefreshMedia();
    }

    protected override void OnClosed() => _mediaTimer.Stop();

    async Task RefreshMedia()
    {
        var info = await Media.GetInfo();
        if (info == null || string.IsNullOrEmpty(info.Title))
        {
            _npTitle.Text = "Not Playing"; _npArtist.Text = ""; _npArt.Source = null;
            ((TextBlock)_npPlay.Content).Text = "";
            return;
        }
        _npTitle.Text = info.Title;
        _npArtist.Text = info.Artist;
        _npArt.Source = info.Art;
        ((TextBlock)_npPlay.Content).Text = info.Playing ? "" : "";
    }

    async void ToggleRadio(RadioKind kind)
    {
        var on = await Radios.IsOn(kind);
        if (on == null) { AppCatalog.Open(kind == RadioKind.WiFi ? "ms-settings:network-wifi" : "ms-settings:bluetooth"); return; }
        await Radios.Set(kind, !on.Value);
        await Task.Delay(400);
        OnOpening();
    }

    void ToggleFocus()
    {
        Settings.Current.FocusMode = !Settings.Current.FocusMode;
        Settings.Commit();
        SetCircle(TileIcon(_focusTile), Settings.Current.FocusMode);
        _focusSub.Text = Settings.Current.FocusMode ? "On" : "";
    }

    void ToggleDark()
    {
        bool dark = !Theme.IsDark;
        var s = Settings.Current;
        if (s.Appearance is "Light" or "Dark") { s.Appearance = dark ? "Dark" : "Light"; Settings.Save(); }
        else if (s.Appearance == "Auto") { s.Appearance = dark ? "Dark" : "Light"; Settings.Save(); }
        Theme.SetWindowsDark(dark);
        SetCircle(TileIcon(_darkTile), dark);
    }
}
