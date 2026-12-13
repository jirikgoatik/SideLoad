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

    /// <summary>Plays the worm-eats-apple start screen (off for --snapshot).</summary>
    public static bool ShowSplash { get; set; } = true;

    private void AddLogoAndSplash()
    {
        // sidebar tile: the white worm from the app icon, placed like in assets\worm_icon.svg
        var worm = Splash.Worm(Brushes.White, weight: 1.6);
        worm.RenderTransform = new MatrixTransform(0.72, 0, 0, 0.72, 60 - 69 * 0.72, 61 - 53.25 * 0.72);
        LogoWorm.Child = new Canvas { Width = 120, Height = 120, Children = { worm } };

        if (!ShowSplash) return;
        var splash = new Splash();
        Grid.SetColumnSpan(splash, 2);
        Panel.SetZIndex(splash, 100);
        RootGrid.Children.Add(splash);
        splash.Done += () => RootGrid.Children.Remove(splash);
    }

    public MainWindow()
    {
        InitializeComponent();
        AddLogoAndSplash();
        Loaded += async (_, _) => await CheckForUpdateAsync();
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
        _svc.AppsChanged += () => Dispatcher.BeginInvoke(() => { RenderApps(); UpdateCompanionButton(); });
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
            Log.Write($"SideLoad started. Data: {AppPaths.Data}");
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
        // selection: square under the icon on the rail, full row in the open menu
        double pillW = open ? OpenWidth - 20 : 36, pillX = open ? 0 : 6;
        if (Theme.ReduceMotion)
        {
            NavPill.BeginAnimation(WidthProperty, null); NavPill.Width = pillW;
            NavPillY.BeginAnimation(TranslateTransform.XProperty, null); NavPillY.X = pillX;
        }
        else
        {
            Animate(NavPill, WidthProperty, null, pillW, ms);
            Animate(NavPillY, TranslateTransform.XProperty, null, pillX, ms);
        }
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

    Task<T> ICompanionHost.OnUiAsync<T>(Func<T> action) => Dispatcher.InvokeAsync(action).Task;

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
                    ? "The Apple Mobile Device service isn't running. Restart the PC or start it in Services."
                    : DriverInstaller.IsStoreAppleDevicesInstalled()
                        ? "Open the Apple Devices app, or uninstall it and install just the driver."
                        : "iPhone driver missing.";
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
            DeviceHint.Text = list.Count > 0 ? (SelectedDevice?.Model ?? "") : "Connect the iPhone with a cable and unlock it.";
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
                "You have Apple Devices or iTunes from the Microsoft Store installed. It has its own driver, which can conflict with the standalone driver.\n\n" +
                "It's best to uninstall it first (Settings → Apps). Continue anyway?",
                "SideLoad", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (r != MessageBoxResult.Yes) return;
        }
        long? size = null;
        try { size = await DriverInstaller.GetDownloadSizeAsync(CancellationToken.None); } catch { }
        var sizeText = size is > 0 ? $"{size.Value / 1048576.0:0} MB" : "about 200 MB";
        var ok = MessageBox.Show(this,
            $"SideLoad will download the official iTunes installer from apple.com ({sizeText}), verify its Apple Inc. signature and extract only the driver package " +
            "“Apple Mobile Device Support”. Neither iTunes nor Apple Devices will be installed.\n\n" +
            "Windows will ask for administrator permission. The installer is deleted afterwards. Continue?",
            "iPhone driver", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (ok != MessageBoxResult.Yes) return;
        await RunBusyAsync("Installing iPhone driver…", (p, ct) => DriverInstaller.InstallAsync(p, ct));
        await PollDevicesAsync();
    }

    private void DeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateInstallButton();
        UpdateCompanionButton();
    }

    // ================= updating SideLoad for Windows =================

    private bool _updateAvailable;

    private async Task CheckForUpdateAsync(bool manual = false)
    {
        UpdateStatus.Text = manual ? "Checking…" : $"{AppUpdater.VersionText}";
        var r = await AppUpdater.CheckAsync();
        _updateAvailable = r == true;
        UpdateDot.Visibility = _updateAvailable ? Visibility.Visible : Visibility.Collapsed;
        UpdateButton.Content = _updateAvailable ? "Update now" : "Check for updates";
        UpdateButton.Style = (Style)FindResource(_updateAvailable ? typeof(Button) : "Secondary");
        UpdateTitle.Text = !_updateAvailable ? "SideLoad for Windows"
            : AppUpdater.LatestVersion is { } nv && nv != AppUpdater.Version ? $"Version {nv} is available" : "A new version is available";
        UpdateStatus.Text = r == null ? $"{AppUpdater.VersionText} · can't reach GitHub"
            : _updateAvailable ? $"{AppUpdater.VersionText} · downloads, installs and restarts SideLoad"
            : $"{AppUpdater.VersionText} · up to date";
        if (_updateAvailable && !manual) Log.Write("A new version of SideLoad for Windows is available (Settings → Update now).");
    }

    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (!_updateAvailable) { await CheckForUpdateAsync(manual: true); return; }
        if (_busy) return;
        bool ok = false;
        await RunBusyAsync("Updating SideLoad…", async (p, ct) => { await AppUpdater.DownloadAndStageAsync(p, ct); ok = true; });
        if (ok) Application.Current.Shutdown();
    }

    // ================= SideLoad for iPhone (device card) =================

    // per device: is SideLoad for iPhone actually on it (asked from the iPhone, not from our records)
    private readonly Dictionary<string, bool> _companionOnDevice = new();
    private readonly HashSet<string> _companionChecking = new();

    private bool CompanionInstalled(IosDevice device) =>
        _companionOnDevice.TryGetValue(device.Udid, out var on)
            ? on
            : _svc.Apps.Any(a => (MobileCompanion.IsCompanion(a.OriginalBundleId) || MobileCompanion.IsCompanion(a.BundleId)) && a.DeviceUdid == device.Udid);

    private void UpdateCompanionButton()
    {
        var device = SelectedDevice;
        CompanionButton.Visibility = device != null ? Visibility.Visible : Visibility.Collapsed;
        CompanionButton.IsEnabled = !_busy;
        if (device == null) return;
        CompanionButtonText.Text = CompanionInstalled(device) ? "Update SideLoad app" : "Install SideLoad app";
        if (!_companionOnDevice.ContainsKey(device.Udid)) _ = CheckCompanionAsync(device);
    }

    private async Task CheckCompanionAsync(IosDevice device, bool force = false)
    {
        if (_busy || (!force && _companionOnDevice.ContainsKey(device.Udid)) || !_companionChecking.Add(device.Udid)) return;
        try
        {
            var known = _svc.Apps.Where(a => a.DeviceUdid == device.Udid && (MobileCompanion.IsCompanion(a.OriginalBundleId) || MobileCompanion.IsCompanion(a.BundleId)))
                                 .Select(a => a.BundleId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var apps = await DeviceService.ListUserAppsAsync(device);
            _companionOnDevice[device.Udid] = apps.Any(a => a.BundleId.StartsWith(MobileCompanion.BundleId, StringComparison.OrdinalIgnoreCase) || known.Contains(a.BundleId));
        }
        catch { /* keep the guess from our records */ }
        finally { _companionChecking.Remove(device.Udid); }
        if (SelectedDevice?.Udid == device.Udid) UpdateCompanionButton();
    }

    private async void InstallCompanion_Click(object sender, RoutedEventArgs e)
    {
        var device = SelectedDevice;
        if (device == null) return;
        if (_svc.Settings.Mode == SigningMode.AppleId && string.IsNullOrEmpty(_svc.Settings.AppleId))
        {
            MessageBox.Show(this, "Sign in with your Apple ID first. SideLoad for iPhone is signed with it and shares its certificate with this PC.", "SideLoad");
            ShowAccountPage();
            return;
        }
        bool update = CompanionInstalled(device);
        await RunBusyAsync(update ? $"Updating SideLoad on {device.Name}…" : $"Installing SideLoad on {device.Name}…", async (p, ct) =>
        {
            var ipa = await MobileCompanion.GetIpaAsync(p, ct);
            await _svc.InstallAsync(ipa, device, this, p, ct);
        });
        await CheckCompanionAsync(device, force: true);
        UpdateCompanionButton();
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
        var dlg = new OpenFileDialog { Filter = "iOS apps (*.ipa)|*.ipa", Title = "Choose an .ipa" };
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
            SelMeta.Text = $"Version {info.Version}  ·  {info.BundleId}  ·  {new FileInfo(path).Length / 1048576.0:0.0} MB"
                           + (info.MinimumOs != null ? $"  ·  iOS {info.MinimumOs}+" : "");
            SelIcon.Source = null;
            try { SelIcon.Source = IpaIcon.Load(path); } catch { }
            SelSigner.Text = _svc.Settings.Mode == SigningMode.AppleId
                ? (string.IsNullOrEmpty(_svc.Settings.AppleId) ? "Sign in on the Account page before installing." : $"Will be signed with {_svc.Settings.AppleId}")
                : "Will be signed with your own certificate";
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
        InstallButtonText.Text = SelectedDevice != null ? $"Install to {SelectedDevice.Name}" : "Connect iPhone";
    }

    private async void InstallButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedIpa == null || SelectedDevice == null) return;
        var ipa = _selectedIpa;
        var device = SelectedDevice;
        await RunBusyAsync("Installing…", (progress, ct) => _svc.InstallAsync(ipa, device, this, progress, ct));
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
                if (r <= TimeSpan.Zero) return "Expired";
                if (r.TotalDays >= 1) return $"{(int)r.TotalDays} d {r.Hours} h";
                return $"{r.Hours} h {r.Minutes} min";
            }
        }
        public string ExpiryDate => App.Remaining <= TimeSpan.Zero ? "Refresh it, or it won't open" : $"until {App.ExpiresUtc.ToLocalTime():d. M. HH:mm}";
        public string Meta => $"{App.BundleId}  ·  {App.DeviceName}" + (App.Mode == SigningMode.CustomCertificate ? "  ·  own certificate" : "");
        public string Expiry
        {
            get
            {
                var r = App.Remaining;
                if (r <= TimeSpan.Zero) return "Expired – the app won't open. Refresh it.";
                if (r.TotalDays >= 1) return $"Valid for {(int)r.TotalDays} d {r.Hours} h  (until {App.ExpiresUtc.ToLocalTime():d.M. HH:mm})";
                return $"Valid for {r.Hours} h {r.Minutes} min";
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
            MessageBox.Show(this, $"Connect “{row.App.DeviceName}”, the device {row.App.Name} is installed on.", "SideLoad");
            return;
        }
        await RunBusyAsync($"Refreshing {row.App.Name}…", (p, ct) => _svc.RefreshAsync(row.App, device, this, p, ct));
    }

    private async void RefreshAll_Click(object sender, RoutedEventArgs e)
    {
        var apps = _svc.Apps.Where(a => DeviceFor(a) != null).ToList();
        if (apps.Count == 0)
        {
            MessageBox.Show(this, "No app has its device connected.", "SideLoad");
            return;
        }
        await RunBusyAsync("Refreshing apps…", async (p, ct) =>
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
            ? $"Uninstall {row.App.Name} from {device.Name} and remove it from the list?"
            : $"Device {row.App.DeviceName} isn't connected. Remove {row.App.Name} from SideLoad's list only?";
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
        Log.Write($"Auto refresh: {string.Join(", ", due.Select(a => a.Name))}");
        await RunBusyAsync("Auto refresh…", async (p, ct) =>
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
            SignedInText.Text = $"Signed in: {_svc.Session!.AppleId}";
            SignedInSub.Text = $"Team {s.TeamName} ({s.TeamId})";
        }
        else if (!string.IsNullOrEmpty(s.AppleId) && s.PasswordEnc != null)
        {
            SignedInText.Text = $"Saved account: {s.AppleId}";
            SignedInSub.Text = "Signs in automatically when installing.";
        }
        else
        {
            SignedInText.Text = "Not signed in";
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
            AccountBadge.Text = string.IsNullOrEmpty(s.AppleId) ? "Not signed in" : s.AppleId;
            AccountBadgeSub.Text = _svc.IsSignedIn ? $"Team {s.TeamName}" : s.PasswordEnc != null ? "Saved account" : "Apple ID";
        }
        else
        {
            AccountInitial.Text = "★";
            AccountBadge.Text = "Own certificate";
            AccountBadgeSub.Text = string.IsNullOrEmpty(s.CustomP12Path) ? "Not chosen" : Path.GetFileName(s.CustomP12Path);
        }
    }

    private async void SignIn_Click(object sender, RoutedEventArgs e)
    {
        var id = AppleIdBox.Text.Trim();
        var pw = PasswordBox.Password;
        if (id.Length == 0 || pw.Length == 0)
        {
            MessageBox.Show(this, "Enter your Apple ID and password.", "SideLoad");
            return;
        }
        bool remember = RememberBox.IsChecked == true;
        await RunBusyAsync("Signing in…", async (p, ct) =>
        {
            p.Report((30, "Signing in to Apple…"));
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
        var dlg = new OpenFileDialog { Filter = "Certificate (*.p12;*.pfx)|*.p12;*.pfx" };
        if (dlg.ShowDialog(this) == true) P12Box.Text = dlg.FileName;
    }

    private void PickProfile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Provisioning profile (*.mobileprovision)|*.mobileprovision" };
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
            var devText = p.Devices.Count == 0 ? "all devices (enterprise)"
                : $"{p.Devices.Count} devices" + (dev != null ? (p.Devices.Contains(dev.Udid, StringComparer.OrdinalIgnoreCase) ? ", including the connected one ✔" : ", connected one is NOT in the profile ✖") : "");
            ProfileInfoText.Text = $"“{p.Name}” · team {p.TeamId} · {p.AppIdentifier} · valid until {p.ExpiresUtc.ToLocalTime():d.M.yyyy} · {devText}";
        }
        catch (Exception ex)
        {
            ProfileInfoText.Text = "Can't read profile: " + ex.Message;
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
        Log.Write("Own certificate saved.");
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
        Log.Write("Settings saved.");
        AnisetteStatus.Text = "Saved.";
    }

    private async void LoadServers_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            AnisetteStatus.Text = "Loading list…";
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
            AnisetteStatus.Text = $"{urls.Count} servers – pick one from the list, test it and save.";
        }
        catch (Exception ex)
        {
            AnisetteStatus.Text = "Can't load the list: " + ex.Message;
        }
    }

    private async void TestAnisette_Click(object sender, RoutedEventArgs e)
    {
        var url = AnisetteCombo.Text.Trim().TrimEnd('/');
        AnisetteStatus.Text = "Testing…";
        var temp = new Settings { AnisetteUrl = url };
        var sw = Stopwatch.StartNew();
        try
        {
            // Throwaway identity: the user's saved identity stays untouched.
            var tempAnisette = new Apple.Anisette(temp, persist: false);
            var h = await tempAnisette.GetHeadersAsync();
            AnisetteStatus.Text = $"✔ Works ({sw.ElapsedMilliseconds} ms, {h.Count} headers).";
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
            if (rethrow) throw new UserException("The computer is busy with another task; try again in a moment.");
            return;
        }
        _busy = true;
        _cts = new CancellationTokenSource();
        ShowToast();
        SetStatusIcon("\uE895", "Accent", spin: true);
        CancelButton.Visibility = Visibility.Visible;
        StatusText.Text = title;
        StatusProgress.Value = 0;
        UpdateInstallButton(); UpdateCompanionButton();
        SignInButton.IsEnabled = false;
        var progress = new Progress<(int percent, string status)>(p =>
        {
            StatusProgress.Value = p.percent;
            StatusText.Text = p.status;
        });
        try
        {
            await work(progress, _cts.Token);
            StatusText.Text = "Done";
            StatusProgress.Value = 100;
            SetStatusIcon("\uE73E", "Good", spin: false);
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Cancelled";
            SetStatusIcon("\uE711", "Muted", spin: false);
            if (rethrow) { Log.Write("Action cancelled."); throw; }
            Log.Write("Action cancelled.");
        }
        catch (Exception ex)
        {
            StatusText.Text = Friendly(ex);
            SetStatusIcon("\uE783", "Bad", spin: false);
            Log.Write("Error: " + (ex is UserException ? ex.Message : ex.ToString()));
            if (!quiet) ShowError(ex);
            if (rethrow) throw;
        }
        finally
        {
            _busy = false;
            CancelButton.Visibility = Visibility.Collapsed;
            SignInButton.IsEnabled = true;
            UpdateInstallButton(); UpdateCompanionButton();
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
        HttpRequestException h => "Network error: " + h.Message,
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
