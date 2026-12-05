using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DesktopToolbar.Services;
using WinForms = System.Windows.Forms;
using WpfDragEventArgs = System.Windows.DragEventArgs;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;
using WpfPoint = System.Windows.Point;

namespace DesktopToolbar
{
    public partial class MainWindow : Window, INotifyPropertyChanged
    {
        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int MA_NOACTIVATE = 3;
        private const double RevealTabHitWidth = 84;
        private const double RevealTabHitHeight = 14;
        private const double TopSnapThreshold = 24;

        private bool _isAutoHideEnabled = true;
        private bool _isExpanded = true;
        private bool _isSnappedToTop = true;
        private bool _isDraggingWindow;
        private double _arrangePreviousLeft;
        private double _arrangePreviousTop;
        private double _arrangePreviousExpandedTop;
        private double _arrangePreviousDockedTop;
        private bool _arrangePreviousIsExpanded;
        private bool _arrangePreviousIsSnappedToTop;
        private DispatcherTimer? _hoverCheckTimer;
        private DispatcherTimer? _hideDelayTimer;
        private double _dockedTop;
        private double _expandedTop;

        private ToolbarConfig _config = new();
        private readonly string _configPath;
        private readonly bool _isChildBar;
        private readonly string _childBarsDir;
        private readonly MainWindow? _parentBar;
        private readonly Dictionary<string, MainWindow> _childBars = new(StringComparer.OrdinalIgnoreCase);
        private CancellationTokenSource? _pinPipeCts;
        private WinForms.NotifyIcon? _trayIcon;
        private WinForms.ContextMenuStrip? _trayMenu;
        private WinForms.ToolStripMenuItem? _trayTopmostItem;
        private WinForms.ToolStripMenuItem? _trayArrangeItem;
        private WinForms.ToolStripMenuItem? _trayChildBarsMenu;
        private bool _isArrangeMode;
        private LauncherItem? _draggedLauncher;
        private WpfPoint _dragStartPoint;

        public event PropertyChangedEventHandler? PropertyChanged;

        public Visibility TextVisibility =>
            _config.ToolbarSettings.DisplayMode == "IconsOnly" ? Visibility.Collapsed : Visibility.Visible;

        public double BarScale => _config.ToolbarSettings.SizeMode?.ToLowerInvariant() switch
        {
            "half" => 0.72,
            "quarter" => 0.50,
            _ => 1.0
        };

        public string ToolbarTitle => _config.ToolbarSettings.TitleText;

        public Visibility ToolbarTitleVisibility =>
            _config.ToolbarSettings.ShowTitle && !string.IsNullOrWhiteSpace(_config.ToolbarSettings.TitleText)
                ? Visibility.Visible
                : Visibility.Collapsed;

        public System.Windows.Controls.Orientation ToolbarOrientation =>
            string.Equals(_config.ToolbarSettings.Orientation, "Vertical", StringComparison.OrdinalIgnoreCase)
                ? System.Windows.Controls.Orientation.Vertical
                : System.Windows.Controls.Orientation.Horizontal;

        public string AppVersionShort
        {
            get
            {
                Version? version = Assembly.GetExecutingAssembly().GetName().Version;
                return version != null ? $"v{version.ToString(3)}" : "v1.0.0";
            }
        }

        public MainWindow() : this(null, false, null)
        {
        }

        public MainWindow(string? customConfigPath, bool isChildBar, MainWindow? parentBar = null)
        {
            InitializeComponent();

            Icon = IconService.GetAppIconImage(64);
            _isChildBar = isChildBar;
            _parentBar = parentBar;

            string appDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SideBar");
            Directory.CreateDirectory(appDataDir);
            _childBarsDir = Path.Combine(appDataDir, "child_bars");
            Directory.CreateDirectory(_childBarsDir);

            _configPath = string.IsNullOrWhiteSpace(customConfigPath)
                ? Path.Combine(appDataDir, "toolbar_config.json")
                : customConfigPath;

            if (_isChildBar)
            {
                MenuExitOrClose.Header = "Close Child Bar";
                MenuDeleteChildBar.Visibility = Visibility.Visible;
            }
            else
            {
                MenuAutoHideToggle.Visibility = Visibility.Collapsed;
            }

            this.DataContext = this;

            SetupAutoHide();
            LoadConfiguration();
            if (!_isChildBar)
            {
                SetupSystemTray();
                SyncShellIntegration();
                _pinPipeCts = PinIpcService.StartServer(req =>
                    Dispatcher.InvokeAsync(() => HandleExternalPinRequest(req)));
            }
            ThemeManager.ThemeChanged += OnThemeChanged;
        }

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        private void NotifyLayoutPropertiesChanged()
        {
            OnPropertyChanged(nameof(TextVisibility));
            OnPropertyChanged(nameof(BarScale));
            OnPropertyChanged(nameof(ToolbarTitle));
            OnPropertyChanged(nameof(ToolbarTitleVisibility));
        }

        private void OnThemeChanged(object? sender, EventArgs e)
        {
            ApplyTrayMenuTheme();
        }

        private void ApplyTrayMenuTheme()
        {
            if (_trayMenu != null)
            {
                _trayMenu.Renderer = new FluentTrayMenuRenderer(ThemeManager.IsDarkTheme);
            }
            ApplyBackgroundColor();
        }

        private void ApplyBackgroundColor()
        {
            if (ToolbarSurface == null)
            {
                return;
            }

            string? colorText = _config?.ToolbarSettings.BackgroundColor?.Trim();
            if (!string.IsNullOrWhiteSpace(colorText))
            {
                try
                {
                    var color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(colorText);
                    ToolbarSurface.Background = new System.Windows.Media.SolidColorBrush(color);
                    return;
                }
                catch
                {
                    // Fall back to theme default if invalid
                }
            }

            ToolbarSurface.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "ToolbarBackgroundBrush");
        }

        private void SetupAutoHide()
        {
            _hoverCheckTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(50)
            };
            _hoverCheckTimer.Tick += (_, _) => CheckMouseProximity();

            _hideDelayTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(550)
            };
            _hideDelayTimer.Tick += (_, _) =>
            {
                _hideDelayTimer.Stop();
                if (IsLoaded && IsVisible &&
                    _isAutoHideEnabled && !_isArrangeMode && _isSnappedToTop && !_isDraggingWindow &&
                    !IsCursorInRevealZone() && !this.IsMouseOver)
                {
                    SlideWindow(false);
                }
            };
        }

        private void CheckMouseProximity()
        {
            if (!IsLoaded || !IsVisible || !_isAutoHideEnabled || !_isSnappedToTop || _isArrangeMode || _isDraggingWindow)
            {
                return;
            }

            bool isInRevealZone = !_isExpanded && IsCursorInRevealZone();
            bool isOverWindow = this.IsMouseOver;

            if ((isInRevealZone || isOverWindow) && !_isExpanded)
            {
                _hideDelayTimer?.Stop();
                SlideWindow(true);
            }
            else if (!isOverWindow && _isExpanded)
            {
                if (_hideDelayTimer != null && !_hideDelayTimer.IsEnabled)
                {
                    _hideDelayTimer.Start();
                }
            }
            else if (isInRevealZone || isOverWindow)
            {
                _hideDelayTimer?.Stop();
            }
        }

        private bool IsCursorInRevealZone()
        {
            if (!_isSnappedToTop || _isExpanded || PresentationSource.FromVisual(this) == null)
            {
                return false;
            }

            try
            {
                var mousePosition = WinForms.Cursor.Position;
                WpfPoint localPosition = PointFromScreen(new WpfPoint(mousePosition.X, mousePosition.Y));
                double tabLeft = (ActualWidth - RevealTabHitWidth) / 2;

                return localPosition.X >= tabLeft &&
                       localPosition.X <= tabLeft + RevealTabHitWidth &&
                       localPosition.Y >= ActualHeight - RevealTabHitHeight &&
                       localPosition.Y <= ActualHeight + 4;
            }
            catch
            {
                return false;
            }
        }

        private void SlideWindow(bool expand)
        {
            if (!IsLoaded || !IsVisible || _isExpanded == expand || (!expand && !_isSnappedToTop)) return;
            _isExpanded = expand;
            RevealTab.Visibility = expand ? Visibility.Collapsed : Visibility.Visible;
            ToolbarSurface.IsHitTestVisible = expand;

            UpdateDockedMetrics();
            double targetTop = expand ? _expandedTop : _dockedTop;
            double fromTop = double.IsNaN(this.Top) || double.IsInfinity(this.Top)
                ? (expand ? _dockedTop : _expandedTop)
                : this.Top;

            TimeSpan duration = TimeSpan.FromMilliseconds(220);

            var slideAnimation = new DoubleAnimation
            {
                From = fromTop,
                To = targetTop,
                Duration = duration,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };

            var surfaceAnimation = new DoubleAnimation
            {
                From = double.IsNaN(ToolbarSurface.Opacity) ? (expand ? 0 : 1) : ToolbarSurface.Opacity,
                To = expand ? 1 : 0,
                Duration = duration,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };

            this.BeginAnimation(Window.TopProperty, slideAnimation);
            ToolbarSurface.BeginAnimation(UIElement.OpacityProperty, surfaceAnimation);
        }

        private void UpdateDockedMetrics()
        {
            double effectiveHeight = ActualHeight > 0 ? ActualHeight : 76;
            _expandedTop = 0;
            _dockedTop = -effectiveHeight + 10;
        }

        private void SetupSystemTray()
        {
            _trayIcon = new WinForms.NotifyIcon
            {
                Icon = IconService.CreateTrayIcon(),
                Text = "PhantomCore SideBar",
                Visible = true
            };

            _trayMenu = new WinForms.ContextMenuStrip
            {
                ShowImageMargin = true,
                Font = new System.Drawing.Font("Segoe UI", 9.5f)
            };
            ApplyTrayMenuTheme();

            _trayTopmostItem = new WinForms.ToolStripMenuItem("Always on Top", null, (_, _) => ToggleAlwaysOnTop())
            {
                Checked = _config.ToolbarSettings.AlwaysOnTop,
                CheckOnClick = true
            };
            _trayMenu.Items.Add(_trayTopmostItem);

            _trayArrangeItem = new WinForms.ToolStripMenuItem("Arrange Icons", null, (_, _) => ToggleArrangeMode())
            {
                CheckOnClick = true
            };
            _trayMenu.Items.Add(_trayArrangeItem);

            _trayMenu.Items.Add(new WinForms.ToolStripSeparator());
            _trayMenu.Items.Add("New Child Bar...", null, (_, _) => CreateNewChildBar());
            _trayChildBarsMenu = new WinForms.ToolStripMenuItem("Child Bars");
            _trayChildBarsMenu.DropDownOpening += (_, _) => PopulateTrayChildBarsMenu();
            _trayMenu.Items.Add(_trayChildBarsMenu);
            _trayMenu.Items.Add(new WinForms.ToolStripSeparator());
            _trayMenu.Items.Add("Edit Shortcuts...", null, (_, _) => ShowShortcutManagerWindow());
            _trayMenu.Items.Add("Toolbar Settings...", null, (_, _) => ShowSettingsWindow());
            _trayMenu.Items.Add("Reload Config", null, (_, _) => LoadConfiguration());
            _trayMenu.Items.Add("Open Config File", null, (_, _) => OpenConfigFile());
            _trayMenu.Items.Add("About PhantomCore SideBar...", null, (_, _) => ShowAboutWindow());
            _trayMenu.Items.Add(new WinForms.ToolStripSeparator());
            _trayMenu.Items.Add("Exit PhantomCore SideBar", null, (_, _) => System.Windows.Application.Current.Shutdown());

            _trayIcon.ContextMenuStrip = _trayMenu;
            _trayIcon.DoubleClick += (_, _) =>
            {
                BringToFrontAndShow();
                foreach (MainWindow child in _childBars.Values.ToList())
                {
                    if (child.IsVisible)
                    {
                        child.BringToFrontAndShow();
                    }
                }
            };
        }

        private void ToggleArrangeMode()
        {
            bool arrangeMode = _trayArrangeItem?.Checked == true;
            _draggedLauncher = null;

            if (arrangeMode == _isArrangeMode)
            {
                return;
            }

            if (arrangeMode)
            {
                _arrangePreviousLeft = Left;
                _arrangePreviousTop = _isSnappedToTop
                    ? (_isExpanded ? _expandedTop : _dockedTop)
                    : Top;
                _arrangePreviousExpandedTop = _expandedTop;
                _arrangePreviousDockedTop = _dockedTop;
                _arrangePreviousIsExpanded = _isExpanded;
                _arrangePreviousIsSnappedToTop = _isSnappedToTop;

                _isArrangeMode = true;
                _hideDelayTimer?.Stop();
                SetAutoHideEnabled(_config.ToolbarSettings.AutoHideEnabled);

                Rect workArea = SystemParameters.WorkArea;
                _isSnappedToTop = false;
                _isExpanded = true;
                double effectiveHeight = ActualHeight > 0 ? ActualHeight : 76;
                double effectiveWidth = ActualWidth > 0 ? ActualWidth : 400;
                _expandedTop = workArea.Bottom - effectiveHeight;
                _dockedTop = _expandedTop;
                this.BeginAnimation(Window.TopProperty, null);
                Left = workArea.Left + (workArea.Width - effectiveWidth) / 2;
                Top = _expandedTop;
                RevealTab.Visibility = Visibility.Collapsed;
                ToolbarSurface.BeginAnimation(UIElement.OpacityProperty, null);
                ToolbarSurface.Opacity = 1;
                ToolbarSurface.IsHitTestVisible = true;
            }
            else
            {
                _isArrangeMode = false;
                SetAutoHideEnabled(_config.ToolbarSettings.AutoHideEnabled);

                ToolbarSurface.BeginAnimation(UIElement.OpacityProperty, null);
                this.BeginAnimation(Window.TopProperty, null);
                Left = _arrangePreviousLeft;
                _expandedTop = _arrangePreviousExpandedTop;
                _dockedTop = _arrangePreviousDockedTop;
                _isSnappedToTop = _arrangePreviousIsSnappedToTop;
                _isExpanded = _arrangePreviousIsExpanded;
                Top = _arrangePreviousTop;
                RevealTab.Visibility = _isExpanded ? Visibility.Collapsed : Visibility.Visible;
                ToolbarSurface.Opacity = _isExpanded ? 1 : 0;
                ToolbarSurface.IsHitTestVisible = _isExpanded;
            }

            Cursor = _isArrangeMode ? System.Windows.Input.Cursors.SizeAll : System.Windows.Input.Cursors.Arrow;
        }

        private void ToggleAlwaysOnTop()
        {
            if (_trayTopmostItem != null)
            {
                _config.ToolbarSettings.AlwaysOnTop = _trayTopmostItem.Checked;
                this.Topmost = _config.ToolbarSettings.AlwaysOnTop;
                SaveConfiguration();
            }
        }

        private void LoadConfiguration()
        {
            try
            {
                if (File.Exists(_configPath))
                {
                    string json = File.ReadAllText(_configPath);
                    _config = JsonSerializer.Deserialize<ToolbarConfig>(json) ?? new ToolbarConfig();
                }
                else
                {
                    _config = new ToolbarConfig();
                    _config.LauncherItems.Add(new LauncherItem { Label = "Terminal", Executable = "wt.exe" });
                    _config.LauncherItems.Add(new LauncherItem { Label = "Explorer", Executable = "explorer.exe" });
                    SaveConfiguration();
                }
            }
            catch
            {
                _config = new ToolbarConfig();
            }

            foreach (var item in _config.LauncherItems)
            {
                item.ClearIconCache();
            }

            ApplySettingsToUI();
            RefreshLauncherItems();
        }

        private void ApplySettingsToUI()
        {
            ThemeManager.SetThemeMode(_config.ToolbarSettings.ThemeMode);
            SetAutoHideEnabled(_config.ToolbarSettings.AutoHideEnabled);

            this.Topmost = _config.ToolbarSettings.AlwaysOnTop;

            if (_trayTopmostItem != null)
            {
                _trayTopmostItem.Checked = _config.ToolbarSettings.AlwaysOnTop;
            }

            if (MenuLockToggle != null)
            {
                MenuLockToggle.IsChecked = _config.ToolbarSettings.IsLocked;
            }

            if (MenuModeIconsAndText != null && MenuModeIconsOnly != null)
            {
                bool isIconsOnly = _config.ToolbarSettings.DisplayMode == "IconsOnly";
                MenuModeIconsOnly.IsChecked = isIconsOnly;
                MenuModeIconsAndText.IsChecked = !isIconsOnly;
            }

            if (MenuSizeNormal != null && MenuSizeHalf != null && MenuSizeQuarter != null)
            {
                string sizeMode = _config.ToolbarSettings.SizeMode?.ToLowerInvariant() ?? "normal";
                MenuSizeNormal.IsChecked = sizeMode != "half" && sizeMode != "quarter";
                MenuSizeHalf.IsChecked = sizeMode == "half";
                MenuSizeQuarter.IsChecked = sizeMode == "quarter";
            }

            if (DragHandleIcon != null)
            {
                DragHandleIcon.Cursor = _config.ToolbarSettings.IsLocked
                    ? System.Windows.Input.Cursors.Arrow
                    : System.Windows.Input.Cursors.SizeAll;
                DragHandleIcon.Opacity = _config.ToolbarSettings.IsLocked ? 0.25 : 0.65;
            }

            NotifyLayoutPropertiesChanged();
        }

        private void RefreshLauncherItems()
        {
            LauncherItemsControl.ItemsSource = null;
            LauncherItemsControl.ItemsSource = _config.LauncherItems;
        }

        private void SaveConfiguration()
        {
            try
            {
                var options = new JsonSerializerOptions { WriteIndented = true };
                string json = JsonSerializer.Serialize(_config, options);
                File.WriteAllText(_configPath, json);
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show(this, $"Failed to save config: {ex.Message}",
                    "Save Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void Window_SourceInitialized(object sender, EventArgs e)
        {
            WindowHelper.ApplyNonActivatingToolWindowStyle(this);

            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            HwndSource? source = HwndSource.FromHwnd(hwnd);
            source?.AddHook(WndProc);
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_MOUSEACTIVATE)
            {
                handled = true;
                return new IntPtr(MA_NOACTIVATE);
            }
            return IntPtr.Zero;
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            if (!_config.ToolbarSettings.IsSnappedToTop &&
                _config.ToolbarSettings.WindowLeft.HasValue &&
                _config.ToolbarSettings.WindowTop.HasValue)
            {
                RestoreFloatingPosition(_config.ToolbarSettings.WindowLeft.Value, _config.ToolbarSettings.WindowTop.Value);
            }
            else
            {
                PositionAtTop();
            }

            _hoverCheckTimer?.Start();

            if (!_isChildBar)
            {
                RestoreChildBars();
            }
        }

        private void RestoreFloatingPosition(double left, double top)
        {
            _isSnappedToTop = false;
            _isExpanded = true;
            this.BeginAnimation(Window.TopProperty, null);
            ToolbarSurface.BeginAnimation(UIElement.OpacityProperty, null);
            ToolbarSurface.Opacity = 1;
            ToolbarSurface.IsHitTestVisible = true;
            RevealTab.Visibility = Visibility.Collapsed;

            double minLeft = SystemParameters.VirtualScreenLeft;
            double maxLeft = SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - Math.Max(ActualWidth, 80);
            double minTop = SystemParameters.VirtualScreenTop;
            double maxTop = SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - Math.Max(ActualHeight, 40);

            Left = Math.Clamp(left, minLeft, Math.Max(minLeft, maxLeft));
            Top = Math.Clamp(top, minTop, Math.Max(minTop, maxTop));
        }

        private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (!_isDraggingWindow && !_isArrangeMode && (e.WidthChanged || e.HeightChanged))
            {
                string dock = _config.ToolbarSettings.DockEdge ?? "Top";
                Rect workArea = SystemParameters.WorkArea;
                if (dock == "Top" && _isSnappedToTop)
                {
                    Left = workArea.Left + (workArea.Width - ActualWidth) / 2;
                    UpdateDockedMetrics();
                }
                else if (dock == "Left")
                {
                    Left = workArea.Left;
                    Top = workArea.Top + (workArea.Height - ActualHeight) / 2;
                }
                else if (dock == "Right")
                {
                    Left = workArea.Right - ActualWidth;
                    Top = workArea.Top + (workArea.Height - ActualHeight) / 2;
                }
            }
        }

        public void BringToFrontAndShow()
        {
            if (!IsVisible)
            {
                Show();
            }
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }
            if (_isSnappedToTop && !_isExpanded)
            {
                SlideWindow(true);
            }
            else if (!_isSnappedToTop && (_config.ToolbarSettings.DockEdge ?? "Top") != "None")
            {
                PositionAtDockEdge();
            }

            bool prevTopmost = Topmost;
            Topmost = true;
            Activate();
            if (!_config.ToolbarSettings.AlwaysOnTop)
            {
                Topmost = prevTopmost;
            }
        }

        private void Menu_DockTop_Click(object sender, RoutedEventArgs e) => SetDockAlignment("Horizontal", "Top");
        private void Menu_DockLeft_Click(object sender, RoutedEventArgs e) => SetDockAlignment("Vertical", "Left");
        private void Menu_DockRight_Click(object sender, RoutedEventArgs e) => SetDockAlignment("Vertical", "Right");

        private void SetDockAlignment(string orientation, string dockEdge)
        {
            _config.ToolbarSettings.Orientation = orientation;
            _config.ToolbarSettings.DockEdge = dockEdge;
            _config.ToolbarSettings.IsSnappedToTop = dockEdge == "Top";
            ApplyLayoutOrientation();
            UpdateLayout();
            PositionAtDockEdge();
            SaveConfiguration();
        }

        private void ApplyLayoutOrientation()
        {
            OnPropertyChanged(nameof(ToolbarOrientation));
            bool isVertical = ToolbarOrientation == System.Windows.Controls.Orientation.Vertical;

            if (DragHandlePanel != null)
            {
                DragHandlePanel.Margin = isVertical ? new Thickness(0, 2, 0, 8) : new Thickness(2, 0, 8, 0);
            }
            if (DragHandleSeparator != null)
            {
                DragHandleSeparator.Width = isVertical ? 22 : 1;
                DragHandleSeparator.Height = isVertical ? 1 : 22;
                DragHandleSeparator.Margin = isVertical ? new Thickness(0, 10, 0, 2) : new Thickness(10, 0, 2, 0);
            }
            if (VersionBadgeButton != null)
            {
                VersionBadgeButton.Margin = isVertical ? new Thickness(0, 6, 0, 0) : new Thickness(6, 0, 0, 0);
            }

            string dock = _config.ToolbarSettings.DockEdge ?? "Top";
            if (MenuDockTop != null) MenuDockTop.IsChecked = dock == "Top";
            if (MenuDockLeft != null) MenuDockLeft.IsChecked = dock == "Left";
            if (MenuDockRight != null) MenuDockRight.IsChecked = dock == "Right";
        }

        private void PositionAtDockEdge()
        {
            string dock = _config.ToolbarSettings.DockEdge ?? "Top";
            Rect workArea = SystemParameters.WorkArea;
            double effectiveWidth = ActualWidth > 0 ? ActualWidth : 400;
            double effectiveHeight = ActualHeight > 0 ? ActualHeight : 76;

            this.BeginAnimation(Window.TopProperty, null);
            ToolbarSurface.BeginAnimation(UIElement.OpacityProperty, null);
            ToolbarSurface.Opacity = 1;
            ToolbarSurface.IsHitTestVisible = true;
            RevealTab.Visibility = Visibility.Collapsed;
            _isExpanded = true;

            if (dock == "Left")
            {
                _isSnappedToTop = false;
                this.Left = workArea.Left;
                this.Top = workArea.Top + (workArea.Height - effectiveHeight) / 2;
            }
            else if (dock == "Right")
            {
                _isSnappedToTop = false;
                this.Left = workArea.Right - effectiveWidth;
                this.Top = workArea.Top + (workArea.Height - effectiveHeight) / 2;
            }
            else
            {
                UpdateDockedMetrics();
                _isSnappedToTop = true;
                this.Left = workArea.Left + (workArea.Width - effectiveWidth) / 2;
                this.Top = _expandedTop;
            }
        }

        private void PositionAtTop()
        {
            _config.ToolbarSettings.DockEdge = "Top";
            _config.ToolbarSettings.Orientation = "Horizontal";
            ApplyLayoutOrientation();
            PositionAtDockEdge();
        }

        protected override void OnClosed(EventArgs e)
        {
            _hoverCheckTimer?.Stop();
            _hideDelayTimer?.Stop();
            _pinPipeCts?.Cancel();
            _pinPipeCts?.Dispose();
            _pinPipeCts = null;
            ThemeManager.ThemeChanged -= OnThemeChanged;

            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
                _trayIcon = null;
            }
            _trayMenu?.Dispose();
            _trayMenu = null;

            base.OnClosed(e);
        }

        private void Border_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed && !_config.ToolbarSettings.IsLocked)
            {
                _isDraggingWindow = true;
                _hideDelayTimer?.Stop();
                this.BeginAnimation(Window.TopProperty, null);
                try
                {
                    this.DragMove();
                }
                catch
                {
                    // DragMove can throw if mouse button was already released
                }
                finally
                {
                    _isDraggingWindow = false;
                    CompleteWindowDrag();
                }
            }
        }

        private void CompleteWindowDrag()
        {
            _isExpanded = true;
            RevealTab.Visibility = Visibility.Collapsed;
            ToolbarSurface.BeginAnimation(UIElement.OpacityProperty, null);
            ToolbarSurface.Opacity = 1;
            ToolbarSurface.IsHitTestVisible = true;

            Rect workArea = SystemParameters.WorkArea;
            if (Math.Abs(Top - workArea.Top) <= TopSnapThreshold)
            {
                _isSnappedToTop = true;
                _config.ToolbarSettings.DockEdge = "Top";
                UpdateDockedMetrics();
                Top = _expandedTop;
            }
            else if (Math.Abs(Left - workArea.Left) <= TopSnapThreshold)
            {
                _isSnappedToTop = false;
                _config.ToolbarSettings.DockEdge = "Left";
                Left = workArea.Left;
            }
            else if (Math.Abs((Left + ActualWidth) - workArea.Right) <= TopSnapThreshold)
            {
                _isSnappedToTop = false;
                _config.ToolbarSettings.DockEdge = "Right";
                Left = workArea.Right - ActualWidth;
            }
            else
            {
                _isSnappedToTop = false;
                _config.ToolbarSettings.DockEdge = "None";
            }

            _config.ToolbarSettings.IsSnappedToTop = _isSnappedToTop;
            _config.ToolbarSettings.WindowLeft = Left;
            _config.ToolbarSettings.WindowTop = Top;
            ApplyLayoutOrientation();
            SaveConfiguration();
        }

        private void Toolbar_DragOver(object sender, WpfDragEventArgs e)
        {
            if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
            {
                e.Effects = System.Windows.DragDropEffects.Copy;
                DropHint.Visibility = Visibility.Visible;
            }
            else
            {
                e.Effects = System.Windows.DragDropEffects.None;
            }

            e.Handled = true;
        }

        private void Toolbar_DragLeave(object sender, WpfDragEventArgs e)
        {
            DropHint.Visibility = Visibility.Collapsed;
        }

        private void Toolbar_Drop(object sender, WpfDragEventArgs e)
        {
            DropHint.Visibility = Visibility.Collapsed;

            if (!e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop) ||
                e.Data.GetData(System.Windows.DataFormats.FileDrop) is not string[] paths)
            {
                return;
            }

            PinPaths(paths);
            e.Handled = true;
        }

        public int PinPaths(IEnumerable<string> paths)
        {
            int addedCount = 0;
            foreach (string path in paths)
            {
                if (!TryCreateLauncherFromPath(path, out LauncherItem? item) || item == null)
                {
                    continue;
                }

                bool alreadyPinned = _config.LauncherItems.Exists(existing =>
                    string.Equals(existing.Executable, item.Executable, StringComparison.OrdinalIgnoreCase));
                if (alreadyPinned)
                {
                    continue;
                }

                _config.LauncherItems.Add(item);
                addedCount++;
            }

            if (addedCount > 0)
            {
                SaveConfiguration();
                RefreshLauncherItems();
                if (_isSnappedToTop && !_isExpanded)
                {
                    SlideWindow(true);
                }
            }

            return addedCount;
        }

        private static bool TryCreateLauncherFromPath(string path, out LauncherItem? item)
        {
            item = null;
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            string clean = path.Trim().Trim('"');
            if (!File.Exists(clean) && !Directory.Exists(clean))
            {
                return false;
            }

            string fullPath = Path.GetFullPath(clean);
            string label = Directory.Exists(fullPath)
                ? new DirectoryInfo(fullPath).Name
                : Path.GetFileNameWithoutExtension(fullPath);
            if (string.IsNullOrWhiteSpace(label))
            {
                label = Path.GetFileName(fullPath);
            }

            item = new LauncherItem
            {
                Label = label,
                Executable = fullPath
            };
            return true;
        }

        private void LauncherButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isArrangeMode)
            {
                return;
            }

            if (sender is FrameworkElement fe && fe.DataContext is LauncherItem item &&
                !string.IsNullOrWhiteSpace(item.Executable))
            {
                try
                {
                    string fileName = Environment.ExpandEnvironmentVariables(item.Executable.Trim());
                    string workingDir = string.IsNullOrWhiteSpace(item.WorkingDirectory)
                        ? (File.Exists(fileName) ? Path.GetDirectoryName(fileName) ?? "" : "")
                        : Environment.ExpandEnvironmentVariables(item.WorkingDirectory.Trim());

                    var startInfo = new ProcessStartInfo
                    {
                        FileName = fileName,
                        Arguments = item.Arguments,
                        UseShellExecute = true
                    };

                    if (!string.IsNullOrWhiteSpace(workingDir) && Directory.Exists(workingDir))
                    {
                        startInfo.WorkingDirectory = workingDir;
                    }

                    Process.Start(startInfo);
                }
                catch (Exception ex)
                {
                    System.Windows.MessageBox.Show(this, $"Failed to launch {item.Label}: {ex.Message}",
                        "Launch Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }

        private void LauncherButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!_isArrangeMode || sender is not FrameworkElement element || element.DataContext is not LauncherItem item)
            {
                return;
            }

            _draggedLauncher = item;
            _dragStartPoint = e.GetPosition(null);
        }

        private void LauncherButton_PreviewMouseMove(object sender, WpfMouseEventArgs e)
        {
            if (!_isArrangeMode || e.LeftButton != MouseButtonState.Pressed || _draggedLauncher == null)
            {
                return;
            }

            WpfPoint currentPoint = e.GetPosition(null);
            Vector movement = currentPoint - _dragStartPoint;
            if (Math.Abs(movement.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(movement.Y) < SystemParameters.MinimumVerticalDragDistance)
            {
                return;
            }

            System.Windows.DataObject data = new(typeof(LauncherItem), _draggedLauncher);
            DragDrop.DoDragDrop((DependencyObject)sender, data, System.Windows.DragDropEffects.Move);
            _draggedLauncher = null;
        }

        private void LauncherButton_Drop(object sender, WpfDragEventArgs e)
        {
            if (!_isArrangeMode || _draggedLauncher == null ||
                sender is not FrameworkElement element || element.DataContext is not LauncherItem target ||
                ReferenceEquals(_draggedLauncher, target))
            {
                return;
            }

            int oldIndex = _config.LauncherItems.IndexOf(_draggedLauncher);
            int newIndex = _config.LauncherItems.IndexOf(target);
            if (oldIndex < 0 || newIndex < 0)
            {
                return;
            }

            _config.LauncherItems.RemoveAt(oldIndex);
            if (oldIndex < newIndex)
            {
                newIndex--;
            }
            _config.LauncherItems.Insert(newIndex, _draggedLauncher);
            _draggedLauncher = null;

            SaveConfiguration();
            RefreshLauncherItems();
            e.Handled = true;
        }

        private void LauncherButton_DragOver(object sender, WpfDragEventArgs e)
        {
            if (_isArrangeMode && _draggedLauncher != null && e.Data.GetDataPresent(typeof(LauncherItem)))
            {
                e.Effects = System.Windows.DragDropEffects.Move;
                e.Handled = true;
            }
            else
            {
                e.Effects = System.Windows.DragDropEffects.None;
            }
        }

        private void Menu_Reload_Click(object sender, RoutedEventArgs e) => LoadConfiguration();

        private void Menu_ToggleLock_Click(object sender, RoutedEventArgs e)
        {
            _config.ToolbarSettings.IsLocked = MenuLockToggle.IsChecked;
            SaveConfiguration();
            ApplySettingsToUI();
        }

        private void Menu_ToggleAutoHide_Click(object sender, RoutedEventArgs e)
        {
            SetAutoHideEnabled(MenuAutoHideToggle.IsChecked);
            SaveConfiguration();
        }

        private void SetAutoHideEnabled(bool isEnabled)
        {
            if (!_isChildBar)
            {
                isEnabled = false;
            }
            _isAutoHideEnabled = isEnabled && !_isArrangeMode;
            _config.ToolbarSettings.AutoHideEnabled = isEnabled;
            if (MenuAutoHideToggle != null)
            {
                MenuAutoHideToggle.IsChecked = isEnabled;
            }

            if (!_isAutoHideEnabled)
            {
                _hideDelayTimer?.Stop();
                if (!_isExpanded && _isSnappedToTop)
                {
                    SlideWindow(true);
                }
            }
        }

        private void Menu_ModeIconsAndText_Click(object sender, RoutedEventArgs e)
        {
            _config.ToolbarSettings.DisplayMode = "IconsAndText";
            SaveConfiguration();
            ApplySettingsToUI();
        }

        private void Menu_ModeIconsOnly_Click(object sender, RoutedEventArgs e)
        {
            _config.ToolbarSettings.DisplayMode = "IconsOnly";
            SaveConfiguration();
            ApplySettingsToUI();
        }

        private void Menu_SizeNormal_Click(object sender, RoutedEventArgs e) => SetSizeMode("Normal");
        private void Menu_SizeHalf_Click(object sender, RoutedEventArgs e) => SetSizeMode("Half");
        private void Menu_SizeQuarter_Click(object sender, RoutedEventArgs e) => SetSizeMode("Quarter");

        private void SetSizeMode(string sizeMode)
        {
            _config.ToolbarSettings.SizeMode = sizeMode;
            SaveConfiguration();
            ApplySettingsToUI();
            if (_isSnappedToTop)
            {
                PositionAtTop();
            }
        }

        private void Menu_NewChildBar_Click(object sender, RoutedEventArgs e)
        {
            MainWindow root = _parentBar ?? this;
            root.CreateNewChildBar();
        }

        private void Menu_DeleteChildBar_Click(object sender, RoutedEventArgs e)
        {
            if (!_isChildBar)
            {
                return;
            }

            string barName = string.IsNullOrWhiteSpace(_config.ToolbarSettings.TitleText)
                ? Path.GetFileNameWithoutExtension(_configPath)
                : _config.ToolbarSettings.TitleText;

            if (System.Windows.MessageBox.Show(this,
                    $"Delete child bar '{barName}' and remove its saved configuration file?",
                    "Delete Child Bar",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning) == MessageBoxResult.Yes)
            {
                try
                {
                    if (File.Exists(_configPath))
                    {
                        File.Delete(_configPath);
                    }
                }
                catch (Exception ex)
                {
                    System.Windows.MessageBox.Show(this, $"Could not delete config file: {ex.Message}",
                        "Delete Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }

                (_parentBar ?? this).SyncShellIntegration();
                Close();
            }
        }

        private void Menu_Close_Click(object sender, RoutedEventArgs e)
        {
            if (_isChildBar)
            {
                Close();
            }
            else
            {
                System.Windows.Application.Current.Shutdown();
            }
        }

        private void RestoreChildBars()
        {
            if (!Directory.Exists(_childBarsDir))
            {
                return;
            }

            foreach (string file in Directory.EnumerateFiles(_childBarsDir, "*.json"))
            {
                OpenChildBar(file);
            }
        }

        private MainWindow OpenChildBar(string configPath)
        {
            if (_childBars.TryGetValue(configPath, out MainWindow? existing) && existing.IsLoaded)
            {
                existing.Activate();
                return existing;
            }

            var child = new MainWindow(configPath, isChildBar: true, parentBar: this);
            child.Closed += (_, _) => _childBars.Remove(configPath);
            _childBars[configPath] = child;
            child.Show();
            return child;
        }

        private MainWindow? CreateNewChildBar()
        {
            if (!PromptNewChildBar(this, out string barName, out string sizeMode))
            {
                return null;
            }

            string safeName = string.Concat(barName.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_'));
            if (string.IsNullOrWhiteSpace(safeName))
            {
                safeName = "bar";
            }

            string fileName = $"{safeName.ToLowerInvariant()}_{Guid.NewGuid().ToString("N")[..6]}.json";
            string configPath = Path.Combine(_childBarsDir, fileName);

            Rect workArea = SystemParameters.WorkArea;
            int offsetIndex = _childBars.Count;
            double initialLeft = workArea.Left + (workArea.Width - 320) / 2 + (offsetIndex * 28);
            double initialTop = workArea.Top + 96 + (offsetIndex * 54);

            var childConfig = new ToolbarConfig
            {
                ToolbarSettings = new ToolbarSettings
                {
                    TitleText = barName,
                    ShowTitle = true,
                    SizeMode = sizeMode,
                    DisplayMode = _config.ToolbarSettings.DisplayMode,
                    ThemeMode = _config.ToolbarSettings.ThemeMode,
                    AlwaysOnTop = _config.ToolbarSettings.AlwaysOnTop,
                    AutoHideEnabled = false,
                    IsSnappedToTop = false,
                    WindowLeft = initialLeft,
                    WindowTop = initialTop
                }
            };

            var options = new JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(configPath, JsonSerializer.Serialize(childConfig, options));
            MainWindow created = OpenChildBar(configPath);
            SyncShellIntegration();
            return created;
        }

        public void SyncShellIntegration()
        {
            if (_isChildBar)
            {
                _parentBar?.SyncShellIntegration();
                return;
            }

            ShellIntegrationService.SyncRegistration(_config.ToolbarSettings.ExplorerContextMenuEnabled, _childBarsDir);
        }

        public void HandleExternalPinRequest(PinRequest request)
        {
            if (_isChildBar)
            {
                _parentBar?.HandleExternalPinRequest(request);
                return;
            }

            switch (request.Mode?.ToLowerInvariant())
            {
                case "bar":
                    PinPathsToChildBarFile(Path.GetFileName(request.BarFileName), request.Paths);
                    break;

                case "new":
                    MainWindow? newBar = CreateNewChildBar();
                    newBar?.PinPaths(request.Paths);
                    break;

                case "pick":
                    HandlePinWithBarPicker(request.Paths);
                    break;

                default:
                    PinPaths(request.Paths);
                    break;
            }
        }

        private void PinPathsToChildBarFile(string barFileName, IEnumerable<string> paths)
        {
            if (string.IsNullOrWhiteSpace(barFileName))
            {
                PinPaths(paths);
                return;
            }

            string targetPath = Path.Combine(_childBarsDir, barFileName);
            if (_childBars.TryGetValue(targetPath, out MainWindow? openChild) && openChild.IsLoaded)
            {
                openChild.PinPaths(paths);
                return;
            }

            if (!File.Exists(targetPath))
            {
                PinPaths(paths);
                return;
            }

            try
            {
                ToolbarConfig cfg = JsonSerializer.Deserialize<ToolbarConfig>(File.ReadAllText(targetPath)) ?? new ToolbarConfig();
                int added = 0;
                foreach (string p in paths)
                {
                    if (!TryCreateLauncherFromPath(p, out LauncherItem? item) || item == null)
                    {
                        continue;
                    }
                    if (!cfg.LauncherItems.Exists(x => string.Equals(x.Executable, item.Executable, StringComparison.OrdinalIgnoreCase)))
                    {
                        cfg.LauncherItems.Add(item);
                        added++;
                    }
                }

                if (added > 0)
                {
                    var options = new JsonSerializerOptions { WriteIndented = true };
                    File.WriteAllText(targetPath, JsonSerializer.Serialize(cfg, options));
                }
            }
            catch
            {
                PinPaths(paths);
            }
        }

        private void HandlePinWithBarPicker(List<string> paths)
        {
            string[] childFiles = Directory.Exists(_childBarsDir)
                ? Directory.GetFiles(_childBarsDir, "*.json")
                : Array.Empty<string>();

            if (childFiles.Length == 0)
            {
                PinPaths(paths);
                return;
            }

            var dialog = new Window
            {
                Title = "Send to SideBar",
                Width = 340,
                SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                Topmost = true,
                Icon = this.Icon,
                Background = (System.Windows.Media.Brush)System.Windows.Application.Current.FindResource("WindowBgBrush"),
                Foreground = (System.Windows.Media.Brush)System.Windows.Application.Current.FindResource("TextPrimaryBrush")
            };
            WindowHelper.ApplyWindows11Chrome(dialog, ThemeManager.IsDarkTheme);

            var root = new System.Windows.Controls.StackPanel { Margin = new Thickness(20) };
            root.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = "Choose Target SideBar",
                FontSize = 16,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 12)
            });

            var combo = new System.Windows.Controls.ComboBox
            {
                Style = (Style)System.Windows.Application.Current.FindResource("FluentComboBoxStyle"),
                Margin = new Thickness(0, 0, 0, 16)
            };
            combo.Items.Add(new System.Windows.Controls.ComboBoxItem { Content = "Main Bar", Tag = "" });

            foreach (string file in childFiles)
            {
                string title = Path.GetFileNameWithoutExtension(file);
                try
                {
                    var cfg = JsonSerializer.Deserialize<ToolbarConfig>(File.ReadAllText(file));
                    if (!string.IsNullOrWhiteSpace(cfg?.ToolbarSettings.TitleText))
                    {
                        title = cfg.ToolbarSettings.TitleText;
                    }
                }
                catch { }
                combo.Items.Add(new System.Windows.Controls.ComboBoxItem { Content = title, Tag = Path.GetFileName(file) });
            }
            combo.Items.Add(new System.Windows.Controls.ComboBoxItem { Content = "+ New Child Bar...", Tag = "__new__" });
            combo.SelectedIndex = 0;
            root.Children.Add(combo);

            var btnRow = new System.Windows.Controls.StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right
            };
            var cancelBtn = new System.Windows.Controls.Button
            {
                Content = "Cancel",
                IsCancel = true,
                MinWidth = 84,
                Style = (Style)System.Windows.Application.Current.FindResource("FluentButtonStyle"),
                Margin = new Thickness(0, 0, 8, 0)
            };
            var pinBtn = new System.Windows.Controls.Button
            {
                Content = "Pin",
                IsDefault = true,
                MinWidth = 84,
                Style = (Style)System.Windows.Application.Current.FindResource("FluentAccentButtonStyle")
            };
            pinBtn.Click += (_, _) => dialog.DialogResult = true;
            btnRow.Children.Add(cancelBtn);
            btnRow.Children.Add(pinBtn);
            root.Children.Add(btnRow);
            dialog.Content = root;

            if (dialog.ShowDialog() == true)
            {
                string tag = (combo.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag?.ToString() ?? "";
                if (tag == "__new__")
                {
                    MainWindow? created = CreateNewChildBar();
                    created?.PinPaths(paths);
                }
                else if (string.IsNullOrEmpty(tag))
                {
                    PinPaths(paths);
                }
                else
                {
                    PinPathsToChildBarFile(tag, paths);
                }
            }
        }

        private void PopulateTrayChildBarsMenu()
        {
            if (_trayChildBarsMenu == null)
            {
                return;
            }

            _trayChildBarsMenu.DropDownItems.Clear();

            if (!Directory.Exists(_childBarsDir))
            {
                var empty = new WinForms.ToolStripMenuItem("(No child bars yet)") { Enabled = false };
                _trayChildBarsMenu.DropDownItems.Add(empty);
                return;
            }

            string[] files = Directory.GetFiles(_childBarsDir, "*.json");
            if (files.Length == 0)
            {
                var empty = new WinForms.ToolStripMenuItem("(No child bars yet)") { Enabled = false };
                _trayChildBarsMenu.DropDownItems.Add(empty);
                return;
            }

            foreach (string file in files)
            {
                string displayName = Path.GetFileNameWithoutExtension(file);
                try
                {
                    var cfg = JsonSerializer.Deserialize<ToolbarConfig>(File.ReadAllText(file));
                    if (!string.IsNullOrWhiteSpace(cfg?.ToolbarSettings.TitleText))
                    {
                        displayName = cfg.ToolbarSettings.TitleText;
                    }
                }
                catch
                {
                    // Fall back to file name
                }

                bool isOpenAndVisible = _childBars.TryGetValue(file, out MainWindow? existingBar) && existingBar.IsVisible;
                var item = new WinForms.ToolStripMenuItem(displayName) { Checked = isOpenAndVisible };
                string capturedFile = file;
                item.Click += (_, _) =>
                {
                    if (_childBars.TryGetValue(capturedFile, out MainWindow? openBar))
                    {
                        if (!openBar.IsVisible)
                        {
                            openBar.BringToFrontAndShow();
                        }
                        else
                        {
                            openBar.Close();
                        }
                    }
                    else
                    {
                        OpenChildBar(capturedFile);
                    }
                };
                _trayChildBarsMenu.DropDownItems.Add(item);
            }
        }

        private static bool PromptNewChildBar(Window owner, out string barName, out string sizeMode)
        {
            barName = "";
            sizeMode = "Normal";

            var dialog = new Window
            {
                Title = "New Child Bar",
                Width = 360,
                SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                Owner = owner,
                Topmost = owner.Topmost,
                Icon = owner.Icon,
                Background = (System.Windows.Media.Brush)System.Windows.Application.Current.FindResource("WindowBgBrush"),
                Foreground = (System.Windows.Media.Brush)System.Windows.Application.Current.FindResource("TextPrimaryBrush")
            };
            WindowHelper.ApplyWindows11Chrome(dialog, ThemeManager.IsDarkTheme);

            var root = new System.Windows.Controls.StackPanel { Margin = new Thickness(20) };
            root.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = "Create Child Bar",
                FontSize = 16,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 12)
            });

            root.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = "Bar Name",
                FontSize = 12,
                Margin = new Thickness(0, 0, 0, 4)
            });
            var nameBox = new System.Windows.Controls.TextBox
            {
                Text = "Servers",
                Style = (Style)System.Windows.Application.Current.FindResource("FluentTextBoxStyle"),
                Margin = new Thickness(0, 0, 0, 12)
            };
            root.Children.Add(nameBox);

            root.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = "Initial Size",
                FontSize = 12,
                Margin = new Thickness(0, 0, 0, 4)
            });
            var sizeBox = new System.Windows.Controls.ComboBox
            {
                Style = (Style)System.Windows.Application.Current.FindResource("FluentComboBoxStyle"),
                Margin = new Thickness(0, 0, 0, 16)
            };
            sizeBox.Items.Add(new System.Windows.Controls.ComboBoxItem { Content = "Normal (Full)", Tag = "Normal" });
            sizeBox.Items.Add(new System.Windows.Controls.ComboBoxItem { Content = "Half", Tag = "Half" });
            sizeBox.Items.Add(new System.Windows.Controls.ComboBoxItem { Content = "Quarter (Tiny)", Tag = "Quarter" });
            sizeBox.SelectedIndex = 0;
            root.Children.Add(sizeBox);

            var btnRow = new System.Windows.Controls.StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right
            };
            var cancelBtn = new System.Windows.Controls.Button
            {
                Content = "Cancel",
                IsCancel = true,
                MinWidth = 84,
                Style = (Style)System.Windows.Application.Current.FindResource("FluentButtonStyle"),
                Margin = new Thickness(0, 0, 8, 0)
            };
            var createBtn = new System.Windows.Controls.Button
            {
                Content = "Create",
                IsDefault = true,
                MinWidth = 84,
                Style = (Style)System.Windows.Application.Current.FindResource("FluentAccentButtonStyle")
            };
            createBtn.Click += (_, _) =>
            {
                if (string.IsNullOrWhiteSpace(nameBox.Text))
                {
                    nameBox.Focus();
                    return;
                }
                dialog.DialogResult = true;
            };
            btnRow.Children.Add(cancelBtn);
            btnRow.Children.Add(createBtn);
            root.Children.Add(btnRow);

            dialog.Content = root;
            dialog.Loaded += (_, _) => { nameBox.Focus(); nameBox.SelectAll(); };

            if (dialog.ShowDialog() == true)
            {
                barName = nameBox.Text.Trim();
                sizeMode = (sizeBox.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag?.ToString() ?? "Normal";
                return true;
            }

            return false;
        }
        private void Menu_EditConfig_Click(object sender, RoutedEventArgs e) => ShowSettingsWindow();
        private void Menu_About_Click(object sender, RoutedEventArgs e) => ShowAboutWindow();
        private void VersionBadge_Click(object sender, RoutedEventArgs e) => ShowAboutWindow();
        private void Menu_EditShortcuts_Click(object sender, RoutedEventArgs e) => ShowShortcutManagerWindow();

        private void ShowAboutWindow()
        {
            var aboutWindow = new AboutWindow
            {
                Owner = this,
                Topmost = this.Topmost,
                Icon = this.Icon
            };
            aboutWindow.ShowDialog();
        }

        private void ShowSettingsWindow()
        {
            var settingsWindow = new SettingsWindow(_config.ToolbarSettings, _isChildBar)
            {
                Owner = this,
                Topmost = this.Topmost,
                Icon = this.Icon
            };

            if (settingsWindow.ShowDialog() == true && settingsWindow.UpdatedSettings is ToolbarSettings updatedSettings)
            {
                _config.ToolbarSettings = updatedSettings;
                SaveConfiguration();
                ApplySettingsToUI();
                SyncShellIntegration();

                if (_isArrangeMode)
                {
                    Rect workArea = SystemParameters.WorkArea;
                    double effectiveHeight = ActualHeight > 0 ? ActualHeight : 76;
                    double effectiveWidth = ActualWidth > 0 ? ActualWidth : 400;
                    _expandedTop = workArea.Bottom - effectiveHeight;
                    _dockedTop = _expandedTop;
                    Left = workArea.Left + (workArea.Width - effectiveWidth) / 2;
                    Top = _expandedTop;
                }
                else if (_isSnappedToTop)
                {
                    PositionAtTop();
                }
            }
        }

        private void ShowShortcutManagerWindow()
        {
            var manager = new ShortcutManagerWindow(_config.LauncherItems, PromptEditLauncher)
            {
                Owner = this,
                Topmost = this.Topmost,
                Icon = this.Icon
            };

            if (manager.ShowDialog() == true && manager.UpdatedItems is not null)
            {
                _config.LauncherItems.Clear();
                _config.LauncherItems.AddRange(manager.UpdatedItems);
                SaveConfiguration();
                RefreshLauncherItems();
            }
        }

        private void OpenConfigFile()
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = _configPath,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show(this, $"Could not open config file: {ex.Message}",
                    "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void Menu_AddLauncher_Click(object sender, RoutedEventArgs e)
        {
            var newItem = new LauncherItem { Label = "New App", Executable = "cmd.exe", Arguments = "" };
            if (PromptEditLauncher(this, "Add New Launcher", newItem))
            {
                _config.LauncherItems.Add(newItem);
                SaveConfiguration();
                RefreshLauncherItems();
            }
        }

        private void ItemContextMenu_Opened(object sender, RoutedEventArgs e)
        {
            if (sender is not System.Windows.Controls.ContextMenu menu)
            {
                return;
            }

            LauncherItem? item = (menu.PlacementTarget as FrameworkElement)?.DataContext as LauncherItem
                                 ?? menu.DataContext as LauncherItem;
            if (item == null)
            {
                return;
            }

            System.Windows.Controls.MenuItem? moveSubmenu = menu.Items
                .OfType<System.Windows.Controls.MenuItem>()
                .FirstOrDefault(mi => string.Equals(mi.Header?.ToString(), "Move to Bar", StringComparison.Ordinal));
            if (moveSubmenu == null)
            {
                return;
            }

            moveSubmenu.Items.Clear();
            MainWindow root = _parentBar ?? this;
            bool addedAnyTarget = false;

            // Option to move back to Main Bar if currently on a Child Bar
            if (_isChildBar)
            {
                var mainItem = new System.Windows.Controls.MenuItem { Header = "Main Bar" };
                mainItem.Click += (_, _) => MoveLauncherToOpenBar(item, root);
                moveSubmenu.Items.Add(mainItem);
                addedAnyTarget = true;
            }

            // Options for all other Child Bars (open or saved on disk)
            if (Directory.Exists(root._childBarsDir))
            {
                foreach (string file in Directory.EnumerateFiles(root._childBarsDir, "*.json"))
                {
                    if (string.Equals(Path.GetFullPath(file), Path.GetFullPath(_configPath), StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string displayName = Path.GetFileNameWithoutExtension(file);
                    if (root._childBars.TryGetValue(file, out MainWindow? openChild) &&
                        !string.IsNullOrWhiteSpace(openChild._config.ToolbarSettings.TitleText))
                    {
                        displayName = openChild._config.ToolbarSettings.TitleText;
                    }
                    else
                    {
                        try
                        {
                            var cfg = JsonSerializer.Deserialize<ToolbarConfig>(File.ReadAllText(file));
                            if (!string.IsNullOrWhiteSpace(cfg?.ToolbarSettings.TitleText))
                            {
                                displayName = cfg.ToolbarSettings.TitleText;
                            }
                        }
                        catch
                        {
                            // Keep fallback name
                        }
                    }

                    string capturedFile = file;
                    var childMenuItem = new System.Windows.Controls.MenuItem { Header = displayName };
                    childMenuItem.Click += (_, _) => MoveLauncherToChildBarPath(item, root, capturedFile);
                    moveSubmenu.Items.Add(childMenuItem);
                    addedAnyTarget = true;
                }
            }

            if (addedAnyTarget)
            {
                moveSubmenu.Items.Add(new System.Windows.Controls.Separator());
            }

            var newBarItem = new System.Windows.Controls.MenuItem { Header = "New Child Bar..." };
            newBarItem.Click += (_, _) =>
            {
                MainWindow? createdBar = root.CreateNewChildBar();
                if (createdBar != null)
                {
                    MoveLauncherToOpenBar(item, createdBar);
                }
            };
            moveSubmenu.Items.Add(newBarItem);
        }

        private void MoveLauncherToOpenBar(LauncherItem item, MainWindow targetBar)
        {
            if (ReferenceEquals(this, targetBar) || !_config.LauncherItems.Contains(item))
            {
                return;
            }

            _config.LauncherItems.Remove(item);
            SaveConfiguration();
            RefreshLauncherItems();

            targetBar._config.LauncherItems.Add(item.Clone());
            targetBar.SaveConfiguration();
            targetBar.RefreshLauncherItems();
        }

        private void MoveLauncherToChildBarPath(LauncherItem item, MainWindow root, string targetConfigPath)
        {
            if (root._childBars.TryGetValue(targetConfigPath, out MainWindow? openTarget) && openTarget.IsLoaded)
            {
                MoveLauncherToOpenBar(item, openTarget);
                return;
            }

            if (!_config.LauncherItems.Contains(item))
            {
                return;
            }

            try
            {
                ToolbarConfig targetConfig = File.Exists(targetConfigPath)
                    ? JsonSerializer.Deserialize<ToolbarConfig>(File.ReadAllText(targetConfigPath)) ?? new ToolbarConfig()
                    : new ToolbarConfig();

                targetConfig.LauncherItems.Add(item.Clone());
                var options = new JsonSerializerOptions { WriteIndented = true };
                File.WriteAllText(targetConfigPath, JsonSerializer.Serialize(targetConfig, options));

                _config.LauncherItems.Remove(item);
                SaveConfiguration();
                RefreshLauncherItems();
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show(this, $"Failed to move launcher: {ex.Message}",
                    "Move Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void ItemMenu_Edit_Click(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.MenuItem mi && mi.DataContext is LauncherItem item)
            {
                if (PromptEditLauncher(this, "Edit Launcher", item))
                {
                    SaveConfiguration();
                    RefreshLauncherItems();
                }
            }
        }

        private void ItemMenu_Delete_Click(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.MenuItem mi && mi.DataContext is LauncherItem item)
            {
                if (System.Windows.MessageBox.Show(this, $"Are you sure you want to remove '{item.Label}'?",
                        "Confirm Delete", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                {
                    _config.LauncherItems.Remove(item);
                    SaveConfiguration();
                    RefreshLauncherItems();
                }
            }
        }

        private static bool PromptEditLauncher(Window owner, string title, LauncherItem item)
        {
            var dialog = new LauncherEditorWindow(title, item)
            {
                Owner = owner,
                Topmost = owner.Topmost,
                Icon = owner.Icon
            };
            return dialog.ShowDialog() == true;
        }
    }
}