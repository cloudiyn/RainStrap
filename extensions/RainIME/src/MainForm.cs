using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;

namespace RainIME
{
    internal static class AppIcon
    {
        private static Icon shared;

        internal static Icon Shared
        {
            get
            {
                if (shared == null) shared = Create();
                return shared;
            }
        }

        private static Icon Create()
        {
            using (var bitmap = new Bitmap(32, 32))
            {
                using (Graphics graphics = Graphics.FromImage(bitmap))
                {
                    graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    graphics.Clear(Color.Transparent);
                    using (GraphicsPath path = RoundedRect(new Rectangle(1, 1, 30, 30), 8))
                    using (var brush = new SolidBrush(Color.FromArgb(79, 123, 232)))
                        graphics.FillPath(brush, path);
                    using (var font = new Font("Microsoft YaHei UI", 15f, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    using (var ink = new SolidBrush(Color.White))
                        graphics.DrawString("中", font, ink, new RectangleF(1, 2, 30, 30), format);
                }
                IntPtr handle = bitmap.GetHicon();
                return Icon.FromHandle(handle);
            }
        }

        internal static GraphicsPath RoundedRect(Rectangle bounds, int radius)
        {
            int diameter = radius * 2;
            var path = new GraphicsPath();
            if (diameter <= 0) { path.AddRectangle(bounds); return path; }
            path.AddArc(bounds.X, bounds.Y, diameter, diameter, 180, 90);
            path.AddArc(bounds.Right - diameter, bounds.Y, diameter, diameter, 270, 90);
            path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(bounds.X, bounds.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    internal sealed class CardPanel : Panel
    {
        internal CardPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Color.White;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.Clear(Parent != null ? Parent.BackColor : Color.FromArgb(244, 246, 250));
            using (GraphicsPath path = AppIcon.RoundedRect(new Rectangle(0, 0, Width - 1, Height - 1), 12))
            using (var fill = new SolidBrush(Color.White))
            using (var border = new Pen(Color.FromArgb(214, 222, 236)))
            {
                e.Graphics.FillPath(fill, path);
                e.Graphics.DrawPath(border, path);
            }
        }
    }

    internal sealed class StatusDot : Control
    {
        private Color color = Color.FromArgb(100, 116, 139);

        internal Color DotColor
        {
            get { return color; }
            set { if (color != value) { color = value; Invalidate(); } }
        }

        internal StatusDot()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Size = new Size(12, 12);
            TabStop = false;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var brush = new SolidBrush(color)) e.Graphics.FillEllipse(brush, 0, 0, Width - 1, Height - 1);
        }
    }

    internal sealed class MainForm : Form
    {
        private static readonly Color Ink = Color.FromArgb(28, 41, 66);
        private static readonly Color Muted = Color.FromArgb(91, 107, 132);
        private static readonly Color PageBack = Color.FromArgb(244, 246, 250);

        private readonly GuardWorker worker;
        private readonly SettingsManager settings;
        private readonly string dataDir, logPath;
        private readonly bool launcherMode;

        private CheckBox enabledCheck, openKeysCheck, openCursorCheck, openZoneCheck, clickShiftCheck;
        private NumericUpDown zoneWidthInput, zoneHeightInput;
        private StatusDot statusDot;
        private Label statusLabel, statusDetail, rememberedLabel, footerLabel;
        private Button forceCloseButton, openDataButton, hideButton, exitButton, setChineseButton, setEnglishButton;
        private bool loading = true;
        private bool allowClose;
        private string lastSettingsKey = "";

        internal event Action ExitRequested;
        internal event Action HideRequested;

        internal MainForm(GuardWorker worker, SettingsManager settings, string dataDir, string logPath, bool launcherMode)
        {
            this.worker = worker;
            this.settings = settings;
            this.dataDir = dataDir;
            this.logPath = logPath;
            this.launcherMode = launcherMode;

            Text = "RainIME · Roblox 输入法修复";
            Font = new Font("Microsoft YaHei UI", 9F);
            BackColor = PageBack;
            ForeColor = Ink;
            ClientSize = new Size(620, 656);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Icon = AppIcon.Shared;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96F, 96F);

            var title = new Label { Text = "Roblox 输入法修复", Font = new Font("Microsoft YaHei UI", 16F, FontStyle.Bold), ForeColor = Ink, AutoSize = true, Location = new Point(24, 16) };
            Controls.Add(title);

            var subtitle = new Label {
                Text = "只在呼出游戏内聊天框或点击输入框时启用系统输入法（微软拼音、搜狗等），其余时间自动关闭，避免中文输入法拦截游戏按键。",
                Font = new Font("Microsoft YaHei UI", 9F), ForeColor = Muted, Location = new Point(24, 54), Size = new Size(572, 36)
            };
            Controls.Add(subtitle);

            var card = new CardPanel { Location = new Point(24, 96), Size = new Size(572, 118) };
            statusDot = new StatusDot { Location = new Point(18, 21) };
            statusLabel = new Label { Text = "正在读取状态…", Font = new Font("Microsoft YaHei UI", 11.5F, FontStyle.Bold), ForeColor = Ink, Location = new Point(40, 13), Size = new Size(516, 26), AutoEllipsis = true };
            statusDetail = new Label { Text = "", Font = new Font("Microsoft YaHei UI", 8.5F), ForeColor = Muted, Location = new Point(40, 43), Size = new Size(516, 68) };
            card.Controls.Add(statusDot);
            card.Controls.Add(statusLabel);
            card.Controls.Add(statusDetail);
            Controls.Add(card);

            var timing = new GroupBox { Text = "什么时候打开输入法", Location = new Point(24, 226), Size = new Size(572, 204), ForeColor = Ink };
            openKeysCheck = AddCheck(timing, "按 Enter 或 / 呼出聊天框时", 18, 28, "Roblox 的聊天框默认用 Enter 或 / 键呼出；呼出后立刻恢复你上次使用的中英文模式。");
            openCursorCheck = AddCheck(timing, "点击输入框（文本光标）时", 18, 56, "鼠标指针变成输入框的文本光标（I 形）时点击，视为点进了输入框，会打开输入法。");
            openZoneCheck = AddCheck(timing, "点击左上角聊天按钮区域时", 18, 84, "Roblox 顶栏的聊天按钮在窗口左上角；点击这一块区域时视为呼出聊天框。在带有左上角游戏按钮的体验里可关闭。");
            clickShiftCheck = AddCheck(timing, "点击后按 Shift 切到中文时也视为在输入（兜底）", 18, 112, "如果某个输入框没能被识别出来：点击它之后马上按 Shift 把输入法切到中文，也会进入输入状态并保持输入法打开。");

            var zoneCaption = new Label { Text = "聊天按钮区域：宽", ForeColor = Muted, Font = new Font("Microsoft YaHei UI", 8.5F), AutoSize = true, Location = new Point(18, 150) };
            zoneWidthInput = new NumericUpDown { Location = new Point(136, 146), Size = new Size(64, 26), Minimum = 40, Maximum = 800, Increment = 8, TextAlign = HorizontalAlignment.Right };
            var zoneMid = new Label { Text = "高", ForeColor = Muted, Font = new Font("Microsoft YaHei UI", 8.5F), AutoSize = true, Location = new Point(210, 150) };
            zoneHeightInput = new NumericUpDown { Location = new Point(228, 146), Size = new Size(64, 26), Minimum = 24, Maximum = 600, Increment = 8, TextAlign = HorizontalAlignment.Right };
            var zoneUnit = new Label { Text = "逻辑像素，随窗口 DPI 缩放", ForeColor = Muted, Font = new Font("Microsoft YaHei UI", 8.5F), AutoSize = true, Location = new Point(300, 150) };
            var note = new Label {
                Text = "聊天框内按 Enter 发送、Esc 关闭，或点击聊天框外之后，都会记住当前中英文模式并自动关闭输入法。",
                ForeColor = Muted, Font = new Font("Microsoft YaHei UI", 8.25F), Location = new Point(18, 174), Size = new Size(540, 20)
            };
            timing.Controls.Add(zoneCaption); timing.Controls.Add(zoneWidthInput); timing.Controls.Add(zoneMid);
            timing.Controls.Add(zoneHeightInput); timing.Controls.Add(zoneUnit); timing.Controls.Add(note);
            Controls.Add(timing);

            var mode = new GroupBox { Text = "中英文模式", Location = new Point(24, 438), Size = new Size(572, 92), ForeColor = Ink };
            var modeInfo = new Label { Text = "在聊天框里切换的中英文模式会被记住，下次呼出聊天框时直接沿用。", ForeColor = Muted, Font = new Font("Microsoft YaHei UI", 8.5F), AutoSize = true, Location = new Point(18, 24) };
            rememberedLabel = new Label { Text = "上次聊天模式：中文", Font = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Bold), ForeColor = Ink, AutoSize = true, Location = new Point(18, 54) };
            setChineseButton = MakeButton(mode, "设为中文", 376, 46, 84, 30);
            setEnglishButton = MakeButton(mode, "设为英文", 468, 46, 84, 30);
            mode.Controls.Add(modeInfo); mode.Controls.Add(rememberedLabel);
            Controls.Add(mode);

            enabledCheck = new CheckBox { Text = "启用守护", AutoSize = true, Font = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Bold), ForeColor = Ink, Location = new Point(24, 546) };
            Controls.Add(enabledCheck);
            var enabledNote = new Label { Text = "关闭后不再控制输入法，恢复系统默认行为", ForeColor = Muted, Font = new Font("Microsoft YaHei UI", 8.25F), AutoSize = true, Location = new Point(116, 550) };
            Controls.Add(enabledNote);

            forceCloseButton = MakeButton(this, "立即关闭输入法", 24, 584, 150, 34);
            openDataButton = MakeButton(this, "打开数据目录", 182, 584, 120, 34);
            hideButton = MakeButton(this, "隐藏到托盘", 310, 584, 110, 34);
            exitButton = MakeButton(this, "退出", 496, 584, 100, 34);

            footerLabel = new Label {
                Text = (launcherMode ? "扩展模式：由 RainStrap 扩展总控启动（启动器退出时自动结束）" : "扩展模式：独立运行 · 可放入 RainStrapData\\Expand\\RainIME 作为 RainStrap 扩展使用"),
                ForeColor = Muted, Font = new Font("Microsoft YaHei UI", 8.25F), Location = new Point(24, 628), Size = new Size(572, 18), AutoEllipsis = true
            };
            Controls.Add(footerLabel);

            var tips = new ToolTip();
            tips.SetToolTip(zoneWidthInput, "左上角聊天按钮区域的宽度（逻辑像素）");
            tips.SetToolTip(zoneHeightInput, "左上角聊天按钮区域的高度（逻辑像素）");
            tips.SetToolTip(forceCloseButton, "立即关闭当前 Roblox 窗口的输入法并记住当前中英文模式");
            tips.SetToolTip(rememberedLabel, "下次呼出聊天框时会自动恢复到这个中英文模式");
            tips.SetToolTip(openDataButton, dataDir);

            openKeysCheck.CheckedChanged += OnControlChanged;
            openCursorCheck.CheckedChanged += OnControlChanged;
            openZoneCheck.CheckedChanged += OnControlChanged;
            clickShiftCheck.CheckedChanged += OnControlChanged;
            zoneWidthInput.ValueChanged += OnControlChanged;
            zoneHeightInput.ValueChanged += OnControlChanged;
            enabledCheck.CheckedChanged += OnControlChanged;
            forceCloseButton.Click += delegate { worker.RequestForceClose(); forceCloseButton.Enabled = false; };
            openDataButton.Click += delegate { try { Process.Start("explorer.exe", "\"" + dataDir + "\""); } catch (Exception) { } };
            hideButton.Click += delegate { if (HideRequested != null) HideRequested(); };
            exitButton.Click += delegate { if (ExitRequested != null) ExitRequested(); };
            setChineseButton.Click += delegate { worker.RequestRemembered(true); };
            setEnglishButton.Click += delegate { worker.RequestRemembered(false); };

            FormClosing += delegate(object sender, FormClosingEventArgs e)
            {
                if (!allowClose && e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    if (HideRequested != null) HideRequested();
                }
            };

            LoadFromSettings(settings.Get());
            loading = false;
        }

        internal void AllowClose() { allowClose = true; }

        private static CheckBox AddCheck(Control parent, string text, int x, int y, string tip)
        {
            var check = new CheckBox { Text = text, AutoSize = true, Location = new Point(x, y), ForeColor = Ink };
            parent.Controls.Add(check);
            var tooltip = new ToolTip();
            tooltip.SetToolTip(check, tip);
            return check;
        }

        private static Button MakeButton(Control parent, string text, int x, int y, int width, int height)
        {
            var button = new Button {
                Text = text, Location = new Point(x, y), Size = new Size(width, height), FlatStyle = FlatStyle.System, UseVisualStyleBackColor = true, Cursor = Cursors.Hand
            };
            parent.Controls.Add(button);
            return button;
        }

        private void LoadFromSettings(ExtensionSettings value)
        {
            bool previous = loading;
            loading = true;
            try
            {
                enabledCheck.Checked = value.Enabled;
                openKeysCheck.Checked = value.OpenOnChatKeys;
                openCursorCheck.Checked = value.OpenOnTextCursorClick;
                openZoneCheck.Checked = value.OpenOnChatZoneClick;
                clickShiftCheck.Checked = value.ClickThenShift;
                zoneWidthInput.Value = Math.Max(zoneWidthInput.Minimum, Math.Min(zoneWidthInput.Maximum, value.ChatZoneWidth));
                zoneHeightInput.Value = Math.Max(zoneHeightInput.Minimum, Math.Min(zoneHeightInput.Maximum, value.ChatZoneHeight));
                lastSettingsKey = KeyOf(value);
            }
            finally { loading = previous; }
        }

        private static string KeyOf(ExtensionSettings value)
        {
            return (value.Enabled ? "1" : "0") + (value.OpenOnChatKeys ? "1" : "0") + (value.OpenOnTextCursorClick ? "1" : "0") +
                (value.OpenOnChatZoneClick ? "1" : "0") + (value.ClickThenShift ? "1" : "0") + "|" + value.ChatZoneWidth + "|" + value.ChatZoneHeight;
        }

        private void OnControlChanged(object sender, EventArgs e)
        {
            if (loading) return;
            bool enabled = enabledCheck.Checked, keys = openKeysCheck.Checked, cursor = openCursorCheck.Checked, zone = openZoneCheck.Checked, clickShift = clickShiftCheck.Checked;
            int width = (int)zoneWidthInput.Value, height = (int)zoneHeightInput.Value;
            ExtensionSettings updated = settings.Update(delegate(ExtensionSettings s)
            {
                s.Enabled = enabled; s.OpenOnChatKeys = keys; s.OpenOnTextCursorClick = cursor; s.OpenOnChatZoneClick = zone; s.ClickThenShift = clickShift;
                s.ChatZoneWidth = width; s.ChatZoneHeight = height;
            });
            worker.ApplySettings(updated);
            lastSettingsKey = KeyOf(updated);
        }

        /// <summary>Called from the UI timer with the latest settings snapshot; refreshes controls changed elsewhere (tray, launcher-managed file).</summary>
        internal void SyncSettings(ExtensionSettings value)
        {
            string key = KeyOf(value);
            if (key != lastSettingsKey) LoadFromSettings(value);
        }

        /// <summary>Called from the UI timer with the latest guard state.</summary>
        internal void UpdateStatus(GuardSnapshot snapshot, bool enabled)
        {
            Color dot;
            string title;
            if (!enabled)
            {
                dot = Color.FromArgb(148, 163, 184);
                title = "守护已暂停 · 输入法由系统管理";
            }
            else if (snapshot.State == GuardState.Playing)
            {
                dot = Color.FromArgb(34, 197, 94);
                title = "守护中 · 游戏中：输入法已关闭（" + (snapshot.RememberedChinese ? "记住中文" : "记住英文") + "）";
            }
            else if (snapshot.State == GuardState.Input)
            {
                dot = Color.FromArgb(245, 158, 11);
                title = "输入中 · " + (snapshot.RememberedChinese ? "中文模式" : "英文模式");
            }
            else
            {
                dot = Color.FromArgb(59, 130, 246);
                title = "守护中 · 等待 Roblox Player 启动";
            }
            statusDot.DotColor = dot;
            if (statusLabel.Text != title) statusLabel.Text = title;
            string detail = "最近状态：" + (snapshot.Status ?? "") + Environment.NewLine +
                "前台窗口：" + (String.IsNullOrEmpty(snapshot.ForegroundProcess) ? "—" : snapshot.ForegroundProcess) +
                "  ·  窗口输入法：" + ImeNative.DescribeLayout(snapshot.CurrentLayout.ToInt64()) +
                (snapshot.CurrentLayout != IntPtr.Zero ? " " + Hex(snapshot.CurrentLayout) : "") +
                "  ·  中英文：" + (snapshot.ImeStateText ?? "—") + Environment.NewLine +
                "进入 Roblox 前记录的输入法：" + ImeNative.DescribeLayout(snapshot.PreferredLayout.ToInt64());
            if (statusDetail.Text != detail) statusDetail.Text = detail;
            string remembered = "上次聊天模式：" + (snapshot.RememberedChinese ? "中文" : "英文");
            if (rememberedLabel.Text != remembered) rememberedLabel.Text = remembered;
            forceCloseButton.Enabled = enabled && snapshot.State != GuardState.Outside;
        }

        private static string Hex(IntPtr value) { return "0x" + ((ulong)value.ToInt64()).ToString("X8"); }
    }
}
