using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DesktopToolbar.Services;

namespace DesktopToolbar
{
    public partial class LauncherEditorWindow : Window
    {
        private sealed record IconChoice(string DisplayName, string Value, ImageSource? Icon);

        private readonly LauncherItem _item;
        private string _selectedBuiltInIcon;
        private bool _suppressEvents;

        public LauncherEditorWindow(string title, LauncherItem item)
        {
            InitializeComponent();
            WindowHelper.ApplyWindows11Chrome(this, ThemeManager.IsDarkTheme);

            _item = item;
            _selectedBuiltInIcon = item.BuiltInIcon ?? "";

            Title = title;
            HeaderTitleText.Text = title;

            var iconChoices = new List<IconChoice>
            {
                new("Use application / folder icon", "", null)
            };

            foreach (var (displayName, key, filePath) in LauncherItem.GetBundledIcons())
            {
                iconChoices.Add(new IconChoice(displayName, key, LauncherItem.LoadImageFromFile(filePath)));
            }

            foreach (var (iconName, shellIndex) in LauncherItem.BuiltInIconIndexes)
            {
                iconChoices.Add(new IconChoice(iconName, iconName, LauncherItem.GetShell32Icon(shellIndex)));
            }

            _suppressEvents = true;
            LabelTextBox.Text = item.Label;
            ExecutableTextBox.Text = item.Executable;
            ArgumentsTextBox.Text = item.Arguments;
            WorkingDirectoryTextBox.Text = item.WorkingDirectory;
            IconPathTextBox.Text = item.IconPath;
            BuiltInIconComboBox.ItemsSource = iconChoices;
            BuiltInIconComboBox.SelectedValue = iconChoices.Any(c => string.Equals(c.Value, _selectedBuiltInIcon, StringComparison.OrdinalIgnoreCase))
                ? iconChoices.First(c => string.Equals(c.Value, _selectedBuiltInIcon, StringComparison.OrdinalIgnoreCase)).Value
                : "";
            _suppressEvents = false;

            UpdateIconPreview();
        }

        private void UpdateIconPreview()
        {
            var previewItem = new LauncherItem
            {
                Executable = ExecutableTextBox.Text,
                IconPath = IconPathTextBox.Text,
                BuiltInIcon = _selectedBuiltInIcon
            };
            IconPreview.Source = previewItem.AppIcon;
        }

        private void IconInput_Changed(object sender, TextChangedEventArgs e)
        {
            if (_suppressEvents) return;
            UpdateIconPreview();
        }

        private void BuiltInIconComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents) return;

            _selectedBuiltInIcon = BuiltInIconComboBox.SelectedValue?.ToString() ?? "";
            if (!string.IsNullOrEmpty(_selectedBuiltInIcon))
            {
                _suppressEvents = true;
                IconPathTextBox.Text = "";
                _suppressEvents = false;
            }
            UpdateIconPreview();
        }

        private void BrowseExecutable_Click(object sender, RoutedEventArgs e)
        {
            var ofd = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "Executables (*.exe;*.bat;*.cmd;*.lnk)|*.exe;*.bat;*.cmd;*.lnk|All Files (*.*)|*.*"
            };
            if (ofd.ShowDialog(this) == true)
            {
                ExecutableTextBox.Text = ofd.FileName;
                if (string.IsNullOrWhiteSpace(LabelTextBox.Text) ||
                    LabelTextBox.Text == "New App" ||
                    LabelTextBox.Text == "New Shortcut")
                {
                    LabelTextBox.Text = Path.GetFileNameWithoutExtension(ofd.FileName);
                }
                if (string.IsNullOrWhiteSpace(WorkingDirectoryTextBox.Text))
                {
                    WorkingDirectoryTextBox.Text = Path.GetDirectoryName(ofd.FileName) ?? "";
                }
                UpdateIconPreview();
            }
        }

        private void BrowseWorkingDirectory_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "Select Start In Folder"
            };
            if (!string.IsNullOrWhiteSpace(WorkingDirectoryTextBox.Text) &&
                Directory.Exists(WorkingDirectoryTextBox.Text))
            {
                dialog.InitialDirectory = WorkingDirectoryTextBox.Text;
            }
            if (dialog.ShowDialog(this) == true)
            {
                WorkingDirectoryTextBox.Text = dialog.FolderName;
            }
        }

        private void BrowseIcon_Click(object sender, RoutedEventArgs e)
        {
            var ofd = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "Icon & Image Files (*.ico;*.png;*.jpg;*.jpeg)|*.ico;*.png;*.jpg;*.jpeg|All Files (*.*)|*.*"
            };
            if (ofd.ShowDialog(this) == true)
            {
                _suppressEvents = true;
                IconPathTextBox.Text = ofd.FileName;
                _selectedBuiltInIcon = "";
                BuiltInIconComboBox.SelectedValue = "";
                _suppressEvents = false;
                UpdateIconPreview();
            }
        }

        private void ChooseShellIcon_Click(object sender, RoutedEventArgs e)
        {
            var picker = new Shell32IconPickerWindow
            {
                Owner = this,
                Topmost = this.Topmost,
                Icon = this.Icon
            };

            if (picker.ShowDialog() == true && picker.SelectedIcon != null)
            {
                _suppressEvents = true;
                _selectedBuiltInIcon = picker.SelectedIcon;
                BuiltInIconComboBox.SelectedValue = LauncherItem.BuiltInIconIndexes.ContainsKey(_selectedBuiltInIcon)
                    ? _selectedBuiltInIcon
                    : "";
                IconPathTextBox.Text = "";
                _suppressEvents = false;
                UpdateIconPreview();
            }
        }

        private void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(ExecutableTextBox.Text))
            {
                System.Windows.MessageBox.Show(this, "Please enter an executable path, folder, or command.",
                    "Missing Target", MessageBoxButton.OK, MessageBoxImage.Warning);
                ExecutableTextBox.Focus();
                return;
            }

            _item.Label = string.IsNullOrWhiteSpace(LabelTextBox.Text)
                ? Path.GetFileNameWithoutExtension(ExecutableTextBox.Text.Trim())
                : LabelTextBox.Text.Trim();
            _item.Executable = ExecutableTextBox.Text.Trim();
            _item.Arguments = ArgumentsTextBox.Text;
            _item.WorkingDirectory = WorkingDirectoryTextBox.Text.Trim();
            _item.IconPath = IconPathTextBox.Text.Trim();
            _item.BuiltInIcon = _selectedBuiltInIcon;
            _item.ClearIconCache();

            DialogResult = true;
        }
    }
}

