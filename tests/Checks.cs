using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VtSwitch
{
    internal sealed class FakeStore : IStore
    {
        internal Entry State;
        internal Launch? Saved;
        internal int Writes;
        internal bool Corrupt, Fail, BlockBackup;
        internal FakeStore(Launch initial) { State = new Entry(Guid.NewGuid(), initial); }
        public Entry Read() { return State; }
        public void Write(Launch target)
        {
            if (Fail) throw new IOException("write denied");
            Writes++;
            if (!Corrupt) State = new Entry(State.Id, target);
        }
        public Launch? Original(Guid id) { return Saved; }
        public void Remember(Entry before)
        {
            if (BlockBackup) throw new IOException("backup denied");
            if (Saved == null) Saved = before.Policy;
        }
    }

    // Only read-only OS queries are used. All writes and UI actions use an in-memory store.
    internal static class Tests
    {
        static int count;
        static void Check(bool ok, string name)
        {
            if (!ok) throw new Exception("FAILED: " + name);
            count++;
            Console.WriteLine("PASS " + name);
        }

        static void Expect<T>(Action action, string name) where T : Exception
        {
            try { action(); }
            catch (T) { Check(true, name); return; }
            throw new Exception("Expected failure: " + name);
        }

        static void Core()
        {
            string id = "{2ab19d29-ccbc-4821-94c0-662422be303e}";
            string en = "\r\nWindows Boot Loader\r\n-------------------\r\nidentifier      " + id +
                "\r\ndevice        partition=C:\r\npath           \\Windows\\system32\\winload.efi\r\n";
            string cn = "Windows 启动加载器\n-------------------\n标识符       " + id +
                "\n路径    \\Windows\\system32\\winload.exe\n";
            Check(Entry.Parse(en).Policy == Launch.Unset, "default with no explicit override");
            Check(Entry.Parse(en + "hypervisorlaunchtype    Auto\r\n").Policy == Launch.Auto, "explicit Auto");
            Check(Entry.Parse(cn + " hypervisorlaunchtype       Off\n").Policy == Launch.Off, "Chinese locale and Off");
            Check(Entry.Parse(cn + "hypervisorlaunchtype   On").Policy == Launch.On, "On");
            Check(Entry.Parse(cn).Id == new Guid(id), "correct current GUID");
            Expect<InvalidDataException>(() => Entry.Parse("Access is denied."), "incomplete output");
            Expect<InvalidDataException>(() => Entry.Parse(cn + en), "multiple entries rejected");
            Expect<InvalidDataException>(() => Entry.Parse(en + "hypervisorlaunchtype      bad"), "unknown setting rejected");
            Expect<InvalidDataException>(() => Entry.Parse(en + "hypervisorlaunchtype Auto\nhypervisorlaunchtype Off"), "ambiguous setting rejected");
            Expect<InvalidDataException>(() => Entry.Parse(cn.Replace("winload.exe","bootmgfw.efi")), "not an OS loader");
            Check(Entry.Command(Launch.Off) == "/set {current} hypervisorlaunchtype Off", "game command");
            Check(Entry.Command(Launch.Auto) == "/set {current} hypervisorlaunchtype Auto", "sandbox command");
            Check(Entry.Command(Launch.Unset) == "/deletevalue {current} hypervisorlaunchtype", "restore missing option");
            Expect<InvalidOperationException>(() => Entry.Command((Launch)99), "invalid enum");
            foreach (Launch start in Enum.GetValues(typeof(Launch)))
            {
                var f = new FakeStore(start);
                Switcher.Apply(f, f.State, start);
                Check(f.Writes == 0 && f.Saved == null, "no-op from " + start);
                Switcher.Apply(f, f.State, Launch.Off);
                Switcher.Apply(f, f.State, Launch.Auto);
                Check(f.Saved == start && f.State.Policy == Launch.Auto, "keep first backup from " + start);
                Switcher.Apply(f, f.State, f.Saved.Value);
                Check(f.State.Policy == start, "restore " + start);
            }
            var fake = new FakeStore(Launch.Auto);
            Expect<InvalidOperationException>(() => Switcher.Apply(fake, new Entry(Guid.NewGuid(), Launch.Auto), Launch.Off), "do not touch a different entry");
            Expect<InvalidOperationException>(() => Switcher.Apply(fake, new Entry(fake.State.Id, Launch.Off), Launch.Auto), "prevent stale writes");
            fake.BlockBackup = true;
            Expect<IOException>(() => Switcher.Apply(fake, fake.State, Launch.Off), "backup failure blocks writes");
            fake.BlockBackup = false;
            fake.Fail = true;
            Expect<IOException>(() => Switcher.Apply(fake, fake.State, Launch.Off), "write error");
            Check(fake.Writes == 0 && fake.Saved == Launch.Auto, "failure preserved original policy");
            fake.Fail = false;
            fake.Corrupt = true;
            Expect<IOException>(() => Switcher.Apply(fake, fake.State, Launch.Off), "verify read-back after change");
        }

        static void Render(Window w, string file)
        {
            FrameworkElement root = (FrameworkElement)w.FindName("Root");
            root.Measure(new Size(Double.PositiveInfinity,Double.PositiveInfinity));
            root.Arrange(new Rect(root.DesiredSize));
            root.UpdateLayout();
            int width = (int)Math.Ceiling(root.ActualWidth), height = (int)Math.Ceiling(root.ActualHeight);
            var image = new RenderTargetBitmap(width, height, 96,96,PixelFormats.Pbgra32);
            image.Render(root);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            using (var stream = File.Create("tests\\" + file + ".png")) png.Save(stream);
            Console.WriteLine("Preview " + file + ": " + width + " x " + height);
        }

        static void Windows()
        {
            var app = new Application();
            var fake = new FakeStore(Launch.Auto);
            var ui = new UI(fake);
            new WindowInteropHelper(ui.Main).EnsureHandle();
            var initial = new Status { Boot = fake.State, BootOption = "AUTO", Running = true,
                Vbs = 2, Firmware = false, Protected = null };
            ui.Display(initial);
            var claude = (Button)ui.Main.FindName("Claude");
            var game = (Button)ui.Main.FindName("Game");
            var restore = (Button)ui.Main.FindName("Restore");
            var notice = (Border)ui.Main.FindName("Notice");
            Check(!claude.IsEnabled && game.IsEnabled && !restore.IsEnabled, "only available actions enabled");
            Check(initial.FirmwareLabel == "已启用", "hypervisor hides VT flags");
            Render(ui.Main, "main");
            foreach (bool? protection in new bool?[] { true, false, null })
            {
                var w = ui.Confirmation(Launch.Off, false, protection);
                var ready = (CheckBox)w.FindName("KeyReady");
                var ok = (Button)w.FindName("OK");
                Check(ok.IsEnabled == (protection == false), "default key check, state " + protection);
                if (protection == true) Render(w, "confirm");
                if (protection != false)
                {
                    ready.IsChecked = true;
                    Check(ok.IsEnabled, "acknowledgement activates save");
                    ready.IsChecked = false;
                    Check(!ok.IsEnabled, "revoking acknowledgement deactivates save");
                }
                w.Close();
            }
            Check(fake.Writes == 0, "closing confirmation does not write");
            initial.Original = Launch.Auto;
            initial.Boot = new Entry(fake.State.Id, Launch.Off);
            ui.Display(initial);
            Check(initial.ChangedSinceBoot && notice.IsVisible == false && notice.Visibility == Visibility.Visible &&
                !game.IsEnabled && claude.IsEnabled && restore.IsEnabled, "pending restart and undo available");
            Render(ui.Main,"pending");
            initial.Running = false;
            initial.Firmware = true;
            initial.Vbs = 0;
            initial.BootOption = "OFF";
            ui.Display(initial);
            Check(!initial.ChangedSinceBoot && notice.Visibility == Visibility.Collapsed, "game mode after restart");
            Render(ui.Main,"game");
            ui.Display(new Status { Error = "Access denied." });
            Check(!game.IsEnabled && !claude.IsEnabled && !restore.IsEnabled, "unsafe actions blocked on detection error");
            Render(ui.Main,"blocked");
            ui.Main.Close();
            app.Shutdown();
        }

        [STAThread]
        public static int Main(string[] args)
        {
            try
            {
                if (args.Length == 1 && args[0] == "--probe")
                {
                    Status s = Status.Read(new WindowsStore());
                    Console.WriteLine("Hypervisor={0}, FirmwareFlag={1}, VBS={2}, VolumeProtection={3}, SystemStartOptions={4}",
                        s.Running, s.Firmware, s.Vbs, s.Protected, s.BootOption);
                    Console.WriteLine("Boot: " + (s.Boot != null ? s.Boot.Policy.ToString() : s.Error));
                    if (s.Boot == null) return 40;
                    if (s.Error != null) return 41;
                    // A numeric result lets us verify an elevated read without persisting any system details.
                    return 10 + (int)s.Boot.Policy + (s.Protected == null ? 0 : s.Protected == true ? 4 : 8);
                }
                Core();
                Windows();
                Console.WriteLine("Tests passed: " + count);
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
    }
}
