using Microsoft.Win32;
using Newtonsoft.Json.Linq;
using System;
using System.IO;
using System.Text.RegularExpressions;

namespace RBX_Alt_Manager.Classes
{
    public static class ClientSettingsPatcher
    {
        public static void PatchSettings()
        {
            DirectoryInfo VersionFolder = FindVersionFolder();

            if (VersionFolder == null || !VersionFolder.Exists)
            {
                Program.Logger.Error($"Can't patch ClientAppSettings, Roblox version folder not found (looked: roblox-player protocol handler, roblox\\DefaultIcon registry keys)");
                return;
            }

            DirectoryInfo SettingsFolder = new DirectoryInfo(Path.Combine(VersionFolder.FullName, "ClientSettings"));

            if (!SettingsFolder.Exists) SettingsFolder.Create();

            string CustomFN = AccountManager.General.Exists("CustomClientSettings") ? AccountManager.General.Get<string>("CustomClientSettings") : string.Empty;
            string SettingsFN = Path.Combine(SettingsFolder.FullName, "ClientAppSettings.json");

            if (!string.IsNullOrEmpty(CustomFN) && File.Exists(CustomFN))
                File.Copy(CustomFN, SettingsFN);
            else if (AccountManager.General.Get<bool>("UnlockFPS"))
            {
                if (File.Exists(SettingsFN) && File.ReadAllText(SettingsFN).TryParseJson(out JObject Settings))
                {
                    Settings["DFIntTaskSchedulerTargetFps"] = AccountManager.General.Exists("MaxFPSValue") ? AccountManager.General.Get<int>("MaxFPSValue") : 240;
                    File.WriteAllText(SettingsFN, Settings.ToString(Newtonsoft.Json.Formatting.None));
                }
                else
                    File.WriteAllText(SettingsFN, "{\"DFIntTaskSchedulerTargetFps\":240}");
            }
        }

        // Modern Roblox clients (2023+) no longer ship RobloxPlayerLauncher.exe — the
        // roblox-player protocol handler points straight at RobloxPlayerBeta.exe inside
        // the active version folder, so that is what we use to locate the folder.
        private static DirectoryInfo FindVersionFolder()
        {
            try
            {
                using (RegistryKey Key = Registry.ClassesRoot.OpenSubKey(@"roblox-player\shell\open\command"))
                {
                    if (Key?.GetValue("") is string Command)
                    {
                        // Example: "C:\Users\...\Roblox\Versions\version-abc123\RobloxPlayerBeta.exe" %1
                        Match match = Regex.Match(Command, @"\""([^""]+\\version-[0-9a-zA-Z]+\\RobloxPlayer[^""\s]*\.exe)""", RegexOptions.IgnoreCase);

                        if (match.Success)
                        {
                            string Dir = Path.GetDirectoryName(match.Groups[1].Value);

                            if (Dir != null && Directory.Exists(Dir))
                                return new DirectoryInfo(Dir);
                        }
                    }
                }
            }
            catch (Exception e) { Program.Logger.Error($"Failed to read roblox-player protocol handler: {e.Message}"); }

            // Legacy fallback: roblox\DefaultIcon pointed at an executable inside the version folder.
            try
            {
                object RegistryValue = Registry.ClassesRoot.OpenSubKey(@"roblox\DefaultIcon")?.GetValue("");

                if (RegistryValue is string RobloxPath && File.Exists(RobloxPath))
                {
                    DirectoryInfo Dir = Directory.GetParent(RobloxPath);

                    if (Dir != null && Dir.Exists)
                        return Dir;
                }
            }
            catch (Exception e) { Program.Logger.Error($"Failed to read roblox\\DefaultIcon registry key: {e.Message}"); }

            return null;
        }
    }
}
