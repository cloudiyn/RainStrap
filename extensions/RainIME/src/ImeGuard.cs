using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace RainIME
{
    internal enum GuardState
    {
        Outside = 0,
        Playing = 1,
        Input = 2
    }

    internal enum GuardTrigger
    {
        None = 0,
        EnterKey = 1,
        SlashKey = 2,
        TextCursorClick = 3,
        ChatZoneClick = 4,
        ClickThenShift = 5
    }

    internal sealed class GuardOptions
    {
        internal bool Enabled = true;
        internal bool OpenOnChatKeys = true;
        internal bool OpenOnTextCursorClick = true;
        internal bool OpenOnChatZoneClick = true;
        internal bool ClickThenShift = true;
        internal int ClickThenShiftMs = 2500;
    }

    internal sealed class GuardSnapshot
    {
        internal GuardState State;
        internal GuardTrigger Trigger;
        internal string Status = "";
        internal bool RememberedChinese;
        internal IntPtr PreferredLayout, CurrentLayout, Window;
        internal int LastOpen = -1, LastConv = -1;
        internal bool LayoutPending;
        internal string ForegroundProcess = "";
        internal string ImeStateText = "";
    }

    /// <summary>
    /// The chat-centric input method state machine for Roblox Player:
    /// <list type="bullet">
    /// <item><b>Playing</b>: Roblox Player is in front and no text input is active. The user's
    /// system IME layout is kept, but the IME is forced closed (open=0, conversion language=0)
    /// so WASD / Shift / Space go straight to the game.</item>
    /// <item><b>Input</b>: the in-game chat box or another text box was invoked (Enter or "/",
    /// a click on a text caret, or a click on the top-left chat button area, or the user turned
    /// the IME on right after clicking). The remembered Chinese/English mode is restored and the
    /// user's own system IME (Microsoft Pinyin, Sogou, ...) does the typing.</item>
    /// <item><b>Outside</b>: no Roblox Player window in front; nothing is touched.</item>
    /// </list>
    /// Leaving Input (Enter send, Esc, click outside the chat box, alt-tab) remembers the current
    /// Chinese/English mode and closes the IME again. All Win32 access goes through
    /// <see cref="IGuardEnvironment"/>, so the whole machine is testable with a fake environment.
    /// </summary>
    internal sealed class ImeGuard
    {
        internal const int MaxLayoutAttempts = 3;
        internal const int LayoutRetryMs = 450;
        internal const int MaintainBudget = 6;
        internal const int MaintainIntervalMs = 700;
        internal const int EnforceCooldownMs = 180;
        internal const int VkReturn = 0x0D;
        internal const int VkEscape = 0x1B;
        internal const int VkOem2 = 0xBF;

        private static readonly HashSet<string> ShellProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "explorer", "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost", "SearchApp", "SearchUI", "LockApp",
            "TextInputHost", "ApplicationFrameHost", "ShellHost", "LogonUI", "CredentialUIBroker", "RainStrap", "RainStrap.Core"
        };
        private static readonly string SelfProcessName = Process.GetCurrentProcess().ProcessName;

        private readonly IGuardEnvironment env;
        private readonly Func<long> clock;
        private GuardOptions options = new GuardOptions();
        private GuardState state = GuardState.Outside;
        private IntPtr window, preferredLayout, settledLayout, layoutTarget, lastForeground;
        private bool layoutPending, rememberedChinese;
        private int layoutAttempts, maintainLeft, lastOpen = -1, lastConv = -1;
        private long nextLayoutAt, nextMaintainAt, nextEnforceAt, lastClickAt = long.MinValue / 4;
        private GuardTrigger trigger = GuardTrigger.None;
        private string status = "等待 Roblox Player 启动";

        internal event Action RememberedChanged;

        internal ImeGuard(IGuardEnvironment environment, Func<long> clockMilliseconds, bool rememberedChinese)
        {
            if (environment == null) throw new ArgumentNullException("environment");
            env = environment;
            this.rememberedChinese = rememberedChinese;
            if (clockMilliseconds != null) clock = clockMilliseconds;
            else
            {
                Stopwatch watch = Stopwatch.StartNew();
                clock = delegate { return watch.ElapsedMilliseconds; };
            }
        }

        internal GuardState State { get { return state; } }
        internal GuardTrigger Trigger { get { return trigger; } }
        internal string Status { get { return status; } }
        internal bool RememberedChinese { get { return rememberedChinese; } }
        internal IntPtr PreferredLayout { get { return preferredLayout; } }
        internal IntPtr Window { get { return window; } }

        internal static bool IsRobloxPlayerProcess(string name)
        {
            return String.Equals(name, "RobloxPlayerBeta", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(name, "RobloxPlayer", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsRobloxProcess(string name)
        {
            return !String.IsNullOrEmpty(name) && name.StartsWith("Roblox", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsShellProcess(string name)
        {
            return String.IsNullOrEmpty(name) || ShellProcesses.Contains(name) || String.Equals(name, SelfProcessName, StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsLearnableProcess(string name)
        {
            return !IsRobloxProcess(name) && !IsShellProcess(name);
        }

        internal void UpdateOptions(GuardOptions value)
        {
            options = value ?? new GuardOptions();
        }

        /// <summary>
        /// Called when the extension exits: hand the IME back on the Roblox window in the remembered
        /// mode so the system behaves as if the guard had never been there.
        /// </summary>
        internal void Shutdown()
        {
            if (state != GuardState.Outside && window != IntPtr.Zero && env.IsWindow(window))
            {
                int open = env.ReadImeOpen(window);
                int conv = env.ReadConversionMode(window);
                ApplyNative(window, rememberedChinese, open, conv);
            }
            state = GuardState.Outside;
            window = IntPtr.Zero;
            trigger = GuardTrigger.None;
            layoutPending = false;
            lastOpen = -1;
            lastConv = -1;
            status = "已退出";
        }

        internal void SetRemembered(bool chinese, bool persist)
        {
            if (rememberedChinese == chinese) return;
            rememberedChinese = chinese;
            if (persist) RaiseRememberedChanged();
        }

        // ------------------------------------------------------------------ polling

        internal void Tick()
        {
            long now = clock();
            IntPtr fg = env.ForegroundWindow;
            if (fg == IntPtr.Zero)
            {
                if (state != GuardState.Outside) Leave();
                return;
            }
            bool roblox = IsRobloxPlayerProcess(env.ProcessName(fg));
            if (!roblox)
            {
                if (state != GuardState.Outside) Leave();
                if (IsLearnableProcess(env.ProcessName(fg))) Learn(fg);
                lastForeground = fg;
                return;
            }
            lastForeground = fg;
            if (!options.Enabled)
            {
                if (state != GuardState.Outside) Leave();
                return;
            }
            if (state == GuardState.Outside) { EnterRoblox(fg, now); return; }
            if (fg != window) { Leave(); EnterRoblox(fg, now); return; }

            int open = env.ReadImeOpen(fg);
            int conv = env.ReadConversionMode(fg);
            lastOpen = open; lastConv = conv;
            MaintainLayout(fg, now);
            bool? native = IsNative(open, conv);

            if (state == GuardState.Playing)
            {
                if (native == true)
                {
                    if (options.ClickThenShift && options.ClickThenShiftMs > 0 && now >= lastClickAt && now - lastClickAt <= options.ClickThenShiftMs)
                    {
                        // The user clicked (likely into a text box we could not recognise) and then
                        // switched the IME to Chinese: accept it as text input and keep the mode.
                        rememberedChinese = true;
                        EnterInput(fg, now, GuardTrigger.ClickThenShift, false);
                        RaiseRememberedChanged();
                        return;
                    }
                    if (now >= nextEnforceAt)
                    {
                        ApplyNative(fg, false, open, conv);
                        lastOpen = 0;
                        if (conv >= 0) lastConv = conv & ~3;
                        nextEnforceAt = now + EnforceCooldownMs;
                        status = "游戏中 · 输入法已自动关闭";
                    }
                }
                else if (open == 0 && conv >= 0 && (conv & 3) != 0 && now >= nextEnforceAt)
                {
                    ApplyNative(fg, false, open, conv);
                    lastConv = conv & ~3;
                    nextEnforceAt = now + EnforceCooldownMs;
                }
            }
            else if (state == GuardState.Input)
            {
                if (native.HasValue && native.Value != rememberedChinese)
                {
                    rememberedChinese = native.Value;
                    status = "输入状态 · 已切换为" + (rememberedChinese ? "中文" : "英文") + "模式并记住";
                    RaiseRememberedChanged();
                }
            }
        }

        // ------------------------------------------------------------------ input events (worker thread)

        internal void OnKeyDown(int virtualKey, bool ctrl, bool alt, bool shift)
        {
            if (!options.Enabled || state == GuardState.Outside || window == IntPtr.Zero) return;
            if (env.ForegroundWindow != window) return;
            long now = clock();
            if (state == GuardState.Playing)
            {
                if (!options.OpenOnChatKeys || ctrl || alt) return;
                if (virtualKey == VkReturn) EnterInput(window, now, GuardTrigger.EnterKey, true);
                else if (virtualKey == VkOem2 && !shift) EnterInput(window, now, GuardTrigger.SlashKey, true);
            }
            else if (state == GuardState.Input)
            {
                if (ctrl || alt) return;
                if (virtualKey == VkReturn) LeaveInput(window, now, "Enter 发送");
                else if (virtualKey == VkEscape) LeaveInput(window, now, "Esc 关闭");
            }
        }

        internal void OnLeftClick(int screenX, int screenY, IntPtr cursorHandle)
        {
            if (!options.Enabled || state == GuardState.Outside || window == IntPtr.Zero) return;
            if (env.ForegroundWindow != window) return;
            long now = clock();
            bool textCursor = cursorHandle != IntPtr.Zero && env.IsTextCursor(cursorHandle);
            bool chatZone = env.IsChatZonePoint(window, screenX, screenY);
            if (state == GuardState.Playing)
            {
                lastClickAt = now;
                if (textCursor && options.OpenOnTextCursorClick) EnterInput(window, now, GuardTrigger.TextCursorClick, true);
                else if (chatZone && options.OpenOnChatZoneClick) EnterInput(window, now, GuardTrigger.ChatZoneClick, true);
            }
            else if (state == GuardState.Input)
            {
                if (!textCursor && !chatZone) LeaveInput(window, now, "点击到聊天框外");
            }
        }

        internal string ForceClose()
        {
            long now = clock();
            if (state == GuardState.Outside || window == IntPtr.Zero || !env.IsWindow(window))
            {
                status = "当前没有 Roblox Player 窗口";
                return status;
            }
            int open = env.ReadImeOpen(window), conv = env.ReadConversionMode(window);
            bool? native = IsNative(open, conv);
            if (native.HasValue && native.Value != rememberedChinese)
            {
                rememberedChinese = native.Value;
                RaiseRememberedChanged();
            }
            ApplyNative(window, false, open, conv);
            if (state == GuardState.Input) { state = GuardState.Playing; trigger = GuardTrigger.None; }
            nextEnforceAt = now + EnforceCooldownMs;
            status = "已立即关闭输入法 · 记住" + (rememberedChinese ? "中文" : "英文") + "模式";
            return status;
        }

        internal GuardSnapshot Snapshot()
        {
            var snapshot = new GuardSnapshot {
                State = state, Trigger = trigger, Status = status, RememberedChinese = rememberedChinese,
                PreferredLayout = preferredLayout, Window = window, LayoutPending = layoutPending,
                LastOpen = lastOpen, LastConv = lastConv
            };
            try
            {
                if (window != IntPtr.Zero && env.IsWindow(window))
                {
                    snapshot.CurrentLayout = env.WindowLayout(window);
                    snapshot.ForegroundProcess = env.ProcessName(window);
                }
                if (lastOpen >= 0)
                {
                    bool? native = IsNative(lastOpen, lastConv);
                    snapshot.ImeStateText = native.HasValue ? (native.Value ? "中文（开启）" : "英文（关闭）") : "未知";
                }
                else snapshot.ImeStateText = state == GuardState.Outside ? "—" : "未知";
            }
            catch (Exception) { }
            return snapshot;
        }

        // ------------------------------------------------------------------ state helpers

        private void Learn(IntPtr fg)
        {
            IntPtr layout = env.WindowLayout(fg);
            if (layout != IntPtr.Zero) preferredLayout = layout;
        }

        private void EnterRoblox(IntPtr fg, long now)
        {
            state = GuardState.Playing;
            window = fg;
            trigger = GuardTrigger.None;
            layoutPending = false;
            maintainLeft = MaintainBudget;
            nextMaintainAt = now + MaintainIntervalMs;
            lastClickAt = long.MinValue / 4;

            IntPtr current = env.WindowLayout(fg);
            settledLayout = current;
            long[] configured = ConfiguredLayouts();
            IntPtr target = preferredLayout;
            if (target == IntPtr.Zero || !Contains(configured, target))
            {
                if (current != IntPtr.Zero && Contains(configured, current)) target = current;
                else if (configured.Length > 0) target = new IntPtr(configured[0]);
                else target = current;
            }
            if (target != IntPtr.Zero && !env.IsIme(target))
            {
                // Prefer an installed CJK input method so chat can actually use the user's IME.
                IntPtr ime = FirstIme(configured);
                if (ime != IntPtr.Zero) target = ime;
            }
            if (target != IntPtr.Zero && Contains(configured, target)) preferredLayout = target;
            if (current != IntPtr.Zero && target != IntPtr.Zero && current != target) StartLayout(fg, target, now);

            int open = env.ReadImeOpen(fg);
            int conv = env.ReadConversionMode(fg);
            ApplyNative(fg, false, open, conv);
            lastOpen = 0;
            lastConv = conv >= 0 ? conv & ~3 : -1;
            nextEnforceAt = now + EnforceCooldownMs;
            status = "游戏中 · 输入法已关闭（Enter 或 / 呼出聊天框）";
        }

        private void EnterInput(IntPtr fg, long now, GuardTrigger reason, bool applyRemembered)
        {
            state = GuardState.Input;
            trigger = reason;
            if (applyRemembered)
            {
                int open = env.ReadImeOpen(fg);
                int conv = env.ReadConversionMode(fg);
                ApplyNative(fg, rememberedChinese, open, conv);
                lastOpen = rememberedChinese ? 1 : 0;
                lastConv = conv < 0 ? -1 : ((conv & ~3) | (rememberedChinese ? 1 : 0));
            }
            status = "输入状态 · " + (rememberedChinese ? "中文模式" : "英文模式") + TriggerText(reason);
        }

        private void LeaveInput(IntPtr fg, long now, string reason)
        {
            int open = env.ReadImeOpen(fg);
            int conv = env.ReadConversionMode(fg);
            bool? native = IsNative(open, conv);
            if (native.HasValue && native.Value != rememberedChinese)
            {
                rememberedChinese = native.Value;
                RaiseRememberedChanged();
            }
            ApplyNative(fg, false, open, conv);
            state = GuardState.Playing;
            trigger = GuardTrigger.None;
            nextEnforceAt = now + EnforceCooldownMs;
            lastOpen = 0;
            lastConv = conv < 0 ? -1 : conv & ~3;
            status = "游戏中 · 输入法已关闭（" + reason + "）· 记住" + (rememberedChinese ? "中文" : "英文") + "模式";
        }

        private void Leave()
        {
            if (window != IntPtr.Zero && env.IsWindow(window))
            {
                if (state == GuardState.Input)
                {
                    int open = env.ReadImeOpen(window);
                    int conv = env.ReadConversionMode(window);
                    bool? native = IsNative(open, conv);
                    if (native.HasValue && native.Value != rememberedChinese)
                    {
                        rememberedChinese = native.Value;
                        RaiseRememberedChanged();
                    }
                    ApplyNative(window, false, open, conv);
                }
                else if (state == GuardState.Playing && !options.Enabled)
                {
                    // Guard switched off while Roblox is in front: hand the IME back to the user.
                    int open = env.ReadImeOpen(window);
                    int conv = env.ReadConversionMode(window);
                    ApplyNative(window, rememberedChinese, open, conv);
                }
            }
            state = GuardState.Outside;
            window = IntPtr.Zero;
            trigger = GuardTrigger.None;
            layoutPending = false;
            lastOpen = -1;
            lastConv = -1;
            status = options.Enabled ? "等待 Roblox Player 启动" : "守护已暂停";
        }

        // ------------------------------------------------------------------ layout maintenance

        private void StartLayout(IntPtr fg, IntPtr target, long now)
        {
            layoutPending = true;
            layoutTarget = target;
            layoutAttempts = 1;
            nextLayoutAt = now + LayoutRetryMs;
            env.RequestLayout(fg, target);
        }

        private void MaintainLayout(IntPtr fg, long now)
        {
            IntPtr current = env.WindowLayout(fg);
            if (current == IntPtr.Zero) return;
            if (layoutPending)
            {
                if (current == layoutTarget) { layoutPending = false; settledLayout = current; return; }
                long[] configured = ConfiguredLayouts();
                if (Contains(configured, current)) { layoutPending = false; settledLayout = current; return; }
                if (now < nextLayoutAt) return;
                if (layoutAttempts >= MaxLayoutAttempts) { layoutPending = false; settledLayout = current; return; }
                env.RequestLayout(fg, layoutTarget);
                layoutAttempts++;
                nextLayoutAt = now + LayoutRetryMs;
                return;
            }
            if (now < nextMaintainAt) return;
            nextMaintainAt = now + MaintainIntervalMs;
            if (current == settledLayout) return;
            long[] layouts = ConfiguredLayouts();
            if (Contains(layouts, current)) { settledLayout = current; return; } // user switched to one of their own layouts
            if (maintainLeft <= 0) return;
            IntPtr target = preferredLayout;
            if (target == IntPtr.Zero || !Contains(layouts, target)) target = layouts.Length > 0 ? new IntPtr(layouts[0]) : IntPtr.Zero;
            if (target == IntPtr.Zero || target == current) return;
            maintainLeft--;
            StartLayout(fg, target, now);
        }

        // ------------------------------------------------------------------ IME state helpers

        /// <summary>true = native (Chinese/Japanese/Korean) mode, false = English, null = unknown.</summary>
        internal static bool? IsNative(int open, int conversionMode)
        {
            if (open < 0) return null;
            if (open == 0) return false;
            if (conversionMode < 0) return true;
            return (conversionMode & 3) != 0;
        }

        private void ApplyNative(IntPtr fg, bool chinese, int open, int conv)
        {
            if (open < 0 && conv < 0) return;
            if (chinese)
            {
                if (open >= 0 && open != 1) env.WriteImeOpen(fg, true);
                if (conv >= 0 && (conv & 3) == 0) env.WriteConversionMode(fg, (conv & ~3) | 1);
            }
            else
            {
                if (open >= 0 && open != 0) env.WriteImeOpen(fg, false);
                if (conv >= 0 && (conv & 3) != 0) env.WriteConversionMode(fg, conv & ~3);
            }
        }

        private void RaiseRememberedChanged()
        {
            Action handler = RememberedChanged;
            if (handler != null) { try { handler(); } catch (Exception) { } }
        }

        private static string TriggerText(GuardTrigger value)
        {
            switch (value)
            {
                case GuardTrigger.EnterKey: return "（Enter 呼出聊天框）";
                case GuardTrigger.SlashKey: return "（/ 呼出聊天框）";
                case GuardTrigger.TextCursorClick: return "（点击输入框）";
                case GuardTrigger.ChatZoneClick: return "（点击聊天按钮区域）";
                case GuardTrigger.ClickThenShift: return "（点击后切到中文）";
                default: return "";
            }
        }

        private long[] ConfiguredLayouts()
        {
            try { return env.ConfiguredLayouts() ?? new long[0]; }
            catch (Exception) { return new long[0]; }
        }

        private static bool Contains(long[] values, IntPtr layout)
        {
            if (layout == IntPtr.Zero) return false;
            long target = layout.ToInt64();
            for (int i = 0; i < values.Length; i++) if (values[i] == target) return true;
            return false;
        }

        private IntPtr FirstIme(long[] configured)
        {
            for (int i = 0; i < configured.Length; i++)
            {
                IntPtr layout = new IntPtr(configured[i]);
                if (env.IsIme(layout)) return layout;
            }
            return IntPtr.Zero;
        }
    }
}
