using System;
using Microsoft.Win32;

namespace OpenPixel.Services
{
    // Windows only shows a verb carrying an "Extended" value when the user holds
    // Shift while opening the context menu. The verb lives under HKCU, so it needs
    // no administrator rights and is removed by OpenPixel's own uninstaller.
    public static class ShellIntegration
    {
        private const string VerbPath = @"Software\Classes\*\shell\OpenPixel.Convert";

        public static string ExecutablePath
        {
            get
            {
                try
                {
                    string path = Environment.ProcessPath;
                    if (!string.IsNullOrWhiteSpace(path)) return path;
                }
                catch { }
                return System.Windows.Forms.Application.ExecutablePath;
            }
        }

        public static string BuildCommand(string executable)
        {
            string exe = string.IsNullOrWhiteSpace(executable) ? ExecutablePath : executable;
            return "\"" + exe + "\" --convert \"%1\"";
        }

        public static bool EnsureConverterVerb()
        {
            try
            {
                string exe = ExecutablePath;
                if (string.IsNullOrWhiteSpace(exe)) return false;
                using RegistryKey key = Registry.CurrentUser.CreateSubKey(VerbPath);
                if (key == null) return false;
                key.SetValue(null, "Convert with OpenPixel", RegistryValueKind.String);
                key.SetValue("Icon", "\"" + exe + "\"", RegistryValueKind.String);
                // Presence alone (even an empty value) makes this a Shift-only verb.
                key.SetValue("Extended", "", RegistryValueKind.String);
                using RegistryKey command = key.CreateSubKey("command");
                if (command == null) return false;
                command.SetValue(null, BuildCommand(exe), RegistryValueKind.String);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool RemoveConverterVerb()
        {
            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(VerbPath, throwOnMissingSubKey: false);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
