using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace GCSuspend
{
    /// <summary>
    /// <summary>
    /// Suspends the managed GC (Boehm) to eliminate the periodic GC stutter.
    ///
    /// --------- How it works ---------
    /// Koikatsu runs Unity 5.6 + Mono (Boehm GC), which can only collect with a full stop-the-world.
    /// This reuses two exports of monoPatcher.dll (bundled with CharaAnime):
    ///   monoPatchInit()        patches mono memory at runtime (no game files touched)
    ///   monoSetGCStatus(bool)  enable / disable GC
    ///
    /// Note: "disabling GC" here actually means **raising the collection threshold a lot**
    /// (not turning it off completely).
    /// Measured: the heap grows to ~9 GB before one collection, drops back to ~3.4 GB, then grows again.
    /// So process memory does not grow without bound - it has a ceiling, but a high one.
    ///
    /// --------- Changes in v1.2 vs v1.1 ---------
    /// 1) Reverted the workarounds added for "ResourceUnloadOptimizations was removed":
    ///    - Multi-round collection (3x GC.Collect + WaitForPendingFinalizers + 4MB convergence check)
    ///      -> back to a single GC.Collect(GC.MaxGeneration)
    ///      (RUO must stay installed now; it owns native resources, so we no longer need to crush memory)
    ///    - "Also release native memory" default changed from on -> **off**
    ///      (when on it also runs Resources.UnloadUnusedAssets + EmptyWorkingSet, which stutters badly)
    /// 2) Heap limit: default 8192 -> **16384 MB**, max 16384 -> **32768 MB**
    /// 3) Force collect key: default F10 -> **None**
    /// 4) Performance: hotkey cached in a KeyCode field (no per-frame ConfigEntry reads),
    ///    WaitForSeconds reused, struct sizes cached, Update returns immediately when no hotkey.
    /// 5) "Restore on quit" removed as an option and made **always on**:
    ///    GC is always restored on plugin unload / quit, so it cannot be left suspended.
    /// 6) The GCSuspendDiag F8 panel was merged in (same content, plus one Display option):
    ///    option "Show panel" = panel toggle, the hotkey flips it and writes back to cfg.
    ///    When the panel is closed nothing is sampled or drawn, zero overhead.
    /// 7) The safety valve re-asserts "suspended" every round, so other plugins cannot silently re-enable GC:
    ///    MMD Director calls GcSetStatusX(True) when playback stops and does not notify us -
    ///    measured: "after running MMD once in the studio this plugin silently stopped working".
    ///    Now it is re-disabled every N seconds, so it self-heals within N seconds.
    ///
    /// --------- Changes in v1.3 vs v1.2 ---------
    /// 1) New: background cleanup. On losing focus it collects once immediately, then keeps
    ///    checking the heap against the background threshold (default 5 GB) while in the background.
    ///    Works for both runInBackground settings; ValveLoop steps aside via _bgPending.
    /// 2) GC.Collect is thread-agnostic, but it MUST be preceded by SetGcPaused(false) -
    ///    otherwise Boehm ignores it (measured: 0ms, heap unchanged).
    /// 3) Display name stays "GC Suspend"; the panel hotkey is configurable (default F8).
    ///
    /// --------- Safety valve ---------
    /// While suspended it checks GC.GetTotalMemory() every N seconds; above the heap limit it does
    /// "enable -> one forced collection -> disable again". Note that an explicit Collect does nothing
    /// while GC is suspended - monoSetGCStatus(true) must come first.
    ///
    /// --------- Relationship with ResourceUnloadOptimizations ---------
    /// They do not conflict and can be installed together. RUO handles "native asset unloading",
    /// this plugin handles "managed GC frequency", each owns its own part.
    /// **RUO must not be removed** - without it the studio and the main game stutter badly when loading scenes.
    /// </summary>
    /// </summary>
    [BepInPlugin(Guid, "GC Suspend", Version)]
    [BepInIncompatibility("bucky.kk.gcsuspend.cn")]
#if !NOPROC
    [BepInProcess("Koikatu.exe")]
    [BepInProcess("CharaStudio.exe")]
    [BepInProcess("KoikatuVR.exe")]
    [BepInProcess("Koikatsu Party.exe")]
    [BepInProcess("Koikatsu Party VR.exe")]
#endif
    public class GCSuspendPlugin : BaseUnityPlugin
    {
        public const string Guid = "bucky.kk.gcsuspend";
        public const string Version = "1.3.2";

        private const string HSceneName = "HProc";

        // ---------------- Native interop ----------------

        private delegate bool GcInitDelegate();

        private delegate bool GcSetStatusDelegate(bool enable);

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_MEMORY_COUNTERS_EX2
        {
            public uint cb;
            public uint PageFaultCount;
            public ulong PeakWorkingSetSize;
            public ulong WorkingSetSize;
            public ulong QuotaPeakPagedPoolUsage;
            public ulong QuotaPagedPoolUsage;
            public ulong QuotaPeakNonPagedPoolUsage;
            public ulong QuotaNonPagedPoolUsage;
            public ulong PagefileUsage;
            public ulong PeakPagefileUsage;
            public ulong PrivateUsage;
            public ulong PrivateWorkingSetSize;
            public ulong SharedCommitUsage;
        }

        private static readonly uint MemCountersSize =
            (uint)Marshal.SizeOf(typeof(PROCESS_MEMORY_COUNTERS_EX2));

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibrary(string lpFileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("psapi.dll", SetLastError = true)]
        private static extern bool GetProcessMemoryInfo(IntPtr hProcess,
            ref PROCESS_MEMORY_COUNTERS_EX2 counters, uint size);

        [DllImport("psapi.dll", SetLastError = true)]
        private static extern bool EmptyWorkingSet(IntPtr hProcess);

        /// <summary>Output of GlobalMemoryStatusEx (dwMemoryLoad is the same percentage Task Manager shows).</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        private static GcSetStatusDelegate _gcSetStatus;

        /// <summary>
        /// Address of the GC suspend counter inside mono.dll (>0 = GC fully stopped).
        /// Resolved from the actual instructions by LocateGcCounter(), never hardcoded.
        /// </summary>
        private static IntPtr _gcCounter;

        // ---------------- Configuration ----------------

        private ConfigEntry<bool> _enabled;
        private ConfigEntry<bool> _onlyInH;
        private ConfigEntry<int> _heapLimitGb;
        private ConfigEntry<float> _checkInterval;
        private ConfigEntry<int> _sysMemTriggerPct;
        private ConfigEntry<int> _trimMinMb;
        private ConfigEntry<float> _trimCooldown;
        private ConfigEntry<bool> _showPanel;
        /// <summary>Panel hotkey (configurable, F8 by default).</summary>
        private ConfigEntry<KeyboardShortcut> _panelKey;

        // ---------------- Background safety valve (the only path that works when runInBackground=false) ----------------

        /// <summary>Background timer. Runs on the ThreadPool, independent of the Unity main loop (only does the process memory trim).</summary>
        private System.Threading.Timer _bgTimer;
        /// <summary>Timestamp of the last focus-loss collection (global throttle, so fast Alt+Tab does not collect repeatedly).</summary>
        private long _lastBgCleanTicks;
        /// <summary>Timestamp of the last background heap read. Checking the background limit every 5 s is enough; the less we read, the less we fight the main thread for the allocator lock.</summary>
        private long _lastBgHeapCheckTicks;

        /// <summary>Background heap limit (GB) used while unfocused. Lower than the foreground one, so it collects more eagerly.</summary>
        private ConfigEntry<int> _bgHeapLimitGb;
        /// <summary>Volatile cache of _bgHeapLimitGb (background threads must not read ConfigEntry).</summary>
        private volatile int _vBgHeapLimitGb = 5;

        // ---- Background cleanup ----
        /// <summary>Master switch for background cleanup. Off = nothing on this page applies.</summary>
        private ConfigEntry<bool> _bgEnabled;
        /// <summary>Collect once immediately after losing focus (without waiting for the heap to reach the threshold).</summary>
        private ConfigEntry<bool> _bgInstantClean;
        /// <summary>Whether we are in "background mode": set on focus loss, cleared on focus gain. Read by the background thread; ValveLoop steps aside while it is set.</summary>
        private volatile bool _bgPending;

        /// <summary>Cached Application.runInBackground (background threads must not call Unity APIs).</summary>
        private volatile bool _vRunInBg;

        // ---------------- State ----------------

        private bool _isStudio;
        private volatile bool _suspended;
        private bool _patchFailed;
        private Coroutine _valve;

        /// <summary>Time of the last system memory trim.</summary>
        // Stopwatch ticks instead of Time: background threads read this and the Time API is not thread-safe
        private long _lastTrimTicks = long.MinValue / 2;
        /// <summary>When to check system memory next.</summary>
        private long _nextTrimCheckTicks;

        // Volatile caches of config values: written on the main thread (Awake / SettingChanged), read-only on background threads
        private volatile int _vTriggerPct = 85;
        private volatile int _vTrimMinMb = 6144;
        private volatile int _vTrimCooldownMs = 10000;
        private volatile int _vCheckIntervalMs = 3000;
        /// <summary>Whether a trim is running on a worker thread (1 = running), prevents re-entry.</summary>
        private static int _trimRunning;

        /// <summary>Cached hotkey. No need to read the ConfigEntry every frame; refreshed only when the config changes.</summary>

        // ---------------- Monitor panel ----------------

        private bool _panelOn;                 // Cached value of _showPanel, avoids reading the ConfigEntry every frame
        private GUIStyle _style;
        private float _nextCache;
        private bool _cSuspended;
        private bool _cHProc;
        private string _cHeap = "?";
        private string _cProcMem = "?";
        private string _cProc = "?";
        private string _cCounter = "?";
        private string _cSysMem = "?";
        private string _cLastTrim = "—";
        private string _cHotkey = "F8";

        // Panel text cache: OnGUI runs several times per frame (Layout/Repaint), so the strings are
        // built once every 0.5 s in Update and OnGUI only draws them - no per-frame string garbage.
        private string _sTitle = "GC Suspend  monitor";
        private string _sSusp = "Suspended: (GC disabled)";
        private string _sHeap = "Managed heap: — MB    GC counter: —";
        private string _sProc = "Process memory: — MB (same as Task Manager)";
        private string _sSys = "System memory: —";
        private string _sH = "H scene: —    Process: —";
        private string _sTrim = "Last trim: —";

        // ---------------- Diagnostic fields (read via reflection by GCSuspendDiag, do not rename) ----------------

        public static int DiagValveCount;
        public static long DiagProcBefore;
        public static long DiagProcAfter;
        public static long DiagHeapBefore;
        public static long DiagHeapAfter;
        public static float DiagUnloadSeconds;
        public static bool DiagUnloadCompleted;
        public static int DiagUnloadState;
        public static string DiagUnloadError = "";
        public static int DiagRounds;
        public static int DiagAttempt;
        public static int DiagF10Count;
        public static long DiagF10Before;
        public static long DiagF10After;
        public static int DiagF10Rounds;

        // System memory trim (fully independent of the GC collection above)
        public static int DiagTrimCount;        // Total number of trims
        public static int DiagTrimLoad;         // System memory percentage when triggered
        public static long DiagTrimBefore;      // Process memory before the trim (bytes)
        public static long DiagTrimAfter;       // Process memory after the trim (bytes)
        public static long DiagTrimMs;          // Actual duration of this trim on the worker thread
        public static bool DiagTrimManual;      // Whether this trim was triggered manually

        // ---------------- Lifecycle ----------------

        /// <summary>
        /// Sort tag for ConfigurationManager. Larger Order comes first within a section.
        /// Without ConfigurationManager installed this is just a plain object and does not affect loading.
        /// </summary>
        private static ConfigurationManagerAttributes OrderTag(int order)
        {
            return new ConfigurationManagerAttributes { Order = order };
        }

        private void Awake()
        {
            _enabled = Config.Bind("General", "Enable", true,
                new ConfigDescription(
                    "Master switch\n"
                    + "Off = re-enable GC immediately (no restart needed)",
                    null, OrderTag(7)));

            _onlyInH = Config.Bind("General", "Only in H scenes", true,
                new ConfigDescription(
                    "Suspend GC only in H scenes (auto on when entering, auto off when leaving)\n"
                    + "Off = suspend GC globally\n"
                    + "CharaStudio is unaffected and always suspends",
                    null, OrderTag(6)));

            _heapLimitGb = Config.Bind("General", "Heap limit (GB)", 16,
                new ConfigDescription(
                    "Collect once the managed heap exceeds this size\n"
                    + "Higher = fewer collections but longer stutters each time; too high is pointless",
                    new AcceptableValueRange<int>(1, 32), OrderTag(5)));

            _checkInterval = Config.Bind("General", "Check interval (s)", 3f,
                new ConfigDescription(
                    "Seconds between heap checks. Exceeding the limit triggers one collection",
                    new AcceptableValueRange<float>(1f, 60f), OrderTag(4)));

            _sysMemTriggerPct = Config.Bind("General", "System memory trigger (%)", 85,
                new ConfigDescription(
                    "Trim the game process memory once system memory (the Task Manager percentage) reaches this value\n"
                    + "Unrelated to GC: it does not clear the managed heap and does not affect GC\n"
                    + "It hands our pages back to the system on a worker thread, freeing memory early so other programs are not squeezed once memory runs out (the reason system software loads slowly)\n"
                    + "0 = disable this feature",
                    new AcceptableValueRange<int>(0, 95), OrderTag(3)));

            _trimMinMb = Config.Bind("General", "Process memory floor (MB)", 6144,
                new ConfigDescription(
                    "Skip the trim while our process memory is below this value. Unrelated to the heap limit; it prevents repeated trims when the system pressure comes from other programs",
                    new AcceptableValueRange<int>(0, 65536), OrderTag(2)));

            _trimCooldown = Config.Bind("General", "Min seconds between trims", 10f,
                new ConfigDescription(
                    "Minimum time between two process memory trims\n"
                    + "Prevents trimming again every round while the percentage is still above the threshold",
                    new AcceptableValueRange<float>(5f, 600f), OrderTag(1)));

            _bgEnabled = Config.Bind("Background", "Enable background cleanup", true,
                new ConfigDescription(
                    "Clean up GC automatically after switching to the background\n"
                    + "Off = nothing on this page applies",
                    null, OrderTag(3)));

            _bgInstantClean = Config.Bind("Background", "Collect once immediately after switching to the background", true,
                new ConfigDescription(
                    "Collect once when the game loses focus\n"
                    + "Off = only collect when the heap exceeds the background threshold",
                    null, OrderTag(2)));

            _bgHeapLimitGb = Config.Bind("Background", "Background GC heap limit (GB)", 5,
                new ConfigDescription(
                    "Once the game is in the background this heap limit is used instead. Returning to the foreground restores the Heap limit from the General section immediately",
                    new AcceptableValueRange<int>(1, 32), OrderTag(1)));

            _panelKey = Config.Bind("Display", "Panel hotkey", new KeyboardShortcut(KeyCode.F8),
                new ConfigDescription(
                    "Press this key to show / hide the monitor panel\n"
                    + "Click it and press any key to rebind",
                    null, OrderTag(1)));

            _showPanel = Config.Bind("Display", "Show panel", false,
                new ConfigDescription(
                    "Show the memory monitor in the top-left corner\n"
                    + "Can also be toggled with the hotkey below",
                    null, OrderTag(2)));

            _panelOn = _showPanel.Value;

            _enabled.SettingChanged += OnSettingChanged;
            _onlyInH.SettingChanged += OnSettingChanged;
            _heapLimitGb.SettingChanged += OnSettingChanged;
            _checkInterval.SettingChanged += OnSettingChanged;
            _showPanel.SettingChanged += OnPanelSettingChanged;
            _sysMemTriggerPct.SettingChanged += OnSettingChanged;
            _trimMinMb.SettingChanged += OnSettingChanged;
            _trimCooldown.SettingChanged += OnSettingChanged;
            _bgHeapLimitGb.SettingChanged += OnSettingChanged;

            SyncTrimConfig();

            SceneManager.sceneLoaded += OnSceneLoaded;
            SceneManager.sceneUnloaded += OnSceneUnloaded;
        }

        private void Start()
        {
            if (!InitPatcher())
            {
                _patchFailed = true;
                Warn("Signature not found and monoPatcher.dll is unavailable; this plugin will not work."
                     + " (monoPatcher.dll ships with CharaAnime)");
                return;
            }

            _isStudio = IsStudioProcess();
            // Cache it once, otherwise _vRunInBg stays false until the first focus loss
            // and the background timer would trim in parallel with Update (throttled, but pointless)
            try { _vRunInBg = Application.runInBackground; } catch { }
            Reconcile();

            // Background safety valve: with runInBackground=false the main loop stops, so coroutines and Update never run.
            // Only a ThreadPool timer still works. It ticks once per second and returns on the first check most of the time.
            try { _bgTimer = new System.Threading.Timer(BgTickFull, null, 1000, 1000); }
            catch { Warn("Failed to create the background timer; nothing will be cleaned up in the background"); }
        }

        private void Update()
        {
            // Hotkey: toggles the monitor panel. Writing the config entry keeps F1 in sync and persists to cfg
            if (_panelKey != null && _panelKey.Value.IsDown())
            {
                _panelOn = !_panelOn;
                _showPanel.Value = _panelOn;
            }

            // Only sample while the panel is open, refresh every 0.5 s (nothing at all when closed)
            if (_panelOn && Time.unscaledTime >= _nextCache)
            {
                _nextCache = Time.unscaledTime + 0.5f;
                _cSuspended = _suspended;
                _cHProc = IsHSceneLoaded();
                _cHeap = HeapMb();
                _cProcMem = ProcMemMb();
                _cProc = SafeProcName();
                _cCounter = GcCounterText();
                _cSysMem = SysMemText();
                _cLastTrim = LastTrimText();
                _cHotkey = _panelKey.Value.MainKey.ToString();
                RefreshPanelText();
            }

            // System memory check: fully independent of GC suspension, runs even when GC is not suspended.
            // The throttle lives inside TryTrimForSystemPressure so Update and the background Timer share it.
            TryTrimForSystemPressure();
        }

        /// <summary>
        /// Focus change. Collect once on the main thread the instant focus is lost,
        /// then let the background timer take over the process memory side.
        ///
        /// Why collect at that moment:
        ///   GC.Collect itself is thread-agnostic (a background thread works just as well, same cost),
        ///   but it blocks the calling thread for a few hundred milliseconds. Doing it inside the
        ///   focus-loss callback puts that stall exactly where you are already switching away,
        ///   so it is over before you come back. The later threshold loop is handled by
        ///   BgTickCollect on the ThreadPool.
        /// </summary>
        private void OnApplicationFocus(bool focus)
        {
            // Read once on the main thread and cache it for background threads (Unity APIs are not thread-safe)
            try { _vRunInBg = Application.runInBackground; } catch { }

            if (focus)
            {
                // Back to the game: leave background mode, ValveLoop restores the foreground heap limit immediately
                bool wasBg = _bgPending;
                _bgPending = false;

                // 1.3.2 self-heal: the background path used to write 1 without owning the suspension.
                // If we are back in the foreground and are not suspended, release it - otherwise GC stays
                // disabled forever and the managed heap grows without bound until the process is killed.
                if (wasBg && !_suspended && IsGcPaused()) SetGcPaused(false);
                return;
            }

            if (_bgEnabled == null || !_bgEnabled.Value) return;

            // Collect once right after losing focus (without waiting for the heap to reach the threshold)
            if (_bgInstantClean != null && _bgInstantClean.Value)
                DoBgCollect();

            // Enter background mode: afterwards the heap is checked every second against the background limit.
            // With runInBackground=true the main loop keeps running; ValveLoop sees _bgPending and steps aside.
            _bgPending = true;
        }

        /// <summary>Runs one collection. Main thread only (focus loss), with a 2 s throttle.</summary>
        private void DoBgCollect()
        {
            long now = Stopwatch.GetTimestamp();
            long prev = Interlocked.Read(ref _lastBgCleanTicks);
            if (now - prev < Stopwatch.Frequency * 2) return;   // 2 s throttle

            // Atomic claim: the main thread (focus-loss collection) and the background thread (threshold loop)
            // can enter at the same time; only the one that flips the timestamp from prev to now proceeds -
            // otherwise two SetGcPaused(false/true) pairs interrupt each other and Collect becomes a 0 ms no-op.
            if (Interlocked.CompareExchange(ref _lastBgCleanTicks, now, prev) != prev) return;

            // ** Key point: while GC is suspended by us, Boehm ignores GC.Collect outright (measured: 0 ms, heap unchanged).
            //    The counter must be released first and restored afterwards - exactly like the collection path in ValveLoop.
            bool wasPaused = _suspended;
            try
            {
                if (wasPaused) SetGcPaused(false);
                GC.Collect(GC.MaxGeneration);
            }
            catch { }
            finally
            {
                if (wasPaused) SetGcPaused(true);
            }
        }

        /// <summary>
        /// Background timer (ThreadPool, 1 s). With runInBackground=false the main loop stops and only this still runs.
        /// Handles (1) background GC cleanup and (2) the process memory trim (only when runInBackground=false).
        /// </summary>
        private void BgTickFull(object state)
        {
            // GC cleanup: runs for both runInBackground settings.
            // With runInBackground=true the main loop keeps running; ValveLoop sees _bgPending and steps aside.
            BgTickCollect();

            // Process memory: with runInBackground=true the main loop runs and Update handles it, so skip here;
            // only when the main loop is stopped (false) does this take over.
            if (!_vRunInBg)
                try { TryTrimForSystemPressure(); } catch { }
        }

        /// <summary>
        /// Background GC cleanup (ThreadPool thread):
        ///   after losing focus it checks the heap every second and collects once it exceeds the background limit.
        ///
        /// GC.Collect itself is thread-agnostic (any thread may call it),
        /// but SetGcPaused(false) must come first, otherwise Boehm ignores it (measured: 0 ms, heap unchanged).
        /// </summary>
        private void BgTickCollect()
        {
            if (!_bgPending) return;

            // runInBackground = no: the main loop is stopped and the managed heap cannot grow,
            // so reading the heap size every second is pure waste - and GC.GetTotalMemory has to
            // take the Boehm allocator lock, so calling it at this rate slows down allocations on
            // the main thread and shows up as a CPU sawtooth (measured 2.7% <-> 5% every second).
            // Only re-assert the suspension here (a single memory write, guards against other
            // plugins re-enabling GC); no heap read, no collection. The one collection that matters
            // is done by "Collect once immediately after switching to the background" on focus loss.
            if (!_vRunInBg)
            {
                // 1.3.2: only re-assert when we actually own the suspension. Writing 1 while _suspended
                // is false silently disables GC and leaves no code path that would ever release it again.
                if (_suspended) SetGcPaused(true);
                return;
            }

            // With runInBackground = yes the main loop keeps running and the heap keeps growing,
            // but the player has already switched away. The check simply follows "Check interval (s)",
            // the same slider used by the foreground loop and the process memory check - no magic number.
            // The heap can overshoot by at most one interval (3 s ~ 240-330 MB), still far below the 16 GB limit.
            long now = Stopwatch.GetTimestamp();
            long prevCheck = Interlocked.Read(ref _lastBgHeapCheckTicks);
            long checkElapsed = now - prevCheck;
            if (checkElapsed < 0)   // time went backwards (sleep/resume, QPC reset): reset the baseline, skip this round
            {
                Interlocked.Exchange(ref _lastBgHeapCheckTicks, now);
                return;
            }
            long checkIntervalTicks = (long)_vCheckIntervalMs * Stopwatch.Frequency / 1000L;
            if (checkElapsed < checkIntervalTicks) return;
            Interlocked.Exchange(ref _lastBgHeapCheckTicks, now);

            long limit = (long)_vBgHeapLimitGb * 1073741824L;
            long heap;
            try { heap = GC.GetTotalMemory(false); } catch { return; }
            if (heap <= limit)
            {
                // Guards against other plugins silently re-enabling GC (MMD Director calls GcSetStatusX(True)
                // when playback stops and does not notify us). ValveLoop has stepped aside in background mode, so
                // re-asserting is this method's job - idempotent, one memory write. During the main-thread focus-loss collection _bgPending is still false, so this returns early and never fights it.
                // 1.3.2: same rule as above - only re-assert while we actually own the suspension.
                if (_suspended) SetGcPaused(true);
                return;
            }

            DoBgCollect();
        }

        /// <summary>Builds and caches the seven panel lines. Called on the 0.5 s refresh, never from OnGUI.</summary>
        private void RefreshPanelText()
        {
            try
            {
                _sTitle = "GC Suspend  monitor    [" + _cHotkey + " to hide]";
                _sSusp = _cSuspended ? "Suspended: (GC disabled)" : "Suspended: (GC enabled)";
                _sHeap = "Managed heap: " + _cHeap + " MB    GC counter: " + _cCounter;
                _sProc = "Process memory: " + _cProcMem + " MB (same as Task Manager)";
                _sSys = "System memory: " + _cSysMem;
                _sH = "H scene: " + (_cHProc ? "inside" : "outside") + "    Process: " + _cProc;
                _sTrim = "Last trim: " + _cLastTrim;
            }
            catch { }
        }

        private void OnGUI()
        {
            if (!_panelOn) return;

            try
            {
                if (_style == null)
                {
                    _style = new GUIStyle(GUI.skin.label);
                    _style.fontSize = 15;
                    _style.normal.textColor = Color.white;
                }

                GUI.Box(new Rect(10f, 10f, 400f, 176f), "");
                GUI.Label(new Rect(20f, 14f, 380f, 22f), _sTitle, _style);

                // Green = GC collection disabled (no stutter); red = GC collection enabled (stutters)
                _style.normal.textColor = _cSuspended
                    ? new Color(0.5f, 1f, 0.5f)
                    : new Color(1f, 0.45f, 0.45f);
                GUI.Label(new Rect(20f, 38f, 380f, 22f), _sSusp, _style);

                _style.normal.textColor = Color.white;
                GUI.Label(new Rect(20f, 62f, 380f, 22f), _sHeap, _style);
                GUI.Label(new Rect(20f, 86f, 380f, 22f), _sProc, _style);
                GUI.Label(new Rect(20f, 110f, 380f, 22f), _sSys, _style);
                GUI.Label(new Rect(20f, 134f, 380f, 22f), _sH, _style);
                GUI.Label(new Rect(20f, 158f, 380f, 22f), _sTrim, _style);
            }
            catch { }
        }

        private void OnDestroy()
        {
            try
            {
                SceneManager.sceneLoaded -= OnSceneLoaded;
                SceneManager.sceneUnloaded -= OnSceneUnloaded;
                _enabled.SettingChanged -= OnSettingChanged;
                _onlyInH.SettingChanged -= OnSettingChanged;
                _heapLimitGb.SettingChanged -= OnSettingChanged;
                _checkInterval.SettingChanged -= OnSettingChanged;
                _showPanel.SettingChanged -= OnPanelSettingChanged;
                _sysMemTriggerPct.SettingChanged -= OnSettingChanged;
                _trimMinMb.SettingChanged -= OnSettingChanged;
                _trimCooldown.SettingChanged -= OnSettingChanged;
                _bgHeapLimitGb.SettingChanged -= OnSettingChanged;
            }
            catch { }

            StopValve();
            try { if (_bgTimer != null) { _bgTimer.Dispose(); _bgTimer = null; } } catch { }

            // GC is always restored on unload / quit (not configurable, so a disabled plugin can never leave GC suspended)
            if (_suspended) Resume();
        }

        // ---------------- Events ----------------

        private void OnSettingChanged(object sender, EventArgs e)
        {
            SyncTrimConfig();
            if (!_patchFailed) Reconcile();
        }

        /// <summary>Copies the trim related settings into volatiles for background threads.</summary>
        private void SyncTrimConfig()
        {
            try
            {
                if (_sysMemTriggerPct != null) _vTriggerPct = _sysMemTriggerPct.Value;
                if (_trimMinMb != null) _vTrimMinMb = _trimMinMb.Value;
                if (_trimCooldown != null) _vTrimCooldownMs = (int)(_trimCooldown.Value * 1000f);
                if (_checkInterval != null) _vCheckIntervalMs = (int)(Mathf.Max(1f, _checkInterval.Value) * 1000f);
                if (_bgHeapLimitGb != null) _vBgHeapLimitGb = _bgHeapLimitGb.Value;
            }
            catch { }
        }

        private void OnPanelSettingChanged(object sender, EventArgs e)
        {
            _panelOn = _showPanel.Value;
            if (_panelOn) _nextCache = 0f;   // panel just opened: sample on the next frame, no blank line
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            if (_patchFailed || !_enabled.Value) return;
            if (scene.name == HSceneName) Reconcile();
        }

        private void OnSceneUnloaded(Scene scene)
        {
            if (_patchFailed || !_enabled.Value) return;
            if (scene.name == HSceneName) Reconcile();
        }

        /// <summary>Aligns "should be suspended" with the current state. Idempotent, call it freely.</summary>
        private void Reconcile()
        {
            if (!_enabled.Value)
            {
                Resume();
                return;
            }

            bool shouldSuspend = _isStudio || !_onlyInH.Value || IsHSceneLoaded();

            if (shouldSuspend && !_suspended) Suspend();
            else if (!shouldSuspend && _suspended) Resume();
        }

        // ---------------- Core ----------------

        /// <summary>
        /// Initialisation. Two paths, either one is enough:
        ///   (1) the monoPatcher.dll API (old path, has the lying-flag trap)
        ///   (2) locate the GC suspend counter in mono.dll directly (new path, real state)
        /// When (2) succeeds it wins; (1) is only a fallback.
        /// </summary>
        private bool InitPatcher()
        {
            bool apiOk = TryLoadPatcher();
            LocateGcCounter();

            // Read-only diagnostics: tells the user which path is in use, helps with bug reports
            if (_gcCounter != IntPtr.Zero)
            {
                try
                {
                    IntPtr mono = GetModuleHandle("mono.dll");
                    Logger.LogInfo("[GCSuspend] GC counter located: mono+0x"
                                   + (_gcCounter.ToInt64() - mono.ToInt64()).ToString("X"));
                }
                catch { }
            }
            else
            {
                Warn("Could not locate the GC counter (signature miss), falling back to the old monoPatcher path.");
            }

            return apiOk || _gcCounter != IntPtr.Zero;
        }

        private bool TryLoadPatcher()
        {
            try
            {
                string path = Path.Combine(Paths.PluginPath, "monoPatcher.dll");
                if (!File.Exists(path)) return false;

                IntPtr h = LoadLibrary(path);
                if (h == IntPtr.Zero) return false;

                IntPtr pInit = GetProcAddress(h, "monoPatchInit");
                IntPtr pSet = GetProcAddress(h, "monoSetGCStatus");
                if (pInit == IntPtr.Zero || pSet == IntPtr.Zero) return false;

                var gcInit = (GcInitDelegate)Marshal.GetDelegateForFunctionPointer(
                    pInit, typeof(GcInitDelegate));
                _gcSetStatus = (GcSetStatusDelegate)Marshal.GetDelegateForFunctionPointer(
                    pSet, typeof(GcSetStatusDelegate));

                return gcInit();
            }
            catch
            {
                return false;
            }
        }

        // ---------------- GC suspend counter (the core fix) ----------------

        /// <summary>
        /// Locates the GC suspend counter inside mono.dll.
        ///
        /// ----- Why bypass monoPatcher -----
        /// monoSetGCStatus keeps an internal "state flag", and it has a fatal flaw:
        ///   monoPatchInit() sets that flag to 1 **unconditionally** (announcing "enabled"),
        ///   even when GC is in fact still stopped. Once the flag lies, everything after it breaks:
        ///     - enabling is blocked by the flag -> GC_enable is never called -> collection never comes back
        ///     - disabling still calls GC_disable -> the counter gets an extra +1
        ///   The counter in mono.dll has inc/dec semantics (not a boolean),
        ///   so that extra +1 can never be undone -> GC stays stopped forever, only a process restart helps.
        ///   (Measured: MMD Director calls monoPatchInit when entering its player; reproducible every time.)
        ///
        /// ----- How it is found (signature scan, no fixed offsets) -----
        ///   1. GetModuleHandle("mono.dll"), read the PE section table for the .text RVA and size
        ///   2. Copy only .text into a managed array and search for `48 83 EC 28 48 8D 0D`
        ///      (= sub rsp,0x28 ; lea rcx,[rip+disp32], the standard prologue of GC_enable/disable)
        ///   3. Within 40 bytes after the function start, look for `FF 0D` (dec) / `FF 05` (inc)
        ///   4. Compute the counter address from the disp32 in that instruction
        ///   5. Both functions must resolve to the same address before we trust it (guards against false matches)
        ///
        /// Measured hits (same signature set):
        ///   Koikatu / CharaStudio / Koikatsu Party -> function 0x157308, counter 0x266BF4
        ///   KoikatuVR / Koikatsu Party VR           -> function 0x15730C, counter 0x266BF4
        ///   community debug mono (2,855,936 bytes)  -> function 0x1A4414, counter 0x2AD57C
        /// The three layouts differ completely, yet the signature matches uniquely in each.
        /// </summary>
        private static void LocateGcCounter()
        {
            try
            {
                IntPtr mono = GetModuleHandle("mono.dll");
                if (mono == IntPtr.Zero) return;

                // Only scan .text (the code section): it is always committed and readable,
                // so we never touch the unmapped holes between sections inside SizeOfImage.
                int textRva, textSize;
                if (!TextSection(mono, out textRva, out textSize)) return;
                if (textSize < 0x10000 || textSize > 0x8000000) return;

                byte[] text = new byte[textSize];
                Marshal.Copy(Ptr(mono, textRva), text, 0, textSize);

                IntPtr fromDec = FindCounter(mono, text, textRva, SigDec);
                IntPtr fromInc = FindCounter(mono, text, textRva, SigInc);

                // Both directions must resolve to the same address; otherwise we matched some other function and refuse it
                if (fromDec != IntPtr.Zero && fromDec == fromInc)
                    _gcCounter = fromDec;
            }
            catch
            {
                _gcCounter = IntPtr.Zero;
            }
        }

        // Prologue shared by the enable / disable functions: sub rsp,0x28 ; lea rcx,[rip+disp32]
        private static readonly byte[] SigFuncHead = { 0x48, 0x83, 0xEC, 0x28, 0x48, 0x8D, 0x0D };
        // Counter decrement (GC_enable) / increment (GC_disable)
        private static readonly byte[] SigDec = { 0xFF, 0x0D };
        private static readonly byte[] SigInc = { 0xFF, 0x05 };

        /// <summary>
        /// Reads the PE section table and returns the .text RVA and size.
        /// The first 4 bytes of the section name == ".tex" (little endian 0x7865742E).
        /// </summary>
        private static bool TextSection(IntPtr module, out int rva, out int size)
        {
            rva = 0; size = 0;
            try
            {
                int pe = Marshal.ReadInt32(Ptr(module, 0x3C));
                if (pe <= 0 || pe > 0x1000) return false;
                if (Marshal.ReadInt32(Ptr(module, pe)) != 0x00004550) return false;   // "PE\0\0"

                int coff = pe + 4;
                int nsec = Marshal.ReadInt16(Ptr(module, coff + 2)) & 0xFFFF;
                int optSize = Marshal.ReadInt16(Ptr(module, coff + 16)) & 0xFFFF;
                int table = pe + 24 + optSize;

                for (int i = 0; i < nsec; i++)
                {
                    int s = table + i * 40;
                    if (Marshal.ReadInt32(Ptr(module, s)) != 0x7865742E) continue;    // ".tex"
                    int vsize = Marshal.ReadInt32(Ptr(module, s + 8));
                    int vaddr = Marshal.ReadInt32(Ptr(module, s + 12));
                    if (vsize <= 0) continue;
                    rva = vaddr;
                    size = vsize;
                    return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// Finds the spot with "function prologue + the given inc/dec instruction" and returns the counter address.
        /// text holds the .text bytes and textRva is its starting RVA inside the module.
        /// Returns IntPtr.Zero when nothing is found.
        /// </summary>
        private static IntPtr FindCounter(IntPtr baseAddr, byte[] text, int textRva, byte[] op)
        {
            int i = 0;
            while (i < text.Length)
            {
                int func = IndexOf(text, SigFuncHead, i, text.Length);
                if (func < 0) return IntPtr.Zero;

                int ins = IndexOf(text, op, func, func + 40);
                if (ins >= 0)
                {
                    int disp = BitConverter.ToInt32(text, ins + 2);
                    int insRva = textRva + ins;                 // RVA of the instruction inside the module
                    // counter = address of the next instruction + disp32
                    return Ptr(Ptr(baseAddr, insRva + 6), disp);
                }

                i = func + 1;
            }
            return IntPtr.Zero;
        }

        /// <summary>Searches hay[start..end) for needle and returns the index, or -1.</summary>
        private static int IndexOf(byte[] hay, byte[] needle, int start, int end)
        {
            int limit = Math.Min(end, hay.Length) - needle.Length;
            byte first = needle[0];
            for (int i = Math.Max(0, start); i <= limit; i++)
            {
                if (hay[i] != first) continue;
                int j = 1;
                while (j < needle.Length && hay[i + j] == needle[j]) j++;
                if (j == needle.Length) return i;
            }
            return -1;
        }

        /// <summary>net35 has no IntPtr arithmetic.</summary>
        private static IntPtr Ptr(IntPtr p, int offset)
        {
            return new IntPtr(p.ToInt64() + offset);
        }

        /// <summary>Suspends / resumes GC. Writes the counter directly when possible, falls back to monoPatcher otherwise.</summary>
        private static void SetGcPaused(bool paused)
        {
            if (_gcCounter != IntPtr.Zero)
            {
                try
                {
                    Marshal.WriteInt32(_gcCounter, paused ? 1 : 0);
                    return;
                }
                catch { }
            }

            if (_gcSetStatus != null)
            {
                try { _gcSetStatus(!paused); }
                catch { }
            }
        }

        /// <summary>Reads the real state: counter &gt; 0 = GC is stopped. Falls back to the caller's own state when the counter was not located.</summary>
        private static bool IsGcPaused()
        {
            if (_gcCounter == IntPtr.Zero) return true;   // Counter not located, we can only trust ourselves
            try { return Marshal.ReadInt32(_gcCounter) > 0; }
            catch { return true; }
        }

        private void Suspend()
        {
            if (_suspended) return;

            SetGcPaused(true);
            if (!IsGcPaused()) return;   // Only start the safety valve when GC is really suspended

            _suspended = true;

            if (_valve != null) return;
            try { _valve = StartCoroutine(ValveLoop()); }
            catch { _valve = null; }
        }

        private void Resume()
        {
            StopValve();

            if (!_suspended) return;

            SetGcPaused(false);
            _suspended = false;
        }

        private void StopValve()
        {
            if (_valve == null) return;
            try { StopCoroutine(_valve); }
            catch { }
            _valve = null;
        }

        /// <summary>
        /// Single forced collection.
        /// Uses the overload with an argument - IllusionFixes' ResourceUnloadOptimizations only intercepts the
        /// parameterless GC.Collect(), so the argument is what makes the collection actually happen.
        /// (v1.1 did "3 rounds + wait for finalizers + 4MB convergence check" to crush memory,
        ///   but RUO is back now and owns native resources, so a single pass is enough.)
        /// </summary>
        private static void ForceCollect()
        {
            try { GC.Collect(GC.MaxGeneration); }
            catch { }
        }

        /// <summary>
        /// Safety valve: while suspended it checks the heap periodically and, above the heap limit, collects once and suspends again.
        /// Only runs while suspended; when GC is not suspended this coroutine does not exist.
        /// </summary>
        private IEnumerator ValveLoop()
        {
            WaitForSeconds wait = null;
            float lastInterval = -1f;

            while (_suspended)
            {
                // WaitForSeconds is reused instead of allocating a new one every round (one piece of garbage per cycle)
                float interval = Mathf.Max(1f, _checkInterval.Value);
                if (wait == null || !Mathf.Approximately(interval, lastInterval))
                {
                    wait = new WaitForSeconds(interval);
                    lastInterval = interval;
                }
                yield return wait;

                if (!_suspended) break;

                // Stepping aside while background mode is active: **do not even touch the GC counter**.
                // Calling SetGcPaused(true) here would re-suspend the collection the background thread is running
                // -> Boehm decides "a thread is in a critical section" -> the collection is dropped (measured: 0 ms, heap unchanged).
                // The counter is restored by the finally block at the end of the background collection.
                if (_bgPending) continue;

                // Re-assert suspension: write the counter directly, idempotent, a single memory write.
                //   Even if another plugin (MMD) messes up the counter, this pulls it back to 1.
                SetGcPaused(true);

                long limit = (long)_heapLimitGb.Value * 1073741824L;
                long heap;
                try { heap = GC.GetTotalMemory(false); }
                catch { continue; }

                if (heap <= limit) continue;

                DiagProcBefore = ProcessMemoryBytes();
                try { DiagHeapBefore = GC.GetTotalMemory(false); }
                catch { DiagHeapBefore = -1L; }

                try
                {
                    SetGcPaused(false);
                    ForceCollect();
                }
                catch { }
                DiagRounds = 1;

                if (_suspended) SetGcPaused(true);

                // Note: TrimWorkingSet() is no longer called here.
                // Process memory cleanup is independent now and triggered separately by the system memory
                // threshold in Update; the two do not interfere.

                yield return new WaitForSeconds(0.5f);

                DiagProcAfter = ProcessMemoryBytes();
                try { DiagHeapAfter = GC.GetTotalMemory(false); }
                catch { DiagHeapAfter = -1L; }

                DiagValveCount++;
            }
        }

        // ---------------- Utilities ----------------

        /// <summary>
        /// Trims process memory once system memory reaches the threshold. Fully independent of GC:
        /// it does not write the GC counter and does not collect the managed heap, it only moves
        /// our working set pages to the standby list so the system has pages to reclaim instead of squeezing other programs.
        /// </summary>
        /// <summary>
        /// Trims process memory once system memory reaches the threshold. Fully independent of GC.
        ///
        /// Called from both the foreground (Update) and the background (BgTick), so all internal state
        /// goes through volatile / Interlocked and the time base is Stopwatch instead of Time (Time is not thread-safe).
        /// Throttling also happens inside: at most one check every _vCheckIntervalMs, at least _vTrimCooldownMs between trims.
        /// </summary>
        private void TryTrimForSystemPressure()
        {
            int trigger = _vTriggerPct;
            if (trigger <= 0) return;                                    // 0 = disabled

            long now = Stopwatch.GetTimestamp();
            long freq = Stopwatch.Frequency;

            // Check throttle: look at system memory at most once every N seconds
            long next = Interlocked.Read(ref _nextTrimCheckTicks);
            if (now < next) return;
            Interlocked.Exchange(ref _nextTrimCheckTicks,
                now + (long)_vCheckIntervalMs * freq / 1000L);

            // Minimum interval between two trims
            long prev = Interlocked.Read(ref _lastTrimTicks);
            if (now - prev < (long)_vTrimCooldownMs * freq / 1000L) return;

            long proc = ProcessMemoryBytes();
            if (proc < 0) return;
            if (proc < (long)_vTrimMinMb * 1024L * 1024L) return;        // We are using too little, trimming would not help

            int load = SystemMemoryLoad();
            if (load < 0 || load < trigger) return;

            Interlocked.Exchange(ref _lastTrimTicks, now);
            DiagTrimManual = false;
            DiagTrimLoad = load;
            DiagTrimBefore = proc;
            TrimWorkingSetAsync();
        }

        /// <summary>
        /// Trims the working set on a worker thread.
        /// EmptyWorkingSet is a synchronous call (walks the page tables, dirty pages go to the pagefile),
        /// so doing it on the main thread would stall rendering - it must go to the thread pool.
        /// It never touches the GC counter, so the suspended state is unaffected.
        /// </summary>
        private static void TrimWorkingSetAsync()
        {
            if (Interlocked.CompareExchange(ref _trimRunning, 1, 0) != 0) return;   // Already running

            try
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        long t0 = Stopwatch.GetTimestamp();
                        try { EmptyWorkingSet(GetCurrentProcess()); }
                        catch { }
                        DiagTrimMs = (long)((Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency);
                        DiagTrimAfter = ProcessMemoryBytes();
                        DiagTrimCount++;
                    }
                    catch { }
                    finally
                    {
                        Interlocked.Exchange(ref _trimRunning, 0);
                    }
                });
            }
            catch
            {
                Interlocked.Exchange(ref _trimRunning, 0);
            }
        }

        /// <summary>System memory usage percentage (0-100, same as Task Manager); -1 = unavailable.</summary>
        private static int SystemMemoryLoad()
        {
            try
            {
                var ms = new MEMORYSTATUSEX();
                ms.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
                if (!GlobalMemoryStatusEx(ref ms)) return -1;
                return (int)ms.dwMemoryLoad;
            }
            catch { return -1; }
        }

        private static string SysMemText()
        {
            try
            {
                var ms = new MEMORYSTATUSEX();
                ms.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
                if (!GlobalMemoryStatusEx(ref ms)) return "?";
                double totalGb = ms.ullTotalPhys / 1073741824.0;
                double usedGb = (ms.ullTotalPhys - ms.ullAvailPhys) / 1073741824.0;
                return ms.dwMemoryLoad + "% " + usedGb.ToString("F0") + "/" + totalGb.ToString("F0") + "G";
            }
            catch { return "?"; }
        }

        private static string LastTrimText()
        {
            if (DiagTrimCount <= 0) return "—";
            long before = DiagTrimBefore / 1048576L;
            long after = DiagTrimAfter / 1048576L;
            return (DiagTrimManual ? "manual " : "")
                + DiagTrimLoad + "%  " + before + "→" + after + " MB  " + DiagTrimMs + "ms";
        }

        private static long ProcessMemoryBytes()
        {
            try
            {
                var counters = new PROCESS_MEMORY_COUNTERS_EX2 { cb = MemCountersSize };
                if (!GetProcessMemoryInfo(GetCurrentProcess(), ref counters, counters.cb))
                    return -1L;
                return (long)counters.PrivateWorkingSetSize;
            }
            catch
            {
                return -1L;
            }
        }

        private static bool IsStudioProcess()
        {
            try
            {
                return string.Equals(Process.GetCurrentProcess().ProcessName, "CharaStudio",
                    StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        // ---------------- Panel sampling (only called while the panel is open) ----------------

        private static string HeapMb()
        {
            try { return (GC.GetTotalMemory(false) / 1048576L).ToString(); }
            catch { return "?"; }
        }

        /// <summary>Real GC counter (&gt;0 = stopped). Read only when the panel refreshes, never in per-frame logic.</summary>
        private static string GcCounterText()
        {
            if (_gcCounter == IntPtr.Zero) return "?";
            try { return Marshal.ReadInt32(_gcCounter).ToString(); }
            catch { return "?"; }
        }

        private static string ProcMemMb()
        {
            long bytes = ProcessMemoryBytes();
            return bytes < 0 ? "?" : (bytes / 1048576L).ToString();
        }

        private static string SafeProcName()
        {
            try { return Process.GetCurrentProcess().ProcessName; }
            catch { return "?"; }
        }

        private static bool IsHSceneLoaded()
        {
            try { return SceneManager.GetSceneByName(HSceneName).isLoaded; }
            catch { return false; }
        }

        private void Warn(string msg)
        {
            try { Logger.LogWarning("[GCSuspend] " + msg); }
            catch { }
        }
    }

    /// <summary>
    /// Sort tag for ConfigurationManager.
    ///
    /// It is recognised by "type name == ConfigurationManagerAttributes" (**the namespace does not matter**),
    /// and the fields are copied by reflection onto the internal Order property.
    /// The ordering rule is `orderby Order descending, DispName` - **larger Order comes first**
    /// (the source comment says "lower is higher on the list", which is the opposite of the implementation - do not trust it).
    ///
    /// Without ConfigurationManager installed this is just a plain class and does not affect loading.
    /// </summary>
    public class ConfigurationManagerAttributes
    {
        public int Order;
    }
}
