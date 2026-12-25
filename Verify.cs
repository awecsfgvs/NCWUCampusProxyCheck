using System;
using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

internal static class Verify
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string windowName);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    private static void Check(Form form, string color, string title)
    {
        Control panel = form.Controls.Find("Banner", true)[0];
        Control heading = form.Controls.Find("Headline", true)[0];
        if (ColorTranslator.ToHtml(panel.BackColor) != color || heading.Text != title)
            throw new Exception("Unexpected view: " + heading.Text + " " + ColorTranslator.ToHtml(panel.BackColor));
        CheckText(form);
    }

    private static void CheckText(Form form)
    {
        foreach (string name in new string[] { "Status", "Headline", "Hint", "CheckedAt" })
        {
            Control label = form.Controls.Find(name, true)[0];
            Size available = new Size(label.ClientSize.Width, 65535);
            Size text = TextRenderer.MeasureText(label.Text, label.Font, available, TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            if (text.Width > label.ClientSize.Width || text.Height > label.ClientSize.Height)
                throw new Exception("Clipped text in " + name + ": " + text + " vs " + label.ClientSize);
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        try { return Run(args); }
        catch (Exception ex) { Console.Error.WriteLine("FAIL: " + ex.GetBaseException().Message); return 1; }
    }

    private static int Run(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Assembly exe = Assembly.LoadFrom(args[0]);
        Type view = exe.GetType("CampusProxyCheck.ProxyWindow", true);
        MethodInfo refresh = view.GetMethod("RefreshStatus", BindingFlags.NonPublic | BindingFlags.Instance);
        int? state = 1;
        bool throwOnRead = false;
        int reads = 0;
        Func<int?> source = delegate { reads++; if (throwOnRead) throw new Exception("Simulated unavailable settings"); return state; };
        bool campus = false;
        bool disconnectWorks = true;
        int disconnects = 0;
        Func<bool> isCampus = delegate { return campus; };
        Func<bool> disconnect = delegate { disconnects++; if (disconnectWorks) campus = false; return disconnectWorks; };
        using (Form form = (Form)Activator.CreateInstance(view, new object[] { source, isCampus, disconnect }))
        {
            form.ShowInTaskbar = false;
            form.Opacity = 0;
            form.StartPosition = FormStartPosition.Manual;
            form.Location = new Point(-30000, -30000);
            form.Show();
            Application.DoEvents();
            Check(form, "#166748", "可以连接校园网");
            foreach (int flags in new int[] { 2, 3, 4, 5, 7, 11, 13, 15 })
            {
                state = flags;
                refresh.Invoke(form, null);
                Check(form, "#A92030", "不可以连校园网");
            }
            foreach (int flags in new int[] { 8, 9 })
            {
                state = flags;
                refresh.Invoke(form, null);
                Check(form, "#805108", "先确认，再连校园网");
            }
            foreach (int? flags in new int?[] { null, 0, 32 })
            {
                state = flags;
                refresh.Invoke(form, null);
                Check(form, "#805108", "请先核对代理设置");
            }
            throwOnRead = true;
            state = 1;
            refresh.Invoke(form, null);
            Check(form, "#805108", "请先核对代理设置");
            throwOnRead = false;
            refresh.Invoke(form, null);
            Check(form, "#166748", "可以连接校园网");
            Console.WriteLine("PASS direct, manual, PAC, manual+PAC, auto-detect, unknown and read failure; UI colors, labels and text fitting");
            foreach (int next in new int[] { 3, 1 })
            {
                int before = reads;
                state = next;
                Stopwatch wait = Stopwatch.StartNew();
                while (reads == before && wait.ElapsedMilliseconds < 4500) { Application.DoEvents(); Thread.Sleep(30); }
                if (reads == before) throw new Exception("Automatic refresh timed out");
                Check(form, next == 3 ? "#A92030" : "#166748", next == 3 ? "不可以连校园网" : "可以连接校园网");
                Console.WriteLine("PASS automatic update -> flags {0} after {1} ms", next, wait.ElapsedMilliseconds);
            }

            // 代理开启 + 连接 NCWU：第一次断开失败也要红色置顶，按失败文案提示。
            state = 3;
            campus = true;
            disconnectWorks = false;
            refresh.Invoke(form, null);
            Check(form, "Red", "立即断开 NCWU");
            if (form.BackColor != Color.Red || !form.TopMost || disconnects != 1)
                throw new Exception("Alert (disconnect failed) not shown: back=" + form.BackColor + " topmost=" + form.TopMost + " calls=" + disconnects);

            // 下一次断开成功：先显示正在断开，等 SSID 消失后保持红色置顶。
            disconnectWorks = true;
            refresh.Invoke(form, null);
            Check(form, "Red", "正在断开 NCWU");
            if (form.BackColor != Color.Red || !form.TopMost || disconnects != 2)
                throw new Exception("Alert (disconnecting) not shown");
            refresh.Invoke(form, null);
            Check(form, "Red", "已断开 NCWU");
            if (form.BackColor != Color.Red || !form.TopMost)
                throw new Exception("Alert should stay pinned after disconnect");
            Console.WriteLine("PASS proxy + NCWU -> disconnect request, red window, topmost, pinned until proxy off");

            // 关掉代理后恢复普通绿色界面。
            state = 1;
            refresh.Invoke(form, null);
            Check(form, "#166748", "可以连接校园网");
            if (form.BackColor != Color.White || form.TopMost)
                throw new Exception("Alert was not cleared after proxy off: back=" + form.BackColor + " topmost=" + form.TopMost);

            // 自动配置脚本同样算代理开启；只有自动检测设置时不算。
            state = 4;
            campus = true;
            refresh.Invoke(form, null);
            Check(form, "Red", "正在断开 NCWU");
            if (!form.TopMost) throw new Exception("PAC proxy did not trigger alert");
            state = 8;
            campus = true;
            refresh.Invoke(form, null);
            Check(form, "#805108", "先确认，再连校园网");
            if (form.BackColor != Color.White || form.TopMost)
                throw new Exception("Auto-detect should not keep alert mode");
            Console.WriteLine("PASS alert clears on proxy off, PAC triggers, auto-detect does not");
        }

        // 设置页：勾选/取消开机自启，状态同步，失败时回退。
        Type settingsView = exe.GetType("CampusProxyCheck.SettingsForm", true);
        bool fakeEnabled = false;
        int setCalls = 0;
        Func<bool> getEnabled = delegate { return fakeEnabled; };
        Func<bool, bool> setEnabled = delegate (bool value) { setCalls++; fakeEnabled = value; return true; };
        using (Form settings = (Form)Activator.CreateInstance(settingsView, new object[] { getEnabled, setEnabled }))
        {
            settings.ShowInTaskbar = false;
            settings.Opacity = 0;
            settings.StartPosition = FormStartPosition.Manual;
            settings.Location = new Point(-30000, -30000);
            settings.Show();
            Application.DoEvents();
            CheckBox box = (CheckBox)settings.Controls.Find("AutoStart", true)[0];
            Label stateLabel = (Label)settings.Controls.Find("AutoStartState", true)[0];
            if (box.Checked || stateLabel.Text.IndexOf("未开启") < 0)
                throw new Exception("Settings initial state wrong: " + box.Checked + " " + stateLabel.Text);
            box.Checked = true;
            if (!fakeEnabled || !box.Checked || setCalls != 1 || stateLabel.Text.IndexOf("已开启") < 0)
                throw new Exception("Settings enable did not apply");
            box.Checked = false;
            if (fakeEnabled || box.Checked || setCalls != 2 || stateLabel.Text.IndexOf("未开启") < 0)
                throw new Exception("Settings disable did not apply");
            Console.WriteLine("PASS settings page toggles auto-start and updates state");
        }
        bool failEnabled = false;
        int failCalls = 0;
        Func<bool> getFail = delegate { return failEnabled; };
        Func<bool, bool> setFail = delegate (bool value) { failCalls++; return false; };
        using (Form settings = (Form)Activator.CreateInstance(settingsView, new object[] { getFail, setFail }))
        {
            settings.ShowInTaskbar = false;
            settings.Opacity = 0;
            settings.StartPosition = FormStartPosition.Manual;
            settings.Location = new Point(-30000, -30000);
            settings.Show();
            Application.DoEvents();
            CheckBox box = (CheckBox)settings.Controls.Find("AutoStart", true)[0];
            Thread watcher = new Thread(delegate ()
            {
                for (int i = 0; i < 80; i++)
                {
                    IntPtr message = FindWindow("#32770", "设置");
                    if (message != IntPtr.Zero)
                    {
                        PostMessage(message, 0x0010, IntPtr.Zero, IntPtr.Zero);
                        return;
                    }
                    Thread.Sleep(100);
                }
            });
            watcher.IsBackground = true;
            watcher.Start();
            box.Checked = true;
            watcher.Join(2000);
            if (failCalls != 1 || box.Checked || failEnabled)
                throw new Exception("Settings failure did not revert: calls=" + failCalls + " checked=" + box.Checked);
            Console.WriteLine("PASS settings page reverts when the registry write fails");
        }

        // AutoStart 注册表项读写；测试写入 Verify 自身路径，结束后还原原值。
        Type autoStartType = exe.GetType("CampusProxyCheck.AutoStart", true);
        MethodInfo isEnabled = autoStartType.GetMethod("IsEnabled", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo setAuto = autoStartType.GetMethod("SetEnabled", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        const string runKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        object originalValue = null;
        RegistryValueKind originalKind = RegistryValueKind.String;
        using (RegistryKey run = Registry.CurrentUser.OpenSubKey(runKeyPath, false))
        {
            if (run != null)
            {
                originalValue = run.GetValue("CampusProxyCheck");
                if (originalValue != null) originalKind = run.GetValueKind("CampusProxyCheck");
            }
        }
        try
        {
            if ((bool)setAuto.Invoke(null, new object[] { true }) != true) throw new Exception("AutoStart enable failed");
            if (!(bool)isEnabled.Invoke(null, null)) throw new Exception("AutoStart not reported enabled");
            string written = null;
            using (RegistryKey run = Registry.CurrentUser.OpenSubKey(runKeyPath, false))
                if (run != null) written = run.GetValue("CampusProxyCheck") as string;
            if (written == null || written.IndexOf(System.IO.Path.GetFileName(Application.ExecutablePath), StringComparison.OrdinalIgnoreCase) < 0)
                throw new Exception("AutoStart entry unexpected: " + (written ?? "<null>"));
            if ((bool)setAuto.Invoke(null, new object[] { false }) != true) throw new Exception("AutoStart disable failed");
            if ((bool)isEnabled.Invoke(null, null)) throw new Exception("AutoStart still enabled after disable");
            Console.WriteLine("PASS auto-start registry enable/disable: " + written);
        }
        finally
        {
            using (RegistryKey run = Registry.CurrentUser.CreateSubKey(runKeyPath))
            {
                if (originalValue == null)
                {
                    if (run.GetValue("CampusProxyCheck") != null) run.DeleteValue("CampusProxyCheck", false);
                }
                else run.SetValue("CampusProxyCheck", originalValue, originalKind);
            }
        }

        MethodInfo live = exe.GetType("CampusProxyCheck.WindowsProxy", true).GetMethod("ReadFlags");
        object result = live.Invoke(null, null);
        Console.WriteLine("Local Windows proxy flags = {0}", result ?? "unavailable");
        return 0;
    }
}
