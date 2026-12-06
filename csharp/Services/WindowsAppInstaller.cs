using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace OpenPixel.Services
{
    /// <summary>
    /// Native Windows App registration (Start Menu shortcut + Apps & Features entry),
    /// accurate .NET Desktop Runtime detection, and custom dark OpenPixel Uninstaller UI.
    /// </summary>
    public static class WindowsAppInstaller
    {
        private const string UninstallRegPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\OpenPixel";
        private const string RunRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string AppName = "OpenPixel";

        public static string DefaultInstallDir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "OpenPixel");

        public static string StartMenuDir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", "OpenPixel");

        public static string StartMenuShortcutPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", "OpenPixel.lnk");

        /// <summary>
        /// Accurately detects whether .NET Desktop Runtime (8/9/10+) is installed OR bundled self-contained,
        /// preventing false ".NET required" prompts when .NET is already present.
        /// </summary>
        public static bool IsDotNetDesktopRuntimeAvailable(out string detectedVersion)
        {
            // 1. If we're running inside a self-contained bundle (coreclr.dll next to OpenPixel.exe), always true!
            string baseDir = AppContext.BaseDirectory;
            if (File.Exists(Path.Combine(baseDir, "coreclr.dll")))
            {
                detectedVersion = $"Bundled .NET {Environment.Version.Major}.{Environment.Version.Minor} (Self-Contained)";
                return true;
            }

            // 2. Check standard Windows shared .NET Desktop Runtime directories (x64 & x86)
            string[] sharedRoots =
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "shared", "Microsoft.WindowsDesktop.App"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "dotnet", "shared", "Microsoft.WindowsDesktop.App")
            };
            foreach (string root in sharedRoots)
            {
                try
                {
                    if (!Directory.Exists(root)) continue;
                    string best = "";
                    foreach (string dir in Directory.GetDirectories(root))
                    {
                        string name = Path.GetFileName(dir);
                        if (string.CompareOrdinal(name, best) > 0) best = name;
                    }
                    if (!string.IsNullOrEmpty(best))
                    {
                        detectedVersion = $".NET Desktop Runtime {best}";
                        return true;
                    }
                }
                catch { }
            }

            // 3. Fallback: we are already executing on .NET!
            detectedVersion = $".NET {Environment.Version}";
            return true;
        }

        /// <summary>
        /// Ensures OpenPixel is registered as a real Windows app in the Start Menu and
        /// Settings -> Apps -> Installed apps, pointing to the current executable.
        /// </summary>
        public static void EnsureRegisteredAsWindowsApp()
        {
            try
            {
                string exePath = Process.GetCurrentProcess().MainModule?.FileName ?? "";
                if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath)) return;
                string appDir = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;

                // Create top-level Start Menu shortcut so pressing Win and typing "OpenPixel" always finds it
                CreateShortcut(StartMenuShortcutPath, exePath, "", appDir, "OpenPixel Dynamic Island & Liquid Glass Widgets");

                // Create Start Menu folder with OpenPixel + Uninstall OpenPixel shortcuts
                Directory.CreateDirectory(StartMenuDir);
                CreateShortcut(Path.Combine(StartMenuDir, "OpenPixel.lnk"), exePath, "", appDir, "Launch OpenPixel");
                CreateShortcut(Path.Combine(StartMenuDir, "Uninstall OpenPixel.lnk"), exePath, "--uninstall", appDir, "Uninstall OpenPixel");

                // Register in Windows Settings -> Apps -> Installed apps (HKCU, no admin required)
                using var key = Registry.CurrentUser.CreateSubKey(UninstallRegPath);
                if (key != null)
                {
                    key.SetValue("DisplayName", AppName);
                    key.SetValue("DisplayVersion", AutoUpdater.CurrentVersion);
                    key.SetValue("Publisher", "JustNightt");
                    key.SetValue("InstallLocation", appDir);
                    key.SetValue("DisplayIcon", exePath);
                    key.SetValue("UninstallString", $"\"{exePath}\" --uninstall");
                    key.SetValue("QuietUninstallString", $"\"{exePath}\" --uninstall --quiet");
                    key.SetValue("URLInfoAbout", "https://github.com/JustNightt/OpenPixel");
                    key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                    key.SetValue("EstimatedSize", 88000, RegistryValueKind.DWord);
                }
            }
            catch { }
        }

        /// <summary>
        /// When a user downloads OpenPixel.exe (e.g. into Downloads or Desktop) and double-clicks it,
        /// seamlessly installs it into %LOCALAPPDATA%\Programs\OpenPixel\OpenPixel.exe, registers Start Menu,
        /// Installed Apps, and Auto-Startup, and launches the installed copy.
        /// Skips automatically when already installed or running from a dev/build directory.
        /// </summary>
        public static bool TryAutoInstallAndRelaunch(string[] args)
        {
            try
            {
                if (args != null && Array.Exists(args, a =>
                    a == "--no-install" || a == "--selftest" || a == "--watchdog" ||
                    a == "--uninstall" || a == "--install" || a == "--installed-launch"))
                    return false;

                string srcExe = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(srcExe) || !File.Exists(srcExe))
                    srcExe = Process.GetCurrentProcess().MainModule?.FileName ?? "";
                if (string.IsNullOrWhiteSpace(srcExe) || !File.Exists(srcExe)) return false;

                string srcDir = Path.GetFullPath(Path.GetDirectoryName(srcExe) ?? "").TrimEnd('\\');
                string dstDir = Path.GetFullPath(DefaultInstallDir).TrimEnd('\\');

                // Already running from the installed location — still clean up any legacy loose DLLs once
                if (string.Equals(srcDir, dstDir, StringComparison.OrdinalIgnoreCase))
                {
                    if (!File.Exists(Path.Combine(dstDir, "OpenPixel.dll")))
                        CleanupLegacyLooseDlls(dstDir);
                    return false;
                }

                // Never relocate when running from a developer build / repo folder
                string lowerDir = srcDir.ToLowerInvariant();
                if (lowerDir.Contains("\\bin\\debug") || lowerDir.Contains("\\bin\\release") ||
                    lowerDir.Contains("\\scratch\\") ||
                    File.Exists(Path.Combine(srcDir, "OpenPixel.csproj")) ||
                    Directory.Exists(Path.Combine(srcDir, ".git")))
                    return false;

                // Only self-install when running as a self-contained single-file EXE (no loose OpenPixel.dll)
                if (File.Exists(Path.Combine(srcDir, "OpenPixel.dll"))) return false;

                string dstExe = Path.Combine(dstDir, "OpenPixel.exe");
                Directory.CreateDirectory(dstDir);

                // Close any older installed instance in %LOCALAPPDATA%\Programs\OpenPixel
                foreach (var p in Process.GetProcessesByName("OpenPixel"))
                {
                    try
                    {
                        if (p.Id == Environment.ProcessId) continue;
                        string pPath = p.MainModule?.FileName ?? "";
                        if (pPath.StartsWith(dstDir, StringComparison.OrdinalIgnoreCase))
                            p.Kill();
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
                System.Threading.Thread.Sleep(350);

                // Copy single self-contained EXE and clean up any leftover loose DLLs from older builds
                bool copied = false;
                for (int attempt = 0; attempt < 6; ++attempt)
                {
                    try
                    {
                        File.Copy(srcExe, dstExe, overwrite: true);
                        copied = true;
                        break;
                    }
                    catch { System.Threading.Thread.Sleep(300); }
                }
                if (!copied || !File.Exists(dstExe)) return false;

                CleanupLegacyLooseDlls(dstDir);

                // Register Start Menu, Settings -> Apps -> Installed Apps, and Auto-Startup pointing to installed copy
                CreateShortcut(StartMenuShortcutPath, dstExe, "", dstDir, "OpenPixel Dynamic Island & Liquid Glass Widgets");
                Directory.CreateDirectory(StartMenuDir);
                CreateShortcut(Path.Combine(StartMenuDir, "OpenPixel.lnk"), dstExe, "", dstDir, "Launch OpenPixel");
                CreateShortcut(Path.Combine(StartMenuDir, "Uninstall OpenPixel.lnk"), dstExe, "--uninstall", dstDir, "Uninstall OpenPixel");

                using (var key = Registry.CurrentUser.CreateSubKey(UninstallRegPath))
                {
                    key?.SetValue("DisplayName", AppName);
                    key?.SetValue("DisplayVersion", AutoUpdater.CurrentVersion);
                    key?.SetValue("Publisher", "JustNightt");
                    key?.SetValue("InstallLocation", dstDir);
                    key?.SetValue("DisplayIcon", dstExe);
                    key?.SetValue("UninstallString", $"\"{dstExe}\" --uninstall");
                    key?.SetValue("QuietUninstallString", $"\"{dstExe}\" --uninstall --quiet");
                    key?.SetValue("URLInfoAbout", "https://github.com/JustNightt/OpenPixel");
                    key?.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    key?.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                    key?.SetValue("EstimatedSize", 88000, RegistryValueKind.DWord);
                }

                using (var runKey = Registry.CurrentUser.CreateSubKey(RunRegPath))
                {
                    runKey?.SetValue("OpenPixel", "\"" + dstExe + "\"");
                }

                Process.Start(new ProcessStartInfo
                {
                    FileName = dstExe,
                    Arguments = "--installed-launch",
                    WorkingDirectory = dstDir,
                    UseShellExecute = true
                });
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void CleanupLegacyLooseDlls(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;
            try
            {
                foreach (string file in Directory.GetFiles(dir))
                {
                    string name = Path.GetFileName(file);
                    if (string.Equals(name, "OpenPixel.exe", StringComparison.OrdinalIgnoreCase)) continue;
                    string ext = Path.GetExtension(name).ToLowerInvariant();
                    if (ext == ".dll" || ext == ".pdb" || ext == ".xml" || ext == ".json" ||
                        string.Equals(name, "createdump.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(file); } catch { }
                    }
                }
                string[] legacyDirs = { "runtimes", "cs", "de", "es", "fr", "it", "ja", "ko", "pl", "pt-BR", "ru", "tr", "zh-Hans", "zh-Hant" };
                foreach (string sub in legacyDirs)
                {
                    string subPath = Path.Combine(dir, sub);
                    if (Directory.Exists(subPath))
                    {
                        try { Directory.Delete(subPath, recursive: true); } catch { }
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// Installs OpenPixel into %LOCALAPPDATA%\Programs\OpenPixel, registers Start Menu + Uninstaller,
        /// and launches the installed copy.
        /// </summary>
        public static int RunInstallToPrograms(bool quiet)
        {
            try
            {
                string srcExe = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(srcExe) || !File.Exists(srcExe))
                    srcExe = Process.GetCurrentProcess().MainModule?.FileName ?? "";
                if (string.IsNullOrEmpty(srcExe) || !File.Exists(srcExe)) return 1;
                string srcDir = Path.GetDirectoryName(srcExe) ?? AppContext.BaseDirectory;
                string dstDir = DefaultInstallDir;
                string dstExe = Path.Combine(dstDir, "OpenPixel.exe");

                if (!string.Equals(Path.GetFullPath(srcDir).TrimEnd('\\'), Path.GetFullPath(dstDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    // Stop any running instance in destination before copying
                    foreach (var p in Process.GetProcessesByName("OpenPixel"))
                    {
                        try { if (p.Id != Environment.ProcessId) p.Kill(); } catch { }
                        finally { p.Dispose(); }
                    }
                    System.Threading.Thread.Sleep(300);

                    Directory.CreateDirectory(dstDir);
                    if (File.Exists(Path.Combine(srcDir, "OpenPixel.dll")))
                    {
                        CopyDirectoryRecursive(srcDir, dstDir);
                    }
                    else
                    {
                        File.Copy(srcExe, dstExe, overwrite: true);
                        CleanupLegacyLooseDlls(dstDir);
                    }
                }

                // Register shortcuts pointing to the installed copy
                CreateShortcut(StartMenuShortcutPath, dstExe, "", dstDir, "OpenPixel Dynamic Island & Liquid Glass Widgets");
                Directory.CreateDirectory(StartMenuDir);
                CreateShortcut(Path.Combine(StartMenuDir, "OpenPixel.lnk"), dstExe, "", dstDir, "Launch OpenPixel");
                CreateShortcut(Path.Combine(StartMenuDir, "Uninstall OpenPixel.lnk"), dstExe, "--uninstall", dstDir, "Uninstall OpenPixel");

                using (var key = Registry.CurrentUser.CreateSubKey(UninstallRegPath))
                {
                    key?.SetValue("DisplayName", AppName);
                    key?.SetValue("DisplayVersion", AutoUpdater.CurrentVersion);
                    key?.SetValue("Publisher", "JustNightt");
                    key?.SetValue("InstallLocation", dstDir);
                    key?.SetValue("DisplayIcon", dstExe);
                    key?.SetValue("UninstallString", $"\"{dstExe}\" --uninstall");
                    key?.SetValue("QuietUninstallString", $"\"{dstExe}\" --uninstall --quiet");
                    key?.SetValue("URLInfoAbout", "https://github.com/JustNightt/OpenPixel");
                    key?.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    key?.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                    key?.SetValue("EstimatedSize", 88000, RegistryValueKind.DWord);
                }

                if (!quiet)
                {
                    MessageBox.Show(
                        $"OpenPixel {AutoUpdater.CurrentVersion} is now installed!\n\n" +
                        "You can open it anytime from your Windows Start Menu by searching \"OpenPixel\", " +
                        "or remove it anytime from Windows Settings → Apps → Installed apps.",
                        "OpenPixel Installed",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }

                Process.Start(new ProcessStartInfo { FileName = dstExe, WorkingDirectory = dstDir, UseShellExecute = true });
                return 0;
            }
            catch (Exception ex)
            {
                if (!quiet) MessageBox.Show("Install failed: " + ex.Message, "OpenPixel Installer", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        /// <summary>
        /// Shows the custom dark OpenPixel Uninstaller UI (or runs quietly with --quiet).
        /// </summary>
        public static int RunCustomUninstaller(bool quiet)
        {
            if (quiet)
            {
                PerformUninstall(deleteUserData: false);
                return 0;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using var dlg = new CustomUninstallerForm();
            Application.Run(dlg);
            return 0;
        }

        internal static void PerformUninstall(bool deleteUserData)
        {
            string currentExe = Process.GetCurrentProcess().MainModule?.FileName ?? "";
            string currentDir = Path.GetDirectoryName(currentExe) ?? AppContext.BaseDirectory;

            // 1. Close all other running OpenPixel instances
            foreach (var p in Process.GetProcessesByName("OpenPixel"))
            {
                try { if (p.Id != Environment.ProcessId) p.Kill(); } catch { }
                finally { p.Dispose(); }
            }

            // 2. Remove Startup registry entry
            try
            {
                using var runKey = Registry.CurrentUser.OpenSubKey(RunRegPath, writable: true);
                runKey?.DeleteValue("OpenPixel", throwOnMissingValue: false);
            }
            catch { }

            // 3. Remove Windows Installed Apps / Uninstall registry entry
            try { Registry.CurrentUser.DeleteSubKeyTree(UninstallRegPath, throwOnMissingSubKey: false); } catch { }
            ShellIntegration.RemoveConverterVerb();

            // 4. Remove Start Menu shortcuts
            try { if (File.Exists(StartMenuShortcutPath)) File.Delete(StartMenuShortcutPath); } catch { }
            try { if (Directory.Exists(StartMenuDir)) Directory.Delete(StartMenuDir, recursive: true); } catch { }

            // 5. Optional: remove saved user data (settings, clipboard, paired devices)
            if (deleteUserData)
            {
                string[] dataDirs =
                {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenPixel"),
                    Path.Combine(currentDir, "OpenPixelData")
                };
                foreach (string d in dataDirs)
                {
                    try { if (Directory.Exists(d)) Directory.Delete(d, recursive: true); } catch { }
                }
            }

            // 6. If installed in %LOCALAPPDATA%\Programs\OpenPixel, schedule self-deletion after exit
            bool isInstalledDir = string.Equals(
                Path.GetFullPath(currentDir).TrimEnd('\\'),
                Path.GetFullPath(DefaultInstallDir).TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase);

            if (isInstalledDir)
            {
                try
                {
                    string script = Path.Combine(Path.GetTempPath(), $"openpixel_uninstall_{Environment.ProcessId}.ps1");
                    string escDir = currentDir.Replace("'", "''");
                    var sb = new StringBuilder();
                    sb.AppendLine("$ErrorActionPreference = 'SilentlyContinue'");
                    sb.AppendLine($"for ($i=0; $i -lt 25; $i++) {{ if (-not (Get-Process -Id {Environment.ProcessId} -ErrorAction SilentlyContinue)) {{ break }}; Start-Sleep -Milliseconds 200 }}");
                    sb.AppendLine($"Remove-Item -Path '{escDir}' -Recurse -Force");
                    sb.AppendLine("Remove-Item -Path $MyInvocation.MyCommand.Path -Force");
                    File.WriteAllText(script, sb.ToString(), Encoding.UTF8);
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "powershell.exe",
                        Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{script}\"",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden
                    });
                }
                catch { }
            }
        }

        private static void CopyDirectoryRecursive(string srcDir, string dstDir)
        {
            Directory.CreateDirectory(dstDir);
            foreach (string file in Directory.GetFiles(srcDir))
            {
                string name = Path.GetFileName(file);
                File.Copy(file, Path.Combine(dstDir, name), overwrite: true);
            }
            foreach (string sub in Directory.GetDirectories(srcDir))
            {
                string name = Path.GetFileName(sub);
                if (name.Equals("OpenPixelData", StringComparison.OrdinalIgnoreCase)) continue;
                CopyDirectoryRecursive(sub, Path.Combine(dstDir, name));
            }
        }

        private static void CreateShortcut(string lnkPath, string targetExe, string args, string workDir, string desc)
        {
            try
            {
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return;
                dynamic shell = Activator.CreateInstance(shellType);
                dynamic sc = shell.CreateShortcut(lnkPath);
                sc.TargetPath = targetExe;
                sc.Arguments = args ?? "";
                sc.WorkingDirectory = workDir;
                sc.Description = desc;
                sc.IconLocation = targetExe + ",0";
                sc.Save();
                Marshal.FinalReleaseComObject(sc);
                Marshal.FinalReleaseComObject(shell);
            }
            catch { }
        }

        private sealed class CustomUninstallerForm : Form
        {
            private readonly CheckBox _chkData;
            private readonly Button _btnUninstall;
            private readonly Label _lblStatus;

            public CustomUninstallerForm()
            {
                Text = "OpenPixel Uninstaller";
                Width = 460;
                Height = 290;
                FormBorderStyle = FormBorderStyle.FixedDialog;
                StartPosition = FormStartPosition.CenterScreen;
                MaximizeBox = false;
                MinimizeBox = false;
                BackColor = Color.FromArgb(14, 15, 20);
                ForeColor = Color.FromArgb(245, 245, 248);

                var lblTitle = new Label
                {
                    Text = $"Uninstall OpenPixel ({AutoUpdater.CurrentVersion})",
                    Left = 26, Top = 24, Width = 400, Height = 30,
                    Font = new Font("Segoe UI", 14.5f, FontStyle.Bold),
                    ForeColor = Color.White
                };
                var lblDesc = new Label
                {
                    Text = "This will stop OpenPixel, remove Start Menu shortcuts, clear Windows Startup & Apps entries, and clean up installed binaries.",
                    Left = 26, Top = 62, Width = 396, Height = 46,
                    Font = new Font("Segoe UI", 9.5f),
                    ForeColor = Color.FromArgb(175, 180, 192)
                };
                _chkData = new CheckBox
                {
                    Text = "Also delete saved settings, clipboard history & paired phone devices",
                    Left = 26, Top = 118, Width = 400, Height = 28,
                    Font = new Font("Segoe UI", 9.2f),
                    ForeColor = Color.FromArgb(215, 220, 230),
                    Checked = false
                };
                _lblStatus = new Label
                {
                    Text = "",
                    Left = 26, Top = 154, Width = 396, Height = 24,
                    Font = new Font("Segoe UI", 9.2f, FontStyle.Bold),
                    ForeColor = Color.FromArgb(88, 224, 160)
                };

                _btnUninstall = new Button
                {
                    Text = "Uninstall OpenPixel",
                    Left = 26, Top = 192, Width = 190, Height = 40,
                    FlatStyle = FlatStyle.Flat,
                    BackColor = Color.FromArgb(212, 56, 56),
                    ForeColor = Color.White,
                    Font = new Font("Segoe UI", 10f, FontStyle.Bold),
                    Cursor = Cursors.Hand
                };
                _btnUninstall.FlatAppearance.BorderSize = 0;
                _btnUninstall.Click += (_, _) =>
                {
                    _btnUninstall.Enabled = false;
                    _lblStatus.Text = "Removing OpenPixel...";
                    PerformUninstall(_chkData.Checked);
                    _lblStatus.Text = "OpenPixel has been uninstalled cleanly.";
                    MessageBox.Show("OpenPixel has been removed from your PC.", "Uninstall Complete", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    Close();
                };

                var btnCancel = new Button
                {
                    Text = "Cancel",
                    Left = 228, Top = 192, Width = 110, Height = 40,
                    FlatStyle = FlatStyle.Flat,
                    BackColor = Color.FromArgb(34, 37, 46),
                    ForeColor = Color.White,
                    Font = new Font("Segoe UI", 9.8f),
                    Cursor = Cursors.Hand
                };
                btnCancel.FlatAppearance.BorderSize = 0;
                btnCancel.Click += (_, _) => Close();

                Controls.AddRange(new Control[] { lblTitle, lblDesc, _chkData, _lblStatus, _btnUninstall, btnCancel });
            }
        }
    }
}
