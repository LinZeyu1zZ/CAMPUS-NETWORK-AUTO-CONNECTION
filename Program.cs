using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("CAMPUS NETWORK AUTO CONNECTION")]
[assembly: System.Reflection.AssemblyProduct("CAMPUS NETWORK AUTO CONNECTION")]
[assembly: System.Reflection.AssemblyVersion("1.0.1.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.0.1.0")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.7.2")]

namespace CampusNetwork
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "--diagnose")
            {
                var internet = new NetworkMonitor(Settings.Load(), null).Observe(CancellationToken.None).GetAwaiter().GetResult();
                File.WriteAllLines(args[1], new[] {
                    "Internet=" + internet.State,
                    "CampusSession=" + internet.CampusSession,
                    "Target=" + internet.TargetLabel,
                    "TargetNetwork=" + internet.NetworkId,
                    "ProbeDetail=" + internet.Detail,
                    "SystemProxyUnreachable=" + internet.ProxyUnreachable,
                    "WindowsNetworks=" + WindowsServices.ConnectedNetworks().Length,
                    "SavedWifiProfiles=" + WifiProfiles.List().Length,
                    "Hotspot=" + WindowsServices.Hotspot(false, CancellationToken.None)
                });
                return;
            }

            bool autoStart = args.Length == 1 && (args[0] == "--auto-start" || args[0] == "--resume");
            bool resume = args.Length == 1 && args[0] == "--resume";
            bool firstInstance;
            using (var mutex = new Mutex(true, @"Local\CampusNetworkKeeper", out firstInstance))
            {
                if (!firstInstance)
                {
                    if (!autoStart) MessageBox.Show("程序已在运行。从 Windows 系统托盘打开它。", "CAMPUS NETWORK AUTO CONNECTION");
                    return;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using (var form = new MainForm(autoStart, resume)) Application.Run(form);
                mutex.ReleaseMutex();
            }
        }
    }

    internal sealed class MainForm : Form
    {
        private readonly Label networkStatus = new Label();
        private readonly Label hotspotStatus = new Label();
        private readonly ComboBox wifi = new ComboBox { Dock = DockStyle.Fill };
        private readonly TextBox campusNames = new TextBox { Dock = DockStyle.Fill };
        private readonly TextBox account = new TextBox { Dock = DockStyle.Fill, MaxLength = 160 };
        private readonly TextBox password = new TextBox { Dock = DockStyle.Fill, MaxLength = 256, UseSystemPasswordChar = true };
        private readonly NumericUpDown interval = new NumericUpDown { Minimum = 5, Maximum = 300, Width = 78 };
        private readonly CheckBox hotspot = new CheckBox { Text = "联网后自动开启和恢复移动热点", AutoSize = true };
        private readonly CheckBox autoStart = new CheckBox { Text = "登录 Windows 后自动开始", AutoSize = true };
        private readonly TextBox log = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill };
        private readonly Button run = new Button { Text = "开始监控", AutoSize = true };
        private readonly NotifyIcon tray = new NotifyIcon { Icon = SystemIcons.Information, Text = "CAMPUS NETWORK AUTO CONNECTION" };
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        private readonly ToolStripMenuItem trayToggle = new ToolStripMenuItem("开始监控");
        private readonly bool startHidden;
        private NetworkMonitor monitor;
        private CancellationTokenSource cancellation;
        private bool checking, exiting;
        private string lastAction;
        private string lastTarget;

        internal MainForm(bool startHidden, bool resume)
        {
            this.startHidden = startHidden;
            Text = "CAMPUS NETWORK AUTO CONNECTION";
            Icon = SystemIcons.Information;
            Font = new Font("Microsoft YaHei UI", 9F);
            AutoScaleMode = AutoScaleMode.Font;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(645, 525);
            MinimumSize = new Size(660, 525);
            BackColor = Color.White;
            BuildLayout();

            Settings settings;
            try { settings = Settings.Load(); }
            catch (Exception ex)
            {
                settings = new Settings();
                WriteLog("读取配置失败，已加载默认值（" + ex.GetType().Name + "）。");
            }
            interval.Value = settings.Interval;
            hotspot.Checked = settings.KeepHotspot;
            campusNames.Text = settings.CampusNetworks;
            autoStart.Checked = Settings.IsAutoStartEnabled();
            wifi.Items.Add("");
            try { wifi.Items.AddRange(WifiProfiles.List()); }
            catch (Exception ex) { WriteLog("读取 Wi-Fi 配置失败（" + ex.GetType().Name + "）。"); }
            wifi.Text = settings.WifiProfile;
            wifi.Enabled = campusNames.Enabled = false;
            LoadCredentials(settings);

            timer.Tick += CheckNow;
            run.Click += Toggle;
            trayToggle.Click += Toggle;
            tray.DoubleClick += delegate { ShowWindow(); };
            var menu = new ContextMenuStrip();
            menu.Items.Add("打开主窗口", null, delegate { ShowWindow(); });
            menu.Items.Add(trayToggle);
            menu.Items.Add("退出", null, delegate { exiting = true; Close(); });
            tray.ContextMenuStrip = menu;
            if (startHidden && (resume || autoStart.Checked))
                Shown += delegate { HideToTray(false); StartMonitoring(); };
        }

        private void LoadCredentials(Settings settings)
        {
            try
            {
                var credentials = CampusCredentials.Unprotect(settings.ProtectedCredentials);
                if (credentials == null && ScriptLogin.HasSavedCredentials)
                {
                    WriteLog("已检测到保存的账号。账号和密码留空即可使用，填写后使用当前窗口提供的账号。");
                    return;
                }
                if (credentials == null && settings.ProtectedCredentials == null)
                {
                    string legacyFile = Path.GetFullPath(Path.Combine(Application.StartupPath, "..", "config.ini"));
                    credentials = CampusCredentials.ImportLegacy(legacyFile);
                    if (credentials != null) WriteLog("已导入同一校园网门户的旧账号配置。");
                }
                if (credentials == null) return;
                account.Text = credentials.Account;
                password.Text = credentials.Password;
            }
            catch (Exception ex) { WriteLog("读取校园网凭据失败（" + ex.GetType().Name + "）。"); }
        }

        private void BuildLayout()
        {
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(22), ColumnCount = 1, RowCount = 5 };
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(layout);

            var title = new Label { Text = "CAMPUS NETWORK AUTO CONNECTION", AutoSize = true, Font = new Font(Font.FontFamily, 16F, FontStyle.Bold), Margin = new Padding(0, 0, 0, 12), ForeColor = Color.FromArgb(19, 38, 58) };
            layout.Controls.Add(title, 0, 0);
            var statuses = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, AutoSize = true, Margin = new Padding(0, 0, 0, 11) };
            statuses.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            statuses.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            ConfigureStatus(networkStatus, "监控未启动");
            ConfigureStatus(hotspotStatus, "等待监控启动");
            statuses.Controls.Add(networkStatus, 0, 0);
            statuses.Controls.Add(hotspotStatus, 1, 0);
            layout.Controls.Add(statuses, 0, 1);

            var options = new TableLayoutPanel { ColumnCount = 2, Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0, 0, 0, 11) };
            options.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 157));
            options.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            AddOption(options, "上网／提速账号", account, 0);
            AddOption(options, "上网门户密码", password, 1);
            AddOption(options, "检测间隔（秒）", interval, 2);
            AddCheck(options, hotspot, 3);
            AddCheck(options, autoStart, 4);
            layout.Controls.Add(options, 0, 2);
            var help = new ToolTip();
            help.SetToolTip(wifi, "联网脚本负责连接已保存的 ahu.portal，此旧配置不再用于自动连接。");
            help.SetToolTip(campusNames, "联网脚本自行选择有线或 ahu.portal，此旧配置不再限制认证。");
            help.SetToolTip(account, "此账号仅用于 172.16.253.3 上网门户。移动提速填写学号@CMCC。");
            help.SetToolTip(hotspot, "使用 Windows 默认上游连接和系统当前的移动热点名称及密码。");
            Disposed += delegate { help.Dispose(); };

            log.BackColor = Color.FromArgb(247, 249, 252);
            log.AccessibleName = "状态日志";
            log.Margin = new Padding(0, 0, 0, 10);
            layout.Controls.Add(log, 0, 3);

            var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, AutoSize = true, Margin = Padding.Empty };
            run.MinimumSize = new Size(108, 32);
            buttons.Controls.Add(run);
            AddButton(buttons, "热点设置", delegate { Process.Start(new ProcessStartInfo("ms-settings:network-mobilehotspot") { UseShellExecute = true }); });
            layout.Controls.Add(buttons, 0, 4);
        }

        private static void ConfigureStatus(Label label, string text)
        {
            label.Text = text;
            label.AutoEllipsis = true;
            label.Height = 39;
            label.Margin = new Padding(0, 0, 8, 0);
            label.Padding = new Padding(10, 0, 4, 0);
            label.Dock = DockStyle.Fill;
            label.TextAlign = ContentAlignment.MiddleLeft;
            label.BackColor = Color.FromArgb(235, 242, 251);
            label.ForeColor = Color.FromArgb(26, 53, 83);
        }

        private static void AddOption(TableLayoutPanel layout, string label, Control control, int row)
        {
            layout.Controls.Add(new Label { AutoSize = true, Text = label, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 0, 4) }, 0, row);
            control.Margin = new Padding(0, 0, 0, 5);
            control.AccessibleName = label;
            layout.Controls.Add(control, 1, row);
        }

        private static void AddCheck(TableLayoutPanel layout, CheckBox box, int row)
        {
            box.Margin = new Padding(0, 0, 0, 4);
            layout.Controls.Add(box, 0, row);
            layout.SetColumnSpan(box, 2);
        }

        private void AddButton(FlowLayoutPanel panel, string text, Action action)
        {
            var button = new Button { Text = text, AutoSize = true, MinimumSize = new Size(0, 32) };
            button.Click += delegate {
                try { action(); }
                catch (Exception ex) { WriteLog(text + "失败（0x" + ex.HResult.ToString("X8") + "）。"); }
            };
            panel.Controls.Add(button);
        }

        private void Toggle(object sender, EventArgs args)
        {
            if (cancellation == null) StartMonitoring();
            else StopMonitoring();
        }

        private void StartMonitoring()
        {
            if (checking || cancellation != null) return;
            if (String.IsNullOrWhiteSpace(account.Text) != String.IsNullOrEmpty(password.Text))
            {
                WriteLog("账号和密码需同时填写，或同时留空以使用已保存的凭据。");
                return;
            }
            var credentials = new CampusCredentials(account.Text, password.Text);
            var settings = new Settings {
                Interval = (int)interval.Value, KeepHotspot = hotspot.Checked,
                CampusNetworks = campusNames.Text, WifiProfile = wifi.Text.Trim()
            };
            try
            {
                settings.ProtectedCredentials = credentials.Protect() ?? "";
                settings.Save();
                if (autoStart.Checked || Settings.IsAutoStartEnabled()) Settings.SetAutoStart(autoStart.Checked, Application.ExecutablePath);
            }
            catch (Exception ex) { WriteLog("保存配置失败（" + ex.GetType().Name + "）。"); }
            monitor = new NetworkMonitor(settings, credentials);
            cancellation = new CancellationTokenSource();
            lastAction = null;
            lastTarget = null;
            SetRunning(true);
            ShowStatus(networkStatus, "正在检测互联网");
            ShowStatus(hotspotStatus, settings.KeepHotspot ? "等待检测结果" : "自动热点已关闭");
            WriteLog("监控已启动，间隔 " + settings.Interval + " 秒。");
            WriteLog(credentials.Valid || ScriptLogin.HasSavedCredentials ? "自动联网已启用，连续两次检测失败后调用。" : "填写校园网账号和密码以启用自动联网。");
            timer.Interval = settings.Interval * 1000;
            timer.Start();
            CheckNow(this, EventArgs.Empty);
        }

        private void StopMonitoring()
        {
            timer.Stop();
            cancellation.Cancel();
            if (!checking) FinishStop();
            else { run.Enabled = false; trayToggle.Enabled = false; }
        }

        private void FinishStop()
        {
            cancellation.Dispose();
            cancellation = null;
            SetRunning(false);
            ShowStatus(networkStatus, "监控已暂停");
            ShowStatus(hotspotStatus, "自动热点已暂停");
            WriteLog("监控已暂停。");
        }

        private void SetRunning(bool running)
        {
            run.Enabled = trayToggle.Enabled = true;
            run.Text = trayToggle.Text = running ? "暂停监控" : "开始监控";
            account.Enabled = password.Enabled = wifi.Enabled = campusNames.Enabled = interval.Enabled = hotspot.Enabled = autoStart.Enabled = !running;
            wifi.Enabled = campusNames.Enabled = false;
        }

        private async void CheckNow(object sender, EventArgs args)
        {
            if (checking || cancellation == null) return;
            var token = cancellation.Token;
            var activeMonitor = monitor;
            checking = true;
            try
            {
                var result = await System.Threading.Tasks.Task.Run(() => activeMonitor.Check(token), token);
                if (token.IsCancellationRequested || exiting) return;
                if (result.Target != null && result.Target != lastTarget)
                {
                    WriteLog("当前监控网卡：" + result.Target);
                    lastTarget = result.Target;
                }
                ShowStatus(networkStatus, result.Network);
                ShowStatus(hotspotStatus, result.Hotspot);
                if (result.Network == "互联网已连接") lastAction = null;
                if (result.Action != null && result.Action != lastAction)
                {
                    WriteLog(result.Action);
                    lastAction = result.Action;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { if (!exiting) WriteLog("检测失败（0x" + ex.HResult.ToString("X8") + "），下轮重试。"); }
            finally
            {
                checking = false;
                if (token.IsCancellationRequested && !exiting) FinishStop();
            }
        }

        private void ShowStatus(Label label, string text)
        {
            if (label.Text == text) return;
            label.Text = text;
            WriteLog(text);
        }

        private void WriteLog(string message)
        {
            try
            {
                string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "CampusNetworkKeeper", "logs");
                Directory.CreateDirectory(directory);
                File.AppendAllText(Path.Combine(directory, DateTime.Now.ToString("yyyy-MM-dd") + ".log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + message + Environment.NewLine,
                    System.Text.Encoding.UTF8);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            if (log.TextLength > 16000)
            {
                int start = log.Text.IndexOf('\n', 8000);
                log.Text = start >= 0 ? log.Text.Substring(start + 1) : "";
            }
            log.AppendText(DateTime.Now.ToString("HH:mm:ss") + "  " + message + Environment.NewLine);
        }

        private void HideToTray(bool notify)
        {
            tray.Visible = true;
            Hide();
            if (notify) tray.ShowBalloonTip(2500, "CAMPUS NETWORK AUTO CONNECTION", "监控正在系统托盘运行。", ToolTipIcon.Info);
        }

        private void ShowWindow()
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!exiting && cancellation != null && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                HideToTray(!startHidden);
            }
            else
            {
                exiting = true;
                timer.Stop();
                if (cancellation != null) cancellation.Cancel();
                tray.Visible = false;
            }
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                tray.Dispose();
                timer.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
