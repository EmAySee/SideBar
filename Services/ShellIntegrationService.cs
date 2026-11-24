using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using Microsoft.Win32;

namespace DesktopToolbar.Services
{
    public static class ShellIntegrationService
    {
        private const string MenuKeyName = "PhantomCoreSideBar";
        private static readonly string[] TargetClasses =
        {
            @"Software\Classes\*\shell\" + MenuKeyName,
            @"Software\Classes\Directory\shell\" + MenuKeyName
        };

        private static string SendToShortcutPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SendTo), "PhantomCore SideBar.lnk");

        public static string? GetExecutablePath()
        {
            string? processPath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(processPath) && File.Exists(processPath))
            {
                return processPath;
            }

            return Process.GetCurrentProcess().MainModule?.FileName;
        }

        public static void SyncRegistration(bool enabled, string childBarsDir)
        {
            if (enabled)
            {
                Register(childBarsDir);
            }
            else
            {
                Unregister();
            }
        }

        public static void Register(string childBarsDir)
        {
            string? exePath = GetExecutablePath();
            if (string.IsNullOrWhiteSpace(exePath))
            {
                return;
            }

            var childBars = ReadSavedChildBars(childBarsDir);

            foreach (string baseKeyPath in TargetClasses)
            {
                // Clean any stale subcommands before writing fresh list
                Registry.CurrentUser.DeleteSubKeyTree(baseKeyPath, throwOnMissingSubKey: false);

                using RegistryKey? menuKey = Registry.CurrentUser.CreateSubKey(baseKeyPath);
                if (menuKey == null)
                {
                    continue;
                }

                menuKey.SetValue("MUIVerb", "Send to SideBar", RegistryValueKind.String);
                menuKey.SetValue("Icon", $"\"{exePath}\",0", RegistryValueKind.String);
                menuKey.SetValue("SubCommands", "", RegistryValueKind.String);

                using RegistryKey? shellSubKey = menuKey.CreateSubKey("shell");
                if (shellSubKey == null)
                {
                    continue;
                }

                // 1. Main Bar
                WriteVerb(shellSubKey, "00_main", "Main Bar", $"\"{exePath}\",0",
                    $"\"{exePath}\" --pin-main \"%1\"", separatorBefore: false);

                // 2. Saved Child Bars
                for (int i = 0; i < childBars.Count; i++)
                {
                    var (fileName, title) = childBars[i];
                    string safeTitle = title.Replace("&", "&&");
                    WriteVerb(shellSubKey, $"01_child_{i:D3}", safeTitle, null,
                        $"\"{exePath}\" --pin-bar \"{fileName}\" \"%1\"", separatorBefore: i == 0);
                }

                // 3. New Child Bar...
                WriteVerb(shellSubKey, "99_new", "New Child Bar...", null,
                    $"\"{exePath}\" --pin-new \"%1\"", separatorBefore: true);
            }

            CreateSendToShortcut(exePath);
        }

        public static void Unregister()
        {
            foreach (string baseKeyPath in TargetClasses)
            {
                try
                {
                    Registry.CurrentUser.DeleteSubKeyTree(baseKeyPath, throwOnMissingSubKey: false);
                }
                catch
                {
                    // Ignore cleanup errors
                }
            }

            try
            {
                if (File.Exists(SendToShortcutPath))
                {
                    File.Delete(SendToShortcutPath);
                }
            }
            catch
            {
                // Ignore cleanup errors
            }
        }

        private static void WriteVerb(
            RegistryKey parentShellKey,
            string subKeyName,
            string title,
            string? icon,
            string commandLine,
            bool separatorBefore)
        {
            using RegistryKey? verbKey = parentShellKey.CreateSubKey(subKeyName);
            if (verbKey == null)
            {
                return;
            }

            verbKey.SetValue("MUIVerb", title, RegistryValueKind.String);
            if (!string.IsNullOrWhiteSpace(icon))
            {
                verbKey.SetValue("Icon", icon, RegistryValueKind.String);
            }
            if (separatorBefore)
            {
                // ECF_SEPARATORBEFORE = 0x20
                verbKey.SetValue("CommandFlags", 0x20, RegistryValueKind.DWord);
            }

            using RegistryKey? cmdKey = verbKey.CreateSubKey("command");
            cmdKey?.SetValue("", commandLine, RegistryValueKind.String);
        }

        private static List<(string FileName, string Title)> ReadSavedChildBars(string childBarsDir)
        {
            var list = new List<(string FileName, string Title)>();
            if (string.IsNullOrWhiteSpace(childBarsDir) || !Directory.Exists(childBarsDir))
            {
                return list;
            }

            foreach (string file in Directory.EnumerateFiles(childBarsDir, "*.json"))
            {
                string fileName = Path.GetFileName(file);
                string title = Path.GetFileNameWithoutExtension(file);
                try
                {
                    var cfg = JsonSerializer.Deserialize<ToolbarConfig>(File.ReadAllText(file));
                    if (!string.IsNullOrWhiteSpace(cfg?.ToolbarSettings.TitleText))
                    {
                        title = cfg.ToolbarSettings.TitleText;
                    }
                }
                catch
                {
                    // Fall back to filename
                }

                list.Add((fileName, title));
            }

            list.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Title, b.Title));
            return list;
        }

        private static void CreateSendToShortcut(string exePath)
        {
            try
            {
                string? sendToDir = Path.GetDirectoryName(SendToShortcutPath);
                if (!string.IsNullOrWhiteSpace(sendToDir))
                {
                    Directory.CreateDirectory(sendToDir);
                }

                Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null)
                {
                    return;
                }

                object? shell = Activator.CreateInstance(shellType);
                if (shell == null)
                {
                    return;
                }

                object? shortcut = shellType.InvokeMember(
                    "CreateShortcut",
                    BindingFlags.InvokeMethod,
                    null,
                    shell,
                    new object[] { SendToShortcutPath });

                if (shortcut == null)
                {
                    return;
                }

                Type shortcutType = shortcut.GetType();
                shortcutType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { exePath });
                shortcutType.InvokeMember("Arguments", BindingFlags.SetProperty, null, shortcut, new object[] { "--pin-pick" });
                shortcutType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { $"{exePath},0" });
                shortcutType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { "Send to PhantomCore SideBar" });
                shortcutType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, Array.Empty<object>());
            }
            catch
            {
                // Non-fatal if WScript.Shell is unavailable
            }
        }
    }
}

