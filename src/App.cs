using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

[assembly: AssemblyTitle("虚拟化切换器")]
[assembly: AssemblyProduct("虚拟化切换器")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyDescription("切换当前 Windows 启动项的虚拟机监控程序加载方式")]

namespace VtSwitch
{
    internal class UI
    {
        private readonly IStore store;
        public readonly Window Main;
        private Status current;
        private bool busy;
        private bool writing;
        private bool saved;

        private static Window ReadWindow(string name)
        {
            using (var source = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
                return (Window)XamlReader.Load(source);
        }
        private T Get<T>(string id) where T : class { return (T)Main.FindName(id); }
        private Button Btn(string id) { return Get<Button>(id); }
        private TextBlock Text(string id) { return Get<TextBlock>(id); }
        public UI(IStore backing)
        {
            store = backing;
            Main = ReadWindow("Main.xaml");
            var viewport = Get<Viewbox>("Viewport");
            viewport.MaxHeight = Math.Max(270, SystemParameters.WorkArea.Height - 70);
            viewport.MaxWidth = Math.Max(340, SystemParameters.WorkArea.Width - 36);
            Btn("Refresh").Click += (s, e) => Refresh();
            Btn("Claude").Click += (s, e) => Change(Launch.Auto, false);
            Btn("Game").Click += (s, e) => Change(Launch.Off, false);
            Btn("Restore").Click += (s, e) => {
                if (current != null && current.Original.HasValue) Change(current.Original.Value, true);
            };
            Btn("Guide").Click += (s, e) => Help();
            Btn("NoticeAction").Click += (s, e) => {
                if (current == null) return;
                if (current.Error != null) Tell("无法读取启动设置", current.Error, MessageBoxImage.Warning);
                else if (saved || current.ChangedSinceBoot) OfferRestart();
                else Help();
            };
            Main.Closing += delegate(object sender, CancelEventArgs e) { if (writing) e.Cancel = true; };
        }

        private void Tell(string title, string description, MessageBoxImage icon)
        {
            MessageBox.Show(Main, description, title, MessageBoxButton.OK, icon);
        }

        private void Help()
        {
            string settings = current == null || current.Boot == null ? "暂不可用" : Entry.Label(current.Boot.Policy);
            string original = current != null && current.Original.HasValue ? Entry.Label(current.Original.Value) : "首次修改时保存";
            Tell("使用说明",
                "① 玩三角洲前，保留 BIOS 里的 VT-x / AMD-V，退出沙盒、模拟器和虚拟机。选择「切换到三角洲」并重启。游戏模式会使部分基于虚拟化的保护暂停。\n\n" +
                "② 使用 Claude 沙盒前，选择「切换到 Claude」并重启。关机再开机可能使用快速启动，请用 Windows 的「重启」。\n\n" +
                "③ 本工具只修改当前启动项的 hypervisorlaunchtype。不会更改 BIOS、卸载组件或修改游戏。若重启后监控程序仍在运行，或游戏仍提示 1005，请参考游戏内官方指引。模式名称不代表应用已通过检测。\n\n" +
                "下次启动设置　" + settings + "\n首次修改前　　" + original + "\n\n" +
                "如果启用了设备加密，请先在另一台设备上确认能找到系统盘的 BitLocker 恢复密钥。程序不会读取密钥。",
                MessageBoxImage.Information);
        }

        private void Enable(bool allow)
        {
            busy = !allow;
            Btn("Refresh").IsEnabled = allow;
            bool ok = allow && current != null && current.Boot != null && current.Error == null;
            Btn("Claude").IsEnabled = ok && current.Boot.Policy != Launch.Auto;
            Btn("Game").IsEnabled = ok && current.Boot.Policy != Launch.Off;
            Btn("Restore").IsEnabled = ok && current.Original.HasValue && current.Original.Value != current.Boot.Policy;
            Btn("NoticeAction").IsEnabled = allow;
        }

        public void Display(Status s)
        {
            current = s;
            bool auto = s.Boot != null && s.Boot.Policy == Launch.Auto;
            bool off = s.Boot != null && s.Boot.Policy == Launch.Off;
            Text("Runtime").Text = s.Running == true ? "监控程序正在运行" :
                s.Running == false ? "监控程序未运行" : "运行状态未知";
            Text("RuntimeNote").Text = s.Running == true ? "Windows 正在使用硬件虚拟化" :
                s.Running == false ? "未检测到 Windows 虚拟机监控程序" : "无法读取系统状态，请刷新重试";
            Get<Ellipse>("Light").Fill = new SolidColorBrush(s.Running.HasValue ?
                Color.FromRgb(105,230,199) : Color.FromRgb(249,185,96));
            Text("Next").Text = s.Boot == null ? "读取失败" : auto ? "Claude 模式" : off ? "三角洲模式" :
                s.Boot.Policy == Launch.On ? "强制加载" : "系统默认";
            Text("NextNote").Text = s.Boot == null ? "未能读取当前 Windows 启动项" :
                off ? "不加载 Windows 虚拟机监控程序" :
                auto ? "自动加载 Windows 虚拟机监控程序" : Entry.Label(s.Boot.Policy);
            Text("Firmware").Text = s.FirmwareLabel;
            Text("Drive").Text = s.EncryptionLabel;
            Text("Vbs").Text = s.VbsLabel;
            Btn("Claude").Content = auto ? "已设为 Claude 模式" : "切换到 Claude";
            Btn("Game").Content = off ? "已设为三角洲模式" : "切换到三角洲";
            Btn("Restore").ToolTip = !s.Original.HasValue ? "首次修改时将保存原始设置" :
                "恢复至首次修改前的值  " + Entry.Label(s.Original.Value);
            var notice = Get<Border>("Notice");
            notice.Visibility = Visibility.Visible;
            if (s.Error != null)
            {
                Text("NoticeText").Text = "未能核实启动设置，切换按钮已停用。";
                Btn("NoticeAction").Content = "查看详情";
            }
            else if (saved || s.ChangedSinceBoot)
            {
                Text("NoticeText").Text = "启动设置已更改。请保存工作，重启后再检查运行状态。";
                Btn("NoticeAction").Content = "重启电脑…";
            }
            else if (s.Firmware == false && s.Running == false)
            {
                Text("NoticeText").Text = "未检测到固件虚拟化。请检查 BIOS 中的 VT-x 或 AMD-V。";
                Btn("NoticeAction").Content = "查看说明";
            }
            else if ((off && s.Running == true) || (auto && s.Running == false))
            {
                Text("NoticeText").Text = "实际运行状态与启动设置不同。若已重启，请检查系统配置。";
                Btn("NoticeAction").Content = "查看说明";
            }
            else notice.Visibility = Visibility.Collapsed;
            Enable(true);
        }

        public async void Refresh()
        {
            if (busy) return;
            Enable(false);
            Btn("Refresh").Opacity = 0.55;
            try
            {
                Status s = await Task.Run(() => Status.Read(store));
                if (saved && current != null && current.Boot != null && !current.Boot.Same(s.Boot)) saved = false;
                Display(s);
            }
            catch (Exception e) { Display(new Status { Error = e.Message }); }
            finally { Btn("Refresh").Opacity = 1; }
        }

        internal Window Confirmation(Launch target, bool restore, bool? protection)
        {
            var w = ReadWindow("Confirm.xaml");
            w.Owner = Main;
            ((TextBlock)w.FindName("TitleText")).Text = restore ? "恢复首次修改前的设置？" :
                target == Launch.Off ? "切换到三角洲模式？" : "切换到 Claude 模式？";
            ((TextBlock)w.FindName("Change")).Text = Entry.Label(current.Boot.Policy) + "    →    " + Entry.Label(target);
            ((TextBlock)w.FindName("Impact")).Text =
                target == Launch.Off ? "Windows 将不加载虚拟机监控程序。Claude 沙盒、WSL 2 等将不可用，依赖虚拟化的安全保护（如内存完整性）可能暂停。游戏能否启动仍取决于官方检测。" :
                target == Launch.Unset ? "将移除手动指定的加载选项，交由 Windows 决定是否加载。沙盒和依赖虚拟化的防护能否运行取决于系统配置。" :
                "Windows 将允许虚拟机监控程序启动。Claude 沙盒可使用系统虚拟化功能，部分游戏可能提示虚拟化资源被占用。";
            Button ok = (Button)w.FindName("OK");
            Button cancel = (Button)w.FindName("Cancel");
            ok.Style = cancel.Style = (Style)Main.Resources["Base"];
            cancel.Focusable = true;
            w.Loaded += (sender, args) => cancel.Focus();
            CheckBox check = (CheckBox)w.FindName("KeyReady");
            if (protection == false)
                ((Border)w.FindName("Caution")).Visibility = Visibility.Collapsed;
            else
            {
                ((TextBlock)w.FindName("Warning")).Text =
                    (protection == true ? "系统盘加密保护已开启。" : "未能确认系统盘加密状态。") +
                    "更改启动设置可能要求输入 BitLocker 恢复密钥。请确保重启时能在其他设备上找到它。";
                check.Content = protection == true ? "我已确认能取回恢复密钥" : "我已确认系统盘未加密，或能取回恢复密钥";
                ok.IsEnabled = false;
                check.Checked += (s, e) => ok.IsEnabled = true;
                check.Unchecked += (s, e) => ok.IsEnabled = false;
            }
            ok.Click += (s, e) => { if (protection == false || check.IsChecked == true) w.DialogResult = true; };
            return w;
        }

        private async void Change(Launch target, bool restore)
        {
            if (busy || current == null || current.Boot == null || current.Error != null) return;
            Entry before = current.Boot;
            if (before.Policy == target) return;
            Enable(false);
            bool attempted = false;
            try
            {
                bool? protection = await Task.Run(() => Status.VolumeProtection());
                if (!Main.IsVisible || Confirmation(target, restore, protection).ShowDialog() != true) return;
                writing = true;
                attempted = true;
                await Task.Run(() => Switcher.Apply(store, before, target));
                current.Boot = new Entry(before.Id, target);
                if (!current.Original.HasValue) current.Original = before.Policy;
                current.Protected = protection;
                saved = !String.Equals(current.BootOption, target.ToString(), StringComparison.OrdinalIgnoreCase);
                Display(current);
                if (saved) OfferRestart();
                else Tell("已保存并核实", "已恢复到本次启动时的设置，无需为此次修改重启。", MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                Tell("切换未能确认", ex.Message, MessageBoxImage.Warning);
            }
            finally
            {
                writing = false;
                Enable(true);
                if (attempted && Main.IsVisible) Refresh();
            }
        }

        private void OfferRestart()
        {
            if (MessageBox.Show(Main,
                "下次启动将使用「" + Text("Next").Text + "」。\n\n请先保存所有工作并关闭程序。现在重启电脑吗？\n选择「否」可稍后手动重启。",
                "确认重启", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            try
            {
                if (!current.Boot.Same(store.Read())) throw new InvalidOperationException("启动项有变化，请刷新并重新确认。");
                var info = new ProcessStartInfo(System.IO.Path.Combine(Environment.SystemDirectory, "shutdown.exe"), "/r /t 0");
                info.UseShellExecute = false;
                info.CreateNoWindow = true;
                info.WorkingDirectory = Environment.SystemDirectory;
                using (Process p = Process.Start(info))
                {
                    if (p.WaitForExit(4000) && p.ExitCode != 0)
                        throw new IOException("系统未接受重启请求。请使用 Windows 开始菜单手动重启。");
                }
            }
            catch (Exception ex) { Tell("无法重启", ex.Message, MessageBoxImage.Warning); }
        }
    }

    internal static class Program
    {
        [STAThread]
        public static void Main()
        {
            if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
            {
                MessageBox.Show("请以管理员身份运行，才能读取当前 Windows 启动项。", "虚拟化切换器");
                return;
            }
            bool unique;
            using (var mutex = new Mutex(true, @"Local\LocalVtSwitch_UI_v1", out unique))
            {
                if (!unique) { MessageBox.Show("切换器已在运行，请查看任务栏。", "虚拟化切换器"); return; }
                try
                {
                    var app = new Application();
                    var ui = new UI(new WindowsStore());
                    ui.Main.Loaded += (s, e) => ui.Refresh();
                    app.Run(ui.Main);
                }
                catch (Exception ex)
                {
                    MessageBox.Show("请重新打开并检查启动配置。\n" + ex.Message, "虚拟化切换器", MessageBoxButton.OK, MessageBoxImage.Error);
                }
                finally { mutex.ReleaseMutex(); }
            }
        }
    }
}
