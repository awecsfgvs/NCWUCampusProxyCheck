using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("校园网代理检查")]
[assembly: System.Reflection.AssemblyDescription("连接校园网前检查 Windows 代理开关")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]

namespace CampusProxyCheck
{
    internal static class WindowsProxy
    {
        internal const int Direct = 1, Manual = 2, Script = 4, AutoDetect = 8;
        private const int PerConnectionOption = 75, FlagsUi = 10, Flags = 1;

        // Match the WinINet union on both 32-bit and 64-bit Windows.
        [StructLayout(LayoutKind.Explicit)]
        private struct OptionValue
        {
            [FieldOffset(0)] public int Number;
            [FieldOffset(0)] public IntPtr Pointer;
            [FieldOffset(0)] public System.Runtime.InteropServices.ComTypes.FILETIME Time;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ConnectionOption
        {
            public int Id;
            public OptionValue Value;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct OptionList
        {
            public int Size;
            public IntPtr Connection; // NULL selects the default LAN / Wi-Fi connection.
            public int Count;
            public int ErrorIndex;
            public IntPtr Options;
        }

        [DllImport("wininet.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool InternetQueryOptionW(IntPtr handle, int option, ref OptionList buffer, ref int size);

        private static int? QueryFlags(IntPtr storage, int optionId)
        {
            ConnectionOption option = new ConnectionOption { Id = optionId };
            Marshal.StructureToPtr(option, storage, false);
            OptionList list = new OptionList { Size = Marshal.SizeOf(typeof(OptionList)), Count = 1, Options = storage };
            int size = list.Size;
            if (!InternetQueryOptionW(IntPtr.Zero, PerConnectionOption, ref list, ref size)) return null;
            option = (ConnectionOption)Marshal.PtrToStructure(storage, typeof(ConnectionOption));
            return option.Value.Number;
        }

        private static bool ManualSwitchOn()
        {
            // Some clients toggle ProxyEnable directly. Respect the per-machine policy
            // when present. A saved server address alone is not an enabled switch.
            const string settings = @"\Software\Microsoft\Windows\CurrentVersion\Internet Settings";
            const string policy = @"HKEY_LOCAL_MACHINE\Software\Policies\Microsoft\Windows\CurrentVersion\Internet Settings";
            try
            {
                bool shared = object.Equals(Registry.GetValue(policy, "ProxySettingsPerUser", null), 0);
                string hive = shared ? "HKEY_LOCAL_MACHINE" : "HKEY_CURRENT_USER";
                object enabled = Registry.GetValue(hive + settings, "ProxyEnable", null);
                return enabled is int && (int)enabled != 0;
            }
            catch (SecurityException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (IOException) { return false; }
        }

        public static int? ReadFlags()
        {
            IntPtr storage = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(ConnectionOption)));
            try
            {
                int? flags = QueryFlags(storage, FlagsUi) ?? QueryFlags(storage, Flags);
                if (ManualSwitchOn()) return flags.GetValueOrDefault() | Manual;
                return flags;
            }
            finally { Marshal.FreeHGlobal(storage); }
        }
    }

    internal static class Wifi
    {
        private const string CampusSsid = "NCWU";
        private const int NetshTimeoutMs = 6000;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WlanInterfaceInfo
        {
            public Guid InterfaceGuid;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string Description;
            public int State;
        }

        [DllImport("wlanapi.dll")]
        private static extern int WlanOpenHandle(int clientVersion, IntPtr reserved, out int negotiatedVersion, out IntPtr clientHandle);

        [DllImport("wlanapi.dll")]
        private static extern int WlanCloseHandle(IntPtr clientHandle, IntPtr reserved);

        [DllImport("wlanapi.dll")]
        private static extern int WlanEnumInterfaces(IntPtr clientHandle, IntPtr reserved, out IntPtr interfaceList);

        [DllImport("wlanapi.dll")]
        private static extern int WlanDisconnect(IntPtr clientHandle, ref Guid interfaceGuid, IntPtr reserved);

        [DllImport("wlanapi.dll")]
        private static extern void WlanFreeMemory(IntPtr memory);

        // The current SSID is read from netsh: WlanQueryInterface needs a location permission this app does not
        // hold (returns ERROR_ACCESS_DENIED). Only the "SSID" field name is matched, which netsh leaves in
        // English on every Windows language; the interface name and state wording are localised, so ignore them.
        private static string RunNetsh(string arguments)
        {
            ProcessStartInfo start = new ProcessStartInfo("netsh.exe", arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            using (Process process = Process.Start(start))
            {
                if (process == null) return null;
                if (!process.WaitForExit(NetshTimeoutMs))
                {
                    try { process.Kill(); } catch (Exception) { }
                    return null;
                }
                string output = process.StandardOutput.ReadToEnd();
                return process.ExitCode == 0 ? output : null;
            }
        }

        internal static bool IsConnectedToCampus()
        {
            string output;
            try { output = RunNetsh("wlan show interfaces"); }
            catch (Exception) { return false; }
            if (string.IsNullOrEmpty(output)) return false;
            foreach (string raw in output.Split(new char[] { '\r', '\n' }))
            {
                string line = raw.Trim();
                int colon = line.IndexOfAny(new char[] { ':', '：' });
                if (colon <= 0) continue;
                string key = line.Substring(0, colon).Trim();
                string value = line.Substring(colon + 1).Trim();
                if (key.Equals("SSID", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(value, CampusSsid, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        // WlanDisconnect needs no location permission; the GUID comes from WlanEnumInterfaces, so no interface
        // name has to be parsed out of the localised netsh output.
        private static bool DisconnectAllWirelessInterfaces()
        {
            int negotiated;
            IntPtr handle;
            if (WlanOpenHandle(2, IntPtr.Zero, out negotiated, out handle) != 0) return false;
            try
            {
                IntPtr list;
                if (WlanEnumInterfaces(handle, IntPtr.Zero, out list) != 0) return false;
                try
                {
                    int count = Marshal.ReadInt32(list);
                    int itemSize = Marshal.SizeOf(typeof(WlanInterfaceInfo));
                    int stateOffset = (int)Marshal.OffsetOf(typeof(WlanInterfaceInfo), "State");
                    bool any = false;
                    for (int i = 0; i < count; i++)
                    {
                        IntPtr item = IntPtr.Add(list, 8 + i * itemSize);
                        if (Marshal.ReadInt32(item, stateOffset) != 1) continue; // only interfaces that are connected
                        Guid id = (Guid)Marshal.PtrToStructure(item, typeof(Guid));
                        if (WlanDisconnect(handle, ref id, IntPtr.Zero) == 0) any = true;
                    }
                    return any;
                }
                finally { WlanFreeMemory(list); }
            }
            finally { WlanCloseHandle(handle, IntPtr.Zero); }
        }

        internal static bool DisconnectFromCampus()
        {
            if (!IsConnectedToCampus()) return false;
            try
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    if (!DisconnectAllWirelessInterfaces()) return false;
                    // Confirm the adapter has actually left NCWU; Windows may auto-reconnect within a moment.
                    for (int wait = 0; wait < 4; wait++)
                    {
                        if (!IsConnectedToCampus()) return true;
                        System.Threading.Thread.Sleep(150);
                    }
                }
                return false;
            }
            catch (Exception) { return false; }
        }
    }

    internal static class AutoStart
    {
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        internal const string ValueName = "CampusProxyCheck";

        internal static bool IsEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                {
                    if (key == null) return false;
                    return key.GetValue(ValueName) is string && ((string)key.GetValue(ValueName)).Length > 0;
                }
            }
            catch (SecurityException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (IOException) { return false; }
        }

        internal static bool SetEnabled(bool enabled)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKeyPath))
                {
                    if (key == null) return false;
                    if (enabled)
                    {
                        string exe = Application.ExecutablePath;
                        if (string.IsNullOrEmpty(exe)) return false;
                        key.SetValue(ValueName, "\"" + exe + "\"", RegistryValueKind.String);
                    }
                    else if (key.GetValue(ValueName) != null)
                    {
                        key.DeleteValue(ValueName, false);
                    }
                }
                return IsEnabled() == enabled;
            }
            catch (SecurityException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (IOException) { return false; }
        }
    }

    internal sealed class ProxyWindow : Form
    {
        private readonly Func<int?> readFlags;
        private readonly Func<bool> isCampusConnected;
        private readonly Func<bool> disconnectCampus;
        private readonly Timer timer = new Timer { Interval = 2000 };
        private readonly TableLayoutPanel banner = new TableLayoutPanel { Name = "Banner", Dock = DockStyle.Fill, Margin = Padding.Empty, ColumnCount = 1, RowCount = 3, Padding = new Padding(18, 10, 18, 12) };
        private readonly Label status = MakeLabel("Status");
        private readonly Label headline = MakeLabel("Headline");
        private readonly Label hint = MakeLabel("Hint");
        private readonly Label checkedAt = MakeLabel("CheckedAt");
        private bool firstCheck = true;
        private bool alertActive;
        private int? lastFlags;

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, IntPtr processId);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AttachThreadInput(uint attach, uint attachTo, bool attachInput);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr window);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        private static Label MakeLabel(string name)
        {
            return new Label { Name = name, Dock = DockStyle.Fill, Margin = Padding.Empty, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false };
        }

        public ProxyWindow(Func<int?> readFlags) : this(readFlags, Wifi.IsConnectedToCampus, Wifi.DisconnectFromCampus) { }

        public ProxyWindow(Func<int?> readFlags, Func<bool> isCampusConnected, Func<bool> disconnectCampus)
        {
            this.readFlags = readFlags;
            this.isCampusConnected = isCampusConnected;
            this.disconnectCampus = disconnectCampus;
            Text = "校园网代理检查";
            Font = new Font("Microsoft YaHei UI", 10f);
            AutoScaleDimensions = new SizeF(96f, 96f);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(466, 244);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.White;
            Icon = Icon.ExtractAssociatedIcon(typeof(ProxyWindow).Assembly.Location);

            TableLayoutPanel layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(14), ColumnCount = 1, RowCount = 2 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
            Controls.Add(layout);

            banner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            banner.RowStyles.Add(new RowStyle(SizeType.Absolute, 27));
            banner.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            banner.RowStyles.Add(new RowStyle(SizeType.Absolute, 51));
            banner.ForeColor = Color.White;
            headline.Font = new Font(Font.FontFamily, 23f, FontStyle.Bold);
            banner.Controls.Add(status, 0, 0);
            banner.Controls.Add(headline, 0, 1);
            banner.Controls.Add(hint, 0, 2);
            layout.Controls.Add(banner, 0, 0);

            TableLayoutPanel footer = new TableLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, Padding = new Padding(0, 9, 0, 0), RowCount = 1, ColumnCount = 3 };
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 118));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 84));
            checkedAt.Font = new Font(Font.FontFamily, 9f);
            checkedAt.ForeColor = Color.FromArgb(71, 78, 83);
            footer.Controls.Add(checkedAt, 0, 0);
            Button settings = new Button { Text = "打开代理设置", Name = "ProxySettings", Dock = DockStyle.Fill, Margin = Padding.Empty, UseVisualStyleBackColor = true };
            settings.Click += delegate
            {
                try { Process.Start(new ProcessStartInfo("ms-settings:network-proxy") { UseShellExecute = true }); }
                catch (System.ComponentModel.Win32Exception)
                {
                    MessageBox.Show(this, "请在 Windows 设置中打开“网络和 Internet → 代理”。", "打开代理设置", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            };
            footer.Controls.Add(settings, 1, 0);
            Button appSettings = new Button { Text = "设置", Name = "Settings", Dock = DockStyle.Fill, Margin = new Padding(8, 0, 0, 0), UseVisualStyleBackColor = true };
            appSettings.Click += delegate
            {
                using (SettingsForm dialog = new SettingsForm()) { dialog.ShowDialog(this); }
            };
            footer.Controls.Add(appSettings, 2, 0);
            layout.Controls.Add(footer, 0, 1);
            timer.Tick += delegate { RefreshStatus(); };
            Load += delegate { RefreshStatus(); timer.Start(); };
            Activated += delegate { RefreshStatus(); };
        }

        private void ShowNotice(Color background, string mode, string title, string instruction)
        {
            banner.BackColor = background;
            status.Text = mode;
            headline.Text = title;
            hint.Text = instruction;
            Text = title + " · 校园网代理检查";
        }

        private void ShowAlert(bool disconnectRequested, bool connected)
        {
            BackColor = Color.Red;
            checkedAt.ForeColor = Color.White;
            if (!connected)
                ShowNotice(Color.Red, "已断开 NCWU · 代理仍开启", "已断开 NCWU", "请关闭系统代理后再重新连接校园网。");
            else if (disconnectRequested)
                ShowNotice(Color.Red, "代理开启 · 正在断开校园网", "正在断开 NCWU", "检测到系统代理开启，正在自动断开当前 Wi-Fi。");
            else
                ShowNotice(Color.Red, "代理开启 · 自动断开失败", "立即断开 NCWU", "请手动断开当前 Wi-Fi，再关闭系统代理。");
        }

        private void JumpToFront()
        {
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Show();
            TopMost = true;
            BringToFront();
            uint foreground = GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero);
            uint current = GetCurrentThreadId();
            bool attached = foreground != 0 && foreground != current && AttachThreadInput(foreground, current, true);
            try
            {
                SetForegroundWindow(Handle);
                Activate();
            }
            finally
            {
                if (attached) AttachThreadInput(foreground, current, false);
            }
        }

        private void RefreshStatus()
        {
            int? flags;
            try { flags = readFlags(); }
            catch (Exception) { flags = null; } // A failed read must never leave a green result on screen.

            int bits = flags.GetValueOrDefault();
            bool manual = (bits & WindowsProxy.Manual) != 0;
            bool script = (bits & WindowsProxy.Script) != 0;
            bool proxyOn = manual || script;

            if (proxyOn || (alertActive && !flags.HasValue))
            {
                bool connected = false;
                bool requested = false;
                try
                {
                    connected = isCampusConnected();
                    if (connected) requested = disconnectCampus();
                }
                catch (Exception) { }

                if (connected)
                {
                    bool raise = !alertActive;
                    alertActive = true;
                    ShowAlert(requested, true);
                    if (raise) JumpToFront();
                    lastFlags = flags;
                    firstCheck = false;
                    checkedAt.Text = "上次检查 " + DateTime.Now.ToString("HH:mm:ss") + "  ·  每 2 秒刷新";
                    return;
                }
                if (alertActive)
                {
                    // Wi-Fi was cut; keep the red window pinned until the system proxy is switched off.
                    ShowAlert(true, false);
                    lastFlags = flags;
                    firstCheck = false;
                    checkedAt.Text = "上次检查 " + DateTime.Now.ToString("HH:mm:ss") + "  ·  每 2 秒刷新";
                    return;
                }
            }

            if (alertActive)
            {
                // Proxy is confirmed off: leave alert mode and draw the normal state again.
                alertActive = false;
                TopMost = false;
                BackColor = Color.White;
                checkedAt.ForeColor = Color.FromArgb(71, 78, 83);
                lastFlags = null;
            }

            if (firstCheck || flags != lastFlags)
            {
                if (manual || script)
                {
                    string mode = manual && script ? "手动代理和配置脚本" : manual ? "手动代理" : "自动配置脚本";
                    string switches = manual && script ? "“使用代理服务器”和“使用设置脚本”" : manual ? "“使用代理服务器”" : "“使用设置脚本”";
                    ShowNotice(Color.FromArgb(169, 32, 48), "系统代理已开启 · " + mode, "不可以连校园网", "请在代理设置中关闭" + switches + "。");
                }
                else if ((bits & WindowsProxy.AutoDetect) != 0)
                {
                    ShowNotice(Color.FromArgb(128, 81, 8), "自动检测设置已开启", "先确认，再连校园网", "Windows 会向当前网络查找代理，实际使用情况待确认。");
                }
                else if (flags == WindowsProxy.Direct)
                {
                    ShowNotice(Color.FromArgb(22, 103, 72), "系统代理已关闭", "可以连接校园网", "Windows 当前设置为直连。");
                }
                else
                {
                    ShowNotice(Color.FromArgb(128, 81, 8), "系统代理状态未知", "请先核对代理设置", "请打开代理设置，确认开关状态后再连接校园网。");
                }
                lastFlags = flags;
                firstCheck = false;
            }
            checkedAt.Text = "上次检查 " + DateTime.Now.ToString("HH:mm:ss") + "  ·  每 2 秒刷新";
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) timer.Dispose();
            base.Dispose(disposing);
        }
    }

    internal sealed class SettingsForm : Form
    {
        private readonly Func<bool> getEnabled;
        private readonly Func<bool, bool> setEnabled;
        private readonly CheckBox autoStart;
        private readonly Label stateLabel;
        private bool syncing;

        public SettingsForm() : this(AutoStart.IsEnabled, AutoStart.SetEnabled) { }

        public SettingsForm(Func<bool> getEnabled, Func<bool, bool> setEnabled)
        {
            this.getEnabled = getEnabled;
            this.setEnabled = setEnabled;
            Text = "设置 · 校园网代理检查";
            Font = new Font("Microsoft YaHei UI", 10f);
            AutoScaleDimensions = new SizeF(96f, 96f);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(420, 212);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            BackColor = Color.White;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch (Exception) { }

            Label heading = new Label { Text = "设置", Font = new Font(Font.FontFamily, 15f, FontStyle.Bold), ForeColor = Color.FromArgb(32, 38, 42), AutoSize = true, Location = new Point(24, 18) };
            Controls.Add(heading);

            autoStart = new CheckBox { Name = "AutoStart", Text = "开机自启", AutoSize = true, Location = new Point(26, 76), Font = new Font(Font.FontFamily, 11f, FontStyle.Bold), ForeColor = Color.FromArgb(32, 38, 42), UseVisualStyleBackColor = false };
            Controls.Add(autoStart);

            Label description = new Label { Text = "开启后，登录 Windows 时自动运行本程序。", AutoSize = true, Location = new Point(48, 110), ForeColor = Color.FromArgb(71, 78, 83), Font = new Font(Font.FontFamily, 9f) };
            Controls.Add(description);

            stateLabel = new Label { Name = "AutoStartState", AutoSize = true, Location = new Point(26, 140), Font = new Font(Font.FontFamily, 9f) };
            Controls.Add(stateLabel);

            Button close = new Button { Text = "关闭", Name = "CloseSettings", Size = new Size(92, 32), Location = new Point(ClientSize.Width - 24 - 92, ClientSize.Height - 20 - 32), Anchor = AnchorStyles.Bottom | AnchorStyles.Right, UseVisualStyleBackColor = true };
            close.Click += delegate { Close(); };
            Controls.Add(close);

            autoStart.CheckedChanged += delegate
            {
                if (syncing) return;
                bool wanted = autoStart.Checked;
                bool ok = false;
                try { ok = setEnabled(wanted); } catch (Exception) { ok = false; }
                if (!ok)
                {
                    syncing = true;
                    try { autoStart.Checked = getEnabled(); } catch (Exception) { autoStart.Checked = false; }
                    syncing = false;
                    MessageBox.Show(this, wanted ? "开启开机自启失败，请稍后重试。" : "关闭开机自启失败，请稍后重试。", "设置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                RefreshState();
            };
            CancelButton = close;
            RefreshState();
        }

        private void RefreshState()
        {
            bool enabled;
            try { enabled = getEnabled(); } catch (Exception) { enabled = false; }
            syncing = true;
            autoStart.Checked = enabled;
            syncing = false;
            stateLabel.Text = enabled ? "当前状态：已开启，登录 Windows 后自动启动本程序。" : "当前状态：未开启";
            stateLabel.ForeColor = enabled ? Color.FromArgb(22, 103, 72) : Color.FromArgb(71, 78, 83);
        }
    }

    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new ProxyWindow(WindowsProxy.ReadFlags));
        }
    }
}
