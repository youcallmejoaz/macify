using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Media;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Macify.Core;
using Microsoft.Win32;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace Macify.UI;

public sealed class MacNotification
{
    public uint Id;
    public string App = "";
    public string? Aumid;
    public string Title = "";
    public string Body = "";
    public DateTimeOffset Time;
    public ImageSource? Icon;
}

/// <summary>
/// Reads Windows notifications (with the user's permission) and re-shows them as Mac-style banners,
/// while switching off Windows' own pop-up banners per app. Everything still lands in the Windows notification list.
/// </summary>
public sealed class NotificationService
{
    const string SettingsKey = @"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings";
    UserNotificationListener? _listener;
    readonly HashSet<uint> _seen = new();
    readonly DispatcherTimer _poll;
    readonly List<BannerWindow> _banners = new();
    bool _primed;

    public string Status { get; private set; } = "Not started";
    public bool Running => _poll.IsEnabled || _safety.IsEnabled;
    bool _eventDriven;
    readonly DispatcherTimer _safety;
    public event Action? ListChanged;

    public NotificationService()
    {
        _safety = new DispatcherTimer(TimeSpan.FromSeconds(20), DispatcherPriority.ApplicationIdle, async (_, _) => await Poll(), Dispatcher.CurrentDispatcher);
        _poll = new DispatcherTimer(TimeSpan.FromMilliseconds(1500), DispatcherPriority.Background, async (_, _) => await Poll(), Dispatcher.CurrentDispatcher);
    }

    public async Task Start()
    {
        try
        {
            _listener = UserNotificationListener.Current;
            var access = await _listener.RequestAccessAsync();
            if (access != UserNotificationListenerAccessStatus.Allowed)
            {
                Status = "Windows denied notification access. Allow it in Settings › Privacy & security › Notifications.";
                Log.Info("notification access: " + access);
                return;
            }
            Status = "Running";
            SuppressWindowsBanners();
            _primed = false;
            await Poll();
            // Push notifications when Windows allows it (no polling at all); otherwise poll every 1.5 s.
            try
            {
                if (!_eventDriven)
                {
                    var d = Dispatcher.CurrentDispatcher;
                    _listener.NotificationChanged += (_, _) => d.BeginInvoke(async () => await Poll());
                    _eventDriven = true;
                }
                _safety.Start();
            }
            catch { _poll.Start(); }
        }
        catch (Exception ex)
        {
            Status = "This Windows build doesn't let Macify read notifications (" + ex.Message + ").";
            Log.Error("notification listener", ex);
        }
    }

    public void Stop()
    {
        _poll.Stop();
        _safety.Stop();
        RestoreWindowsBanners();
        foreach (var b in _banners.ToList()) b.Close();
        _banners.Clear();
        Status = "Off";
    }

    async Task Poll()
    {
        if (_listener == null) return;
        IReadOnlyList<UserNotification> list;
        try { list = await _listener.GetNotificationsAsync(NotificationKinds.Toast); }
        catch { return; }
        bool changed = false;
        var current = new HashSet<uint>();
        foreach (var n in list)
        {
            current.Add(n.Id);
            if (_seen.Contains(n.Id)) continue;
            _seen.Add(n.Id);
            changed = true;
            if (!_primed) continue; // don't replay everything that was already there at start-up
            var mac = await Convert(n);
            if (mac == null) continue;
            if (mac.Aumid != null) SuppressBannerFor(mac.Aumid);
            if (!Settings.Current.FocusMode && !WindowTracker.IsFullscreen(Native.GetForegroundWindow())) ShowBanner(mac);
        }
        if (_seen.RemoveWhere(id => !current.Contains(id)) > 0) changed = true;
        _primed = true;
        if (changed) ListChanged?.Invoke();
    }

    public async Task<List<MacNotification>> GetAll()
    {
        var result = new List<MacNotification>();
        if (_listener == null) return result;
        try
        {
            foreach (var n in await _listener.GetNotificationsAsync(NotificationKinds.Toast))
            {
                var m = await Convert(n);
                if (m != null) result.Add(m);
            }
        }
        catch { }
        return result.OrderByDescending(m => m.Time).ToList();
    }

    public void Remove(uint id) { try { _listener?.RemoveNotification(id); } catch { } }
    public void ClearAll() { try { _listener?.ClearNotifications(); } catch { } }

    static readonly Dictionary<string, ImageSource?> LogoCache = new();

    static async Task<MacNotification?> Convert(UserNotification n)
    {
        try
        {
            var binding = n.Notification?.Visual?.GetBinding(KnownNotificationBindings.ToastGeneric);
            var texts = binding?.GetTextElements().Select(t => t.Text).Where(t => !string.IsNullOrWhiteSpace(t)).ToList() ?? new List<string>();
            string app = "", aumid = "";
            try { app = n.AppInfo.DisplayInfo.DisplayName; aumid = n.AppInfo.AppUserModelId; } catch { }
            var m = new MacNotification
            {
                Id = n.Id, App = app, Aumid = string.IsNullOrEmpty(aumid) ? null : aumid, Time = n.CreationTime,
                Title = texts.ElementAtOrDefault(0) ?? app, Body = string.Join("\n", texts.Skip(1)),
            };
            string key = aumid.Length > 0 ? aumid : app;
            if (!LogoCache.TryGetValue(key, out var icon))
            {
                icon = aumid.Length > 0 ? IconLoader.Get(@"shell:AppsFolder\" + aumid, 64) : null;
                if (icon == null)
                {
                    try
                    {
                        var logo = n.AppInfo.DisplayInfo.GetLogo(new Windows.Foundation.Size(64, 64));
                        using var ras = await logo.OpenReadAsync();
                        using var s = ras.AsStreamForRead();
                        var ms = new MemoryStream(); await s.CopyToAsync(ms); ms.Position = 0;
                        var bi = new BitmapImage(); bi.BeginInit(); bi.CacheOption = BitmapCacheOption.OnLoad; bi.StreamSource = ms; bi.EndInit(); bi.Freeze();
                        icon = bi;
                    }
                    catch { }
                }
                LogoCache[key] = icon;
            }
            m.Icon = icon;
            return m;
        }
        catch { return null; }
    }

    // ------------------------------------------------------------------ banners
    void ShowBanner(MacNotification n)
    {
        var b = new BannerWindow(n, this);
        b.Closed += (_, _) => { _banners.Remove(b); Restack(); };
        _banners.Insert(0, b);
        while (_banners.Count > 4) _banners[^1].Dismiss();
        Restack();
        b.ShowBanner();
        if (Settings.Current.NotificationSound)
        {
            try { var p = Personalize.NotificationSoundPath(); if (File.Exists(p)) new SoundPlayer(p).Play(); } catch { }
        }
    }

    void Restack()
    {
        var (b, _, scale) = Native.PrimaryMonitor();
        double y = b.Top / scale + MenuBar.HeightDip + 8;
        foreach (var w in _banners)
        {
            w.TargetTop = y;
            y += w.ActualHeight > 0 ? w.ActualHeight + 8 : 84;
        }
    }

    public void OpenApp(MacNotification n)
    {
        // Prefer an existing window of that app; otherwise launch it.
        var wins = WindowTracker.GetAppWindows();
        var match = wins.FirstOrDefault(w => n.Aumid != null && string.Equals(w.Aumid, n.Aumid, StringComparison.OrdinalIgnoreCase))
                 ?? wins.FirstOrDefault(w => !string.IsNullOrEmpty(n.App) && (WindowTracker.FriendlyName(w.ExePath).Contains(n.App, StringComparison.OrdinalIgnoreCase)
                                                                              || n.App.Contains(WindowTracker.FriendlyName(w.ExePath), StringComparison.OrdinalIgnoreCase)));
        if (match != null) WindowTracker.Activate(match.Hwnd);
        else if (n.Aumid != null) AppCatalog.Launch(@"shell:AppsFolder\" + n.Aumid);
    }

    // ------------------------------------------------------------------ Windows banner suppression
    void SuppressWindowsBanners()
    {
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(SettingsKey);
            if (root == null) return;
            foreach (var aumid in root.GetSubKeyNames()) SuppressBannerFor(aumid);
        }
        catch (Exception ex) { Log.Error("suppress banners", ex); }
    }

    void SuppressBannerFor(string aumid)
    {
        var backup = Settings.Current.BannerBackup;
        if (backup.ContainsKey(aumid)) return;
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(SettingsKey + "\\" + aumid);
            object? old = k.GetValue("ShowBanner");
            backup[aumid] = old is int i ? i : -1;
            k.SetValue("ShowBanner", 0, RegistryValueKind.DWord);
            Settings.Save();
        }
        catch { }
    }

    public static void RestoreWindowsBanners()
    {
        var backup = Settings.Current.BannerBackup;
        if (backup.Count == 0) return;
        foreach (var (aumid, value) in backup)
        {
            try
            {
                using var k = Registry.CurrentUser.CreateSubKey(SettingsKey + "\\" + aumid);
                if (value < 0) k.DeleteValue("ShowBanner", false);
                else k.SetValue("ShowBanner", value, RegistryValueKind.DWord);
            }
            catch { }
        }
        backup.Clear();
        Settings.Save();
    }
}

/// <summary>A single Mac-style notification banner (top-right, slides in, auto-dismisses).</summary>
public sealed class BannerWindow : Window
{
    readonly MacNotification _n;
    readonly NotificationService _svc;
    readonly DispatcherTimer _timer;
    readonly TranslateTransform _slide = new(360, 0);
    double _targetTop;
    bool _closing;

    public double TargetTop
    {
        get => _targetTop;
        set
        {
            _targetTop = value;
            if (IsLoaded) BeginAnimation(TopProperty, new DoubleAnimation(value, TimeSpan.FromMilliseconds(200)) { EasingFunction = new CubicEase() });
            else Top = value;
        }
    }

    public BannerWindow(MacNotification n, NotificationService svc)
    {
        _n = n; _svc = svc;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Width = 360;
        SizeToContent = SizeToContent.Height;
        Title = "Notification";
        WinChrome.MakeShellWindow(this, noActivate: true);

        var frame = new Border { CornerRadius = new CornerRadius(16), Padding = new Thickness(12, 10, 12, 11), BorderThickness = new Thickness(0.8), RenderTransform = _slide };
        frame.SetResourceReference(Border.BackgroundProperty, "BannerBg");
        frame.SetResourceReference(Border.BorderBrushProperty, "PanelBorder");
        frame.SetResourceReference(TextElement.FontFamilyProperty, "MacFont");
        frame.SetResourceReference(TextElement.ForegroundProperty, "Fg");

        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        var icon = new Image { Source = n.Icon, Width = 36, Height = 36, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Top };
        RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
        g.Children.Add(icon);
        var text = new StackPanel();
        Grid.SetColumn(text, 1);
        var head = new DockPanel();
        var time = Ui.Text("now", 11.5, null, "FgDim");
        DockPanel.SetDock(time, Dock.Right);
        head.Children.Add(time);
        head.Children.Add(Ui.Text(n.Title, 13, FontWeights.SemiBold));
        text.Children.Add(head);
        if (!string.IsNullOrWhiteSpace(n.Body))
        {
            var body = Ui.Text(n.Body, 13);
            body.TextWrapping = TextWrapping.Wrap;
            body.MaxHeight = 54;
            text.Children.Add(body);
        }
        g.Children.Add(text);
        frame.Child = g;

        // close "x" at the top-left on hover, like macOS
        var close = Ui.Plain(Ui.Glyph("", 8), Dismiss, new Thickness(0));
        close.Width = close.Height = 18;
        close.HorizontalAlignment = HorizontalAlignment.Left;
        close.VerticalAlignment = VerticalAlignment.Top;
        close.Margin = new Thickness(-6, -6, 0, 0);
        close.Visibility = Visibility.Hidden;
        close.SetResourceReference(Control.BackgroundProperty, "MenuBg");
        var host = new Grid { Margin = new Thickness(6) };
        host.Children.Add(frame);
        host.Children.Add(close);
        Content = host;

        host.MouseEnter += (_, _) => { close.Visibility = Visibility.Visible; _timer.Stop(); };
        host.MouseLeave += (_, _) => { close.Visibility = Visibility.Hidden; _timer.Start(); };
        frame.MouseLeftButtonUp += (_, _) => { _svc.OpenApp(_n); Dismiss(); };

        _timer = new DispatcherTimer(TimeSpan.FromSeconds(Math.Max(2, Settings.Current.BannerSeconds)), DispatcherPriority.Normal, (_, _) => Dismiss(), Dispatcher);
    }

    public void ShowBanner()
    {
        var (b, _, scale) = Native.PrimaryMonitor();
        Left = b.Right / scale - Width - 4;
        Show();
        _slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(360, 0, TimeSpan.FromMilliseconds(320)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        _timer.Start();
    }

    public void Dismiss()
    {
        if (_closing) return;
        _closing = true;
        _timer.Stop();
        var a = new DoubleAnimation(0, 380, TimeSpan.FromMilliseconds(220)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
        a.Completed += (_, _) => Close();
        _slide.BeginAnimation(TranslateTransform.XProperty, a);
    }
}

/// <summary>Notification Centre: date, calendar and the notification list. Opens from the clock.</summary>
public sealed class NotificationCenterWindow : PanelWindow
{
    readonly NotificationService _svc;
    readonly StackPanel _list;
    readonly TextBlock _dateBig, _status;
    readonly Grid _calendar;
    readonly TextBlock _monthLabel;
    DateTime _month = new(DateTime.Today.Year, DateTime.Today.Month, 1);

    public NotificationCenterWindow(NotificationService svc) : base(360)
    {
        _svc = svc;
        Title = "Notification Centre";
        Frame.Padding = new Thickness(12);
        var root = new StackPanel();
        Frame.Child = root;

        // date + calendar widget
        var cal = new StackPanel();
        _dateBig = Ui.Text("", 15, FontWeights.SemiBold);
        cal.Children.Add(_dateBig);
        var monthRow = new DockPanel { Margin = new Thickness(0, 8, 0, 4) };
        var nav = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(nav, Dock.Right);
        nav.Children.Add(Ui.Plain(Ui.Glyph("", 10), () => { _month = _month.AddMonths(-1); BuildCalendar(); }, new Thickness(6, 2, 6, 2)));
        nav.Children.Add(Ui.Plain(Ui.Glyph("", 10), () => { _month = _month.AddMonths(1); BuildCalendar(); }, new Thickness(6, 2, 6, 2)));
        monthRow.Children.Add(nav);
        _monthLabel = Ui.Text("", 12, FontWeights.SemiBold, "Accent");
        monthRow.Children.Add(_monthLabel);
        cal.Children.Add(monthRow);
        _calendar = new Grid();
        for (int i = 0; i < 7; i++) _calendar.ColumnDefinitions.Add(new ColumnDefinition());
        cal.Children.Add(_calendar);
        root.Children.Add(Ui.Card(cal));

        // notifications header
        var header = new DockPanel { Margin = new Thickness(4, 14, 4, 6) };
        var clear = Ui.Plain(Ui.Text("Clear All", 12, null, "FgDim"), async () => { _svc.ClearAll(); await Task.Delay(150); await Reload(); }, new Thickness(6, 2, 6, 2));
        DockPanel.SetDock(clear, Dock.Right);
        header.Children.Add(clear);
        header.Children.Add(Ui.Text("Notifications", 14, FontWeights.SemiBold));
        root.Children.Add(header);

        _status = Ui.Text("", 12, null, "FgDim");
        _status.TextWrapping = TextWrapping.Wrap;
        _status.Margin = new Thickness(4, 0, 4, 6);
        root.Children.Add(_status);

        _list = new StackPanel();
        var scroll = new ScrollViewer { Content = _list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 520 };
        root.Children.Add(scroll);
        _svc.ListChanged += async () => { if (IsVisible) await Reload(); };
    }

    protected override async void OnOpening()
    {
        _month = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        _dateBig.Text = DateTime.Now.ToString("dddd d MMMM", CultureInfo.CurrentCulture);
        BuildCalendar();
        await Reload();
    }

    void BuildCalendar()
    {
        _calendar.Children.Clear();
        _calendar.RowDefinitions.Clear();
        _monthLabel.Text = _month.ToString("MMMM yyyy", CultureInfo.CurrentCulture).ToUpperInvariant();
        var culture = CultureInfo.CurrentCulture;
        int firstDow = (int)culture.DateTimeFormat.FirstDayOfWeek;
        _calendar.RowDefinitions.Add(new RowDefinition());
        for (int i = 0; i < 7; i++)
        {
            var d = Ui.Text(culture.DateTimeFormat.ShortestDayNames[(firstDow + i) % 7], 10.5, FontWeights.SemiBold, "FgDim");
            d.HorizontalAlignment = HorizontalAlignment.Center;
            Grid.SetColumn(d, i);
            _calendar.Children.Add(d);
        }
        int offset = ((int)_month.DayOfWeek - firstDow + 7) % 7;
        int days = DateTime.DaysInMonth(_month.Year, _month.Month);
        int rows = (offset + days + 6) / 7;
        for (int r = 0; r < rows; r++) _calendar.RowDefinitions.Add(new RowDefinition { Height = new GridLength(26) });
        for (int day = 1; day <= days; day++)
        {
            int cell = offset + day - 1;
            bool today = _month.Year == DateTime.Today.Year && _month.Month == DateTime.Today.Month && day == DateTime.Today.Day;
            var t = Ui.Text(day.ToString(), 12, today ? FontWeights.Bold : FontWeights.Normal, today ? "AccentFg" : "Fg");
            t.HorizontalAlignment = HorizontalAlignment.Center;
            var b = new Border { Width = 24, Height = 24, CornerRadius = new CornerRadius(12), Child = t };
            if (today) b.SetResourceReference(Border.BackgroundProperty, "Accent");
            Grid.SetRow(b, 1 + cell / 7);
            Grid.SetColumn(b, cell % 7);
            _calendar.Children.Add(b);
        }
    }

    async Task Reload()
    {
        _status.Text = _svc.Running ? "" : (Settings.Current.MacNotifications ? _svc.Status : "Mac-style notifications are off in Macify Settings.");
        _status.Visibility = string.IsNullOrEmpty(_status.Text) ? Visibility.Collapsed : Visibility.Visible;
        var all = await _svc.GetAll();
        _list.Children.Clear();
        if (all.Count == 0 && _svc.Running)
        {
            var none = Ui.Text("No Notifications", 13, null, "FgDim");
            none.HorizontalAlignment = HorizontalAlignment.Center;
            none.Margin = new Thickness(0, 10, 0, 10);
            _list.Children.Add(none);
        }
        foreach (var group in all.GroupBy(n => n.App))
        {
            foreach (var n in group.Take(5)) _list.Children.Add(Row(n));
        }
    }

    UIElement Row(MacNotification n)
    {
        var g = new Grid { Cursor = Cursors.Hand };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        var icon = new Image { Source = n.Icon, Width = 32, Height = 32, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Top };
        g.Children.Add(icon);
        var sp = new StackPanel();
        Grid.SetColumn(sp, 1);
        var head = new DockPanel();
        var ago = Ui.Text(Ago(n.Time), 11, null, "FgDim");
        DockPanel.SetDock(ago, Dock.Right);
        head.Children.Add(ago);
        head.Children.Add(Ui.Text(n.Title, 13, FontWeights.SemiBold));
        sp.Children.Add(head);
        if (!string.IsNullOrWhiteSpace(n.Body))
        {
            var body = Ui.Text(n.Body, 12.5);
            body.TextWrapping = TextWrapping.Wrap;
            body.MaxHeight = 52;
            sp.Children.Add(body);
        }
        var app = Ui.Text(n.App, 11, null, "FgDim");
        sp.Children.Add(app);
        g.Children.Add(sp);
        var card = Ui.Card(g, padding: new Thickness(10));
        card.Margin = new Thickness(0, 0, 0, 8);
        card.MouseLeftButtonUp += (_, _) => { _svc.OpenApp(n); HidePanel(); };
        card.MouseRightButtonUp += async (_, _) => { _svc.Remove(n.Id); await Task.Delay(100); await Reload(); };
        card.ToolTip = "Click to open · right-click to clear";
        return card;
    }

    static string Ago(DateTimeOffset t)
    {
        var d = DateTimeOffset.Now - t;
        if (d.TotalMinutes < 1) return "now";
        if (d.TotalMinutes < 60) return $"{(int)d.TotalMinutes}m ago";
        if (d.TotalHours < 24) return $"{(int)d.TotalHours}h ago";
        return t.LocalDateTime.ToString("d MMM", CultureInfo.CurrentCulture);
    }
}
