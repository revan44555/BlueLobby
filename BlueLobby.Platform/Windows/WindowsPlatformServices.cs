using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace BlueLobby.Platform.Windows
{
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public sealed class WindowsPlatformServices : IPlatformServices
    {
        private sealed class WindowsPaths : IPlatformPaths
        {
            public string RoamingDataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BlueLobby");
            public string LocalDataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BlueLobby");

            public IReadOnlyList<string> GetGameSearchRoots()
            {
                var roots = new List<string>();
                string? programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                string? programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
                if (!string.IsNullOrWhiteSpace(programFiles)) roots.Add(programFiles);
                if (!string.IsNullOrWhiteSpace(programFilesX86)) roots.Add(programFilesX86);
                return roots;
            }

            public IReadOnlyList<string> GetSteamRoots()
            {
                var roots = new List<string>();
                string? programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                string? programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
                AddSteamRoot(roots, ReadRegistrySteamPath(Registry.CurrentUser, @"Software\Valve\Steam"));
                AddSteamRoot(roots, ReadRegistrySteamPath(Registry.LocalMachine, @"SOFTWARE\Valve\Steam"));
                AddSteamRoot(roots, ReadRegistrySteamPath(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam"));
                AddSteamRoot(roots, Path.Combine(programFiles ?? string.Empty, "Steam"));
                AddSteamRoot(roots, Path.Combine(programFilesX86 ?? string.Empty, "Steam"));
                return roots;
            }

            private static string? ReadRegistrySteamPath(RegistryKey hive, string subKey)
            {
                try
                {
                    using RegistryKey? key = hive.OpenSubKey(subKey);
                    if (key == null) return null;
                    // HKCU kayıt olarak SteamPath tutar; HKLM altında değer adı InstallPath'tir.
                    return (key.GetValue("SteamPath") ?? key.GetValue("InstallPath")) as string;
                }
                catch
                {
                    return null;
                }
            }

            private static void AddSteamRoot(List<string> roots, string? path)
            {
                if (string.IsNullOrWhiteSpace(path)) return;
                try
                {
                    string full = Path.GetFullPath(path);
                    bool alreadyPresent = false;
                    foreach (string existing in roots)
                    {
                        if (string.Equals(existing, full, StringComparison.OrdinalIgnoreCase))
                        {
                            alreadyPresent = true;
                            break;
                        }
                    }

                    if (Directory.Exists(full) && !alreadyPresent)
                    {
                        roots.Add(full);
                    }
                }
                catch { }
            }
        }

        private static readonly string[] VpnInterfaceKeywords = { "radmin", "tailscale", "zerotier", "hamachi", "wireguard", "netbird" };

        private readonly WindowsPaths _paths = new();

        public bool SupportsFirewall => true;
        public string VpnDownloadUrl => "https://www.radmin-vpn.com/";

        public bool IsElevated
        {
            get
            {
                try
                {
                    using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                    var principal = new System.Security.Principal.WindowsPrincipal(identity);
                    return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
                }
                catch
                {
                    return false;
                }
            }
        }

        public Task<bool> IsGameRunningAsync(string exePath)
        {
            string name = Path.GetFileNameWithoutExtension(exePath);
            string expected = Path.GetFullPath(exePath);
            bool matchingProcessCouldNotBeInspected = false;

            foreach (Process process in Process.GetProcessesByName(name))
            {
                try
                {
                    string? actual = process.MainModule?.FileName;
                    if (string.IsNullOrWhiteSpace(actual))
                    {
                        // A matching process with an inaccessible image path must be treated
                        // as running; otherwise a permission boundary could permit live patching.
                        matchingProcessCouldNotBeInspected = true;
                        continue;
                    }

                    if (string.Equals(Path.GetFullPath(actual), expected, StringComparison.OrdinalIgnoreCase))
                        return Task.FromResult(true);
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    matchingProcessCouldNotBeInspected = true;
                }
                catch (InvalidOperationException)
                {
                    // The process may have exited between enumeration and inspection.
                }
                catch
                {
                    // Any other inspection failure is conservative: do not patch a potentially live game.
                    matchingProcessCouldNotBeInspected = true;
                }
                finally
                {
                    process.Dispose();
                }
            }

            return Task.FromResult(matchingProcessCouldNotBeInspected);
        }

        public IPlatformPaths Paths => _paths;

        public async Task<bool> EnsureFirewallRuleAsync(string exePath, string ruleName)
        {
            if (string.IsNullOrWhiteSpace(ruleName)) return false;
            ProcessResult add = await RunNetshAsync("advfirewall", "firewall", "add", "rule", $"name=\"{ruleName}\"", "dir=in", "action=allow", $"program=\"{exePath}\"", "enable=yes");
            return add.ExitCode == 0;
        }

        public async Task<bool> RemoveFirewallRuleAsync(string ruleName)
        {
            if (string.IsNullOrWhiteSpace(ruleName)) return true;

            ProcessResult show = await RunNetshAsync("advfirewall", "firewall", "show", "rule", $"name=\"{ruleName}\"");
            if (show.ExitCode != 0) return true;

            ProcessResult delete = await RunNetshAsync("advfirewall", "firewall", "delete", "rule", $"name=\"{ruleName}\"");
            return delete.ExitCode == 0;
        }

        private static async Task<ProcessResult> RunNetshAsync(params string[] arguments)
        {
            var psi = new ProcessStartInfo("netsh")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            foreach (string argument in arguments)
                psi.ArgumentList.Add(argument);

            using var process = Process.Start(psi) ?? throw new InvalidOperationException("netsh başlatılamadı.");
            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = process.StandardError.ReadToEndAsync();

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                await process.WaitForExitAsync();
                throw new TimeoutException("Windows Firewall işlemi 20 saniye içinde tamamlanmadı; netsh işlemi durduruldu.");
            }

            string stdout = await stdoutTask;
            string stderr = await stderrTask;
            return new ProcessResult(process.ExitCode, stdout + stderr);
        }

        public Task LaunchGameAsync(string exePath, string gameDir, int? steamAppId = null)
        {
            try
            {
                // Oyunu mümkünse explorer üzerinden normal kullanıcı bağlamında aç.
                Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{exePath}\"", UseShellExecute = true });
            }
            catch
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = exePath,
                    WorkingDirectory = Path.GetDirectoryName(exePath) ?? gameDir,
                    UseShellExecute = true
                });
            }

            return Task.CompletedTask;
        }

        public Task<bool> IsVpnActiveAsync()
        {
            bool processFound = Process.GetProcessesByName("RvService").Length > 0 ||
                                Process.GetProcessesByName("RvServices").Length > 0 ||
                                Process.GetProcessesByName("Radmin_VPN").Length > 0 ||
                                Process.GetProcessesByName("Radmin VPN").Length > 0;
            return Task.FromResult(processFound || !string.IsNullOrWhiteSpace(GetVpnIpv4()));
        }

        public string? GetVpnIpv4()
        {
            foreach ((string ipv4, string interfaceText) in EnumerateVpnIpv4())
                if (IsSupportedVpnIpv4(ipv4, interfaceText)) return ipv4;
            return null;
        }

        public IReadOnlyList<string> GetVpnInterfaceNames()
        {
            var names = new List<string>();
            foreach (NetworkInterface nic in SafeGetInterfaces())
                if (IsVpnInterface(nic)) names.Add(nic.Name);
            return names;
        }

        private static IEnumerable<(string Ipv4, string InterfaceText)> EnumerateVpnIpv4()
        {
            foreach (NetworkInterface nic in SafeGetInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || !IsVpnInterface(nic)) continue;
                string text = $"{nic.Name} {nic.Description}".ToLowerInvariant();
                foreach (UnicastIPAddressInformation ip in nic.GetIPProperties().UnicastAddresses)
                    if (ip.Address.AddressFamily == AddressFamily.InterNetwork) yield return (ip.Address.ToString(), text);
            }
        }

        private static NetworkInterface[] SafeGetInterfaces()
        {
            try { return NetworkInterface.GetAllNetworkInterfaces(); } catch { return Array.Empty<NetworkInterface>(); }
        }

        private static bool IsVpnInterface(NetworkInterface nic)
        {
            string text = $"{nic.Name} {nic.Description}".ToLowerInvariant();
            foreach (string keyword in VpnInterfaceKeywords)
                if (text.Contains(keyword, StringComparison.Ordinal)) return true;
            return nic.Name.StartsWith("wg", StringComparison.OrdinalIgnoreCase) ||
                   nic.Name.StartsWith("wt", StringComparison.OrdinalIgnoreCase) ||
                   nic.Name.StartsWith("zt", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSupportedVpnIpv4(string ipv4, string interfaceText)
        {
            if (!IPAddress.TryParse(ipv4, out IPAddress? address) || address.AddressFamily != AddressFamily.InterNetwork) return false;
            byte[] b=address.GetAddressBytes();
            bool tailscale=b[0]==100 && b[1]>=64 && b[1]<=127;
            bool privateRange=b[0]==10 || (b[0]==172 && b[1]>=16 && b[1]<=31) || (b[0]==192 && b[1]==168);
            if(interfaceText.Contains("radmin",StringComparison.Ordinal)) return b[0]==26;
            if(interfaceText.Contains("tailscale",StringComparison.Ordinal)) return tailscale;
            if (interfaceText.Contains("zerotier", StringComparison.Ordinal) ||
                interfaceText.StartsWith("zt", StringComparison.Ordinal))
                return b[0] == 10;
            if(interfaceText.Contains("hamachi",StringComparison.Ordinal)) return b[0]==25;
            if (interfaceText.Contains("wireguard", StringComparison.Ordinal) ||
                interfaceText.Contains("netbird", StringComparison.Ordinal) ||
                interfaceText.StartsWith("wg", StringComparison.Ordinal) ||
                interfaceText.StartsWith("wt", StringComparison.Ordinal))
                return privateRange || tailscale;
            return false;
        }

        private sealed record ProcessResult(int ExitCode, string Output);
    }
}
