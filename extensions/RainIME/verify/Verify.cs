using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace RainIME
{
    /// <summary>
    /// Standalone checks for RainIME. Compiles together with the non-UI sources in
    /// extensions/RainIME/src. Offline checks drive ImeGuard through a fake environment and test
    /// the settings/telemetry code against temporary files. The native probe creates a throw-away
    /// window in a child process (this EXE with --probe-ime) and exercises the real WM_IME_CONTROL
    /// open/conversion-mode calls on that window only; it never loads or unloads keyboard layouts.
    /// </summary>
    internal static class VerifyProgram
    {
        private const long Chinese = 0x08040804L;
        private const long English = 0x04090409L;
        private const long Japanese = 0x04110411L;
        private const long Wubi = 0xE0200804L;
        private const long German = 0x04070407L;
        private static int passed;

        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            if (args.Length >= 2 && args[0] == "--probe-ime") return ProbeMain(args[1]);
            bool native = true;
            foreach (string arg in args) if (arg == "--no-native") native = false;
            try
            {
                CheckStatics();
                CheckEnterRobloxAndLayoutRestore();
                CheckAccidentalActivation();
                CheckEnterChatAndRememberedMode();
                CheckSlashAndEnterRules();
                CheckClickTriggers();
                CheckClickThenShiftFallback();
                CheckLeaveAndShells();
                CheckFallbackLayoutChoice();
                CheckTransientLayoutMaintenance();
                CheckLayoutRetryAndFailure();
                CheckForceCloseDisabledShutdown();
                CheckTriggerToggles();
                CheckSettingsAndTelemetry();
                if (native) CheckNativeImeProbe();
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("FAIL " + error.Message);
                Console.Error.WriteLine(error.StackTrace);
                return 1;
            }
            Console.WriteLine("TOTAL " + passed + " checks passed" + (native ? " (offline + native IME probe)" : " (offline only)"));
            return 0;
        }

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("检查失败：" + message);
            passed++;
            Console.WriteLine("PASS " + message);
        }

        private static void Info(string message)
        {
            Console.WriteLine("INFO " + message);
        }

        // ------------------------------------------------------------------ fake environment

        private sealed class FakeWindow
        {
            internal string Process = "";
            internal long Layout;
            internal int Open = -1;
            internal int Conv = -1;
            internal bool Alive = true;
        }

        private sealed class FakeEnvironment : IGuardEnvironment
        {
            internal readonly Dictionary<long, FakeWindow> Windows = new Dictionary<long, FakeWindow>();
            internal readonly List<string> Writes = new List<string>();
            internal readonly HashSet<long> TextCursors = new HashSet<long>();
            internal long Foreground;
            internal long[] Configured = { Chinese };
            internal int ZoneWidth = 176, ZoneHeight = 72;
            internal int RejectLayoutRequests;

            public IntPtr ForegroundWindow { get { return new IntPtr(Foreground); } }

            public string ProcessName(IntPtr window)
            {
                FakeWindow value;
                return Windows.TryGetValue(window.ToInt64(), out value) && value.Alive ? value.Process : "";
            }

            public int ThreadId(IntPtr window) { return 1; }

            public IntPtr WindowLayout(IntPtr window)
            {
                FakeWindow value;
                return Windows.TryGetValue(window.ToInt64(), out value) && value.Alive ? new IntPtr(value.Layout) : IntPtr.Zero;
            }

            public long[] ConfiguredLayouts() { return (long[])Configured.Clone(); }

            public bool IsIme(IntPtr layout) { return ImeNative.IsImeLayout(layout.ToInt64()); }

            public int ReadImeOpen(IntPtr window)
            {
                FakeWindow value;
                return Windows.TryGetValue(window.ToInt64(), out value) && value.Alive ? value.Open : -1;
            }

            public int ReadConversionMode(IntPtr window)
            {
                FakeWindow value;
                return Windows.TryGetValue(window.ToInt64(), out value) && value.Alive ? value.Conv : -1;
            }

            public bool WriteImeOpen(IntPtr window, bool open)
            {
                Writes.Add("open:" + (open ? "1" : "0"));
                FakeWindow value;
                if (!Windows.TryGetValue(window.ToInt64(), out value) || !value.Alive) return false;
                if (value.Open >= 0) value.Open = open ? 1 : 0;
                return true;
            }

            public bool WriteConversionMode(IntPtr window, int mode)
            {
                Writes.Add("conv:0x" + mode.ToString("X", CultureInfo.InvariantCulture));
                FakeWindow value;
                if (!Windows.TryGetValue(window.ToInt64(), out value) || !value.Alive) return false;
                if (value.Conv >= 0) value.Conv = mode;
                return true;
            }

            public bool RequestLayout(IntPtr window, IntPtr layout)
            {
                Writes.Add("layout:" + ((ulong)layout.ToInt64()).ToString("X8", CultureInfo.InvariantCulture));
                FakeWindow value;
                if (!Windows.TryGetValue(window.ToInt64(), out value) || !value.Alive) return false;
                if (RejectLayoutRequests > 0) { RejectLayoutRequests--; return true; }
                value.Layout = layout.ToInt64();
                return true;
            }

            public bool IsWindow(IntPtr window)
            {
                FakeWindow value;
                return Windows.TryGetValue(window.ToInt64(), out value) && value.Alive;
            }

            public bool IsTextCursor(IntPtr cursorHandle) { return TextCursors.Contains(cursorHandle.ToInt64()); }

            public bool IsChatZonePoint(IntPtr window, int screenX, int screenY)
            {
                return screenX >= 0 && screenY >= 0 && screenX <= ZoneWidth && screenY <= ZoneHeight;
            }

            internal FakeWindow Add(long handle, string process, long layout, int open, int conv)
            {
                var value = new FakeWindow { Process = process, Layout = layout, Open = open, Conv = conv };
                Windows[handle] = value;
                return value;
            }

            internal string Log() { return String.Join(",", Writes.ToArray()); }
        }

        private sealed class ManualClock
        {
            internal long Now;
            internal long Read() { return Now; }
        }

        private sealed class Scenario
        {
            internal readonly FakeEnvironment Env = new FakeEnvironment();
            internal readonly ManualClock Clock = new ManualClock();
            internal readonly ImeGuard Guard;
            internal int RememberedEvents;
            internal bool LastRemembered;

            internal Scenario(bool rememberedChinese)
            {
                Guard = new ImeGuard(Env, Clock.Read, rememberedChinese);
                Guard.RememberedChanged += delegate { RememberedEvents++; LastRemembered = Guard.RememberedChinese; };
            }

            internal void Tick(long advanceMs)
            {
                Clock.Now += advanceMs;
                Guard.Tick();
            }
        }

        // ------------------------------------------------------------------ static helpers

        private static void CheckStatics()
        {
            Check(ImeGuard.IsRobloxPlayerProcess("RobloxPlayerBeta") && ImeGuard.IsRobloxPlayerProcess("robloxplayer") &&
                !ImeGuard.IsRobloxPlayerProcess("RobloxStudioBeta") && ImeGuard.IsRobloxProcess("RobloxStudioBeta") &&
                ImeGuard.IsShellProcess("explorer") && ImeGuard.IsShellProcess("ShellExperienceHost") && ImeGuard.IsShellProcess("") &&
                ImeGuard.IsLearnableProcess("chrome") && !ImeGuard.IsLearnableProcess("RobloxPlayerBeta") && !ImeGuard.IsLearnableProcess("explorer"),
                "进程分类：仅 Roblox Player 是守护目标，Studio、资源管理器与外壳窗口被忽略");
            uint klid;
            Check(ImeNative.TryParseKlid("00000804", out klid) && ImeNative.LayoutFromKlid(klid) == Chinese &&
                ImeNative.TryParseKlid("00000409", out klid) && ImeNative.LayoutFromKlid(klid) == English &&
                ImeNative.TryParseKlid("E0200804", out klid) && ImeNative.LayoutFromKlid(klid) == Wubi &&
                ImeNative.TryParseKlid("d0010804", out klid) && ImeNative.LayoutFromKlid(klid) == 0xD0010804L &&
                !ImeNative.TryParseKlid("", out klid) && !ImeNative.TryParseKlid("xyz", out klid),
                "预加载 KLID 正确换算为 HKL 并拒绝无效标识");
            Check(ImeNative.IsImeLayout(Chinese) && ImeNative.IsImeLayout(Japanese) && ImeNative.IsImeLayout(Wubi) &&
                !ImeNative.IsImeLayout(English) && !ImeNative.IsImeLayout(German) && !ImeNative.IsImeLayout(0),
                "中日韩语言布局视为输入法布局，纯英文与其他拉丁布局不是");
            Check(ImeNative.DescribeLayout(Chinese).Contains("中文") && ImeNative.DescribeLayout(English).Contains("英语") &&
                ImeNative.DescribeLayout(0) == "未知" && ImeNative.DescribeLayout(0x12345678L).Contains("12345678"),
                "输入法布局显示名称");
            Check(ImeGuard.IsNative(1, 1) == true && ImeGuard.IsNative(1, 0) == false && ImeGuard.IsNative(0, 1) == false && ImeGuard.IsNative(1, -1) == true && ImeGuard.IsNative(-1, -1) == null,
                "中英文状态判定：开启且语言位为母语才算中文，关闭一律英文");

            var settings = new ExtensionSettings();
            Check(settings.Enabled && settings.OpenOnChatKeys && settings.OpenOnTextCursorClick && settings.OpenOnChatZoneClick &&
                settings.ClickThenShift && settings.RememberedChinese && settings.ChatZoneWidth == 176 && settings.ChatZoneHeight == 72,
                "默认设置：守护开启、全部触发方式开启、记住中文模式");
            settings.ChatZoneWidth = 1; settings.ChatZoneHeight = 9999; settings.ClickThenShiftMs = -5;
            settings.Normalize();
            Check(settings.ChatZoneWidth == 40 && settings.ChatZoneHeight == 600 && settings.ClickThenShiftMs == 0, "设置边界值归一化");
        }

        // ------------------------------------------------------------------ guard scenarios

        private static void CheckEnterRobloxAndLayoutRestore()
        {
            var s = new Scenario(true);
            s.Env.Add(10, "chrome", Chinese, 1, 1);
            s.Env.Add(20, "RobloxPlayerBeta", English, 0, 0);
            s.Env.Foreground = 10;
            s.Tick(100);
            Check(s.Guard.State == GuardState.Outside && s.Env.Writes.Count == 0 && s.Guard.PreferredLayout.ToInt64() == Chinese,
                "普通应用只记录进入前使用的输入法，不发送任何消息");

            s.Env.Foreground = 20;
            s.Tick(300);
            Check(s.Env.Log() == "layout:08040804" && s.Env.Windows[20].Layout == Chinese && s.Guard.State == GuardState.Playing &&
                s.Guard.PreferredLayout.ToInt64() == Chinese,
                "切入 Roblox Player：把被 Roblox 改成英语键盘的布局切回进入前的输入法（搜狗等自定义 HKL 同样适用）");
            Check(s.Guard.Status.Contains("输入法已关闭"), "进入 Roblox 后状态为游戏中且输入法已关闭");
            s.Tick(300);
            Check(s.Env.Writes.Count == 1 && s.Guard.State == GuardState.Playing, "布局恢复完成后不再重复发送消息");
            Check(s.Env.Windows[20].Open == 0 && (s.Env.Windows[20].Conv & 3) == 0, "游戏中窗口的输入法保持关闭（open=0，语言位=0）");
        }

        private static void CheckAccidentalActivation()
        {
            var s = new Scenario(true);
            s.Env.Add(10, "chrome", Chinese, 1, 1);
            FakeWindow roblox = s.Env.Add(20, "RobloxPlayerBeta", Chinese, 0, 0);
            s.Env.Foreground = 10; s.Tick(100);
            s.Env.Foreground = 20; s.Tick(300);
            Check(s.Env.Writes.Count == 0 && s.Guard.State == GuardState.Playing, "布局正确且输入法已关闭时进入 Roblox 不发送多余消息");

            roblox.Open = 1; roblox.Conv = 1; // Shift toggles Sogou to Chinese during gameplay
            s.Tick(400);
            Check(roblox.Open == 0 && (roblox.Conv & 3) == 0 && s.Guard.State == GuardState.Playing && s.Env.Log() == "open:0,conv:0x0" &&
                s.Guard.Status.Contains("自动关闭"),
                "游戏中被 Shift 等误开的中文输入法立刻自动关闭，按键继续直达游戏");

            roblox.Open = 1; roblox.Conv = 1;
            s.Tick(50); // inside the 180 ms enforcement cooldown
            Check(roblox.Open == 1 && s.Env.Writes.Count == 2, "关闭操作有冷却时间，不会在短时间反复发送消息");
            s.Tick(250);
            Check(roblox.Open == 0 && (roblox.Conv & 3) == 0, "冷却结束后再次关闭被误开的输入法");

            roblox.Open = 0; roblox.Conv = 1; // closed IME but conversion language still native (Microsoft Pinyin Shift state)
            s.Tick(500);
            Check((roblox.Conv & 3) == 0 && roblox.Open == 0, "输入法已关闭但语言位残留为中文时归一化为英文");
        }

        private static void CheckEnterChatAndRememberedMode()
        {
            var s = new Scenario(true);
            s.Env.Add(10, "chrome", Chinese, 1, 1);
            FakeWindow roblox = s.Env.Add(20, "RobloxPlayerBeta", Chinese, 0, 0);
            s.Env.Foreground = 10; s.Tick(100);
            s.Env.Foreground = 20; s.Tick(300);

            s.Guard.OnKeyDown(ImeGuard.VkReturn, false, false, false);
            Check(s.Guard.State == GuardState.Input && s.Guard.Trigger == GuardTrigger.EnterKey && roblox.Open == 1 && (roblox.Conv & 3) == 1 &&
                s.Env.Log() == "open:1,conv:0x1" && s.Guard.Status.Contains("中文模式"),
                "按 Enter 呼出聊天框时打开系统输入法并恢复记住的中文模式");

            roblox.Conv = 0; // user presses Shift: Chinese -> English (Sogou keeps open=1, language bit 0)
            s.Tick(300);
            Check(s.Guard.RememberedChinese == false && s.Env.Writes.Count == 2 && s.Guard.State == GuardState.Input,
                "聊天框内用户切到英文模式：只记住新模式，不发送消息、不关闭输入法");

            s.Guard.OnKeyDown(ImeGuard.VkReturn, false, false, false);
            Check(s.Guard.State == GuardState.Playing && roblox.Open == 0 && (roblox.Conv & 3) == 0 && s.Guard.RememberedChinese == false &&
                s.Guard.Status.Contains("记住英文"),
                "聊天框内按 Enter 发送：记住当前英文模式并关闭输入法");

            s.Guard.OnKeyDown(ImeGuard.VkOem2, false, false, false);
            Check(s.Guard.State == GuardState.Input && s.Guard.Trigger == GuardTrigger.SlashKey && roblox.Open == 0 && s.Env.Writes.Count == 3 &&
                s.Guard.Status.Contains("英文模式"),
                "再次用 / 呼出聊天框：沿用记住的英文模式，不强行打开中文输入法");

            roblox.Open = 1; roblox.Conv = 1; // user presses Shift: English -> Chinese
            s.Tick(300);
            Check(s.Guard.RememberedChinese == true && s.Guard.State == GuardState.Input && roblox.Open == 1,
                "聊天框内切回中文：记住中文模式并保持输入法打开");

            s.Guard.OnKeyDown(ImeGuard.VkEscape, false, false, false);
            Check(s.Guard.State == GuardState.Playing && roblox.Open == 0 && (roblox.Conv & 3) == 0 && s.Guard.RememberedChinese == true &&
                s.Guard.Status.Contains("记住中文"),
                "按 Esc 关闭聊天框：记住中文模式并自动关闭输入法");
        }

        private static void CheckSlashAndEnterRules()
        {
            var s = new Scenario(true);
            s.Env.Add(10, "chrome", Chinese, 1, 1);
            FakeWindow roblox = s.Env.Add(20, "RobloxPlayerBeta", Chinese, 0, 0);
            s.Env.Foreground = 10; s.Tick(100);
            s.Env.Foreground = 20; s.Tick(300);

            s.Guard.OnKeyDown(ImeGuard.VkOem2, false, false, true);  // Shift+/ = "?" is not the chat key
            s.Guard.OnKeyDown(ImeGuard.VkOem2, true, false, false);  // Ctrl+/ is not the chat key
            s.Guard.OnKeyDown(ImeGuard.VkReturn, true, false, false); // Ctrl+Enter is not the chat key
            s.Guard.OnKeyDown(ImeGuard.VkReturn, false, true, false); // Alt+Enter is not the chat key
            Check(s.Guard.State == GuardState.Playing && s.Env.Writes.Count == 0, "带 Ctrl/Alt 的 Enter 与 ? 不会被当作呼出聊天框");

            s.Guard.OnKeyDown(ImeGuard.VkReturn, false, false, true); // Shift+Enter still opens chat and keeps Shift+Enter to send
            Check(s.Guard.State == GuardState.Input && s.Guard.Trigger == GuardTrigger.EnterKey, "Shift+Enter 同样呼出聊天框");

            s.Guard.OnKeyDown(ImeGuard.VkEscape, true, false, false); // Ctrl+Esc must not close our input state
            Check(s.Guard.State == GuardState.Input, "Ctrl+Esc 不会误关输入状态");
            s.Guard.OnKeyDown(ImeGuard.VkEscape, false, false, false);
            Check(s.Guard.State == GuardState.Playing && roblox.Open == 0, "Esc 关闭聊天框并关闭输入法");

            s.Guard.OnKeyDown(ImeGuard.VkEscape, false, false, false); // Esc in gameplay (e.g. Roblox menu) does nothing
            Check(s.Guard.State == GuardState.Playing && s.Env.Writes.Count == 4 && roblox.Open == 0, "游戏中的 Esc 不改变状态");
        }

        private static void CheckClickTriggers()
        {
            var s = new Scenario(true);
            s.Env.Add(10, "chrome", Chinese, 1, 1);
            FakeWindow roblox = s.Env.Add(20, "RobloxPlayerBeta", Chinese, 0, 0);
            IntPtr text = new IntPtr(0x20001), arrow = new IntPtr(0x20002);
            s.Env.TextCursors.Add(text.ToInt64());
            s.Env.Foreground = 10; s.Tick(100);
            s.Env.Foreground = 20; s.Tick(300);

            s.Guard.OnLeftClick(400, 300, arrow);
            Check(s.Guard.State == GuardState.Playing && s.Env.Writes.Count == 0, "在游戏画面点击（普通箭头光标）不会打开输入法");

            s.Guard.OnLeftClick(400, 300, text);
            Check(s.Guard.State == GuardState.Input && s.Guard.Trigger == GuardTrigger.TextCursorClick && roblox.Open == 1 && (roblox.Conv & 3) == 1,
                "点击输入框（文本光标）时打开输入法并恢复记住的中文模式");
            s.Guard.OnLeftClick(420, 310, text);
            Check(s.Guard.State == GuardState.Input, "在输入框内继续点击保持输入状态");

            s.Guard.OnLeftClick(500, 400, arrow);
            Check(s.Guard.State == GuardState.Playing && roblox.Open == 0 && s.Guard.Status.Contains("点击到聊天框外"),
                "点击到输入框外：记住当前模式并自动关闭输入法");

            s.Guard.OnLeftClick(50, 30, arrow);
            Check(s.Guard.State == GuardState.Input && s.Guard.Trigger == GuardTrigger.ChatZoneClick && roblox.Open == 1,
                "点击左上角聊天按钮区域视为呼出聊天框");
            s.Guard.OnLeftClick(60, 40, arrow);
            Check(s.Guard.State == GuardState.Input, "聊天按钮区域内再次点击保持输入状态");
            s.Guard.OnLeftClick(300, 500, arrow);
            Check(s.Guard.State == GuardState.Playing && roblox.Open == 0, "点击聊天区域外自动关闭输入法");
        }

        private static void CheckClickThenShiftFallback()
        {
            var s = new Scenario(true);
            s.Env.Add(10, "chrome", Chinese, 1, 1);
            FakeWindow roblox = s.Env.Add(20, "RobloxPlayerBeta", Chinese, 0, 0);
            IntPtr arrow = new IntPtr(0x20002);
            s.Env.Foreground = 10; s.Tick(100);
            s.Env.Foreground = 20; s.Tick(300);

            s.Guard.OnLeftClick(400, 300, arrow);
            Check(s.Guard.State == GuardState.Playing, "无法识别的输入框点击先保持游戏状态");
            roblox.Open = 1; roblox.Conv = 1; // user presses Shift right after clicking: wants to type Chinese
            s.Tick(600);
            Check(s.Guard.State == GuardState.Input && s.Guard.Trigger == GuardTrigger.ClickThenShift && s.Guard.RememberedChinese &&
                s.Env.Writes.Count == 0 && s.Guard.Status.Contains("点击后切到中文"),
                "点击后短时间内按 Shift 切到中文：接受为输入状态并保持输入法打开");

            s.Guard.OnKeyDown(ImeGuard.VkReturn, false, false, false);
            Check(s.Guard.State == GuardState.Playing && roblox.Open == 0 && (roblox.Conv & 3) == 0, "兜底进入的输入状态同样由 Enter 关闭");

            s.Guard.OnLeftClick(400, 300, arrow);
            s.Tick(3000); // beyond the 2500 ms window
            roblox.Open = 1; roblox.Conv = 1;
            s.Tick(200);
            Check(s.Guard.State == GuardState.Playing && roblox.Open == 0 && (roblox.Conv & 3) == 0,
                "超过时间窗口后输入法被打开仍按游戏中的误开处理并关闭");

            var off = new Scenario(true);
            off.Guard.UpdateOptions(new GuardOptions { ClickThenShift = false });
            off.Env.Add(10, "chrome", Chinese, 1, 1);
            FakeWindow roblox2 = off.Env.Add(20, "RobloxPlayerBeta", Chinese, 0, 0);
            off.Env.Foreground = 10; off.Tick(100);
            off.Env.Foreground = 20; off.Tick(300);
            off.Guard.OnLeftClick(400, 300, arrow);
            roblox2.Open = 1; roblox2.Conv = 1;
            off.Tick(300);
            Check(off.Guard.State == GuardState.Playing && roblox2.Open == 0 && (roblox2.Conv & 3) == 0,
                "关闭兜底选项后点击加 Shift 不再触发输入状态，误开的输入法直接关闭");
        }

        private static void CheckLeaveAndShells()
        {
            var s = new Scenario(true);
            FakeWindow chrome = s.Env.Add(10, "chrome", Chinese, 1, 1);
            FakeWindow roblox = s.Env.Add(20, "RobloxPlayerBeta", Chinese, 0, 0);
            s.Env.Add(30, "explorer", English, 0, 0);
            s.Env.Add(40, "RobloxStudioBeta", English, 0, 0);
            s.Env.Foreground = 10; s.Tick(100);
            s.Env.Foreground = 20; s.Tick(300);
            s.Guard.OnKeyDown(ImeGuard.VkReturn, false, false, false);
            Check(s.Guard.State == GuardState.Input && roblox.Open == 1, "进入聊天框后切换到其他窗口前处于输入状态");

            roblox.Conv = 0; // user had toggled chat to English
            s.Tick(250);
            Check(s.Guard.RememberedChinese == false, "离开前记录聊天框内的英文模式");
            s.Env.Foreground = 10;
            s.Tick(300);
            Check(s.Guard.State == GuardState.Outside && roblox.Open == 0 && (roblox.Conv & 3) == 0 && s.Guard.RememberedChinese == false,
                "Alt+Tab 离开 Roblox：记住当前模式并关闭 Roblox 窗口的输入法");
            int writes = s.Env.Writes.Count;

            s.Env.Configured = new[] { Chinese, Japanese };
            chrome.Layout = Japanese;
            s.Tick(300);
            Check(s.Guard.PreferredLayout.ToInt64() == Japanese && s.Env.Writes.Count == writes,
                "游戏外切换输入法会被记录为下次进入 Roblox 时使用的输入法，并且不发送消息");

            s.Env.Foreground = 30; s.Tick(300);   // explorer
            s.Env.Foreground = 40; s.Tick(300);   // Roblox Studio
            Check(s.Guard.State == GuardState.Outside && s.Guard.PreferredLayout.ToInt64() == Japanese && s.Env.Writes.Count == writes,
                "资源管理器与 Roblox Studio 既不触发修复，也不覆盖记录的输入法");

            s.Env.Foreground = 20; s.Tick(300);
            Check(s.Guard.State == GuardState.Playing && roblox.Layout == Japanese && roblox.Open == 0 && s.Env.Writes.Count == writes + 1,
                "回到 Roblox 时按新记录的系统输入法切换布局并关闭输入法");
            Check(s.Env.Windows[20].Open == 0 && (roblox.Conv & 3) == 0, "游戏外记录的日文输入法进入 Roblox 后同样处于关闭状态");
        }

        private static void CheckFallbackLayoutChoice()
        {
            var noExternal = new Scenario(true);
            noExternal.Env.Add(20, "RobloxPlayerBeta", English, 1, 1);
            noExternal.Env.Foreground = 20;
            noExternal.Tick(100);
            Check(noExternal.Env.Log() == "layout:08040804,open:0,conv:0x0" && noExternal.Env.Windows[20].Layout == Chinese &&
                noExternal.Guard.State == GuardState.Playing && noExternal.Guard.PreferredLayout.ToInt64() == Chinese,
                "启动时 Roblox 已在前台且输入法被打开：用系统输入法列表兜底恢复布局并关闭输入法");

            var preferIme = new Scenario(true);
            preferIme.Env.Configured = new[] { English, Chinese };
            preferIme.Env.Add(10, "notepad", English, -1, -1);
            preferIme.Env.Add(20, "RobloxPlayerBeta", English, 0, 0);
            preferIme.Env.Foreground = 10; preferIme.Tick(100);
            preferIme.Env.Foreground = 20; preferIme.Tick(300);
            Check(preferIme.Guard.PreferredLayout.ToInt64() == Chinese && preferIme.Env.Log() == "layout:08040804" &&
                preferIme.Env.Windows[20].Layout == Chinese,
                "进入前是纯英文键盘但系统装有中文输入法时，Roblox 使用中文输入法布局以便聊天框可打中文");

            var latinOnly = new Scenario(true);
            latinOnly.Env.Configured = new[] { German };
            latinOnly.Env.Add(10, "notepad", German, -1, -1);
            latinOnly.Env.Add(20, "RobloxPlayerBeta", German, 0, 0);
            latinOnly.Env.Foreground = 10; latinOnly.Tick(100);
            latinOnly.Env.Foreground = 20; latinOnly.Tick(300);
            Check(latinOnly.Env.Writes.Count == 0 && latinOnly.Env.Windows[20].Layout == German && latinOnly.Guard.State == GuardState.Playing,
                "没有中日韩输入法时保留用户原有布局，不做任何切换或写入");
        }

        private static void CheckTransientLayoutMaintenance()
        {
            var s = new Scenario(true);
            s.Env.Add(10, "chrome", Chinese, 1, 1);
            FakeWindow roblox = s.Env.Add(20, "RobloxPlayerBeta", Chinese, 0, 0);
            s.Env.Foreground = 10; s.Tick(100);
            s.Env.Foreground = 20; s.Tick(300);

            roblox.Layout = English; roblox.Open = 1; roblox.Conv = 1; // Roblox re-injects its US layout mid-game
            int before = s.Env.Writes.Count;
            s.Tick(800);
            Check(roblox.Layout == Chinese && s.Env.Writes.Count > before && s.Env.Log().Contains("layout:08040804"),
                "停留 Roblox 期间 Roblox 再次注入临时英文布局时自动撤销");
            s.Tick(1000);
            Check(roblox.Open == 0 && (roblox.Conv & 3) == 0, "临时布局撤销后输入法仍保持关闭");

            int layoutRequests = 0;
            foreach (string entry in s.Env.Writes) if (entry.StartsWith("layout:", StringComparison.Ordinal)) layoutRequests++;
            for (int i = 0; i < ImeGuard.MaintainBudget + 3; i++)
            {
                roblox.Layout = English; roblox.Open = 0; roblox.Conv = 0;
                s.Tick(800);
                s.Tick(300);
            }
            int after = 0;
            foreach (string entry in s.Env.Writes) if (entry.StartsWith("layout:", StringComparison.Ordinal)) after++;
            Check(after - layoutRequests <= ImeGuard.MaintainBudget && roblox.Layout == English,
                "自动撤销布局有次数上限，Roblox 持续重置时停止干预");

            var own = new Scenario(true);
            own.Env.Configured = new[] { Chinese, English };
            own.Env.Add(10, "chrome", Chinese, 1, 1);
            FakeWindow roblox2 = own.Env.Add(20, "RobloxPlayerBeta", Chinese, 0, 0);
            own.Env.Foreground = 10; own.Tick(100);
            own.Env.Foreground = 20; own.Tick(300);
            roblox2.Layout = English; // user pressed Win+Space to their own installed English layout
            own.Tick(900);
            Check(roblox2.Layout == English && own.Env.Writes.Count == 0 && own.Guard.PreferredLayout.ToInt64() == Chinese,
                "用户手动切到自己的其他输入法布局时尊重选择，不改回也不覆盖记录的游戏外输入法");
        }

        private static void CheckLayoutRetryAndFailure()
        {
            var s = new Scenario(true);
            s.Env.Add(10, "chrome", Chinese, 1, 1);
            FakeWindow roblox = s.Env.Add(20, "RobloxPlayerBeta", English, 0, 0);
            s.Env.RejectLayoutRequests = 99;
            s.Env.Foreground = 10; s.Tick(100);
            s.Env.Foreground = 20; s.Tick(100);
            for (int i = 0; i < 30; i++) s.Tick(100);
            int count = 0;
            foreach (string entry in s.Env.Writes) if (entry.StartsWith("layout:", StringComparison.Ordinal)) count++;
            Check(count == ImeGuard.MaxLayoutAttempts && roblox.Layout == English && s.Guard.State == GuardState.Playing,
                "布局切换未成功时按间隔重试，达到次数上限后停止，不把临时英文布局记成用户输入法");
            Check(s.Guard.PreferredLayout.ToInt64() == Chinese, "布局切换失败后仍保留原来的输入法记录");
            s.Tick(300);
            Check(!s.Guard.Snapshot().LayoutPending, "布局重试结束后不再挂起");
        }

        private static void CheckForceCloseDisabledShutdown()
        {
            var s = new Scenario(true);
            FakeWindow roblox = s.Env.Add(20, "RobloxPlayerBeta", Chinese, 0, 0);
            s.Env.Foreground = 10; // not Roblox
            s.Tick(100);
            Check(s.Guard.ForceClose().Contains("没有 Roblox"), "前台不是 Roblox 时立即关闭按钮只提示，不写输入法");
            s.Env.Foreground = 20; s.Tick(300);
            s.Guard.OnKeyDown(ImeGuard.VkReturn, false, false, false);
            Check(s.Guard.State == GuardState.Input && roblox.Open == 1, "进入聊天框后输入法打开");
            string closed = s.Guard.ForceClose();
            Check(closed.Contains("立即关闭") && s.Guard.State == GuardState.Playing && roblox.Open == 0 && (roblox.Conv & 3) == 0,
                "立即关闭输入法：写回关闭状态并回到游戏状态");

            roblox.Open = 1; roblox.Conv = 1; // user opens IME manually in chat
            s.Tick(300);
            s.Guard.SetRemembered(false, true);
            Check(s.Guard.RememberedChinese == false && s.RememberedEvents == 1, "手动设为英文模式会触发记住事件");

            s.Guard.UpdateOptions(new GuardOptions { Enabled = false });
            s.Env.Windows[20].Open = 1; s.Env.Windows[20].Conv = 1;
            s.Tick(300);
            Check(s.Guard.State == GuardState.Outside && roblox.Open == 0 && roblox.Conv == 0,
                "关闭守护时把输入法交还系统（按记住的英文模式保持关闭）并停止控制");
            int writes = s.Env.Writes.Count;
            s.Env.Foreground = 10; s.Tick(300);
            s.Env.Foreground = 20; s.Tick(300);
            s.Guard.OnKeyDown(ImeGuard.VkReturn, false, false, false);
            s.Guard.OnLeftClick(50, 30, IntPtr.Zero);
            Check(s.Guard.State == GuardState.Outside && s.Env.Writes.Count == writes, "守护关闭后键盘/鼠标事件与切换窗口都不再触发任何写入");

            s.Guard.UpdateOptions(new GuardOptions());
            s.Tick(300);
            Check(s.Guard.State == GuardState.Playing && roblox.Open == 0 && (roblox.Conv & 3) == 0, "重新启用守护后立即恢复关闭输入法");
            s.Guard.OnKeyDown(ImeGuard.VkReturn, false, false, false);
            Check(s.Guard.State == GuardState.Input && roblox.Open == 0 && (roblox.Conv & 3) == 0, "记住英文模式后再次进入聊天框保持英文");

            s.Guard.SetRemembered(true, true);
            s.Guard.Shutdown();
            Check(s.Guard.State == GuardState.Outside && roblox.Open == 1 && (roblox.Conv & 3) == 1, "退出守护时按记住的中文模式把输入法交还系统");
            Check(s.Guard.Snapshot().Status == "已退出", "退出后的状态快照");
        }

        private static void CheckTriggerToggles()
        {
            var noKeys = new Scenario(true);
            noKeys.Guard.UpdateOptions(new GuardOptions { OpenOnChatKeys = false });
            FakeWindow roblox = noKeys.Env.Add(20, "RobloxPlayerBeta", Chinese, 0, 0);
            noKeys.Env.Foreground = 20; noKeys.Tick(300);
            noKeys.Guard.OnKeyDown(ImeGuard.VkReturn, false, false, false);
            noKeys.Guard.OnKeyDown(ImeGuard.VkOem2, false, false, false);
            Check(noKeys.Guard.State == GuardState.Playing && noKeys.Env.Writes.Count == 0, "关闭聊天键触发后 Enter 与 / 不再打开输入法");
            noKeys.Guard.OnLeftClick(50, 30, IntPtr.Zero);
            Check(noKeys.Guard.State == GuardState.Input, "关闭聊天键触发不影响聊天按钮区域点击");

            var noCursor = new Scenario(true);
            noCursor.Guard.UpdateOptions(new GuardOptions { OpenOnTextCursorClick = false, ClickThenShift = false });
            IntPtr text = new IntPtr(0x30001);
            noCursor.Env.TextCursors.Add(text.ToInt64());
            noCursor.Env.Add(20, "RobloxPlayerBeta", Chinese, 0, 0);
            noCursor.Env.Foreground = 20; noCursor.Tick(300);
            noCursor.Guard.OnLeftClick(400, 300, text);
            Check(noCursor.Guard.State == GuardState.Playing && noCursor.Env.Writes.Count == 0, "关闭文本光标点击触发后点击输入框不再打开输入法");

            var noZone = new Scenario(true);
            noZone.Guard.UpdateOptions(new GuardOptions { OpenOnChatZoneClick = false });
            noZone.Env.Add(20, "RobloxPlayerBeta", Chinese, 0, 0);
            noZone.Env.Foreground = 20; noZone.Tick(300);
            noZone.Guard.OnLeftClick(50, 30, IntPtr.Zero);
            Check(noZone.Guard.State == GuardState.Playing && noZone.Env.Writes.Count == 0, "关闭左上角区域点击触发后点击聊天按钮区域不打开输入法");
        }

        // ------------------------------------------------------------------ settings and telemetry

        private static void CheckSettingsAndTelemetry()
        {
            string root = Path.Combine(Path.GetTempPath(), "rainime-verify-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                string path = Path.Combine(root, "nested", "settings.json");
                var manager = new SettingsManager(path, Path.Combine(root, "test.log"));
                ExtensionSettings initial = manager.Get();
                Check(initial.Enabled && initial.RememberedChinese && initial.ChatZoneWidth == 176 && !File.Exists(path),
                    "设置文件不存在时使用默认值且不主动写入");
                ExtensionSettings updated = manager.Update(delegate(ExtensionSettings s) { s.Enabled = false; s.ChatZoneHeight = 96; s.RememberedChinese = false; });
                Check(File.Exists(path) && updated.Enabled == false && updated.ChatZoneHeight == 96 && updated.RememberedChinese == false,
                    "修改设置后写入 JSON 文件");
                Check(manager.ReloadIfChanged() == null, "自己写入的设置不会被当作外部修改再次加载");
                var again = new SettingsManager(path, Path.Combine(root, "test.log"));
                Check(!again.Get().Enabled && again.Get().ChatZoneHeight == 96 && !again.Get().RememberedChinese && again.Get().OpenOnChatKeys,
                    "重新打开设置文件恢复保存的字段与未修改的默认字段");
                Check(File.ReadAllText(path, Encoding.UTF8).Contains("RememberedChinese"), "设置文件为可读的 JSON 字段名");

                File.WriteAllText(path, "{\"Enabled\":false,\"RememberedChinese\":false}", new UTF8Encoding(false));
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(3));
                ExtensionSettings external = again.ReloadIfChanged();
                Check(external != null && external.Enabled == false && external.RememberedChinese == false &&
                    external.OpenOnChatKeys && external.OpenOnTextCursorClick && external.OpenOnChatZoneClick && external.ClickThenShift &&
                    external.ChatZoneWidth == 176 && external.ChatZoneHeight == 72,
                    "外部修改设置文件后重新加载，缺失字段保留默认值（部分字段的设置文件不会把触发方式全部关掉）");
                File.WriteAllText(path, "{\"Enabled\":false,\"UnknownKey\":123,\"ChatZoneHeight\":80}", new UTF8Encoding(false));
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(4));
                ExtensionSettings mixed = again.ReloadIfChanged();
                Check(mixed != null && mixed.Enabled == false && mixed.ChatZoneHeight == 80 && mixed.RememberedChinese && mixed.OpenOnChatKeys,
                    "忽略未知字段并保留已知字段");
                File.WriteAllText(path, "{broken", new UTF8Encoding(false));
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(6));
                again.ReloadIfChanged();
                Check(again.Get().Enabled && again.Get().RememberedChinese, "损坏的设置文件回退为默认值而不是崩溃");

                string telemetryPath = Path.Combine(root, "telemetry.json");
                var snapshot = new GuardSnapshot {
                    State = GuardState.Playing, Trigger = GuardTrigger.None, Status = "游戏中 \"引号\" 测试", RememberedChinese = true,
                    PreferredLayout = new IntPtr(Chinese), CurrentLayout = new IntPtr(Chinese), ImeStateText = "英文（关闭）"
                };
                Telemetry.Write(telemetryPath, snapshot, true, 12345);
                string json = File.ReadAllText(telemetryPath, Encoding.UTF8);
                Check(json.Contains("\"state\":\"Playing\"") && json.Contains("\"remembered\":\"Chinese\"") && json.Contains("\\\"引号\\\"") &&
                    json.Contains("\"layout\":\"0x08040804\"") && json.Contains("\"robloxRunning\":true") && json.Contains("\"time\":12345"),
                    "遥测 JSON 包含状态、记住的模式、布局并正确转义引号");
            }
            finally { try { Directory.Delete(root, true); } catch (Exception) { } }
        }

        // ------------------------------------------------------------------ native IME probe

        private sealed class ProbeEnvironment : Win32GuardEnvironment
        {
            private readonly IntPtr window;
            private readonly long layout;

            internal ProbeEnvironment(IntPtr window, long layout) : base(176, 72) { this.window = window; this.layout = layout; }
            public override IntPtr ForegroundWindow { get { return window; } }
            public override string ProcessName(IntPtr value) { return value == window ? "RobloxPlayerBeta" : base.ProcessName(value); }
            public override long[] ConfiguredLayouts() { return new[] { layout }; }
            public override bool IsTextCursor(IntPtr cursorHandle) { return false; }
            public override bool IsChatZonePoint(IntPtr windowHandle, int screenX, int screenY) { return false; }
        }

        private static void WaitFor(Func<bool> condition, int timeoutMs)
        {
            var watch = Stopwatch.StartNew();
            while (!condition() && watch.ElapsedMilliseconds < timeoutMs) Thread.Sleep(25);
        }

        private static void CheckNativeImeProbe()
        {
            string folder = Path.Combine(Path.GetTempPath(), "rainime-probe-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            string exe = Process.GetCurrentProcess().MainModule.FileName;
            var info = new ProcessStartInfo(exe, "--probe-ime \"" + folder + "\"") { UseShellExecute = false, CreateNoWindow = true };
            bool clean = false;
            using (Process child = Process.Start(info))
            {
                try
                {
                    var watch = Stopwatch.StartNew();
                    while (!File.Exists(Path.Combine(folder, "ready.txt")) && watch.ElapsedMilliseconds < 10000 && !child.HasExited) Thread.Sleep(20);
                    if (!File.Exists(Path.Combine(folder, "ready.txt"))) throw new IOException("IME 探针进程没有就绪");
                    string[] parts = File.ReadAllText(Path.Combine(folder, "ready.txt")).Split(' ');
                    IntPtr handle = new IntPtr(long.Parse(parts[0], CultureInfo.InvariantCulture));
                    long layout = Int64.Parse(parts[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    if (!ImeNative.IsImeLayout(layout))
                    {
                        Info("系统当前线程不是中日韩输入法布局（0x" + layout.ToString("X8") + "），跳过真实 WM_IME_CONTROL 探针");
                        return;
                    }
                    Check(ImeNative.ReadImeOpen(handle) >= 0 && ImeNative.ReadConversionMode(handle) >= 0,
                        "真实独立进程窗口：可读取 IME open 状态与 conversion mode（0x" + layout.ToString("X8") + "）");

                    var clock = new ManualClock();
                    var env = new ProbeEnvironment(handle, layout);
                    var guard = new ImeGuard(env, clock.Read, true);
                    guard.UpdateOptions(new GuardOptions { OpenOnTextCursorClick = false, OpenOnChatZoneClick = false });
                    guard.Tick();
                    WaitFor(delegate { return ImeNative.ReadImeOpen(handle) == 0 && (ImeNative.ReadConversionMode(handle) & 3) == 0; }, 1500);
                    Check(ImeNative.ReadImeOpen(handle) == 0 && (ImeNative.ReadConversionMode(handle) & 3) == 0 && guard.State == GuardState.Playing,
                        "真实窗口进入游戏状态：输入法被关闭（open=0，语言位=0）");

                    guard.OnKeyDown(ImeGuard.VkReturn, false, false, false);
                    WaitFor(delegate { return ImeNative.ReadImeOpen(handle) == 1 && (ImeNative.ReadConversionMode(handle) & 3) == 1; }, 1500);
                    Check(guard.State == GuardState.Input && ImeNative.ReadImeOpen(handle) == 1 && (ImeNative.ReadConversionMode(handle) & 3) == 1,
                        "真实窗口按 Enter 呼出聊天框：输入法打开并恢复记住的中文模式（open=1，语言位=1）");

                    ImeNative.WriteImeOpen(handle, false); // simulate the user pressing Shift to English inside chat
                    clock.Now += 200; guard.Tick();
                    Check(!guard.RememberedChinese && ImeNative.ReadImeOpen(handle) == 0, "真实窗口：聊天框内切到英文后记住英文模式且不关闭输入状态");
                    guard.OnKeyDown(ImeGuard.VkReturn, false, false, false);
                    Check(guard.State == GuardState.Playing && ImeNative.ReadImeOpen(handle) == 0 && (ImeNative.ReadConversionMode(handle) & 3) == 0,
                        "真实窗口：Enter 发送后回到游戏状态并关闭输入法");
                    guard.OnKeyDown(ImeGuard.VkOem2, false, false, false);
                    WaitFor(delegate { return ImeNative.ReadImeOpen(handle) == 0; }, 600);
                    Check(guard.State == GuardState.Input && ImeNative.ReadImeOpen(handle) == 0, "真实窗口：/ 呼出聊天框并沿用记住的英文模式（保持关闭）");

                    ImeNative.WriteImeOpen(handle, true); ImeNative.WriteConversionMode(handle, 3); // user switches to Chinese (Sogou: open=1, language=1)
                    clock.Now += 200; guard.Tick();
                    Check(guard.RememberedChinese && ImeNative.ReadImeOpen(handle) == 1, "真实窗口：聊天框内切回中文后记住中文模式");
                    guard.OnKeyDown(ImeGuard.VkEscape, false, false, false);
                    WaitFor(delegate { return ImeNative.ReadImeOpen(handle) == 0 && (ImeNative.ReadConversionMode(handle) & 3) == 0; }, 1500);
                    Check(guard.State == GuardState.Playing && ImeNative.ReadImeOpen(handle) == 0 && (ImeNative.ReadConversionMode(handle) & 3) == 0,
                        "真实窗口：Esc 关闭聊天框并关闭输入法");
                }
                finally
                {
                    File.WriteAllText(Path.Combine(folder, "stop.txt"), "1");
                    clean = child.WaitForExit(5000);
                    if (!clean && !child.HasExited) { child.Kill(); child.WaitForExit(3000); }
                }
            }
            Check(clean, "IME 探针子进程正常退出");
            try { Directory.Delete(folder, true); } catch (Exception) { }
        }

        // ------------------------------------------------------------------ probe child process

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WndClassEx
        {
            internal int Size;
            internal uint Style;
            internal IntPtr WndProc;
            internal int ClassExtra, WindowExtra;
            internal IntPtr Instance, Icon, Cursor, Background;
            internal string MenuName, ClassName;
            internal IntPtr SmallIcon;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProbeMessage
        {
            internal IntPtr Window;
            internal uint Message;
            internal IntPtr WParam, LParam;
            internal uint Time;
            internal int X, Y;
        }

        private delegate IntPtr ProbeWndProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassEx(ref WndClassEx value);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateWindowEx(int exStyle, string className, string title, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
        [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool PeekMessage(out ProbeMessage message, IntPtr window, uint min, uint max, uint remove);
        [DllImport("user32.dll")] private static extern bool TranslateMessage(ref ProbeMessage message);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr DispatchMessage(ref ProbeMessage message);
        [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr window);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool UnregisterClass(string className, IntPtr instance);
        [DllImport("user32.dll")] private static extern IntPtr GetKeyboardLayout(uint thread);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll")] private static extern IntPtr GetModuleHandle(string name);

        private static readonly ProbeWndProc ProbeHandler = delegate(IntPtr window, uint message, IntPtr wParam, IntPtr lParam) { return DefWindowProc(window, message, wParam, lParam); };

        /// <summary>
        /// Child process: a throw-away window on the thread's current layout. It never loads or
        /// unloads keyboard layouts; the parent only toggles this window's IME state.
        /// </summary>
        private static int ProbeMain(string folder)
        {
            IntPtr module = GetModuleHandle(null);
            string className = "RainIMEVerifyProbe" + Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture);
            var windowClass = new WndClassEx { Size = Marshal.SizeOf(typeof(WndClassEx)), WndProc = Marshal.GetFunctionPointerForDelegate(ProbeHandler), Instance = module, ClassName = className };
            IntPtr window = IntPtr.Zero;
            try
            {
                if (RegisterClassEx(ref windowClass) == 0) return 2;
                window = CreateWindowEx(0, className, "RainIME Verify Probe", 0x00CF0000, 60, 60, 220, 120, IntPtr.Zero, IntPtr.Zero, module, IntPtr.Zero);
                if (window == IntPtr.Zero) return 3;
                string text = window.ToInt64().ToString(CultureInfo.InvariantCulture) + " " + GetCurrentThreadId().ToString(CultureInfo.InvariantCulture) + " " +
                    ((ulong)GetKeyboardLayout(0).ToInt64()).ToString("X8", CultureInfo.InvariantCulture);
                File.WriteAllText(Path.Combine(folder, "ready.txt"), text);
                var watch = Stopwatch.StartNew();
                while (watch.ElapsedMilliseconds < 60000)
                {
                    ProbeMessage message;
                    while (PeekMessage(out message, IntPtr.Zero, 0, 0, 1)) { TranslateMessage(ref message); DispatchMessage(ref message); }
                    if (File.Exists(Path.Combine(folder, "stop.txt"))) break;
                    Thread.Sleep(15);
                }
                return 0;
            }
            catch (Exception) { return 1; }
            finally
            {
                if (window != IntPtr.Zero) DestroyWindow(window);
                UnregisterClass(className, module);
            }
        }
    }
}
