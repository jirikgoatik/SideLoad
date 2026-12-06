using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Shape = System.Windows.Shapes.Shape;
using System.Windows.Threading;
using Microsoft.Win32;
using SideLoad.Core;
using SideLoad.Device;

namespace SideLoad.UI;

public partial class MainWindow : Window, IUserPrompts, ICompanionHost
{
    private readonly SideloadService _svc;
    private readonly DispatcherTimer _deviceTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromMinutes(15) };
    private CancellationTokenSource? _cts;
    private string? _selectedIpa;
    private bool _busy;
    private bool _pollingDevices;

    public MainWindow()
    {
        InitializeComponent();
        _svc = new SideloadService(Settings.Load());

        SourceInitialized += (_, _) => Theme.ApplyBackdrop(this);
        StateChanged += (_, _) =>
            // a maximised WindowChrome window overhangs the screen by the resize border
            RootGrid.Margin = WindowState == WindowState.Maximized ? new Thickness(7, 7, 7, 0) : new Thickness(0);
        Theme.Changed += () => { RenderApps(); };
        DeviceCombo.DropDownClosed += (_, _) => { if (!Sidebar.IsMouseOver) ScheduleSidebar(false, 220); };

        Log.Line += line => Dispatcher.BeginInvoke(() =>
        {
            LogBox.AppendText(line + Environment.NewLine);
            LogBox.ScrollToEnd();
        });
        _svc.AppsChanged += () => Dispatcher.BeginInvoke(RenderApps);
        _svc.SessionChanged += () => Dispatcher.BeginInvoke(RenderAccount);

        LoadSettingsIntoUi();
        RenderAccount();
        RenderApps();

        _deviceTimer.Tick += async (_, _) => await PollDevicesAsync();
        _deviceTimer.Start();
        _refreshTimer.Tick += async (_, _) => await AutoRefreshAsync();
        _refreshTimer.Start();

        Loaded += async (_, _) =>
        {
            MoveNavPill(NavInstall, animate: false);
            if (_svc.Settings.CompanionServer)
            {
                _companion = new CompanionServer(this);
                _companion.Start();
            }
            Log.Write($"SideLoad spuštěn. Data: {AppPaths.Data}");
            await PollDevicesAsync();
        };
    }

    // ================= navigation =================

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        var rb = (RadioButton)sender;
        bool pillWasHidden = NavPill.Opacity < 0.5;
        MoveNavPill(rb, animate: IsLoaded && !pillWasHidden);
        Animate(NavPill, OpacityProperty, null, 1, 180);
        AccountChip.SetResourceReference(Border.BackgroundProperty, "TransparentBrush");
        ShowPage((string)rb.Tag);
    }

    /// <summary>Account isn't in the menu any more: it opens from the account chip, which then carries the selection.</summary>
    private void ShowAccountPage()
    {
        foreach (var rb in new[] { NavInstall, NavApps, NavSettings }) rb.IsChecked = false;
        Animate(NavPill, OpacityProperty, null, 0, 160);
        AccountChip.SetResourceReference(Border.BackgroundProperty, "NavSelected");
        ShowPage("PageAccount");
    }

    private void OpenLog_Click(object sender, System.Windows.Input.MouseButtonEventArgs e) => ShowPage("PageLog");
    private void BackToSettings_Click(object sender, RoutedEventArgs e) => ShowPage("PageSettings");

    private void ShowPage(string target)
    {
        foreach (var page in new FrameworkElement[] { PageInstall, PageApps, PageAccount, PageSettings, PageLog })
        {
            bool show = page.Name == target;
            if (show && page.Visibility != Visibility.Visible)
            {
                page.Visibility = Visibility.Visible;
                // enter: fade in and settle 10px upward (critically damped feel, no overshoot)
                var t = new TranslateTransform();
                page.RenderTransform = t;
                Animate(page, OpacityProperty, 0, 1, 220);
                if (!Theme.ReduceMotion) Animate(t, TranslateTransform.YProperty, 10, 0, 320);
            }
            else if (!show) page.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>The selection pill glides to the chosen item; a new click mid-flight re-targets from where it is.</summary>
    private void MoveNavPill(RadioButton rb, bool animate)
    {
        if (!rb.IsLoaded && animate) return;
        var y = rb.TranslatePoint(new Point(0, 0), NavPanel).Y;
        if (!animate || Theme.ReduceMotion) { NavPillY.BeginAnimation(TranslateTransform.YProperty, null); NavPillY.Y = y; return; }
        Animate(NavPillY, TranslateTransform.YProperty, null, y, 340);
    }

    private void AccountChip_Click(object sender, System.Windows.Input.MouseButtonEventArgs e) => ShowAccountPage();

    // ================= hover sidebar =================
    // A slim icon rail; resting the pointer on it opens the full menu over the page, leaving closes it again.
    // Short delays keep it from flickering when the pointer only passes across it.
    private const double RailWidth = 68, OpenWidth = 248;
    private DispatcherTimer? _sidebarTimer;
    private bool _sidebarOpen;

    private void Sidebar_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e) => ScheduleSidebar(true, 90);

    private void Sidebar_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (DeviceCombo.IsDropDownOpen) return; // the list popup is its own window; leaving into it isn't leaving
        ScheduleSidebar(false, 220);
    }

    private void ScheduleSidebar(bool open, int delayMs)
    {
        _sidebarTimer?.Stop();
        if (open == _sidebarOpen) return;
        _sidebarTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delayMs) };
        _sidebarTimer.Tick += (_, _) => { _sidebarTimer!.Stop(); SetSidebar(open); };
        _sidebarTimer.Start();
    }

    private void AnimateDeviceHost(bool open, int ms)
    {
        DeviceCard.Measure(new Size(DeviceCard.Width, double.PositiveInfinity));
        double from = DeviceHost.ActualHeight, to = open ? DeviceCard.DesiredSize.Height : RailWidth - 20;
        if (Theme.ReduceMotion) ms = 0;
        var a = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = Settle };
        a.Completed += (_, _) =>
        {
            if (_sidebarOpen != open) return;
            DeviceHost.BeginAnimation(HeightProperty, null);
            // open: follow the card (the driver button may appear later); closed: the phone tile
            DeviceHost.Height = open ? double.NaN : RailWidth - 20;
        };
        DeviceHost.BeginAnimation(HeightProperty, a, HandoffBehavior.SnapshotAndReplace);
    }

    private void SetSidebar(bool open)
    {
        if (open == _sidebarOpen) return;
        _sidebarOpen = open;
        int ms = open ? 300 : 240;
        if (Theme.ReduceMotion) { Sidebar.BeginAnimation(WidthProperty, null); Sidebar.Width = open ? OpenWidth : RailWidth; }
        else Animate(Sidebar, WidthProperty, null, open ? OpenWidth : RailWidth, ms);
        Animate(SidebarSheet, OpacityProperty, null, open ? 1 : 0, open ? 180 : 220);
        // the full device card replaces the compact phone icon; its slot grows upward, lifting the avatar smoothly
        if (open) DeviceCard.Visibility = Visibility.Visible;
        AnimateDeviceHost(open, ms);
        Animate(DeviceCard, OpacityProperty, null, open ? 1 : 0, open ? 220 : 120);
        Animate(DeviceRail, OpacityProperty, null, open ? 0 : 1, open ? 120 : 220);
        DeviceRail.IsHitTestVisible = !open;
        if (!open)
        {
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(130) };
            t.Tick += (_, _) => { t.Stop(); if (!_sidebarOpen) DeviceCard.Visibility = Visibility.Hidden; };
            t.Start();
        }
    }
    private void GoInstall_Click(object sender, RoutedEventArgs e) => NavInstall.IsChecked = true;

    private static readonly IEasingFunction Settle = new PowerEase { Power = 4, EasingMode = EasingMode.EaseOut };

    /// <summary>Animates from the current on-screen value (WPF hands off from the live value), so animations can be interrupted.</summary>
    private static void Animate(IAnimatable target, DependencyProperty prop, double? from, double to, int ms)
    {
        var a = new DoubleAnimation { To = to, Duration = TimeSpan.FromMilliseconds(ms), EasingFunction = Settle };
        if (from.HasValue) a.From = from;
        target.BeginAnimation(prop, a, HandoffBehavior.SnapshotAndReplace);
    }

    // ================= devices =================

    private IosDevice? SelectedDevice => DeviceCombo.SelectedItem as IosDevice;

    // ================= iPhone app link =================

    private CompanionServer? _companion;
    SideloadService ICompanionHost.Service => _svc;
    IUserPrompts ICompanionHost.Prompts => this;

    async Task<IosDevice?> ICompanionHost.FindDeviceAsync(string udid) =>
        (await DeviceService.ListAsync()).FirstOrDefault(d => string.Equals(d.Udid, udid, StringComparison.OrdinalIgnoreCase));

    Task ICompanionHost.RunAsync(string title, Func<IProgress<(int percent, string status)>, CancellationToken, Task> work) =>
        Dispatcher.InvokeAsync(() => RunBusyAsync(title, work, quiet: true, rethrow: true)).Task.Unwrap();

    private async Task PollDevicesAsync()
    {
        if (_pollingDevices) return;
        _pollingDevices = true;
        try
        {
            bool mux = await Task.Run(DeviceService.IsUsbmuxdRunning);
            if (!mux)
            {
                DeviceCombo.ItemsSource = null;
                DeviceDot.Fill = DeviceRailDot.Fill = (Brush)FindResource("Bad");
                bool serviceInstalled = DriverInstaller.IsServiceInstalled();
                DeviceHint.Text = serviceInstalled
                    ? "Služba Apple Mobile Device neběží. Restartuj PC nebo ji spusť ve Službách."
                    : DriverInstaller.IsStoreAppleDevicesInstalled()
                        ? "Spusť aplikaci Apple Devices, nebo ji odinstaluj a nainstaluj jen ovladač."
                        : "Chybí ovladač iPhonu.";
                DriverButton.Visibility = serviceInstalled ? Visibility.Collapsed : Visibility.Visible;
                return;
            }
            DriverButton.Visibility = Visibility.Collapsed;
            var list = await DeviceService.ListAsync();
            var prev = SelectedDevice?.Udid;
            var current = DeviceCombo.ItemsSource as List<IosDevice>;
            if (current == null || !current.Select(d => d.Display + d.Udid).SequenceEqual(list.Select(d => d.Display + d.Udid)))
            {
                DeviceCombo.ItemsSource = list;
                DeviceCombo.SelectedItem = list.FirstOrDefault(d => d.Udid == prev) ?? list.FirstOrDefault();
                bool newDevice = list.Any(d => current == null || current.All(c => c.Udid != d.Udid));
                if (newDevice && list.Count > 0) _ = AutoRefreshAsync();
            }
            DeviceDot.Fill = DeviceRailDot.Fill = (Brush)FindResource(list.Count > 0 ? "Good" : "Warn");
            DeviceHint.Text = list.Count > 0 ? (SelectedDevice?.Model ?? "") : "Připoj iPhone kabelem a odemkni ho.";
        }
        catch (Exception ex)
        {
            DeviceHint.Text = ex.Message;
        }
        finally
        {
            _pollingDevices = false;
        }
    }

    private async void InstallDriver_Click(object sender, RoutedEventArgs e)
    {
        if (DriverInstaller.IsStoreAppleDevicesInstalled())
        {
            var r = MessageBox.Show(this,
                "Máš nainstalovanou aplikaci Apple Devices nebo iTunes z Microsoft Store. Ta má vlastní ovladač, který se se samostatným ovladačem může přít.\n\n" +
                "Doporučuji ji nejdřív odinstalovat (Nastavení → Aplikace). Pokračovat přesto?",
                "SideLoad", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (r != MessageBoxResult.Yes) return;
        }
        long? size = null;
        try { size = await DriverInstaller.GetDownloadSizeAsync(CancellationToken.None); } catch { }
        var sizeText = size is > 0 ? $"{size.Value / 1048576.0:0} MB" : "asi 200 MB";
        var ok = MessageBox.Show(this,
            $"SideLoad stáhne oficiální instalátor iTunes z apple.com ({sizeText}), ověří podpis Apple Inc. a vybalí z něj jen balíček ovladače " +
            "„Apple Mobile Device Support“. iTunes ani Apple Devices se instalovat nebudou.\n\n" +
            "Windows se zeptá na oprávnění správce. Instalátor se po dokončení smaže. Pokračovat?",
            "Ovladač iPhonu", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (ok != MessageBoxResult.Yes) return;
        await RunBusyAsync("Instaluji ovladač iPhonu…", (p, ct) => DriverInstaller.InstallAsync(p, ct));
        await PollDevicesAsync();
    }

    private void DeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateInstallButton();
    }

    // ================= install =================

    private bool _dragHighlight;

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        bool ok = e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        if (ok && !_dragHighlight) SetDropHighlight(true);
    }

    private void Window_DragLeave(object sender, DragEventArgs e) => SetDropHighlight(false);

    /// <summary>While a file hovers, the drop zone lights up and the arrow nudges down toward it.</summary>
    private void SetDropHighlight(bool on)
    {
        _dragHighlight = on;
        DropRect.SetResourceReference(Shape.StrokeProperty, on ? "Accent" : "FieldStroke");
        DropRect.SetResourceReference(Shape.FillProperty, on ? "AccentSoft" : "Card");
        if (!Theme.ReduceMotion) Animate(DropGlyphY, TranslateTransform.YProperty, null, on ? 6 : 0, 260);
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        SetDropHighlight(false);
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            var ipa = files.FirstOrDefault(f => f.EndsWith(".ipa", StringComparison.OrdinalIgnoreCase));
            if (ipa != null)
            {
                NavInstall.IsChecked = true;
                SelectIpa(ipa);
            }
        }
    }

    private void DropZone_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_selectedIpa == null) PickIpa();
    }

    private void DropZone_ClickButton(object sender, RoutedEventArgs e) => PickIpa();

    private void PickIpa()
    {
        var dlg = new OpenFileDialog { Filter = "Aplikace pro iOS (*.ipa)|*.ipa", Title = "Vyber .ipa" };
        if (dlg.ShowDialog(this) == true) SelectIpa(dlg.FileName);
    }

    private void SelectIpa(string path)
    {
        try
        {
            var info = Ipa.Read(path);
            _selectedIpa = path;
            SelName.Text = info.Name;
            SelLetter.Text = info.Name.Length > 0 ? info.Name[..1].ToUpperInvariant() : "?";
            SelMeta.Text = $"Verze {info.Version}  ·  {info.BundleId}  ·  {new FileInfo(path).Length / 1048576.0:0.0} MB"
                           + (info.MinimumOs != null ? $"  ·  iOS {info.MinimumOs}+" : "");
            SelIcon.Source = null;
            try { SelIcon.Source = IpaIcon.Load(path); } catch { }
            SelSigner.Text = _svc.Settings.Mode == SigningMode.AppleId
                ? (string.IsNullOrEmpty(_svc.Settings.AppleId) ? "Před instalací se přihlas v záložce Účet." : $"Podepíše se účtem {_svc.Settings.AppleId}")
                : "Podepíše se vlastním certifikátem";
            if (!Theme.ReduceMotion)
            {
                var t = new TranslateTransform();
                DropSelected.RenderTransform = t;
                Animate(t, TranslateTransform.YProperty, 12, 0, 340);
            }
            Animate(DropSelected, OpacityProperty, 0, 1, 220);
            DropEmpty.Visibility = Visibility.Collapsed;
            DropSelected.Visibility = Visibility.Visible;
            UpdateInstallButton();
        }
        catch (Exception ex)
        {
            ShowError(ex);
        }
    }

    private void UpdateInstallButton()
    {
        InstallButton.IsEnabled = !_busy && _selectedIpa != null && SelectedDevice != null;
        InstallButtonText.Text = SelectedDevice != null ? $"Nainstalovat do {SelectedDevice.Name}" : "Připoj iPhone";
    }

    private async void InstallButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedIpa == null || SelectedDevice == null) return;
        var ipa = _selectedIpa;
        var device = SelectedDevice;
        await RunBusyAsync("Instaluji…", (progress, ct) => _svc.InstallAsync(ipa, device, this, progress, ct));
    }

    // ================= my apps =================

    public sealed class AppRow
    {
        public required InstalledApp App { get; init; }
        public string Letter => App.Name.Length > 0 ? App.Name[..1].ToUpperInvariant() : "?";
        public string Title => $"{App.Name}  {App.Version}";
        public ImageSource? Icon => IpaIcon.FromFile(App.IconPath);
        public double RemainingPercent => Math.Clamp(App.Remaining.TotalDays / 7.0 * 100, 0, 100);
        public string ExpiryShort
        {
            get
            {
                var r = App.Remaining;
                if (r <= TimeSpan.Zero) return "Vypršelo";
                if (r.TotalDays >= 1) return $"{(int)r.TotalDays} d {r.Hours} h";
                return $"{r.Hours} h {r.Minutes} min";
            }
        }
        public string ExpiryDate => App.Remaining <= TimeSpan.Zero ? "Obnov ji, jinak se nespustí" : $"do {App.ExpiresUtc.ToLocalTime():d. M. HH:mm}";
        public string Meta => $"{App.BundleId}  ·  {App.DeviceName}" + (App.Mode == SigningMode.CustomCertificate ? "  ·  vlastní certifikát" : "");
        public string Expiry
        {
            get
            {
                var r = App.Remaining;
                if (r <= TimeSpan.Zero) return "Platnost vypršela – aplikace se nespustí. Obnov ji.";
                if (r.TotalDays >= 1) return $"Platí ještě {(int)r.TotalDays} d {r.Hours} h  (do {App.ExpiresUtc.ToLocalTime():d.M. HH:mm})";
                return $"Platí ještě {r.Hours} h {r.Minutes} min";
            }
        }
        public Brush ExpiryBrush => App.Remaining.TotalDays switch
        {
            <= 0 => (Brush)Application.Current.FindResource("Bad"),
            < 2 => (Brush)Application.Current.FindResource("Warn"),
            _ => (Brush)Application.Current.FindResource("Good"),
        };
    }

    private void RenderApps()
    {
        AppsList.ItemsSource = _svc.Apps.OrderBy(a => a.ExpiresUtc).Select(a => new AppRow { App = a }).ToList();
        AppsEmpty.Visibility = _svc.Apps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AppsCount.Text = _svc.Apps.Count.ToString();
        AppsCountBadge.Visibility = _svc.Apps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private IosDevice? DeviceFor(InstalledApp app) =>
        (DeviceCombo.ItemsSource as List<IosDevice>)?.FirstOrDefault(d => d.Udid == app.DeviceUdid);

    private async void RefreshApp_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is not AppRow row) return;
        var device = DeviceFor(row.App);
        if (device == null)
        {
            MessageBox.Show(this, $"Připoj zařízení „{row.App.DeviceName}“, na kterém je {row.App.Name} nainstalovaná.", "SideLoad");
            return;
        }
        await RunBusyAsync($"Obnovuji {row.App.Name}…", (p, ct) => _svc.RefreshAsync(row.App, device, this, p, ct));
    }

    private async void RefreshAll_Click(object sender, RoutedEventArgs e)
    {
        var apps = _svc.Apps.Where(a => DeviceFor(a) != null).ToList();
        if (apps.Count == 0)
        {
            MessageBox.Show(this, "Žádná aplikace nemá připojené zařízení.", "SideLoad");
            return;
        }
        await RunBusyAsync("Obnovuji aplikace…", async (p, ct) =>
        {
            foreach (var app in apps)
            {
                ct.ThrowIfCancellationRequested();
                await _svc.RefreshAsync(app, DeviceFor(app)!, this, p, ct);
            }
        });
    }

    private async void RemoveApp_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is not AppRow row) return;
        var device = DeviceFor(row.App);
        var msg = device != null
            ? $"Odinstalovat {row.App.Name} z {device.Name} a odebrat ze seznamu?"
            : $"Zařízení {row.App.DeviceName} není připojené. Odebrat {row.App.Name} jen ze seznamu SideLoad?";
        if (MessageBox.Show(this, msg, "SideLoad", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try { await _svc.RemoveAsync(row.App, device); }
        catch (Exception ex) { ShowError(ex); }
    }

    private async Task AutoRefreshAsync()
    {
        if (_busy || !_svc.Settings.AutoRefresh) return;
        var due = _svc.Apps
            .Where(a => a.Remaining.TotalDays < _svc.Settings.RefreshDaysBefore && DeviceFor(a) != null)
            .Where(a => a.Mode == SigningMode.CustomCertificate || _svc.IsSignedIn || _svc.Settings.PasswordEnc != null)
            .ToList();
        if (due.Count == 0) return;
        Log.Write($"Automatická obnova: {string.Join(", ", due.Select(a => a.Name))}");
        await RunBusyAsync("Automatická obnova…", async (p, ct) =>
        {
            foreach (var app in due)
                await _svc.RefreshAsync(app, DeviceFor(app)!, this, p, ct);
        }, quiet: true);
    }

    // ================= account =================

    private void RenderAccount()
    {
        var s = _svc.Settings;
        ModeAppleId.IsChecked = s.Mode == SigningMode.AppleId;
        ModeCustom.IsChecked = s.Mode == SigningMode.CustomCertificate;
        AppleIdPanel.Visibility = s.Mode == SigningMode.AppleId ? Visibility.Visible : Visibility.Collapsed;
        CustomPanel.Visibility = s.Mode == SigningMode.CustomCertificate ? Visibility.Visible : Visibility.Collapsed;

        if (AppleIdBox.Text.Length == 0) AppleIdBox.Text = s.AppleId;
        RememberBox.IsChecked = s.RememberPassword;
        if (_svc.IsSignedIn)
        {
            SignedInText.Text = $"Přihlášeno: {_svc.Session!.AppleId}";
            SignedInSub.Text = $"Tým {s.TeamName} ({s.TeamId})";
        }
        else if (!string.IsNullOrEmpty(s.AppleId) && s.PasswordEnc != null)
        {
            SignedInText.Text = $"Uložený účet: {s.AppleId}";
            SignedInSub.Text = "Přihlásím se automaticky při instalaci.";
        }
        else
        {
            SignedInText.Text = "Nepřihlášeno";
            SignedInSub.Text = "";
        }
        SignOutButton.IsEnabled = _svc.IsSignedIn || s.PasswordEnc != null;

        UpdateAccountChip();

        P12Box.Text = s.CustomP12Path ?? "";
        ProfileBox.Text = s.CustomProfilePath ?? "";
        ShowProfileInfo(s.CustomProfilePath);
    }

    private void Mode_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded && !IsInitialized) return;
        var mode = ModeCustom.IsChecked == true ? SigningMode.CustomCertificate : SigningMode.AppleId;
        if (_svc.Settings.Mode != mode)
        {
            _svc.Settings.Mode = mode;
            _svc.Settings.Save();
        }
        AppleIdPanel.Visibility = mode == SigningMode.AppleId ? Visibility.Visible : Visibility.Collapsed;
        CustomPanel.Visibility = mode == SigningMode.CustomCertificate ? Visibility.Visible : Visibility.Collapsed;
        UpdateAccountChip();
    }

    private void UpdateAccountChip()
    {
        var s = _svc.Settings;
        var initial = s.AppleId.Length > 0 ? s.AppleId[..1].ToUpperInvariant() : "?";
        AvatarInitial.Text = initial;
        if (s.Mode == SigningMode.AppleId)
        {
            AccountInitial.Text = initial;
            AccountBadge.Text = string.IsNullOrEmpty(s.AppleId) ? "Nepřihlášeno" : s.AppleId;
            AccountBadgeSub.Text = _svc.IsSignedIn ? $"Tým {s.TeamName}" : s.PasswordEnc != null ? "Uložený účet" : "Apple ID";
        }
        else
        {
            AccountInitial.Text = "★";
            AccountBadge.Text = "Vlastní certifikát";
            AccountBadgeSub.Text = string.IsNullOrEmpty(s.CustomP12Path) ? "Nevybrán" : Path.GetFileName(s.CustomP12Path);
        }
    }

    private async void SignIn_Click(object sender, RoutedEventArgs e)
    {
        var id = AppleIdBox.Text.Trim();
        var pw = PasswordBox.Password;
        if (id.Length == 0 || pw.Length == 0)
        {
            MessageBox.Show(this, "Vyplň Apple ID a heslo.", "SideLoad");
            return;
        }
        bool remember = RememberBox.IsChecked == true;
        await RunBusyAsync("Přihlašuji…", async (p, ct) =>
        {
            p.Report((30, "Přihlašuji k Apple…"));
            await _svc.SignInAsync(id, pw, remember, this, ct);
        });
        PasswordBox.Clear();
        RenderAccount();
    }

    private void SignOut_Click(object sender, RoutedEventArgs e)
    {
        _svc.SignOut();
        PasswordBox.Clear();
        RenderAccount();
    }

    private void PickP12_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Certifikát (*.p12;*.pfx)|*.p12;*.pfx" };
        if (dlg.ShowDialog(this) == true) P12Box.Text = dlg.FileName;
    }

    private void PickProfile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Provisioning profil (*.mobileprovision)|*.mobileprovision" };
        if (dlg.ShowDialog(this) == true)
        {
            ProfileBox.Text = dlg.FileName;
            ShowProfileInfo(dlg.FileName);
        }
    }

    private void ShowProfileInfo(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) { ProfileInfoText.Text = ""; return; }
        try
        {
            var p = ProvisioningProfile.Parse(File.ReadAllBytes(path));
            var dev = SelectedDevice;
            var devText = p.Devices.Count == 0 ? "všechna zařízení (enterprise)"
                : $"{p.Devices.Count} zařízení" + (dev != null ? (p.Devices.Contains(dev.Udid, StringComparer.OrdinalIgnoreCase) ? ", včetně připojeného ✔" : ", připojené NENÍ v profilu ✖") : "");
            ProfileInfoText.Text = $"„{p.Name}“ · tým {p.TeamId} · {p.AppIdentifier} · platí do {p.ExpiresUtc.ToLocalTime():d.M.yyyy} · {devText}";
        }
        catch (Exception ex)
        {
            ProfileInfoText.Text = "Profil nejde přečíst: " + ex.Message;
        }
    }

    private void SaveCustom_Click(object sender, RoutedEventArgs e)
    {
        var s = _svc.Settings;
        s.CustomP12Path = P12Box.Text.Length > 0 ? P12Box.Text : null;
        s.CustomProfilePath = ProfileBox.Text.Length > 0 ? ProfileBox.Text : null;
        if (P12PasswordBox.Password.Length > 0) s.CustomP12PasswordEnc = Secret.Protect(P12PasswordBox.Password);
        s.Save();
        P12PasswordBox.Clear();
        Log.Write("Vlastní certifikát uložen.");
        RenderAccount();
    }

    // ================= settings =================

    private void LoadSettingsIntoUi()
    {
        var s = _svc.Settings;
        AnisetteCombo.Text = s.AnisetteUrl;
        OptRemoveExt.IsChecked = s.RemoveExtensions;
        OptRemoveWatch.IsChecked = s.RemoveWatchApp;
        OptKeepBundle.IsChecked = s.KeepOriginalBundleId;
        OptAutoRefresh.IsChecked = s.AutoRefresh;
        OptDays.Text = s.RefreshDaysBefore.ToString();
        ZsignBox.Text = s.ZsignPath ?? "";
    }

    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        var s = _svc.Settings;
        var url = AnisetteCombo.Text.Trim().TrimEnd('/');
        if (url.Length > 0) s.AnisetteUrl = url;
        s.RemoveExtensions = OptRemoveExt.IsChecked == true;
        s.RemoveWatchApp = OptRemoveWatch.IsChecked == true;
        s.KeepOriginalBundleId = OptKeepBundle.IsChecked == true;
        s.AutoRefresh = OptAutoRefresh.IsChecked == true;
        if (int.TryParse(OptDays.Text, out var d) && d is >= 1 and <= 6) s.RefreshDaysBefore = d;
        s.ZsignPath = ZsignBox.Text.Trim().Length > 0 ? ZsignBox.Text.Trim() : null;
        s.Save();
        LoadSettingsIntoUi();
        Log.Write("Nastavení uloženo.");
        AnisetteStatus.Text = "Uloženo.";
    }

    private async void LoadServers_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            AnisetteStatus.Text = "Načítám seznam…";
            var json = await Apple.Http.Client.GetStringAsync("https://servers.sidestore.io/servers.json");
            using var doc = JsonDocument.Parse(json);
            // kind 2 = Mac ADI, 1 = Windows ADI. Kind 0 (Android ADI) is rejected by Apple since Nov 2026.
            var urls = doc.RootElement.GetProperty("servers").EnumerateArray()
                .Where(s => s.TryGetProperty("kind", out var k) && k.TryGetInt32(out var kind) && kind != 0)
                .OrderByDescending(s => s.GetProperty("kind").GetInt32())
                .Select(s => s.GetProperty("address").GetString())
                .Where(u => !string.IsNullOrEmpty(u) && u!.StartsWith("https://"))
                .Cast<string>().ToList();
            var text = AnisetteCombo.Text;
            AnisetteCombo.ItemsSource = urls;
            AnisetteCombo.Text = text;
            AnisetteStatus.Text = $"{urls.Count} serverů – vyber v seznamu, otestuj a ulož.";
        }
        catch (Exception ex)
        {
            AnisetteStatus.Text = "Seznam nejde načíst: " + ex.Message;
        }
    }

    private async void TestAnisette_Click(object sender, RoutedEventArgs e)
    {
        var url = AnisetteCombo.Text.Trim().TrimEnd('/');
        AnisetteStatus.Text = "Testuji…";
        var temp = new Settings { AnisetteUrl = url };
        var sw = Stopwatch.StartNew();
        try
        {
            // Throwaway identity: the user's saved identity stays untouched.
            var tempAnisette = new Apple.Anisette(temp, persist: false);
            var h = await tempAnisette.GetHeadersAsync();
            AnisetteStatus.Text = $"✔ Funguje ({sw.ElapsedMilliseconds} ms, {h.Count} hlaviček).";
        }
        catch (Exception ex)
        {
            AnisetteStatus.Text = "✖ " + ex.Message;
        }
    }

    private void OpenData_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("explorer.exe", AppPaths.Data) { UseShellExecute = true });

    /// <summary>Test helper (--snapshot dir): renders every page to PNG.</summary>
    public async Task SnapshotPagesAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        await Task.Delay(2500);
        var prefix = Theme.IsDark ? "dark-" : "light-";
        var shots = new (string Name, Action Show)[]
        {
            ("PageInstall", () => NavInstall.IsChecked = true),
            ("PageApps", () => NavApps.IsChecked = true),
            ("PageAccount", ShowAccountPage),
            ("PageSettings", () => NavSettings.IsChecked = true),
            ("PageLog", () => ShowPage("PageLog")),
            ("Sidebar", () => { NavInstall.IsChecked = true; SetSidebar(true); }),
        };
        foreach (var (name, show) in shots)
        {
            show();
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            await Task.Delay(1500);
            var root = (FrameworkElement)Content;
            // RenderTargetBitmap can't capture Mica; paint a stand-in so the glass layers read as they do on screen.
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(Theme.IsDark ? Color.FromRgb(0x20, 0x22, 0x2B) : Color.FromRgb(0xE9, 0xEC, 0xF4)), null,
                    new Rect(0, 0, root.ActualWidth, root.ActualHeight));
                // pin the brush to the window rect; otherwise the sidebar shadow widens the bounds and shifts the picture
                var vb = new VisualBrush(root) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, root.ActualWidth, root.ActualHeight), Stretch = Stretch.None };
                dc.DrawRectangle(vb, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
            }
            var bmp = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(visual);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var fs = File.Create(Path.Combine(dir, $"{prefix}{name}.png"));
            enc.Save(fs);
        }
    }

    // ================= busy / prompts =================

    private async Task RunBusyAsync(string title, Func<IProgress<(int percent, string status)>, CancellationToken, Task> work, bool quiet = false, bool rethrow = false)
    {
        if (_busy)
        {
            if (rethrow) throw new UserException("Počítač právě pracuje na jiné akci, zkus to za chvíli.");
            return;
        }
        _busy = true;
        _cts = new CancellationTokenSource();
        ShowToast();
        SetStatusIcon("\uE895", "Accent", spin: true);
        CancelButton.Visibility = Visibility.Visible;
        StatusText.Text = title;
        StatusProgress.Value = 0;
        UpdateInstallButton();
        SignInButton.IsEnabled = false;
        var progress = new Progress<(int percent, string status)>(p =>
        {
            StatusProgress.Value = p.percent;
            StatusText.Text = p.status;
        });
        try
        {
            await work(progress, _cts.Token);
            StatusText.Text = "Hotovo";
            StatusProgress.Value = 100;
            SetStatusIcon("\uE73E", "Good", spin: false);
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Zrušeno";
            SetStatusIcon("\uE711", "Muted", spin: false);
            if (rethrow) { Log.Write("Akce zrušena."); throw; }
            Log.Write("Akce zrušena.");
        }
        catch (Exception ex)
        {
            StatusText.Text = Friendly(ex);
            SetStatusIcon("\uE783", "Bad", spin: false);
            Log.Write("Chyba: " + (ex is UserException ? ex.Message : ex.ToString()));
            if (!quiet) ShowError(ex);
            if (rethrow) throw;
        }
        finally
        {
            _busy = false;
            CancelButton.Visibility = Visibility.Collapsed;
            SignInButton.IsEnabled = true;
            UpdateInstallButton();
            RenderApps();
            var cts = _cts;
            _ = Task.Delay(6000).ContinueWith(_ => Dispatcher.BeginInvoke(() =>
            {
                if (!_busy && _cts == cts) HideToast();
            }));
        }
    }

    // The toast rises from the bottom edge and leaves the same way it came.
    private void ShowToast()
    {
        StatusBar.Visibility = Visibility.Visible;
        Animate(StatusBar, OpacityProperty, null, 1, 200);
        if (!Theme.ReduceMotion) Animate(StatusY, TranslateTransform.YProperty, StatusBar.Opacity < 0.05 ? 40 : null, 0, 380);
    }

    private void HideToast()
    {
        var fade = new DoubleAnimation { To = 0, Duration = TimeSpan.FromMilliseconds(220) };
        fade.Completed += (_, _) => { if (!_busy && StatusBar.Opacity < 0.05) StatusBar.Visibility = Visibility.Collapsed; };
        StatusBar.BeginAnimation(OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
        if (!Theme.ReduceMotion) Animate(StatusY, TranslateTransform.YProperty, null, 40, 300);
    }

    private void SetStatusIcon(string glyph, string brushKey, bool spin)
    {
        StatusIcon.Text = glyph;
        StatusIcon.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        if (spin && !Theme.ReduceMotion)
            StatusSpin.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.1)) { RepeatBehavior = RepeatBehavior.Forever });
        else
        {
            StatusSpin.BeginAnimation(RotateTransform.AngleProperty, null);
            StatusSpin.Angle = 0;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    private static string Friendly(Exception ex) => ex switch
    {
        UserException => ex.Message,
        Apple.DeveloperApiException d => d.Message,
        HttpRequestException h => "Síťová chyba: " + h.Message,
        _ => ex.Message,
    };

    private void ShowError(Exception ex) =>
        MessageBox.Show(this, Friendly(ex), "SideLoad", MessageBoxButton.OK, MessageBoxImage.Warning);

    public Task<string?> TwoFactorCodeAsync(string message) =>
        Dispatcher.InvokeAsync(() =>
        {
            var dlg = new TwoFactorDialog(message) { Owner = this };
            return dlg.ShowDialog() == true ? dlg.Code : null;
        }).Task;

    public Task<bool> ConfirmAsync(string message) =>
        Dispatcher.InvokeAsync(() =>
            MessageBox.Show(this, message, "SideLoad", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes).Task;
}
