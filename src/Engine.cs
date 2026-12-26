using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Management;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace VtSwitch
{
    internal enum Launch { Unset, Auto, Off, On }

    internal sealed class Entry
    {
        public readonly Guid Id;
        public readonly Launch Policy;
        public Entry(Guid id, Launch policy) { Id = id; Policy = policy; }

        public bool Same(Entry other)
        {
            return other != null && other.Id == Id && other.Policy == Policy;
        }

        // /enum {current} /v returns a single loader with a GUID on its first data line.
        // The labels other than hypervisorlaunchtype depend on the OS display language.
        public static Entry Parse(string text)
        {
            string[] lines = text.Split(new char[] {'\r', '\n'}, StringSplitOptions.RemoveEmptyEntries);
            bool header = false;
            Guid id = Guid.Empty;
            Launch? value = null;
            bool loader = false;
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                if (Regex.IsMatch(line, @"^-{3,}$"))
                {
                    if (header) throw new InvalidDataException("返回了多个启动项，已停止操作。");
                    header = true;
                    continue;
                }
                if (!header) continue;
                if (id == Guid.Empty)
                {
                    Match m = Regex.Match(line, @"^[^\s{}]+\s+(\{[0-9a-fA-F-]{36}\})$");
                    if (!m.Success || !Guid.TryParseExact(m.Groups[1].Value, "B", out id) || id == Guid.Empty)
                        throw new InvalidDataException("无法确认当前启动项的标识符。");
                    continue;
                }
                if (Regex.IsMatch(line, @"\\winload\.(efi|exe)$", RegexOptions.IgnoreCase))
                    loader = true;
                if (!line.StartsWith("hypervisorlaunchtype", StringComparison.OrdinalIgnoreCase)) continue;
                Match mode = Regex.Match(line, @"^hypervisorlaunchtype\s+(auto|off|on)$", RegexOptions.IgnoreCase);
                if (!mode.Success || value.HasValue)
                    throw new InvalidDataException("无法识别 hypervisorlaunchtype 的值。");
                value = (Launch)Enum.Parse(typeof(Launch), mode.Groups[1].Value, true);
            }
            if (id == Guid.Empty || !loader)
                throw new InvalidDataException("没有找到当前 Windows 启动加载器。");
            return new Entry(id, value ?? Launch.Unset);
        }

        public static string Command(Launch target)
        {
            switch (target)
            {
                case Launch.Auto: return "/set {current} hypervisorlaunchtype Auto";
                case Launch.Off: return "/set {current} hypervisorlaunchtype Off";
                case Launch.On: return "/set {current} hypervisorlaunchtype On";
                case Launch.Unset: return "/deletevalue {current} hypervisorlaunchtype";
                default: throw new InvalidOperationException("启动选项不合法。");
            }
        }

        public static string Label(Launch mode)
        {
            switch (mode)
            {
                case Launch.Auto: return "自动加载 (Auto)";
                case Launch.Off: return "关闭加载 (Off)";
                case Launch.On: return "开启加载 (On)";
                default: return "系统默认（未指定）";
            }
        }
    }

    internal interface IStore
    {
        Entry Read();
        void Write(Launch target);
        Launch? Original(Guid id);
        void Remember(Entry entry);
    }

    internal sealed class WindowsStore : IStore
    {
        private const string BackupKey = @"SOFTWARE\LocalVtSwitch\Original";
        private static string Run(string arguments)
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "bcdedit.exe"), arguments);
            info.UseShellExecute = false;
            info.WorkingDirectory = Environment.SystemDirectory;
            info.RedirectStandardOutput = info.RedirectStandardError = info.CreateNoWindow = true;
            info.StandardOutputEncoding = info.StandardErrorEncoding =
                Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
            using (Process p = Process.Start(info))
            {
                var output = p.StandardOutput.ReadToEndAsync();
                var error = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(15000))
                {
                    try { p.Kill(); } catch { }
                    throw new IOException("BCDEdit 超时。请刷新，确认设置后再重启。");
                }
                string stdout = output.Result;
                string stderr = error.Result;
                if (p.ExitCode != 0)
                    throw new IOException("BCDEdit 无法完成操作。\n" + (stderr + "\n" + stdout).Trim());
                return stdout;
            }
        }

        public Entry Read()
        {
            return Entry.Parse(Run("/enum {current} /v"));
        }

        public void Write(Launch target) { Run(Entry.Command(target)); }

        public Launch? Original(Guid id)
        {
            using (var key = Registry.LocalMachine.OpenSubKey(BackupKey))
            {
                if (key == null) return null;
                object stored = key.GetValue(id.ToString("B"));
                if (stored == null) return null;
                foreach (Launch item in Enum.GetValues(typeof(Launch)))
                    if (item.ToString().Equals(stored as string, StringComparison.Ordinal)) return item;
                throw new IOException("原始设置记录损坏，已停止操作。");
            }
        }

        public void Remember(Entry entry)
        {
            if (Original(entry.Id).HasValue) return;
            using (var key = Registry.LocalMachine.CreateSubKey(BackupKey))
                key.SetValue(entry.Id.ToString("B"), entry.Policy.ToString(), RegistryValueKind.String);
            if (Original(entry.Id) != entry.Policy)
                throw new IOException("无法验证原始设置记录，已停止操作。");
        }
    }

    internal static class Switcher
    {
        // The UI confirms one specific change. Do not apply it to a different entry or stale state.
        public static void Apply(IStore store, Entry before, Launch target)
        {
            if (before == null || !before.Same(store.Read()))
                throw new InvalidOperationException("启动配置已变化，请刷新后重新选择。");
            if (target == before.Policy) return;
            store.Remember(before);
            if (!before.Same(store.Read()))
                throw new InvalidOperationException("启动配置已变化，请刷新后重新选择。");
            store.Write(target);
            Entry after;
            try { after = store.Read(); }
            catch (Exception ex)
            {
                throw new IOException("已执行写入，但未能核实结果。请先刷新检查，再决定是否重启。\n" + ex.Message);
            }
            if (after.Id != before.Id || after.Policy != target)
                throw new IOException("写入后的设置与预期不符。请先刷新并检查启动项，暂勿重启。");
        }
    }

    internal sealed class Status
    {
        public bool? Running, Firmware, Protected;
        public int? Vbs;
        public Entry Boot;
        public Launch? Original;
        public string Error;
        public string BootOption;

        private static object Wmi(string space, string query, string field)
        {
            try
            {
                var opts = new EnumerationOptions { Timeout = TimeSpan.FromSeconds(5) };
                using (var searcher = new ManagementObjectSearcher(space, query, opts))
                using (var result = searcher.Get())
                    foreach (ManagementObject row in result)
                        using (row) return row[field];
            }
            catch (Exception) { }
            return null;
        }

        internal static bool? VolumeProtection()
        {
            try
            {
                string drive = Path.GetPathRoot(Environment.SystemDirectory).Substring(0, 2);
                string query = "SELECT * FROM Win32_EncryptableVolume WHERE DriveLetter='" + drive + "'";
                var scope = new ManagementScope(@"\\.\root\CIMV2\Security\MicrosoftVolumeEncryption");
                scope.Options.Authentication = AuthenticationLevel.PacketPrivacy;
                using (var searcher = new ManagementObjectSearcher(scope, new ObjectQuery(query),
                          new EnumerationOptions { Timeout = TimeSpan.FromSeconds(6) }))
                using (var result = searcher.Get())
                    foreach (ManagementObject volume in result)
                        using (volume)
                        using (var values = volume.InvokeMethod("GetProtectionStatus", null, null))
                        {
                            if (Convert.ToUInt32(values["ReturnValue"]) != 0 || values["ProtectionStatus"] == null)
                                return null;
                            uint code = Convert.ToUInt32(values["ProtectionStatus"]);
                            if (code == 0 || code == 1) return code == 1;
                        }
            }
            catch (Exception) { }
            return null;
        }

        internal static Status Read(IStore store)
        {
            var s = new Status();
            try
            {
                s.Boot = store.Read();
                s.Original = store.Original(s.Boot.Id);
            }
            catch (Exception e) { s.Error = e.Message; }
            try
            {
                string opts = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control",
                    "SystemStartOptions", "") as string;
                Match hit = Regex.Match(opts ?? "", @"\bHYPERVISORLAUNCHTYPE=(AUTO|OFF|ON)\b", RegexOptions.IgnoreCase);
                if (hit.Success) s.BootOption = hit.Groups[1].Value.ToUpperInvariant();
            }
            catch { }
            s.Running = Wmi(@"root\CIMV2", "SELECT HypervisorPresent FROM Win32_ComputerSystem", "HypervisorPresent") as bool?;
            s.Firmware = Wmi(@"root\CIMV2", "SELECT VirtualizationFirmwareEnabled FROM Win32_Processor", "VirtualizationFirmwareEnabled") as bool?;
            object v = Wmi(@"root\Microsoft\Windows\DeviceGuard",
                "SELECT VirtualizationBasedSecurityStatus FROM Win32_DeviceGuard", "VirtualizationBasedSecurityStatus");
            if (v != null) s.Vbs = Convert.ToInt32(v);
            s.Protected = VolumeProtection();
            return s;
        }

        public bool ChangedSinceBoot
        {
            get
            {
                if (Boot == null) return false;
                if (BootOption != null)
                    return Boot.Policy != Launch.Unset && !BootOption.Equals(Boot.Policy.ToString(), StringComparison.OrdinalIgnoreCase);
                return Boot.Policy == Launch.Off && Running == true;
            }
        }
        public string EncryptionLabel
        {
            get { return Protected == true ? "保护已开启" : Protected == false ? "保护未开启" : "状态未知"; }
        }
        public string VbsLabel
        {
            get { return Vbs == 2 ? "正在运行" : Vbs == 1 ? "已配置，未运行" : Vbs == 0 ? "未启用" : "状态未知"; }
        }
        public string FirmwareLabel
        {
            get
            {
                // The hypervisor can hide hardware flags from Win32_Processor.
                if (Running == true || Firmware == true) return "已启用";
                return Firmware == false && Running == false ? "未检测到" : "状态未知";
            }
        }
    }
}
