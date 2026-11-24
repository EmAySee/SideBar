using System;
using System.Windows;
using System.Windows.Controls;
using DesktopToolbar.Services;

namespace DesktopToolbar
{
    public partial class SettingsWindow : Window
    {
        private readonly ToolbarSettings _currentSettings;
        public ToolbarSettings? UpdatedSettings { get; private set; }

        public SettingsWindow(ToolbarSettings settings, bool isChildBar = false)
        {
            InitializeComponent();
            WindowHelper.ApplyWindows11Chrome(this, ThemeManager.IsDarkTheme);

            _currentSettings = settings;

            TitleTextBox.Text = settings.TitleText ?? "PhantomCore SideBar";
            ShowTitleCheckBox.IsChecked = settings.ShowTitle;
            DisplayModeComboBox.SelectedIndex = settings.DisplayMode == "IconsOnly" ? 1 : 0;
            SizeModeComboBox.SelectedIndex = settings.SizeMode?.ToLowerInvariant() switch
            {
                "half" => 1,
                "quarter" => 2,
                _ => 0
            };
            ThemeModeComboBox.SelectedIndex = settings.ThemeMode?.ToLowerInvariant() switch
            {
                "dark" => 1,
                "light" => 2,
                _ => 0
            };
            AlwaysOnTopCheckBox.IsChecked = settings.AlwaysOnTop;
            AutoHideCheckBox.IsChecked = settings.AutoHideEnabled;
            IsLockedCheckBox.IsChecked = settings.IsLocked;
            ExplorerContextMenuCheckBox.IsChecked = settings.ExplorerContextMenuEnabled;
            if (isChildBar)
            {
                ExplorerContextMenuCheckBox.Visibility = Visibility.Collapsed;
                IsLockedCheckBox.Margin = new Thickness(0);
            }
        }

        private void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            string selectedTheme = (ThemeModeComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "System";
            string selectedSize = (SizeModeComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Normal";

            UpdatedSettings = new ToolbarSettings
            {
                Height = _currentSettings.Height,
                Width = _currentSettings.Width,
                BottomOffset = _currentSettings.BottomOffset,
                CornerRadius = _currentSettings.CornerRadius,
                DisplayMode = DisplayModeComboBox.SelectedIndex == 1 ? "IconsOnly" : "IconsAndText",
                SizeMode = selectedSize,
                ThemeMode = selectedTheme,
                IsLocked = IsLockedCheckBox.IsChecked == true,
                AlwaysOnTop = AlwaysOnTopCheckBox.IsChecked == true,
                AutoHideEnabled = AutoHideCheckBox.IsChecked == true,
                ExplorerContextMenuEnabled = ExplorerContextMenuCheckBox.IsChecked == true,
                TitleText = TitleTextBox.Text,
                ShowTitle = ShowTitleCheckBox.IsChecked == true,
                IsSnappedToTop = _currentSettings.IsSnappedToTop,
                WindowLeft = _currentSettings.WindowLeft,
                WindowTop = _currentSettings.WindowTop
            };

            DialogResult = true;
        }
    }
}