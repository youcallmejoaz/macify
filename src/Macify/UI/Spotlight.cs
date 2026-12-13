using System;
using System.Collections.Generic;
using System.Data;
using System.Data.OleDb;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Macify.Core;

namespace Macify.UI;

/// <summary>Spotlight: apps, settings, files (Windows Search index), a calculator and web search. Alt+Space.</summary>
public sealed class SpotlightWindow : Window
{
    sealed class Result
    {
        public string Title = "", Subtitle = "", Group = "";
        public ImageSource? Icon;
        public string? Glyph;
        public Action Open = () => { };
        public Action? Reveal;
        public double Score;
    }

    readonly TextBox _box;
    readonly TextBlock _hint;
    readonly StackPanel _results;
    readonly Border _resultsHost;
    List<Result> _items = new();
    int _sel;
    CancellationTokenSource? _fileCts;
    DateTime _hiddenAt = DateTime.MinValue;

    static readonly (string name, string uri, string keywords)[] SettingsPages =
    {
        ("Wi-Fi", "ms-settings:network-wifi", "wifi wireless internet network"),
        ("Bluetooth & devices", "ms-settings:bluetooth", "bluetooth devices headphones mouse"),
        ("Display", "ms-settings:display", "display screen resolution brightness night light scale"),
        ("Sound", "ms-settings:sound", "sound audio volume speakers microphone"),
        ("Notifications", "ms-settings:notifications", "notifications focus do not disturb"),
        ("Battery & power", "ms-settings:batterysaver", "battery power energy sleep"),
        ("Personalisation", "ms-settings:personalization", "personalization wallpaper background theme colors"),
        ("Apps", "ms-settings:appsfeatures", "apps uninstall programs installed"),
        ("Default apps", "ms-settings:defaultapps", "default apps browser"),
        ("Windows Update", "ms-settings:windowsupdate", "update windows updates"),
        ("Storage", "ms-settings:storagesense", "storage disk space"),
        ("Keyboard", "ms-settings:typing", "keyboard typing language"),
        ("Mouse", "ms-settings:mousetouchpad", "mouse cursor pointer"),
        ("Touchpad", "ms-settings:devices-touchpad", "touchpad trackpad gestures"),
        ("Printers", "ms-settings:printers", "printer scanner"),
        ("Accounts", "ms-settings:yourinfo", "account user profile"),
        ("Date & time", "ms-settings:dateandtime", "date time clock timezone"),
        ("Privacy & security", "ms-settings:privacy", "privacy security permissions"),
        ("Control Panel", "control.exe", "control panel classic"),
        ("Task Manager", "taskmgr.exe", "task manager activity monitor processes"),
        ("Terminal", "wt.exe", "terminal console command prompt powershell"),
    };

    public SpotlightWindow()
    {
        Title = "Spotlight";
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Width = 680;
        SizeToContent = SizeToContent.Height;
        WinChrome.MakeShellWindow(this, noActivate: false);

        var frame = new Border { CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(0.8) };
        frame.SetResourceReference(Border.BackgroundProperty, "PanelBg");
        frame.SetResourceReference(Border.BorderBrushProperty, "PanelBorder");
        frame.SetResourceReference(TextElement.FontFamilyProperty, "MacFont");
        frame.SetResourceReference(TextElement.ForegroundProperty, "Fg");
        var root = new StackPanel();
        frame.Child = root;
        Content = frame;

        var bar = new Grid { Height = 56, Margin = new Thickness(16, 0, 16, 0) };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition());
        var glass = Ui.Glyph("", 20, "FgDim");
        glass.Margin = new Thickness(0, 0, 12, 0);
        bar.Children.Add(glass);
        _box = new TextBox { FontSize = 22, BorderThickness = new Thickness(0), Background = Brushes.Transparent, VerticalContentAlignment = VerticalAlignment.Center };
        _box.SetResourceReference(TextBox.ForegroundProperty, "Fg");
        _box.SetResourceReference(TextBox.CaretBrushProperty, "Fg");
        _box.SetResourceReference(TextBox.FontFamilyProperty, "MacFont");
        _hint = Ui.Text("Spotlight Search", 22, null, "FgDim");
        _hint.IsHitTestVisible = false;
        _hint.Margin = new Thickness(3, 0, 0, 0);
        Grid.SetColumn(_box, 1); Grid.SetColumn(_hint, 1);
        bar.Children.Add(_hint);
        bar.Children.Add(_box);
        root.Children.Add(bar);

        _results = new StackPanel { Margin = new Thickness(8, 0, 8, 8) };
        _resultsHost = new Border { Child = new ScrollViewer { Content = _results, MaxHeight = 440, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, Visibility = Visibility.Collapsed, BorderThickness = new Thickness(0, 0.8, 0, 0) };
        _resultsHost.SetResourceReference(Border.BorderBrushProperty, "Separator");
        root.Children.Add(_resultsHost);

        _box.TextChanged += (_, _) => Search();
        PreviewKeyDown += OnKey;
        Deactivated += (_, _) => HideSpotlight();
    }

    public void Toggle()
    {
        if (IsVisible) { HideSpotlight(); return; }
        if ((DateTime.Now - _hiddenAt).TotalMilliseconds < 200) return;
        AppCatalog.RefreshIfStale();
        var (b, _, scale) = Native.PrimaryMonitor();
        Left = b.Left / scale + (b.Width / scale - Width) / 2;
        Top = b.Top / scale + b.Height / scale * 0.22;
        _box.Text = "";
        BeginAnimation(OpacityProperty, null);
        Opacity = 0;
        Show();
        var fade = new System.Windows.Media.Animation.DoubleAnimation(1, TimeSpan.FromMilliseconds(110));
        System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(fade, 60);
        BeginAnimation(OpacityProperty, fade);
        Activate();
        WindowTracker.Activate(new System.Windows.Interop.WindowInteropHelper(this).Handle);
        _box.Focus();
        Keyboard.Focus(_box);
    }

    void HideSpotlight()
    {
        if (!IsVisible) return;
        _hiddenAt = DateTime.Now;
        _fileCts?.Cancel();
        Hide();
    }

    void OnKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape: HideSpotlight(); e.Handled = true; break;
            case Key.Down: Move(1); e.Handled = true; break;
            case Key.Up: Move(-1); e.Handled = true; break;
            case Key.Enter:
                if (_sel >= 0 && _sel < _items.Count)
                {
                    var r = _items[_sel];
                    HideSpotlight();
                    if ((Keyboard.Modifiers & ModifierKeys.Control) != 0 && r.Reveal != null) r.Reveal(); else r.Open();
                }
                e.Handled = true;
                break;
        }
    }

    void Move(int d)
    {
        if (_items.Count == 0) return;
        _sel = Math.Clamp(_sel + d, 0, _items.Count - 1);
        Render();
    }

    // ------------------------------------------------------------------ search
    void Search()
    {
        string q = _box.Text.Trim();
        _hint.Visibility = _box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _fileCts?.Cancel();
        if (q.Length == 0) { _items.Clear(); Render(); return; }

        var items = new List<Result>();
        if (TryCalc(q, out string? answer))
            items.Add(new Result { Group = "Calculator", Title = answer!, Subtitle = q + " =", Glyph = "", Score = 1000, Open = () => Clipboard.SetText(answer!) });

        foreach (var a in AppCatalog.Apps)
        {
            double s = Score(a.Name, q);
            if (s <= 0) continue;
            var app = a;
            items.Add(new Result
            {
                Group = "Applications", Title = a.Name, Subtitle = a.IsStore ? "Application" : (a.ExePath ?? "Application"), Score = 500 + s,
                Icon = IconLoader.Get(a.Launch, 64), Open = () => { Shell.Current?.NotifyLaunch(app); AppCatalog.Launch(app.Launch); },
                Reveal = app.ExePath != null ? () => AppCatalog.Reveal(app.ExePath!) : null,
            });
        }
        foreach (var (name, uri, kw) in SettingsPages)
        {
            double s = Math.Max(Score(name, q), kw.Split(' ').Max(k => Score(k, q)) * 0.8);
            if (s <= 0) continue;
            items.Add(new Result { Group = "System Settings", Title = name, Subtitle = "Settings", Glyph = "", Score = 300 + s, Open = () => AppCatalog.Open(uri) });
        }
        items = items.OrderByDescending(i => i.Score).ToList();
        var apps = items.Where(i => i.Group == "Applications").Take(7).ToHashSet();
        items = items.Where(i => i.Group != "Applications" || apps.Contains(i)).ToList();
        var settings = items.Where(i => i.Group == "System Settings").Take(3).ToHashSet();
        items = items.Where(i => i.Group != "System Settings" || settings.Contains(i)).ToList();

        items.Add(WebResult(q));
        _items = items;
        _sel = 0;
        Render();

        if (Settings.Current.SpotlightFiles && q.Length >= 2) _ = SearchFiles(q);
    }

    static Result WebResult(string q) => new()
    {
        Group = "Web", Title = $"Search the web for “{q}”", Subtitle = "Default browser", Glyph = "", Score = -1,
        Open = () => AppCatalog.Open("https://www.google.com/search?q=" + Uri.EscapeDataString(q)),
    };

    static double Score(string name, string q)
    {
        string n = name.ToLowerInvariant(), s = q.ToLowerInvariant();
        if (n == s) return 100;
        if (n.StartsWith(s)) return 80 - Math.Min(n.Length - s.Length, 20) * 0.5;
        var words = n.Split(new[] { ' ', '-', '.', '_' }, StringSplitOptions.RemoveEmptyEntries);
        if (words.Any(w => w.StartsWith(s))) return 60;
        string initials = new(words.Where(w => w.Length > 0).Select(w => w[0]).ToArray());
        if (s.Length >= 2 && initials.StartsWith(s)) return 50;
        if (s.Length >= 3 && n.Contains(s)) return 35;
        return 0;
    }

    async Task SearchFiles(string q)
    {
        var cts = _fileCts = new CancellationTokenSource();
        try
        {
            await Task.Delay(160, cts.Token);
            var files = await Task.Run(() => QueryIndex(q, 8), cts.Token);
            if (cts.IsCancellationRequested || files.Count == 0) return;
            var web = _items.LastOrDefault(i => i.Group == "Web");
            if (web != null) _items.Remove(web);
            foreach (var (path, name, isFolder) in files)
            {
                string p = path;
                _items.Add(new Result
                {
                    Group = isFolder ? "Folders" : "Documents", Title = name, Subtitle = Path.GetDirectoryName(p) ?? p,
                    Icon = IconLoader.Get(p, 64), Score = 0, Open = () => AppCatalog.Open(p), Reveal = () => AppCatalog.Reveal(p),
                });
            }
            if (web != null) _items.Add(web);
            Render();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Error("file search", ex); }
    }

    static List<(string path, string name, bool folder)> QueryIndex(string q, int max)
    {
        var list = new List<(string, string, bool)>();
        string safe = q.Replace("'", "''").Replace("%", "").Replace("[", "").Replace("_", "[_]");
        string scope = "file:" + Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).Replace('\\', '/');
        string sql = $"SELECT TOP {max} System.ItemPathDisplay, System.ItemNameDisplay, System.ItemType FROM SystemIndex " +
                     $"WHERE SCOPE='{scope}' AND System.ItemNameDisplay LIKE '%{safe}%' " +
                     "AND System.ItemPathDisplay NOT LIKE '%\\AppData\\%' AND System.ItemPathDisplay NOT LIKE '%\\node_modules\\%' " +
                     "ORDER BY System.DateModified DESC";
        using var conn = new OleDbConnection("Provider=Search.CollatorDSO;Extended Properties='Application=Windows';");
        conn.Open();
        using var cmd = new OleDbCommand(sql, conn);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string path = r.GetValue(0)?.ToString() ?? "";
            string name = r.GetValue(1)?.ToString() ?? Path.GetFileName(path);
            string type = r.GetValue(2)?.ToString() ?? "";
            if (path.Length > 0) list.Add((path, name, type.Equals("Directory", StringComparison.OrdinalIgnoreCase) || Directory.Exists(path)));
        }
        return list;
    }

    static readonly Regex CalcChars = new(@"^[\d\s\.\,\+\-\*/\(\)\^%x×÷]+$");

    static bool TryCalc(string q, out string? answer)
    {
        answer = null;
        if (!CalcChars.IsMatch(q) || !Regex.IsMatch(q, @"\d\s*[\+\-\*/\^%x×÷]\s*[\d\(]")) return false;
        try
        {
            string expr = q.Replace("×", "*").Replace("x", "*").Replace("÷", "/").Replace(",", "");
            double v = new Calc(expr).Parse();
            if (double.IsNaN(v) || double.IsInfinity(v)) return false;
            answer = Math.Round(v, 10).ToString("#,0.##########", CultureInfo.CurrentCulture);
            return true;
        }
        catch { return false; }
    }

    /// <summary>Small recursive-descent calculator: + - * / ^ % and parentheses.</summary>
    sealed class Calc
    {
        readonly string _s; int _i;
        public Calc(string s) { _s = s.Replace(" ", ""); }
        public double Parse() { double v = Expr(); if (_i != _s.Length) throw new FormatException(); return v; }
        double Expr() { double v = Term(); while (_i < _s.Length && (_s[_i] == '+' || _s[_i] == '-')) { char op = _s[_i++]; double r = Term(); v = op == '+' ? v + r : v - r; } return v; }
        double Term() { double v = Power(); while (_i < _s.Length && (_s[_i] == '*' || _s[_i] == '/' || _s[_i] == '%')) { char op = _s[_i++]; double r = Power(); v = op == '*' ? v * r : op == '/' ? v / r : v % r; } return v; }
        double Power() { double v = Unary(); if (_i < _s.Length && _s[_i] == '^') { _i++; v = Math.Pow(v, Power()); } return v; }
        double Unary() { if (_i < _s.Length && _s[_i] == '-') { _i++; return -Unary(); } if (_i < _s.Length && _s[_i] == '+') { _i++; return Unary(); } return Atom(); }
        double Atom()
        {
            if (_i < _s.Length && _s[_i] == '(') { _i++; double v = Expr(); if (_i >= _s.Length || _s[_i] != ')') throw new FormatException(); _i++; return v; }
            int start = _i;
            while (_i < _s.Length && (char.IsDigit(_s[_i]) || _s[_i] == '.')) _i++;
            if (start == _i) throw new FormatException();
            return double.Parse(_s[start.._i], CultureInfo.InvariantCulture);
        }
    }

    // ------------------------------------------------------------------ render
    void Render()
    {
        _results.Children.Clear();
        _resultsHost.Visibility = _items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        string? lastGroup = null;
        for (int i = 0; i < _items.Count; i++)
        {
            var r = _items[i];
            if (r.Group != lastGroup)
            {
                var h = Ui.Text(r.Group, 11.5, FontWeights.SemiBold, "FgDim");
                h.Margin = new Thickness(10, 8, 0, 3);
                _results.Children.Add(h);
                lastGroup = r.Group;
            }
            _results.Children.Add(Row(r, i == _sel, i));
        }
    }

    UIElement Row(Result r, bool selected, int index)
    {
        var g = new Grid { Height = 40 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        UIElement icon = r.Icon != null
            ? new Image { Source = r.Icon, Width = 28, Height = 28 }
            : Ui.Glyph(r.Glyph ?? "", 18, selected ? "AccentFg" : "Fg");
        g.Children.Add(icon);
        var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(sp, 1);
        sp.Children.Add(Ui.Text(r.Title, 14, null, selected ? "AccentFg" : "Fg"));
        if (!string.IsNullOrEmpty(r.Subtitle))
        {
            var sub = Ui.Text(r.Subtitle, 11, null, selected ? "AccentFg" : "FgDim");
            if (selected) sub.Opacity = 0.8;
            sp.Children.Add(sub);
        }
        g.Children.Add(sp);
        var b = new Border { Child = g, CornerRadius = new CornerRadius(7), Padding = new Thickness(4, 0, 8, 0), Cursor = Cursors.Hand, Background = Brushes.Transparent };
        if (selected) b.SetResourceReference(Border.BackgroundProperty, "Accent");
        b.MouseLeftButtonUp += (_, _) => { _sel = index; HideSpotlight(); r.Open(); };
        b.MouseEnter += (_, _) => { if (_sel != index) { _sel = index; Render(); } };
        return b;
    }
}
