using System;
using System.Runtime.InteropServices;

namespace RainIME
{
    /// <summary>
    /// Low-level keyboard and mouse hooks. They only observe: every event is passed straight to
    /// the next hook and queued for the guard worker thread, so the callback stays well below the
    /// Windows hook timeout. Must be installed on the thread that pumps messages (the UI thread).
    /// Injected events are ignored, and the hooks are only installed while Roblox Player runs.
    /// </summary>
    internal sealed class InputHooks : IDisposable
    {
        private const int WhKeyboardLl = 13;
        private const int WhMouseLl = 14;
        private const int WmKeyDown = 0x0100;
        private const int WmSysKeyDown = 0x0104;
        private const int WmLButtonDown = 0x0201;
        private const int VkShift = 0x10;
        private const int VkControl = 0x11;
        private const int VkMenu = 0x12;
        private const uint LlkhfInjected = 0x10;
        private const uint LlkhfLowerIlInjected = 0x02;
        private const uint LlmhfInjected = 0x01;

        [StructLayout(LayoutKind.Sequential)]
        private struct KbdLlHookStruct
        {
            internal uint VkCode, ScanCode, Flags, Time;
            internal IntPtr ExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint { internal int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MsLlHookStruct
        {
            internal NativePoint Point;
            internal uint MouseData, Flags, Time;
            internal IntPtr ExtraInfo;
        }

        private delegate IntPtr HookProcedure(int code, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int id, HookProcedure procedure, IntPtr module, uint threadId);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")] private static extern IntPtr GetAsyncKeyState(int key);

        private static readonly HookProcedure KeyboardProcedure = KeyboardCallback;
        private static readonly HookProcedure MouseProcedure = MouseCallback;
        private static InputHooks active;

        private readonly Action<int, bool, bool, bool> onKey;
        private readonly Action<int, int, IntPtr> onClick;
        private readonly string logPath;
        private IntPtr keyboardHook, mouseHook;

        internal InputHooks(Action<int, bool, bool, bool> keyHandler, Action<int, int, IntPtr> clickHandler, string logPath)
        {
            onKey = keyHandler;
            onClick = clickHandler;
            this.logPath = logPath;
        }

        internal bool Installed { get { return keyboardHook != IntPtr.Zero && mouseHook != IntPtr.Zero; } }

        internal bool Install()
        {
            active = this;
            if (keyboardHook == IntPtr.Zero)
            {
                keyboardHook = SetWindowsHookEx(WhKeyboardLl, KeyboardProcedure, GetModuleHandle(null), 0);
                if (keyboardHook == IntPtr.Zero) Log.Write(logPath, "SetWindowsHookEx(WH_KEYBOARD_LL) failed: " + Marshal.GetLastWin32Error());
            }
            if (mouseHook == IntPtr.Zero)
            {
                mouseHook = SetWindowsHookEx(WhMouseLl, MouseProcedure, GetModuleHandle(null), 0);
                if (mouseHook == IntPtr.Zero) Log.Write(logPath, "SetWindowsHookEx(WH_MOUSE_LL) failed: " + Marshal.GetLastWin32Error());
            }
            return Installed;
        }

        internal void Uninstall()
        {
            if (keyboardHook != IntPtr.Zero) { UnhookWindowsHookEx(keyboardHook); keyboardHook = IntPtr.Zero; }
            if (mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(mouseHook); mouseHook = IntPtr.Zero; }
            if (keyboardHook == IntPtr.Zero && mouseHook == IntPtr.Zero) active = null;
        }

        public void Dispose() { Uninstall(); }

        private static IntPtr KeyboardCallback(int code, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                InputHooks current = active;
                if (code >= 0 && current != null)
                {
                    int message = wParam.ToInt32();
                    if (message == WmKeyDown || message == WmSysKeyDown)
                    {
                        var data = (KbdLlHookStruct)Marshal.PtrToStructure(lParam, typeof(KbdLlHookStruct));
                        if ((data.Flags & (LlkhfInjected | LlkhfLowerIlInjected)) == 0)
                        {
                            bool ctrl = (GetAsyncKeyState(VkControl).ToInt64() & 0x8000) != 0;
                            bool alt = (GetAsyncKeyState(VkMenu).ToInt64() & 0x8000) != 0;
                            bool shift = (GetAsyncKeyState(VkShift).ToInt64() & 0x8000) != 0;
                            current.onKey((int)data.VkCode, ctrl, alt, shift);
                        }
                    }
                }
            }
            catch (Exception) { }
            return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
        }

        private static IntPtr MouseCallback(int code, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                InputHooks current = active;
                if (code >= 0 && current != null && wParam.ToInt32() == WmLButtonDown)
                {
                    var data = (MsLlHookStruct)Marshal.PtrToStructure(lParam, typeof(MsLlHookStruct));
                    if ((data.Flags & LlmhfInjected) == 0)
                        current.onClick(data.Point.X, data.Point.Y, ImeNative.CurrentCursor());
                }
            }
            catch (Exception) { }
            return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
        }
    }
}
