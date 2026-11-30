using System.Reflection;

// Without these attributes Windows shows a fallback string (looked like random
// letters/numbers) in Task Manager, the file properties sheet and the tray.
// AssemblyTitle doubles as the FileDescription Task Manager displays.
[assembly: AssemblyTitle("OpenPixel")]
[assembly: AssemblyDescription("OpenPixel - Dynamic Island for Windows 10 and 11")]
[assembly: AssemblyProduct("OpenPixel")]
[assembly: AssemblyCompany("OpenPixel")]
[assembly: AssemblyCopyright("Copyright (c) 2026 OpenPixel")]
[assembly: AssemblyTrademark("OpenPixel")]
// The number comes from version.txt at build time (OpenPixel.Core.AppVersion).
[assembly: AssemblyVersion(OpenPixel.Core.AppVersion.Value)]
[assembly: AssemblyFileVersion(OpenPixel.Core.AppVersion.Value)]
[assembly: AssemblyInformationalVersion(OpenPixel.Core.AppVersion.Value)]
