using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

// ============================================================================
// PHASE C1 OBSERVATION BUILD - shared diagnostic log (compiled into BOTH DLLs; no shared assembly).
//
// One fixed text file: <user profile>\Downloads\TSScoring-Phase-C1-Observation.log (the folder comes from the OS at run time,
// so no user or path text exists in the binaries). Both DLLs of one BVE process append to it; a NEW BVE process (new PID)
// truncates it first, so two different runs are never mixed. Within one process the first DLL that logs does the truncation
// (decided by a per-PID named marker under a per-PID named mutex), the second DLL only appends.
//
// Line format (one event per line, state changes only - never per frame):
//   HH:mm:ss.fff q=<QPC ms> P=<pid> S=<Caller|Bridge> T=<A|B|AB> th=<managed thread> EVENT key=value ...
//   T = Track: A scenario life cycle, B start-up / dependency notice, AB both.
//
// Privacy: only counters, flags, ids, timings and exception TYPE names are logged. Never a message text, path, scenario / vehicle /
// machine / user name. Failure policy: nothing in this class can throw into BVE; a failed write only increments a drop counter.
//
// SI-R5.3 R53-04A (UI thread contract): a blocking wait on an STA (UI) thread lets the CLR dispatch window messages, which re-entered BVE's paint code
// inside the scenario-opened handler. Therefore an STA caller NEVER waits here: it tries the in-process lock with Monitor.TryEnter(sync, 0) and the
// cross-DLL mutex with one non-pumping Win32 WaitForSingleObject(handle, 0). If either is busy the line is not written; it is counted in
// "dropped" and shown by the next successful write as droppedBefore=N (the existing mechanism). Mutex.WaitOne(0) is NOT usable on STA (it dispatches
// messages on contention). Every other thread keeps the old behaviour: it waits up to LockWaitMs. Known diagnostic limit: a last drop that is not followed
// by a successful write is not visible in the log.
//
// Log folder and retention (Owner decision 2026-12-02): the per-PID file lives in <user profile>\Downloads\TScoring-Logs (created when missing), not in the
// Downloads root, and only the logs of runs where something abnormal happened are kept. Each DLL judges every line it writes or drops (AbnormalReason) and, at
// its normal end (Caller / Bridge Dispose), writes RUN_END result=clean only when none of its own lines was abnormal (else RUN_END result=abnormal first=<reason>).
// A crashed or hung run never writes RUN_END, so its log is kept. The Caller (the first TScoring component of a BVE start) deletes, once per process on its
// monitor thread, the CLEAN logs of BVE processes that are no longer alive (CleanUpFinishedRuns, Caller build only).
// ============================================================================
namespace TSScoringPlugin.Handshake
{
    /// <summary>Result of the one non-waiting attempt to own the cross-DLL log mutex.</summary>
    internal enum NoWaitResult
    {
        Acquired,
        Abandoned,   // the previous owner died: the mutex is OURS now
        Busy,
        Failed,
    }

    internal static class ObservationLog
    {
        // Phase PID-S3: one file PER BVE PROCESS (the name carries the PID), so a later BVE can never truncate the evidence of an earlier one. The Caller and both
        // Bridges of one process share that process's file. (No instance id: the DLLs do not know the application's instance GUID, and the PID is the process.)
        internal const string FileNamePrefix = "TSScoring-Phase-C1-Observation-P";
        internal const string FileNameSuffix = ".log";
        internal const string FolderName = "Downloads";
        internal const string LogFolderName = "TScoring-Logs";          // Owner 2026-12-02: <user profile>\Downloads\TScoring-Logs
        internal const string RunEndEvent = "RUN_END";
        internal const string CleanResult = "result=clean";
        internal const long DefaultMaxBytes = 4L * 1024 * 1024;
        internal const int LockWaitMs = 30;

        // Win32 wait results (the only P/Invoke of this log: one declaration, compiled identically into the Current Bridge, the Legacy Bridge and the Caller)
        private const uint WaitObject0 = 0x00000000;
        private const uint WaitAbandoned = 0x00000080;
        private const uint WaitTimeout = 0x00000102;
        private const uint WaitFailed = 0xFFFFFFFF;

#if CALLER_DLL
        internal const string Source = "Caller";
#else
        internal const string Source = "Bridge";
#endif

        private static readonly object sync = new object();

        // Offline-test hooks only (null / 0 in production): a private log file, a fake PID, a small size cap.
        internal static string TestPath { get; set; }
        internal static string TestFolder { get; set; }   // PID-S3: replaces <user profile>\Downloads (the per-PID NAME is still computed by DefaultPathFor)
        internal static int TestPid { get; set; }
        internal static long TestMaxBytes { get; set; }

        private static bool ready;
        private static string path;
        private static int pid;
        private static Mutex fileLock;
        private static EventWaitHandle runMarker;
        private static long dropped;
        private static bool capped;
        private static string firstAbnormal;   // the first abnormal line this DLL wrote or dropped in this process (null = none so far)

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        /// <summary>WAIT_OBJECT_0 -> Acquired, WAIT_ABANDONED -> Abandoned (owned), WAIT_TIMEOUT -> Busy, WAIT_FAILED and anything else -> Failed.</summary>
        internal static NoWaitResult ClassifyWaitResult(uint result)
        {
            switch (result)
            {
                case WaitObject0: return NoWaitResult.Acquired;
                case WaitAbandoned: return NoWaitResult.Abandoned;
                case WaitTimeout: return NoWaitResult.Busy;
                default: return NoWaitResult.Failed; // WaitFailed (0xFFFFFFFF) and every unknown value
            }
        }

        /// <summary>
        /// Tries to own the mutex WITHOUT waiting and without letting the CLR pump messages. The handle is kept alive by a SafeHandle reference for the
        /// duration of the call (a disposed mutex gives Failed, never an exception). The caller releases the mutex only after Acquired / Abandoned.
        /// </summary>
        internal static NoWaitResult TryAcquireNoWait(Mutex mutex)
        {
            SafeWaitHandle handle = null;
            bool added = false;
            try
            {
                handle = mutex.SafeWaitHandle;
                handle.DangerousAddRef(ref added);
                return ClassifyWaitResult(WaitForSingleObject(handle.DangerousGetHandle(), 0));
            }
            catch
            {
                return NoWaitResult.Failed;
            }
            finally
            {
                if (added)
                {
                    handle.DangerousRelease();
                }
            }
        }

        internal static string Version
        {
            get
            {
                try { return Assembly.GetExecutingAssembly().GetName().Version.ToString(); }
                catch { return "?"; }
            }
        }

        /// <summary>The path the production build writes to. Pure: creates nothing.</summary>
        internal static string DefaultPath()
        {
            return DefaultPathFor(TestPid != 0 ? TestPid : HandshakeProtocol.CurrentProcessId());
        }

        /// <summary>The per-PID file of process <paramref name="processId"/>. Pure: creates nothing.</summary>
        internal static string DefaultPathFor(int processId)
        {
            try
            {
                if (!string.IsNullOrEmpty(TestFolder))
                {
                    return Path.Combine(TestFolder, FileNamePrefix + processId + FileNameSuffix);
                }

                string folder = ProductionFolder();
                return folder == null ? null : Path.Combine(folder, FileNamePrefix + processId + FileNameSuffix);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>&lt;user profile&gt;\Downloads\TScoring-Logs (the folder comes from the OS at run time). Pure: creates nothing. null when there is no profile.</summary>
        internal static string ProductionFolder()
        {
            try
            {
                string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (string.IsNullOrEmpty(profile))
                {
                    return null;
                }

                return Path.Combine(Path.Combine(profile, FolderName), LogFolderName);
            }
            catch
            {
                return null;
            }
        }

        internal static void ResetForTests()
        {
            lock (sync)
            {
                ready = false;
                capped = false;
                firstAbnormal = null;
#if CALLER_DLL
                cleanupStarted = 0;
#endif
                Interlocked.Exchange(ref dropped, 0);
                path = null;
                pid = 0;
                try { if (fileLock != null) { fileLock.Dispose(); } } catch { }
                try { if (runMarker != null) { runMarker.Dispose(); } } catch { }
                fileLock = null;
                runMarker = null;
            }
        }

        /// <summary>Writes one observation line. NEVER throws.</summary>
        internal static void Write(string track, string evt, string detail)
        {
            WriteStamped(track, evt, detail, DateTime.Now, Stopwatch.GetTimestamp());
        }

        /// <summary>Same as Write, with the time stamp taken earlier: the immutable payload a component built inside its own gate (SI-R5.3 C prime).</summary>
        internal static void WriteStamped(string track, string evt, string detail, DateTime now, long qpc)
        {
            try
            {
                NoteAbnormal(evt, detail);   // judged before the write: a line that is dropped below still counts
                if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
                {
                    // UI thread: never wait (a wait would let the CLR dispatch window messages into BVE's code)
                    bool entered = false;
                    try
                    {
                        entered = Monitor.TryEnter(sync, 0);
                        if (!entered)
                        {
                            Interlocked.Increment(ref dropped);
                            return;
                        }

                        WriteLocked(now, qpc, track, evt, detail, true);
                    }
                    finally
                    {
                        if (entered)
                        {
                            Monitor.Exit(sync);
                        }
                    }

                    return;
                }

                lock (sync)
                {
                    WriteLocked(now, qpc, track, evt, detail, false);
                }
            }
            catch
            {
                // a diagnostic log must never take BVE down
            }
        }

        private static void WriteLocked(DateTime now, long qpc, string track, string evt, string detail, bool ui)
        {
            if (!ready)
            {
                pid = TestPid != 0 ? TestPid : HandshakeProtocol.CurrentProcessId();
                path = TestPath ?? DefaultPathFor(pid);
                ready = true;
                if (path != null)
                {
                    try { Directory.CreateDirectory(Path.GetDirectoryName(path)); } catch { }   // Owner 2026-12-02: the log folder is created when it is missing
                    try
                    {
                        fileLock = new Mutex(false, "Local\\TSScoringPlugin.v1." + pid + ".ObsLogLock");
                    }
                    catch
                    {
                        fileLock = null;
                    }
                }
            }

            if (path == null || capped)
            {
                return;
            }

            bool locked = false;
            try
            {
                if (fileLock != null)
                {
                    if (ui)
                    {
                        NoWaitResult acquired = TryAcquireNoWait(fileLock);
                        locked = acquired == NoWaitResult.Acquired || acquired == NoWaitResult.Abandoned;
                        if (!locked)
                        {
                            Interlocked.Increment(ref dropped); // busy or failed: do not wait, do not write
                            return;
                        }
                    }
                    else
                    {
                        try
                        {
                            locked = fileLock.WaitOne(LockWaitMs);
                        }
                        catch (AbandonedMutexException)
                        {
                            locked = true; // the other DLL's thread died while holding it: we own it now
                        }

                        if (!locked)
                        {
                            Interlocked.Increment(ref dropped);
                            return;
                        }
                    }
                }

                if (runMarker == null)
                {
                    bool createdNew;
                    EventWaitHandle marker = new EventWaitHandle(false, EventResetMode.ManualReset, "Local\\TSScoringPlugin.v1." + pid + ".ObsLogRun", out createdNew);
                    runMarker = marker; // kept for the life of the process on purpose: it is what says "this run already initialised the log"
                    if (createdNew)
                    {
                        StartNewRun(now, qpc);
                    }
                }

                long limit = TestMaxBytes > 0 ? TestMaxBytes : DefaultMaxBytes;
                bool overCap = false;
                try { overCap = new FileInfo(path).Exists && new FileInfo(path).Length > limit; } catch { }

                long pendingDropped = 0;
                StringBuilder sb = new StringBuilder(160);
                if (overCap)
                {
                    capped = true;
                    NoteAbnormal("LOG_CAP_REACHED", null);   // the run can not be judged any more (and no RUN_END can follow): kept
                    sb.Append(Prefix(now, qpc, "AB")).Append("LOG_CAP_REACHED limitBytes=").Append(limit).Append("\r\n");
                }
                else
                {
                    sb.Append(Prefix(now, qpc, track)).Append(evt);
                    if (!string.IsNullOrEmpty(detail))
                    {
                        sb.Append(' ').Append(detail);
                    }

                    long droppedNow = Interlocked.Read(ref dropped);
                    if (droppedNow > 0)
                    {
                        pendingDropped = droppedNow;
                        sb.Append(" droppedBefore=").Append(pendingDropped);
                    }

                    sb.Append("\r\n");
                }

                if (AppendText(sb.ToString()))
                {
                    Interlocked.Add(ref dropped, -pendingDropped);
                }
                else
                {
                    Interlocked.Increment(ref dropped);
                }
            }
            catch
            {
                Interlocked.Increment(ref dropped);
            }
            finally
            {
                if (locked && fileLock != null)
                {
                    try { fileLock.ReleaseMutex(); } catch { } // only after Acquired / Abandoned / WaitOne success
                }
            }
        }

        private static string Prefix(DateTime now, long qpc, string track)
        {
            return now.ToString("HH:mm:ss.fff") + " q=" + HandshakeProtocol.QpcToMs(qpc).ToString("F1") + " P=" + pid + " S=" + Source + " T=" + track + " th=" + Thread.CurrentThread.ManagedThreadId + " ";
        }

        private static void StartNewRun(DateTime now, long qpc)
        {
            StringBuilder sb = new StringBuilder(256);
            sb.Append("# TScoring Phase C1 observation log (diagnostic build, not for production)\r\n");
            sb.Append("# run start ").Append(now.ToString("yyyy-MM-dd HH:mm:ss")).Append(" P=").Append(pid).Append(" initializedBy=").Append(Source).Append(" ver=").Append(Version).Append("\r\n");
            sb.Append("# line: HH:mm:ss.fff q=<QPC ms> P=<pid> S=<Caller|Bridge> T=<A scenario|B start-up|AB> th=<thread> EVENT key=value\r\n");
            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
                {
                    byte[] bytes = new UTF8Encoding(false).GetBytes(sb.ToString());
                    fs.Write(bytes, 0, bytes.Length);
                }
            }
            catch
            {
                // could not truncate (locked / folder missing): fall back to appending so the run is still recorded if possible
                AppendText(sb.ToString().Replace("# run start", "# run start (append fallback)"));
            }
        }

        private static bool AppendText(string text)
        {
            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                {
                    byte[] bytes = new UTF8Encoding(false).GetBytes(text);
                    fs.Write(bytes, 0, bytes.Length);
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        // ---- Log retention (Owner decision 2026-12-02) ----------------------------------------------------------------------------------------------------------

        // abnormal by name, in addition to every name that holds FAIL, EXCEPTION or TIMEOUT (APP_LAUNCH_FAILED, SR_PUBLISH_FAIL, APP_EXCEPTION, TIMEOUT_REACHED, ...)
        private static readonly string[] AbnormalEventNames =
        {
            "APP_EXIT_BEFORE_READY", "APP_EXIT_AFTER_READY", "APP_LAUNCH_ABORTED", "APP_LAUNCH_CONFIG_ABSENT", "APP_LAUNCH_CONFIG_INVALID", "APP_READY_IGNORED",
            "APP_KILLED", "APP_PROCESS_RESIDUAL", "NOTICE_SHOW_CALL", "SR_E_STALLED", "LOG_CAP_REACHED",
        };

        // the application's [MANAGED] lines (APP_STDERR): an event name that holds one of these words is abnormal ...
        private static readonly string[] AbnormalManagedWords = { "fail", "error", "exception", "timeout", "refused", "reject", "invalid" };

        // ... and so is a value other than 0 of one of these counters
        private static readonly string[] AbnormalManagedCounters = { "errors", "failsafes", "bad", "rejected", "tel_invalid", "outstanding" };

        private static void NoteAbnormal(string evt, string detail)
        {
            try
            {
                if (firstAbnormal != null)
                {
                    return;
                }

                string reason = AbnormalReason(evt, detail);
                if (reason != null)
                {
                    Interlocked.CompareExchange(ref firstAbnormal, reason, null);
                }
            }
            catch
            {
            }
        }

        /// <summary>
        /// Why one observation line is abnormal (null = it is not). The criteria: the event name holds FAIL, EXCEPTION or TIMEOUT, or is one of AbnormalEventNames;
        /// RUN_END without result=clean; APP_EXITED / APP_SHUTDOWN_END with an exitCode other than 0 / none, killed=yes or joined=no; INITDEF_EXITED with a code other
        /// than 0; APP_STREAMS with lastErrorType (an error line of the application); SUBSCRIBE_DONE with failed other than 0; APP_STDERR whose [MANAGED] event name holds
        /// one of AbnormalManagedWords, an event=exit with a code other than 0, or a value other than 0 of one of AbnormalManagedCounters. Pure; never throws.
        /// </summary>
        internal static string AbnormalReason(string evt, string detail)
        {
            try
            {
                if (string.IsNullOrEmpty(evt))
                {
                    return null;
                }

                string d = " " + (detail ?? string.Empty);
                if (evt == RunEndEvent)
                {
                    return d.IndexOf(" " + CleanResult, StringComparison.Ordinal) >= 0 ? null : RunEndEvent;
                }

                if (evt.IndexOf("FAIL", StringComparison.Ordinal) >= 0 || evt.IndexOf("EXCEPTION", StringComparison.Ordinal) >= 0 || evt.IndexOf("TIMEOUT", StringComparison.Ordinal) >= 0
                    || Array.IndexOf(AbnormalEventNames, evt) >= 0)
                {
                    return evt;
                }

                switch (evt)
                {
                    case "APP_EXITED":
                    case "APP_SHUTDOWN_END":
                        string code = ValueOf(d, "exitCode");
                        bool badExit = (code != null && code != "0" && code != "none") || ValueOf(d, "killed") == "yes" || ValueOf(d, "joined") == "no";
                        return badExit ? evt : null;
                    case "INITDEF_EXITED":
                        return ValueOf(d, "code") == "0" ? null : evt;
                    case "APP_STREAMS":
                        return ValueOf(d, "lastErrorType") != null ? evt : null;
                    case "SUBSCRIBE_DONE":
                        return IsNonZero(ValueOf(d, "failed")) ? evt : null;
                    case "APP_STDERR":
                        return ManagedLineReason(d);
                    default:
                        return null;
                }
            }
            catch
            {
                return "judge-error";   // a line that can not be judged keeps the log
            }
        }

        private static string ManagedLineReason(string d)
        {
            string name = ValueOf(d, "event");
            if (name == null)
            {
                return null;
            }

            for (int i = 0; i < AbnormalManagedWords.Length; i++)
            {
                if (name.IndexOf(AbnormalManagedWords[i], StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return "APP_STDERR:" + name;
                }
            }

            if (name == "exit" && ValueOf(d, "code") != "0")
            {
                return "APP_STDERR:exit";
            }

            for (int i = 0; i < AbnormalManagedCounters.Length; i++)
            {
                if (IsNonZero(ValueOf(d, AbnormalManagedCounters[i])))
                {
                    return "APP_STDERR:" + name + ":" + AbnormalManagedCounters[i];
                }
            }

            return null;
        }

        /// <summary>The value of the first " key=value" in a line (up to the next space); null when the key is absent.</summary>
        internal static string ValueOf(string line, string key)
        {
            if (line == null)
            {
                return null;
            }

            string token = " " + key + "=";
            int at = line.IndexOf(token, StringComparison.Ordinal);
            if (at < 0)
            {
                return null;
            }

            int start = at + token.Length;
            int end = line.IndexOf(' ', start);
            return end < 0 ? line.Substring(start) : line.Substring(start, end - start);
        }

        /// <summary>true for a decimal number other than 0 (digits only); false for null, empty, 0 and anything that is not digits.</summary>
        internal static bool IsNonZero(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return false;
            }

            bool nonZero = false;
            foreach (char c in value)
            {
                if (c < '0' || c > '9')
                {
                    return false;
                }

                if (c != '0')
                {
                    nonZero = true;
                }
            }

            return nonZero;
        }

        /// <summary>
        /// The normal end of this DLL's part of the run (Caller / Bridge Dispose): RUN_END result=clean when no line this DLL wrote or dropped in this process was
        /// abnormal, else RUN_END result=abnormal first=&lt;reason&gt;. A crashed or hung run never gets here, so its log never carries the mark. Never throws.
        /// </summary>
        internal static void WriteRunEnd(string detail)
        {
            try
            {
                string first = Volatile.Read(ref firstAbnormal);
                Write("AB", RunEndEvent, (string.IsNullOrEmpty(detail) ? string.Empty : detail + " ") + (first == null ? CleanResult : "result=abnormal first=" + first));
            }
            catch
            {
            }
        }

#if CALLER_DLL
        internal const int MaxCleanupFiles = 500;                         // TScoring log files looked at per BVE start (the rest waits for the next start)
        internal const long MaxCleanupFileBytes = 16L * 1024 * 1024;      // a larger file is never read and never deleted
        internal const long MaxCleanupReadBytes = 64L * 1024 * 1024;      // read per BVE start in all (the rest waits for the next start)
        internal const int CleanupTailBytes = 64 * 1024;                  // the end of a file that must hold the clean-end mark before the whole file is read
        internal const string CurrentTelemetryPrefix = "TSScoring-CurrentTelemetry-P";   // TsScoringPlugin\CurrentDataPlane.cs CurrentTelemetryLogFile
        internal const string CurrentTelemetryCleanEnd = "event=run-end result=clean";   // = CurrentTelemetryLogFile.RunEndClean
        internal const string LegacyTelemetryPrefix = "TSScoring-LegacyTelemetry-P";     // Telemetry\Legacy\src\LegacyTelemetryExtension.cs FileTelemetryDiag
        internal const string LegacyTelemetryCleanEnd = "TEL_RUN_END result=clean";      // = FileTelemetryDiag.RunEndName + " " + FileTelemetryDiag.RunEndClean

        internal enum LogKind
        {
            None,
            Observation,
            CurrentTelemetry,
            LegacyTelemetry,
        }

        private static int cleanupStarted;   // once per process

        /// <summary>
        /// Deletes the CLEAN logs of finished runs from the log folder (Owner decision 2026-12-02). The Caller is the first TScoring component of a BVE start; it calls
        /// this once per process on its monitor thread (never on the UI thread). A file is deleted only when ALL of these hold: its name is one of the three TScoring
        /// per-process log names (KindOf); its process is not this one and is no longer alive (IsProcessGone); its content carries the clean-end mark(s) and nothing
        /// abnormal (IsCleanRun). Everything else is kept. Offline tests clean only TestFolder (nothing when another test hook is set). Never throws; returns the
        /// number of deleted files and logs one LOG_CLEANUP line.
        /// </summary>
        internal static int CleanUpFinishedRuns()
        {
            if (Interlocked.Exchange(ref cleanupStarted, 1) != 0)
            {
                return 0;
            }

            int deleted = 0;
            int kept = 0;
            int live = 0;
            try
            {
                string folder = CleanupFolder();
                if (folder == null || !Directory.Exists(folder))
                {
                    return 0;
                }

                int self = TestPid != 0 ? TestPid : HandshakeProtocol.CurrentProcessId();
                string[] files = Directory.GetFiles(folder, "TSScoring-*.log", SearchOption.TopDirectoryOnly);
                Array.Sort(files, StringComparer.Ordinal);
                int looked = 0;
                long budget = MaxCleanupReadBytes;
                foreach (string file in files)
                {
                    int filePid;
                    LogKind kind = KindOf(Path.GetFileName(file), out filePid);
                    if (kind == LogKind.None || filePid == self)
                    {
                        continue;
                    }

                    if (++looked > MaxCleanupFiles)
                    {
                        break;
                    }

                    try
                    {
                        DateTime lastWriteUtc = File.GetLastWriteTimeUtc(file);
                        if (!IsProcessGone(filePid, lastWriteUtc))
                        {
                            live++;
                            continue;
                        }

                        string text = ReadLogText(file, kind, ref budget);
                        if (text == null || !IsCleanRun(kind, text) || File.GetLastWriteTimeUtc(file) != lastWriteUtc)
                        {
                            kept++;
                            continue;
                        }

                        File.Delete(file);
                        deleted++;
                    }
                    catch
                    {
                        kept++;
                    }
                }
            }
            catch
            {
            }

            Write("B", "LOG_CLEANUP", "deleted=" + deleted + " kept=" + kept + " live=" + live);
            return deleted;
        }

        private static string CleanupFolder()
        {
            if (!string.IsNullOrEmpty(TestFolder))
            {
                return TestFolder;
            }

            if (TestPath != null || TestPid != 0)
            {
                return null;   // an offline test without a folder of its own never reaches the real folder
            }

            return ProductionFolder();
        }

        /// <summary>The kind and the process id of one of the three TScoring log names; LogKind.None for every other name.</summary>
        internal static LogKind KindOf(string name, out int processId)
        {
            processId = 0;
            if (string.IsNullOrEmpty(name) || !name.EndsWith(FileNameSuffix, StringComparison.Ordinal))
            {
                return LogKind.None;
            }

            string stem = name.Substring(0, name.Length - FileNameSuffix.Length);
            if (stem.StartsWith(FileNamePrefix, StringComparison.Ordinal))
            {
                return TryPid(stem.Substring(FileNamePrefix.Length), out processId) ? LogKind.Observation : LogKind.None;
            }

            if (stem.StartsWith(CurrentTelemetryPrefix, StringComparison.Ordinal))
            {
                return TryPid(stem.Substring(CurrentTelemetryPrefix.Length), out processId) ? LogKind.CurrentTelemetry : LogKind.None;
            }

            if (stem.StartsWith(LegacyTelemetryPrefix, StringComparison.Ordinal))
            {
                string rest = stem.Substring(LegacyTelemetryPrefix.Length);
                int dash = rest.IndexOf("-T", StringComparison.Ordinal);
                if (dash <= 0)
                {
                    return LogKind.None;
                }

                string stamp = rest.Substring(dash + 2);
                bool stampOk = stamp == "0" || (stamp.Length == 14 && AllDigits(stamp));
                return stampOk && TryPid(rest.Substring(0, dash), out processId) ? LogKind.LegacyTelemetry : LogKind.None;
            }

            return LogKind.None;
        }

        private static bool AllDigits(string text)
        {
            foreach (char c in text)
            {
                if (c < '0' || c > '9')
                {
                    return false;
                }
            }

            return text.Length > 0;
        }

        private static bool TryPid(string digits, out int processId)
        {
            processId = 0;
            if (digits.Length == 0 || digits.Length > 10 || !AllDigits(digits))
            {
                return false;
            }

            long value = 0;
            foreach (char c in digits)
            {
                value = value * 10 + (c - '0');
            }

            if (value <= 0 || value > int.MaxValue)
            {
                return false;
            }

            processId = (int)value;
            return true;
        }

        /// <summary>
        /// true only when the process that wrote the file can not be alive: no process has that id, the process with that id has exited, or it started AFTER the file
        /// was last written (the id was reused by a later process). Every other answer, including a start time that can not be read, is "alive" (the file is kept).
        /// Integer DateTime comparison only.
        /// </summary>
        internal static bool IsProcessGone(int processId, DateTime lastWriteUtc)
        {
            Process process;
            try
            {
                process = Process.GetProcessById(processId);
            }
            catch (ArgumentException)
            {
                return true;   // no process has this id
            }
            catch
            {
                return false;
            }

            try
            {
                using (process)
                {
                    if (process.HasExited)
                    {
                        return true;
                    }

                    return process.StartTime.ToUniversalTime() > lastWriteUtc;
                }
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// The whole text of a log that MAY be clean: its end (CleanupTailBytes) must hold the clean-end mark of its kind first (a kept abnormal log is not read in
        /// full at every start). null = keep it (too large, over the read budget of this start, no mark at the end, or not readable).
        /// </summary>
        private static string ReadLogText(string file, LogKind kind, ref long budget)
        {
            try
            {
                using (FileStream fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long length = fs.Length;
                    if (length <= 0 || length > MaxCleanupFileBytes)
                    {
                        return null;
                    }

                    int tailLength = (int)Math.Min(length, CleanupTailBytes);
                    fs.Seek(length - tailLength, SeekOrigin.Begin);
                    string tail = ReadBytes(fs, tailLength, ref budget);
                    if (tail == null || !TailMayBeClean(kind, tail))
                    {
                        return null;
                    }

                    if (tailLength == length)
                    {
                        return tail;
                    }

                    fs.Seek(0, SeekOrigin.Begin);
                    return ReadBytes(fs, (int)length, ref budget);
                }
            }
            catch
            {
                return null;
            }
        }

        private static string ReadBytes(FileStream fs, int count, ref long budget)
        {
            if (count > budget)
            {
                return null;
            }

            budget -= count;
            byte[] bytes = new byte[count];
            int got = 0;
            while (got < count)
            {
                int n = fs.Read(bytes, got, count - got);
                if (n <= 0)
                {
                    break;
                }

                got += n;
            }

            return new UTF8Encoding(false).GetString(bytes, 0, got);
        }

        private static bool TailMayBeClean(LogKind kind, string tail)
        {
            string end = tail.TrimEnd('\r', '\n', ' ');
            switch (kind)
            {
                case LogKind.Observation:
                    return tail.IndexOf(" " + RunEndEvent + " ", StringComparison.Ordinal) >= 0 && tail.IndexOf(CleanResult, StringComparison.Ordinal) >= 0;
                case LogKind.CurrentTelemetry:
                    return end.EndsWith(" " + CurrentTelemetryCleanEnd, StringComparison.Ordinal);
                case LogKind.LegacyTelemetry:
                    return end.EndsWith(" " + LegacyTelemetryCleanEnd, StringComparison.Ordinal);
                default:
                    return false;
            }
        }

        /// <summary>
        /// The clean-end rule of each log kind. Observation: every line parses, no line is abnormal (AbnormalReason, the same judgement the writers made), and each
        /// source (Caller / Bridge) that wrote lines wrote RUN_END result=clean at least once and at least once per CALLER_CTOR_BEGIN / BRIDGE_CTOR_BEGIN.
        /// Current telemetry: the last line is "event=run-end result=clean", every run-end line is clean, at least one per "event=init". Legacy telemetry: the last line
        /// is TEL_RUN_END result=clean, every TEL_RUN_END is clean, at least one per TEL_INIT, no TEL_LOG_CAP_REACHED.
        /// </summary>
        internal static bool IsCleanRun(LogKind kind, string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            string[] lines = text.Split('\n');
            switch (kind)
            {
                case LogKind.Observation:
                    return IsCleanObservationRun(lines);
                case LogKind.CurrentTelemetry:
                    return IsCleanCurrentTelemetryRun(lines);
                case LogKind.LegacyTelemetry:
                    return IsCleanLegacyTelemetryRun(lines);
                default:
                    return false;
            }
        }

        private static bool IsCleanObservationRun(string[] lines)
        {
            int callerStarts = 0, callerEnds = 0, bridgeStarts = 0, bridgeEnds = 0;
            bool callerSeen = false, bridgeSeen = false;
            foreach (string raw in lines)
            {
                string line = raw.TrimEnd('\r');
                if (line.Length == 0 || line[0] == '#')
                {
                    continue;
                }

                string source, evt, detail;
                if (!TryParseLine(line, out source, out evt, out detail) || AbnormalReason(evt, detail) != null)
                {
                    return false;
                }

                bool caller = source == "Caller";
                if (caller)
                {
                    callerSeen = true;
                }
                else if (source == "Bridge")
                {
                    bridgeSeen = true;
                }
                else
                {
                    return false;
                }

                if (evt == RunEndEvent)
                {
                    if (caller) { callerEnds++; } else { bridgeEnds++; }
                }
                else if (evt == "CALLER_CTOR_BEGIN")
                {
                    callerStarts++;
                }
                else if (evt == "BRIDGE_CTOR_BEGIN")
                {
                    bridgeStarts++;
                }
            }

            if (!callerSeen && !bridgeSeen)
            {
                return false;
            }

            if (callerSeen && (callerEnds == 0 || callerEnds < callerStarts))
            {
                return false;
            }

            return !bridgeSeen || (bridgeEnds > 0 && bridgeEnds >= bridgeStarts);
        }

        /// <summary>"HH:mm:ss.fff q=.. P=.. S=&lt;source&gt; T=.. th=.. EVENT[ detail]"</summary>
        private static bool TryParseLine(string line, out string source, out string evt, out string detail)
        {
            source = null;
            evt = null;
            detail = string.Empty;
            source = ValueOf(line, "S");
            int th = line.IndexOf(" th=", StringComparison.Ordinal);
            if (source == null || th < 0)
            {
                return false;
            }

            int start = line.IndexOf(' ', th + 4);
            if (start < 0)
            {
                return false;
            }

            start++;
            int end = line.IndexOf(' ', start);
            evt = end < 0 ? line.Substring(start) : line.Substring(start, end - start);
            detail = end < 0 ? string.Empty : line.Substring(end + 1);
            return evt.Length > 0;
        }

        private static bool IsCleanCurrentTelemetryRun(string[] lines)
        {
            string last = null;
            int inits = 0, ends = 0;
            foreach (string raw in lines)
            {
                string line = raw.TrimEnd('\r');
                if (line.Length == 0)
                {
                    continue;
                }

                last = line;
                if (line.IndexOf(" event=run-end", StringComparison.Ordinal) >= 0)
                {
                    if (!line.EndsWith(" " + CurrentTelemetryCleanEnd, StringComparison.Ordinal))
                    {
                        return false;
                    }

                    ends++;
                }
                else if (line.IndexOf(" event=init ", StringComparison.Ordinal) >= 0)
                {
                    inits++;
                }
            }

            return last != null && last.EndsWith(" " + CurrentTelemetryCleanEnd, StringComparison.Ordinal) && ends > 0 && ends >= inits;
        }

        private static bool IsCleanLegacyTelemetryRun(string[] lines)
        {
            string last = null;
            int inits = 0, ends = 0;
            foreach (string raw in lines)
            {
                string line = raw.TrimEnd('\r');
                if (line.Length == 0)
                {
                    continue;
                }

                if (line.IndexOf("TEL_LOG_CAP_REACHED", StringComparison.Ordinal) >= 0)
                {
                    return false;
                }

                last = line;
                int at = line.IndexOf(" I=", StringComparison.Ordinal);
                int start = at < 0 ? -1 : line.IndexOf(' ', at + 3);
                if (start < 0)
                {
                    return false;
                }

                string rest = line.Substring(start + 1);
                if (rest.StartsWith("TEL_RUN_END", StringComparison.Ordinal))
                {
                    if (rest != LegacyTelemetryCleanEnd)
                    {
                        return false;
                    }

                    ends++;
                }
                else if (rest.StartsWith("TEL_INIT ", StringComparison.Ordinal) || rest == "TEL_INIT")
                {
                    inits++;
                }
            }

            return last != null && last.EndsWith(" " + LegacyTelemetryCleanEnd, StringComparison.Ordinal) && ends > 0 && ends >= inits;
        }
#endif
    }
}
