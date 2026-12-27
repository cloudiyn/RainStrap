using System;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;

namespace RainIME
{
    internal static class Log
    {
        private static readonly object Sync = new object();

        internal static void Write(string path, string message)
        {
            if (String.IsNullOrEmpty(path)) return;
            try
            {
                lock (Sync)
                {
                    if (File.Exists(path) && new FileInfo(path).Length > 262144) File.Delete(path);
                    File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + message + Environment.NewLine, new UTF8Encoding(false));
                }
            }
            catch (Exception) { }
        }
    }

    /// <summary>
    /// Persisted extension settings. Stored as JSON in the extension data folder (or the path
    /// supplied by RainStrap through RAINSTRAP_IME_SETTINGS).
    /// </summary>
    [DataContract]
    public sealed class ExtensionSettings
    {
        [DataMember] public bool Enabled { get; set; }
        [DataMember] public bool OpenOnChatKeys { get; set; }
        [DataMember] public bool OpenOnTextCursorClick { get; set; }
        [DataMember] public bool OpenOnChatZoneClick { get; set; }
        [DataMember] public bool ClickThenShift { get; set; }
        [DataMember] public bool RememberedChinese { get; set; }
        [DataMember] public int ChatZoneWidth { get; set; }
        [DataMember] public int ChatZoneHeight { get; set; }
        [DataMember] public int ClickThenShiftMs { get; set; }

        public ExtensionSettings()
        {
            Enabled = true;
            OpenOnChatKeys = true;
            OpenOnTextCursorClick = true;
            OpenOnChatZoneClick = true;
            ClickThenShift = true;
            RememberedChinese = true;
            ChatZoneWidth = 176;
            ChatZoneHeight = 72;
            ClickThenShiftMs = 2500;
        }

        public ExtensionSettings Clone() { return (ExtensionSettings)MemberwiseClone(); }

        public void Normalize()
        {
            if (ChatZoneWidth < 40) ChatZoneWidth = 40;
            if (ChatZoneWidth > 800) ChatZoneWidth = 800;
            if (ChatZoneHeight < 24) ChatZoneHeight = 24;
            if (ChatZoneHeight > 600) ChatZoneHeight = 600;
            if (ClickThenShiftMs < 0) ClickThenShiftMs = 0;
            if (ClickThenShiftMs > 10000) ClickThenShiftMs = 10000;
        }

        internal GuardOptions ToGuardOptions()
        {
            return new GuardOptions {
                Enabled = Enabled, OpenOnChatKeys = OpenOnChatKeys, OpenOnTextCursorClick = OpenOnTextCursorClick,
                OpenOnChatZoneClick = OpenOnChatZoneClick, ClickThenShift = ClickThenShift, ClickThenShiftMs = ClickThenShiftMs
            };
        }
    }

    /// <summary>
    /// Thread-safe settings file owner shared by the UI and the guard worker.
    /// </summary>
    internal sealed class SettingsManager
    {
        /// <summary>
        /// Nullable mirror of <see cref="ExtensionSettings"/>. A settings file written by hand or
        /// by a RainStrap extension master control may only contain a subset of the fields (or
        /// unrelated keys); missing fields keep their defaults instead of becoming false / 0.
        /// </summary>
        [DataContract]
        private sealed class SettingsFile
        {
            [DataMember(Name = "Enabled")] public bool? Enabled { get; set; }
            [DataMember(Name = "OpenOnChatKeys")] public bool? OpenOnChatKeys { get; set; }
            [DataMember(Name = "OpenOnTextCursorClick")] public bool? OpenOnTextCursorClick { get; set; }
            [DataMember(Name = "OpenOnChatZoneClick")] public bool? OpenOnChatZoneClick { get; set; }
            [DataMember(Name = "ClickThenShift")] public bool? ClickThenShift { get; set; }
            [DataMember(Name = "RememberedChinese")] public bool? RememberedChinese { get; set; }
            [DataMember(Name = "ChatZoneWidth")] public int? ChatZoneWidth { get; set; }
            [DataMember(Name = "ChatZoneHeight")] public int? ChatZoneHeight { get; set; }
            [DataMember(Name = "ClickThenShiftMs")] public int? ClickThenShiftMs { get; set; }

            internal ExtensionSettings ToSettings()
            {
                var value = new ExtensionSettings();
                if (Enabled.HasValue) value.Enabled = Enabled.Value;
                if (OpenOnChatKeys.HasValue) value.OpenOnChatKeys = OpenOnChatKeys.Value;
                if (OpenOnTextCursorClick.HasValue) value.OpenOnTextCursorClick = OpenOnTextCursorClick.Value;
                if (OpenOnChatZoneClick.HasValue) value.OpenOnChatZoneClick = OpenOnChatZoneClick.Value;
                if (ClickThenShift.HasValue) value.ClickThenShift = ClickThenShift.Value;
                if (RememberedChinese.HasValue) value.RememberedChinese = RememberedChinese.Value;
                if (ChatZoneWidth.HasValue) value.ChatZoneWidth = ChatZoneWidth.Value;
                if (ChatZoneHeight.HasValue) value.ChatZoneHeight = ChatZoneHeight.Value;
                if (ClickThenShiftMs.HasValue) value.ClickThenShiftMs = ClickThenShiftMs.Value;
                value.Normalize();
                return value;
            }
        }

        private readonly object sync = new object();
        private readonly string path;
        private readonly string logPath;
        private ExtensionSettings current;
        private DateTime loadedWriteUtc;

        internal SettingsManager(string path, string logPath)
        {
            this.path = path;
            this.logPath = logPath;
            current = ReadFile();
        }

        internal string Path { get { return path; } }

        internal ExtensionSettings Get()
        {
            lock (sync) return current.Clone();
        }

        internal ExtensionSettings Update(Action<ExtensionSettings> change)
        {
            lock (sync)
            {
                change(current);
                current.Normalize();
                SaveLocked();
                return current.Clone();
            }
        }

        /// <summary>Returns the new settings when the file was changed by another process, otherwise null.</summary>
        internal ExtensionSettings ReloadIfChanged()
        {
            lock (sync)
            {
                try
                {
                    if (!File.Exists(path)) return null;
                    DateTime write = File.GetLastWriteTimeUtc(path);
                    if (write == loadedWriteUtc) return null;
                    ExtensionSettings loaded = ReadFile();
                    current = loaded;
                    return loaded.Clone();
                }
                catch (Exception error) { Log.Write(logPath, "settings reload: " + error.Message); return null; }
            }
        }

        private ExtensionSettings ReadFile()
        {
            try
            {
                if (File.Exists(path))
                {
                    var info = new FileInfo(path);
                    if (info.Length > 0 && info.Length <= 65536)
                    {
                        byte[] data = File.ReadAllBytes(path);
                        var serializer = new DataContractJsonSerializer(typeof(SettingsFile));
                        using (var stream = new MemoryStream(data))
                        {
                            var loaded = serializer.ReadObject(stream) as SettingsFile;
                            if (loaded != null)
                            {
                                loadedWriteUtc = info.LastWriteTimeUtc;
                                return loaded.ToSettings();
                            }
                        }
                    }
                }
            }
            catch (Exception error) { Log.Write(logPath, "settings load: " + error.Message); }
            return new ExtensionSettings();
        }

        private void SaveLocked()
        {
            try
            {
                string dir = System.IO.Path.GetDirectoryName(path);
                if (!String.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var serializer = new DataContractJsonSerializer(typeof(ExtensionSettings));
                using (var stream = new MemoryStream())
                {
                    serializer.WriteObject(stream, current);
                    string temp = path + ".tmp";
                    File.WriteAllBytes(temp, stream.ToArray());
                    try
                    {
                        if (File.Exists(path)) File.Replace(temp, path, null, true);
                        else File.Move(temp, path);
                    }
                    catch (IOException) { File.Copy(temp, path, true); File.Delete(temp); }
                    catch (PlatformNotSupportedException) { File.Copy(temp, path, true); File.Delete(temp); }
                }
                loadedWriteUtc = File.GetLastWriteTimeUtc(path);
            }
            catch (Exception error) { Log.Write(logPath, "settings save: " + error.Message); }
        }
    }

    internal static class Telemetry
    {
        private static readonly object Sync = new object();

        internal static void Write(string path, GuardSnapshot snapshot, bool robloxRunning, long nowMs)
        {
            if (String.IsNullOrEmpty(path)) return;
            try
            {
                string text = "{" +
                    "\"state\":\"" + snapshot.State + "\"," +
                    "\"trigger\":\"" + snapshot.Trigger + "\"," +
                    "\"status\":" + Quote(snapshot.Status) + "," +
                    "\"remembered\":\"" + (snapshot.RememberedChinese ? "Chinese" : "English") + "\"," +
                    "\"ime\":\"" + (snapshot.ImeStateText ?? "") + "\"," +
                    "\"layout\":\"" + Hex(snapshot.CurrentLayout) + "\"," +
                    "\"preferred\":\"" + Hex(snapshot.PreferredLayout) + "\"," +
                    "\"layoutPending\":" + (snapshot.LayoutPending ? "true" : "false") + "," +
                    "\"robloxRunning\":" + (robloxRunning ? "true" : "false") + "," +
                    "\"time\":" + nowMs.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                    "}";
                lock (Sync)
                {
                    string dir = System.IO.Path.GetDirectoryName(path);
                    if (!String.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.WriteAllText(path, text, new UTF8Encoding(false));
                }
            }
            catch (Exception) { }
        }

        private static string Hex(IntPtr value) { return "0x" + ((ulong)value.ToInt64()).ToString("X8", System.Globalization.CultureInfo.InvariantCulture); }

        private static string Quote(string value)
        {
            if (value == null) return "\"\"";
            var builder = new StringBuilder("\"");
            foreach (char c in value)
            {
                switch (c)
                {
                    case '"': builder.Append("\\\""); break;
                    case '\\': builder.Append("\\\\"); break;
                    case '\n': builder.Append("\\n"); break;
                    case '\r': builder.Append("\\r"); break;
                    case '\t': builder.Append("\\t"); break;
                    default: builder.Append(c); break;
                }
            }
            return builder.Append('"').ToString();
        }
    }
}
