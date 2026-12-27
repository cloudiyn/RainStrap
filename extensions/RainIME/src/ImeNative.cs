using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace RainIME
{
    /// <summary>
    /// Win32 helpers for the Roblox input method guard. Everything here is either a read-only
    /// query or a normal window message sent to the Roblox window / its default IME window.
    /// No injection, no hooks into Roblox, no keyboard layout loading.
    /// </summary>
    internal static class ImeNative
    {
        internal const uint WmInputLangChangeRequest = 0x0050;
        internal const uint WmImeControl = 0x0283;
        internal const int ImcGetConversionMode = 0x0001;
        internal const int ImcSetConversionMode = 0x0002;
        internal const int ImcGetOpenStatus = 0x0005;
        internal const int ImcSetOpenStatus = 0x0006;
        internal const uint SmtoAbortIfHung = 0x0002;
        internal const uint ImeQueryTimeoutMs = 150;
        internal const uint ProcessQueryLimitedInformation = 0x1000;

        [StructLayout(LayoutKind.Sequential)]
        internal struct NativePoint { internal int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        internal struct NativeRect { internal int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        internal struct CursorInfo
        {
            internal int Size;
            internal int Flags;
            internal IntPtr Cursor;
            internal NativePoint Position;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct IconInfo
        {
            [MarshalAs(UnmanagedType.Bool)] internal bool IsIcon;
            internal int HotspotX, HotspotY;
            internal IntPtr MaskBitmap, ColorBitmap;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct NativeBitmap
        {
            internal int Type, Width, Height, WidthBytes;
            internal ushort Planes, BitsPixel;
            internal IntPtr Bits;
        }

        [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [DllImport("user32.dll")] internal static extern IntPtr GetKeyboardLayout(uint threadId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "PostMessageW", SetLastError = true)]
        internal static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
        internal static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll")] internal static extern bool IsWindow(IntPtr window);
        [DllImport("user32.dll")] internal static extern bool GetClientRect(IntPtr window, out NativeRect rect);
        [DllImport("user32.dll")] internal static extern bool ScreenToClient(IntPtr window, ref NativePoint point);
        [DllImport("user32.dll")] internal static extern bool GetCursorInfo(ref CursorInfo info);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern IntPtr LoadCursor(IntPtr instance, IntPtr name);
        [DllImport("user32.dll", SetLastError = true)] internal static extern bool GetIconInfo(IntPtr icon, out IconInfo info);
        [DllImport("user32.dll")] internal static extern uint GetDpiForWindow(IntPtr window);
        [DllImport("user32.dll")] internal static extern short GetAsyncKeyState(int key);
        [DllImport("gdi32.dll")] internal static extern int GetObject(IntPtr value, int size, out NativeBitmap bitmap);
        [DllImport("gdi32.dll")] internal static extern bool DeleteObject(IntPtr value);
        [DllImport("imm32.dll")] internal static extern IntPtr ImmGetDefaultIMEWnd(IntPtr window);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern IntPtr OpenProcess(uint access, bool inherit, int processId);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
        internal static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int length);

        // ------------------------------------------------------------------ IME control

        private static IntPtr SendImeControl(IntPtr window, int command, int value)
        {
            IntPtr ime = ImmGetDefaultIMEWnd(window);
            if (ime == IntPtr.Zero) return new IntPtr(-1);
            IntPtr result;
            if (SendMessageTimeout(ime, WmImeControl, new IntPtr(command), new IntPtr(value), SmtoAbortIfHung, ImeQueryTimeoutMs, out result) == IntPtr.Zero)
                return new IntPtr(-1);
            return result;
        }

        /// <summary>IMC_GETOPENSTATUS: -1 unknown, 0 closed, 1 open.</summary>
        internal static int ReadImeOpen(IntPtr window)
        {
            IntPtr value = SendImeControl(window, ImcGetOpenStatus, 0);
            if (value == new IntPtr(-1)) return -1;
            return value != IntPtr.Zero ? 1 : 0;
        }

        /// <summary>IMC_GETCONVERSIONMODE: -1 unknown, otherwise the IME conversion mode bitmask (low 2 bits = language).</summary>
        internal static int ReadConversionMode(IntPtr window)
        {
            IntPtr value = SendImeControl(window, ImcGetConversionMode, 0);
            if (value == new IntPtr(-1)) return -1;
            return unchecked((int)value.ToInt64());
        }

        internal static bool WriteImeOpen(IntPtr window, bool open)
        {
            return SendImeControl(window, ImcSetOpenStatus, open ? 1 : 0) != new IntPtr(-1);
        }

        internal static bool WriteConversionMode(IntPtr window, int mode)
        {
            return SendImeControl(window, ImcSetConversionMode, mode) != new IntPtr(-1);
        }

        internal static bool RequestLayout(IntPtr window, IntPtr layout)
        {
            return window != IntPtr.Zero && layout != IntPtr.Zero && PostMessage(window, WmInputLangChangeRequest, IntPtr.Zero, layout);
        }

        // ------------------------------------------------------------------ processes and layouts

        internal static string ProcessName(int processId)
        {
            IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
            if (handle != IntPtr.Zero)
            {
                try
                {
                    var buffer = new StringBuilder(1024);
                    int length = buffer.Capacity;
                    if (QueryFullProcessImageName(handle, 0, buffer, ref length) && length > 0)
                        return Path.GetFileNameWithoutExtension(buffer.ToString(0, length));
                }
                finally { CloseHandle(handle); }
            }
            try { using (Process process = Process.GetProcessById(processId)) return process.ProcessName; }
            catch (ArgumentException) { return ""; }
            catch (InvalidOperationException) { return ""; }
            catch (System.ComponentModel.Win32Exception) { return ""; }
        }

        internal static bool TryParseKlid(string text, out uint klid)
        {
            klid = 0;
            if (String.IsNullOrEmpty(text)) return false;
            text = text.Trim();
            if (text.Length == 0 || text.Length > 8) return false;
            return UInt32.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out klid);
        }

        internal static long LayoutFromKlid(uint klid)
        {
            if ((klid & 0xFFFF0000u) == 0) return (long)((klid << 16) | (klid & 0xFFFFu));
            return klid;
        }

        internal static long[] ReadConfiguredLayouts()
        {
            var ordered = new SortedDictionary<int, uint>();
            var result = new List<long>();
            try
            {
                using (RegistryKey preload = Registry.CurrentUser.OpenSubKey(@"Keyboard Layout\Preload", false))
                {
                    if (preload != null)
                    {
                        foreach (string name in preload.GetValueNames())
                        {
                            int order;
                            if (!Int32.TryParse(name, NumberStyles.Integer, CultureInfo.InvariantCulture, out order)) continue;
                            uint klid;
                            if (!TryParseKlid(Convert.ToString(preload.GetValue(name, ""), CultureInfo.InvariantCulture), out klid)) continue;
                            ordered[order] = klid;
                        }
                    }
                }
                using (RegistryKey substitutes = Registry.CurrentUser.OpenSubKey(@"Keyboard Layout\Substitutes", false))
                {
                    foreach (KeyValuePair<int, uint> pair in ordered)
                    {
                        uint klid = pair.Value;
                        if (substitutes != null)
                        {
                            uint mapped;
                            if (TryParseKlid(Convert.ToString(substitutes.GetValue(klid.ToString("x8", CultureInfo.InvariantCulture), null), CultureInfo.InvariantCulture), out mapped)) klid = mapped;
                        }
                        long layout = LayoutFromKlid(klid);
                        if (layout != 0 && !result.Contains(layout)) result.Add(layout);
                    }
                }
            }
            catch (System.Security.SecurityException) { }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
            if (result.Count == 0)
            {
                long current = GetKeyboardLayout(0).ToInt64();
                if (current != 0) result.Add(current);
            }
            return result.ToArray();
        }

        /// <summary>Chinese / Japanese / Korean input languages use an IME whose open state we manage.</summary>
        internal static bool IsImeLanguage(long layout)
        {
            switch ((int)(layout & 0xFFFF))
            {
                case 0x0804: case 0x0404: case 0x0C04: case 0x1004:
                case 0x0411: case 0x0412:
                    return true;
                default:
                    return false;
            }
        }

        internal static bool IsImeLayout(long layout) { return layout != 0 && IsImeLanguage(layout); }

        internal static string DescribeLayout(long layout)
        {
            if (layout == 0) return "未知";
            string name = null;
            switch ((int)(layout & 0xFFFF))
            {
                case 0x0409: name = "英语（美国）"; break;
                case 0x0809: name = "英语（英国）"; break;
                case 0x0804: name = "中文（简体，中国）"; break;
                case 0x0404: name = "中文（繁体，台湾）"; break;
                case 0x0C04: name = "中文（繁体，香港）"; break;
                case 0x0411: name = "日语"; break;
                case 0x0412: name = "韩语"; break;
                case 0x0407: name = "德语"; break;
                case 0x040C: name = "法语"; break;
                case 0x0410: name = "意大利语"; break;
                case 0x0C0A: name = "西班牙语"; break;
                case 0x0416: name = "葡萄牙语（巴西）"; break;
                case 0x0419: name = "俄语"; break;
                case 0x0415: name = "波兰语"; break;
                case 0x0413: name = "荷兰语"; break;
                case 0x041D: name = "瑞典语"; break;
                case 0x0414: name = "挪威语"; break;
                case 0x0406: name = "丹麦语"; break;
                case 0x040B: name = "芬兰语"; break;
                case 0x0405: name = "捷克语"; break;
                case 0x040E: name = "匈牙利语"; break;
                case 0x041F: name = "土耳其语"; break;
            }
            return name ?? ("0x" + ((ulong)layout).ToString("X8", CultureInfo.InvariantCulture));
        }

        // ------------------------------------------------------------------ cursor and chat zone

        private const int IdcArrow = 32512, IdcIbeam = 32513, IdcWait = 32514, IdcCross = 32515, IdcHand = 32649;
        private static readonly object CursorSync = new object();
        private static readonly Dictionary<long, bool> TextCursorCache = new Dictionary<long, bool>();

        /// <summary>
        /// True when the cursor captured at click time looks like a text caret:
        /// the system I-beam, or a custom cursor (such as Roblox's IBeamCursor.png) whose hotspot
        /// sits in the middle of the image. Arrows, hands, cross and hidden cursors return false.
        /// </summary>
        internal static bool IsTextCursor(IntPtr cursor)
        {
            if (cursor == IntPtr.Zero) return false;
            long key = cursor.ToInt64();
            lock (CursorSync)
            {
                bool cached;
                if (TextCursorCache.TryGetValue(key, out cached)) return cached;
            }
            bool result = ClassifyTextCursor(cursor);
            lock (CursorSync)
            {
                if (TextCursorCache.Count > 64) TextCursorCache.Clear();
                TextCursorCache[key] = result;
            }
            return result;
        }

        private static bool ClassifyTextCursor(IntPtr cursor)
        {
            try
            {
                if (cursor == LoadCursor(IntPtr.Zero, new IntPtr(IdcIbeam))) return true;
                if (cursor == LoadCursor(IntPtr.Zero, new IntPtr(IdcArrow)) ||
                    cursor == LoadCursor(IntPtr.Zero, new IntPtr(IdcWait)) ||
                    cursor == LoadCursor(IntPtr.Zero, new IntPtr(IdcCross)) ||
                    cursor == LoadCursor(IntPtr.Zero, new IntPtr(IdcHand))) return false;
                IconInfo info;
                if (!GetIconInfo(cursor, out info)) return false;
                try
                {
                    int width = 0, height = 0;
                    NativeBitmap bitmap;
                    if (info.ColorBitmap != IntPtr.Zero && GetObject(info.ColorBitmap, Marshal.SizeOf(typeof(NativeBitmap)), out bitmap) != 0)
                    {
                        width = bitmap.Width; height = bitmap.Height;
                    }
                    else if (info.MaskBitmap != IntPtr.Zero && GetObject(info.MaskBitmap, Marshal.SizeOf(typeof(NativeBitmap)), out bitmap) != 0)
                    {
                        width = bitmap.Width; height = bitmap.Height / 2;
                    }
                    if (width < 12 || height < 12) return false;
                    // Custom text carets (Roblox builds its cursor from IBeamCursor.png) keep the
                    // hotspot in the middle of the image, while arrows/hands sit at the edges.
                    int toleranceX = Math.Max(2, width / 8), toleranceY = Math.Max(2, height / 8);
                    return Math.Abs(info.HotspotX - width / 2) <= toleranceX && Math.Abs(info.HotspotY - height / 2) <= toleranceY;
                }
                finally
                {
                    if (info.MaskBitmap != IntPtr.Zero) DeleteObject(info.MaskBitmap);
                    if (info.ColorBitmap != IntPtr.Zero) DeleteObject(info.ColorBitmap);
                }
            }
            catch (Exception) { return false; }
        }

        /// <summary>Reads the cursor currently shown on screen; IntPtr.Zero when hidden or unavailable.</summary>
        internal static IntPtr CurrentCursor()
        {
            var info = new CursorInfo { Size = Marshal.SizeOf(typeof(CursorInfo)) };
            if (!GetCursorInfo(ref info)) return IntPtr.Zero;
            if ((info.Flags & 1) == 0) return IntPtr.Zero; // CURSOR_SHOWING
            return info.Cursor;
        }

        internal static double WindowScale(IntPtr window)
        {
            try
            {
                uint dpi = GetDpiForWindow(window);
                if (dpi >= 48 && dpi <= 960) return dpi / 96.0;
            }
            catch (EntryPointNotFoundException) { }
            catch (DllNotFoundException) { }
            return 1.0;
        }

        /// <summary>Top-left corner of the Roblox window (top bar / chat button / chat window).</summary>
        internal static bool IsChatZonePoint(IntPtr window, int screenX, int screenY, int logicalWidth, int logicalHeight)
        {
            try
            {
                NativeRect client;
                if (!GetClientRect(window, out client)) return false;
                var point = new NativePoint { X = screenX, Y = screenY };
                if (!ScreenToClient(window, ref point)) return false;
                double scale = WindowScale(window);
                double limitX = Math.Min(client.Right - client.Left, logicalWidth * scale);
                double limitY = Math.Min(client.Bottom - client.Top, logicalHeight * scale);
                return point.X >= 0 && point.Y >= 0 && point.X <= limitX && point.Y <= limitY;
            }
            catch (Exception) { return false; }
        }
    }

    internal interface IGuardEnvironment
    {
        IntPtr ForegroundWindow { get; }
        string ProcessName(IntPtr window);
        int ThreadId(IntPtr window);
        IntPtr WindowLayout(IntPtr window);
        long[] ConfiguredLayouts();
        bool IsIme(IntPtr layout);
        int ReadImeOpen(IntPtr window);
        int ReadConversionMode(IntPtr window);
        bool WriteImeOpen(IntPtr window, bool open);
        bool WriteConversionMode(IntPtr window, int mode);
        bool RequestLayout(IntPtr window, IntPtr layout);
        bool IsWindow(IntPtr window);
        bool IsTextCursor(IntPtr cursorHandle);
        bool IsChatZonePoint(IntPtr window, int screenX, int screenY);
    }

    internal class Win32GuardEnvironment : IGuardEnvironment
    {
        private readonly object sync = new object();
        private long[] configured = new long[0];
        private int configuredAt;
        private bool configuredValid;
        private int zoneWidth, zoneHeight;

        internal Win32GuardEnvironment(int zoneWidthLogical, int zoneHeightLogical)
        {
            zoneWidth = zoneWidthLogical;
            zoneHeight = zoneHeightLogical;
        }

        internal void SetChatZone(int widthLogical, int heightLogical)
        {
            zoneWidth = widthLogical;
            zoneHeight = heightLogical;
        }

        public virtual IntPtr ForegroundWindow { get { return ImeNative.GetForegroundWindow(); } }

        public virtual string ProcessName(IntPtr window)
        {
            if (window == IntPtr.Zero) return "";
            uint processId;
            ImeNative.GetWindowThreadProcessId(window, out processId);
            return processId == 0 ? "" : ImeNative.ProcessName((int)processId);
        }

        public virtual int ThreadId(IntPtr window)
        {
            uint processId;
            return (int)ImeNative.GetWindowThreadProcessId(window, out processId);
        }

        public virtual IntPtr WindowLayout(IntPtr window)
        {
            if (window == IntPtr.Zero) return IntPtr.Zero;
            int thread = ThreadId(window);
            return thread == 0 ? IntPtr.Zero : ImeNative.GetKeyboardLayout((uint)thread);
        }

        public virtual long[] ConfiguredLayouts()
        {
            lock (sync)
            {
                int now = Environment.TickCount;
                int elapsed = unchecked(now - configuredAt);
                if (!configuredValid || elapsed >= 4000 || elapsed < 0)
                {
                    configured = ImeNative.ReadConfiguredLayouts();
                    configuredAt = now;
                    configuredValid = true;
                }
                return (long[])configured.Clone();
            }
        }

        public virtual bool IsIme(IntPtr layout) { return ImeNative.IsImeLayout(layout.ToInt64()); }
        public virtual int ReadImeOpen(IntPtr window) { return ImeNative.ReadImeOpen(window); }
        public virtual int ReadConversionMode(IntPtr window) { return ImeNative.ReadConversionMode(window); }
        public virtual bool WriteImeOpen(IntPtr window, bool open) { return ImeNative.WriteImeOpen(window, open); }
        public virtual bool WriteConversionMode(IntPtr window, int mode) { return ImeNative.WriteConversionMode(window, mode); }
        public virtual bool RequestLayout(IntPtr window, IntPtr layout) { return ImeNative.RequestLayout(window, layout); }
        public virtual bool IsWindow(IntPtr window) { return window != IntPtr.Zero && ImeNative.IsWindow(window); }
        public virtual bool IsTextCursor(IntPtr cursorHandle) { return ImeNative.IsTextCursor(cursorHandle); }
        public virtual bool IsChatZonePoint(IntPtr window, int screenX, int screenY) { return ImeNative.IsChatZonePoint(window, screenX, screenY, zoneWidth, zoneHeight); }
    }
}
