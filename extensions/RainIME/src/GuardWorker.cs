using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace RainIME
{
    /// <summary>
    /// Owns the guard state machine on a dedicated worker thread: drains the hook events,
    /// polls the foreground window every 50 ms, applies settings changes, persists the
    /// remembered Chinese/English mode, honours the RainStrap extension lifecycle (stop file,
    /// launcher process) and publishes a snapshot + optional telemetry file.
    /// </summary>
    internal sealed class GuardWorker : IDisposable
    {
        private struct KeyEvent
        {
            internal int VirtualKey;
            internal bool Ctrl, Alt, Shift;
        }

        private struct ClickEvent
        {
            internal int X, Y;
            internal IntPtr Cursor;
        }

        private readonly SettingsManager settings;
        private readonly string logPath, stopFile, telemetryPath;
        private readonly int launcherPid;
        private readonly Win32GuardEnvironment env;
        private readonly ImeGuard guard;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly AutoResetEvent signal = new AutoResetEvent(false);
        private readonly object queueLock = new object();
        private readonly Queue<KeyEvent> keys = new Queue<KeyEvent>();
        private readonly Queue<ClickEvent> clicks = new Queue<ClickEvent>();
        private readonly object stateLock = new object();
        private Thread thread;
        private volatile bool stopping;
        private volatile bool finished;
        private volatile bool robloxRunning;
        private bool forceCloseRequested;
        private int requestedRemembered = -1;
        private ExtensionSettings pendingSettings;
        private GuardSnapshot snapshot = new GuardSnapshot();
        private Process launcherProcess;
        private long lastTelemetryAt = long.MinValue / 4;
        private GuardSnapshot lastTelemetrySnapshot;
        private bool lastTelemetryRunning;

        internal GuardWorker(SettingsManager settings, string logPath, string stopFile, string telemetryPath, int launcherPid)
        {
            this.settings = settings;
            this.logPath = logPath;
            this.stopFile = stopFile ?? "";
            this.telemetryPath = telemetryPath ?? "";
            this.launcherPid = launcherPid;
            ExtensionSettings initial = settings.Get();
            env = new Win32GuardEnvironment(initial.ChatZoneWidth, initial.ChatZoneHeight);
            guard = new ImeGuard(env, delegate { return clock.ElapsedMilliseconds; }, initial.RememberedChinese);
            guard.RememberedChanged += OnRememberedChanged;
            ApplySettingsLocked(initial);
        }

        internal int LauncherPid { get { return launcherPid; } }
        internal bool RobloxRunning { get { return robloxRunning; } }
        internal bool HasStopped { get { return finished; } }

        internal void Start()
        {
            if (thread != null) return;
            thread = new Thread(Loop) { IsBackground = true, Name = "RainIME guard" };
            thread.Start();
        }

        internal void Stop()
        {
            stopping = true;
            signal.Set();
            Thread worker = thread;
            if (worker != null && worker.IsAlive && worker != Thread.CurrentThread) worker.Join(4000);
            thread = null;
        }

        public void Dispose() { Stop(); signal.Close(); }

        internal GuardSnapshot GetSnapshot()
        {
            lock (stateLock) return snapshot;
        }

        internal void PostKey(int virtualKey, bool ctrl, bool alt, bool shift)
        {
            lock (queueLock) keys.Enqueue(new KeyEvent { VirtualKey = virtualKey, Ctrl = ctrl, Alt = alt, Shift = shift });
            signal.Set();
        }

        internal void PostClick(int screenX, int screenY, IntPtr cursor)
        {
            lock (queueLock) clicks.Enqueue(new ClickEvent { X = screenX, Y = screenY, Cursor = cursor });
            signal.Set();
        }

        internal void ApplySettings(ExtensionSettings value)
        {
            if (value == null) return;
            lock (queueLock) pendingSettings = value.Clone();
            signal.Set();
        }

        internal void RequestForceClose()
        {
            lock (queueLock) forceCloseRequested = true;
            signal.Set();
        }

        internal void RequestRemembered(bool chinese)
        {
            lock (queueLock) requestedRemembered = chinese ? 1 : 0;
            signal.Set();
        }

        private void ApplySettingsLocked(ExtensionSettings value)
        {
            ExtensionSettings copy = value.Clone();
            copy.Normalize();
            env.SetChatZone(copy.ChatZoneWidth, copy.ChatZoneHeight);
            guard.UpdateOptions(copy.ToGuardOptions());
        }

        private void OnRememberedChanged()
        {
            bool chinese = guard.RememberedChinese;
            try { settings.Update(delegate(ExtensionSettings s) { s.RememberedChinese = chinese; }); }
            catch (Exception error) { Log.Write(logPath, "remembered save: " + error.Message); }
            Log.Write(logPath, "remembered mode: " + (chinese ? "Chinese" : "English"));
            signal.Set();
        }

        private void Loop()
        {
            Log.Write(logPath, "worker started (" + (launcherPid > 0 ? "RainStrap launcher pid " + launcherPid : "standalone") + ")");
            long lastHousekeeping = long.MinValue / 4;
            while (!stopping)
            {
                long now = clock.ElapsedMilliseconds;
                if (now - lastHousekeeping >= 500)
                {
                    lastHousekeeping = now;
                    try
                    {
                        if (ShouldStop()) break;
                        ExtensionSettings reloaded = settings.ReloadIfChanged();
                        if (reloaded != null)
                        {
                            ApplySettingsLocked(reloaded);
                            Log.Write(logPath, "settings reloaded from file");
                        }
                        RefreshRobloxRunning();
                    }
                    catch (Exception error) { Log.Write(logPath, "housekeeping: " + error.Message); }
                }
                ApplyPending();
                try { guard.Tick(); }
                catch (Exception error) { Log.Write(logPath, "tick: " + error.Message); }
                DrainEvents();
                Publish(now);
                signal.WaitOne(50);
            }
            try { guard.Shutdown(); } catch (Exception) { }
            robloxRunning = false;
            Publish(clock.ElapsedMilliseconds);
            Log.Write(logPath, "worker stopped");
            finished = true;
        }

        private void ApplyPending()
        {
            ExtensionSettings next = null;
            bool close = false;
            int remembered = -1;
            lock (queueLock)
            {
                next = pendingSettings; pendingSettings = null;
                close = forceCloseRequested; forceCloseRequested = false;
                remembered = requestedRemembered; requestedRemembered = -1;
            }
            if (next != null) ApplySettingsLocked(next);
            if (remembered >= 0) guard.SetRemembered(remembered == 1, true);
            if (close) Log.Write(logPath, "force close: " + guard.ForceClose());
        }

        private void DrainEvents()
        {
            KeyEvent[] pendingKeys = null;
            ClickEvent[] pendingClicks = null;
            lock (queueLock)
            {
                if (keys.Count > 0) { pendingKeys = keys.ToArray(); keys.Clear(); }
                if (clicks.Count > 0) { pendingClicks = clicks.ToArray(); clicks.Clear(); }
            }
            if (pendingKeys != null)
                for (int i = 0; i < pendingKeys.Length; i++)
                {
                    try { guard.OnKeyDown(pendingKeys[i].VirtualKey, pendingKeys[i].Ctrl, pendingKeys[i].Alt, pendingKeys[i].Shift); }
                    catch (Exception error) { Log.Write(logPath, "key: " + error.Message); }
                }
            if (pendingClicks != null)
                for (int i = 0; i < pendingClicks.Length; i++)
                {
                    try { guard.OnLeftClick(pendingClicks[i].X, pendingClicks[i].Y, pendingClicks[i].Cursor); }
                    catch (Exception error) { Log.Write(logPath, "click: " + error.Message); }
                }
        }

        private void Publish(long now)
        {
            GuardSnapshot next = guard.Snapshot();
            if (next.State == GuardState.Outside)
            {
                IntPtr fg = ImeNative.GetForegroundWindow();
                next.ForegroundProcess = fg != IntPtr.Zero ? env.ProcessName(fg) : "";
            }
            lock (stateLock) snapshot = next;
            if (String.IsNullOrEmpty(telemetryPath)) return;
            bool changed = lastTelemetrySnapshot == null || next.State != lastTelemetrySnapshot.State || next.Trigger != lastTelemetrySnapshot.Trigger ||
                next.Status != lastTelemetrySnapshot.Status || next.RememberedChinese != lastTelemetrySnapshot.RememberedChinese ||
                next.LastOpen != lastTelemetrySnapshot.LastOpen || next.LastConv != lastTelemetrySnapshot.LastConv ||
                next.CurrentLayout != lastTelemetrySnapshot.CurrentLayout || next.LayoutPending != lastTelemetrySnapshot.LayoutPending ||
                next.ForegroundProcess != lastTelemetrySnapshot.ForegroundProcess || robloxRunning != lastTelemetryRunning;
            if (changed || now - lastTelemetryAt >= 1000)
            {
                Telemetry.Write(telemetryPath, next, robloxRunning, now);
                lastTelemetryAt = now;
                lastTelemetrySnapshot = next;
                lastTelemetryRunning = robloxRunning;
            }
        }

        private void RefreshRobloxRunning()
        {
            bool running = false;
            foreach (string name in new[] { "RobloxPlayerBeta", "RobloxPlayer" })
            {
                try
                {
                    Process[] matches = Process.GetProcessesByName(name);
                    if (matches.Length > 0) running = true;
                    for (int i = 0; i < matches.Length; i++) matches[i].Dispose();
                }
                catch (Exception) { }
            }
            robloxRunning = running;
        }

        private bool ShouldStop()
        {
            if (!String.IsNullOrEmpty(stopFile))
            {
                try { if (File.Exists(stopFile)) { Log.Write(logPath, "stop file detected"); return true; } }
                catch (Exception) { }
            }
            if (launcherPid > 0)
            {
                if (launcherProcess == null)
                {
                    try { launcherProcess = Process.GetProcessById(launcherPid); }
                    catch (ArgumentException) { Log.Write(logPath, "launcher process no longer exists"); return true; }
                }
                try { if (launcherProcess.HasExited) { Log.Write(logPath, "launcher process exited"); return true; } }
                catch (InvalidOperationException) { Log.Write(logPath, "launcher process exited"); return true; }
                catch (System.ComponentModel.Win32Exception) { }
            }
            return false;
        }
    }
}
