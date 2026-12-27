using System;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace RainIME
{
    /// <summary>
    /// ApplicationContext for the tray application: owns the settings form, the tray icon, the
    /// input hooks (installed on this UI thread only while Roblox Player runs) and the guard worker.
    /// </summary>
    internal sealed class RainAppContext : ApplicationContext
    {
        private const int MaxTipLength = 63;
        private readonly GuardWorker worker;
        private readonly SettingsManager settings;
        private readonly MainForm form;
        private readonly NotifyIcon tray;
        private readonly ToolStripMenuItem enabledItem;
        private readonly InputHooks hooks;
        private readonly System.Windows.Forms.Timer timer;
        private readonly string logPath;
        private bool exiting, hookWarned, balloonShown;

        internal RainAppContext(GuardWorker worker, SettingsManager settings, string dataDir, string logPath, bool launcherMode, bool startHidden)
        {
            this.worker = worker;
            this.settings = settings;
            this.logPath = logPath;
            form = new MainForm(worker, settings, dataDir, logPath, launcherMode);
            form.ExitRequested += Exit;
            form.HideRequested += delegate { form.Hide(); ShowBalloonOnce(); };

            var menu = new ContextMenuStrip();
            menu.Items.Add("打开设置", null, delegate { ShowForm(); });
            enabledItem = new ToolStripMenuItem("启用守护") { CheckOnClick = true };
            enabledItem.Click += delegate
            {
                bool enabled = enabledItem.Checked;
                ExtensionSettings updated = settings.Update(delegate(ExtensionSettings s) { s.Enabled = enabled; });
                worker.ApplySettings(updated);
            };
            menu.Items.Add(enabledItem);
            menu.Items.Add("立即关闭输入法", null, delegate { worker.RequestForceClose(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出 RainIME", null, delegate { Exit(); });

            tray = new NotifyIcon { Icon = AppIcon.Shared, Text = "RainIME", ContextMenuStrip = menu, Visible = true };
            tray.DoubleClick += delegate { ShowForm(); };

            hooks = new InputHooks(worker.PostKey, worker.PostClick, logPath);
            timer = new System.Windows.Forms.Timer { Interval = 300 };
            timer.Tick += delegate { Poll(); };
            timer.Start();
            Poll();
            if (!startHidden) ShowForm();
        }

        private void ShowForm()
        {
            if (exiting) return;
            if (!form.Visible) form.Show();
            if (form.WindowState == FormWindowState.Minimized) form.WindowState = FormWindowState.Normal;
            form.Activate();
            form.BringToFront();
        }

        private void ShowBalloonOnce()
        {
            if (balloonShown) return;
            balloonShown = true;
            try { tray.ShowBalloonTip(1500, "RainIME", "仍在后台守护 Roblox 输入法，双击托盘图标可重新打开设置。", ToolTipIcon.Info); }
            catch (Exception) { }
        }

        private void Poll()
        {
            if (exiting) return;
            if (worker.HasStopped) { Exit(); return; }
            try
            {
                ExtensionSettings current = settings.Get();
                GuardSnapshot snapshot = worker.GetSnapshot();
                form.SyncSettings(current);
                if (form.Visible) form.UpdateStatus(snapshot, current.Enabled);
                if (enabledItem.Checked != current.Enabled) enabledItem.Checked = current.Enabled;
                string shortState = !current.Enabled ? "已暂停"
                    : snapshot.State == GuardState.Playing ? "游戏中 · 输入法关闭"
                    : snapshot.State == GuardState.Input ? "输入中 · " + (snapshot.RememberedChinese ? "中文" : "英文")
                    : "等待 Roblox";
                string tip = "RainIME · " + shortState;
                if (tip.Length > MaxTipLength) tip = tip.Substring(0, MaxTipLength);
                if (tray.Text != tip) tray.Text = tip;

                bool needHooks = current.Enabled && worker.RobloxRunning;
                if (needHooks && !hooks.Installed)
                {
                    if (hooks.Install()) { hookWarned = false; Log.Write(logPath, "input hooks installed"); }
                    else if (!hookWarned) { hookWarned = true; Log.Write(logPath, "input hook installation failed; will retry"); }
                }
                else if (!needHooks && hooks.Installed) { hooks.Uninstall(); Log.Write(logPath, "input hooks removed"); }
                else if (!needHooks) hookWarned = false;
            }
            catch (Exception error) { Log.Write(logPath, "poll: " + error.Message); }
        }

        private void Exit()
        {
            if (exiting) return;
            exiting = true;
            try { timer.Stop(); } catch (Exception) { }
            try { hooks.Dispose(); } catch (Exception) { }
            try { worker.Dispose(); } catch (Exception) { }
            try { tray.Visible = false; tray.Dispose(); } catch (Exception) { }
            try { form.AllowClose(); form.Close(); form.Dispose(); } catch (Exception) { }
            ExitThread();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { timer.Stop(); timer.Dispose(); } catch (Exception) { }
                try { hooks.Dispose(); } catch (Exception) { }
                try { worker.Dispose(); } catch (Exception) { }
                try { tray.Visible = false; tray.Dispose(); } catch (Exception) { }
            }
            base.Dispose(disposing);
        }
    }

    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            bool createdNew;
            using (var mutex = new Mutex(true, "Local\\RainIME.SingleInstance", out createdNew))
            {
                if (!createdNew)
                {
                    MessageBox.Show("RainIME 已在运行，请查看系统托盘图标。", "RainIME", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return 0;
                }

                string exeDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
                string dataDir = Environment.GetEnvironmentVariable("RAINSTRAP_IME_DATA");
                if (String.IsNullOrEmpty(dataDir))
                    dataDir = IsRainStrapExtensionFolder(exeDir) ? exeDir : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RainIME");
                try { Directory.CreateDirectory(dataDir); } catch (Exception) { }

                string settingsPath = Environment.GetEnvironmentVariable("RAINSTRAP_IME_SETTINGS");
                if (String.IsNullOrEmpty(settingsPath)) settingsPath = Path.Combine(dataDir, "settings.json");
                string stopFile = Environment.GetEnvironmentVariable("RAINSTRAP_IME_STOP_FILE") ?? "";
                string telemetryPath = Environment.GetEnvironmentVariable("RAINSTRAP_IME_TELEMETRY") ?? "";
                int launcherPid;
                Int32.TryParse(Environment.GetEnvironmentVariable("RAINSTRAP_IME_LAUNCHER_PID") ?? "", out launcherPid);
                if (launcherPid < 0) launcherPid = 0;
                bool launcherMode = launcherPid > 0;
                bool startHidden = launcherMode || Environment.GetEnvironmentVariable("RAINSTRAP_IME_HIDE_PANEL") == "1";
                string logPath = Path.Combine(dataDir, "RainIME.log");

                if (!String.IsNullOrEmpty(stopFile))
                {
                    try { if (File.Exists(stopFile)) { Log.Write(logPath, "stop file exists at startup; exiting"); return 0; } }
                    catch (Exception) { }
                }

                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e) { Log.Write(logPath, "ui exception: " + e.Exception); };
                AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e) { Log.Write(logPath, "unhandled exception: " + e.ExceptionObject); };
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                var manager = new SettingsManager(settingsPath, logPath);
                var worker = new GuardWorker(manager, logPath, stopFile, telemetryPath, launcherPid);
                worker.Start();
                Log.Write(logPath, "RainIME started; data=" + dataDir + " settings=" + settingsPath + " launcher=" + (launcherMode ? launcherPid.ToString() : "none"));
                using (var context = new RainAppContext(worker, manager, dataDir, logPath, launcherMode, startHidden))
                    Application.Run(context);
                return 0;
            }
        }

        private static bool IsRainStrapExtensionFolder(string exeDir)
        {
            try
            {
                string trimmed = exeDir.TrimEnd(Path.DirectorySeparatorChar);
                string parent = Path.GetFileName(Path.GetDirectoryName(trimmed) ?? "");
                string leaf = Path.GetFileName(trimmed);
                return String.Equals(parent, "Expand", StringComparison.OrdinalIgnoreCase) && String.Equals(leaf, "RainIME", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception) { return false; }
        }
    }
}
