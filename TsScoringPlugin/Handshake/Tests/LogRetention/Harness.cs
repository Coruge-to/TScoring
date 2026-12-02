// Log folder + retention (Owner decision 2026-12-02), offline. Compiled by Tests\Test-LogRetention.ps1 together with Shared\ObservationLog.cs (/define:CALLER_DLL, so the
// Caller's cleanup is in), Shared\HandshakeProtocol.cs, the Current telemetry log (TsScoringPlugin\CurrentDataPlane.cs + its two shared files) and the FileTelemetryDiag
// class cut out of Telemetry\Legacy\src\LegacyTelemetryExtension.cs. Every file goes to a private temp folder (ObservationLog.TestFolder / directory arguments); no BVE,
// no network, no Downloads. A dead process id is searched at run time; the live one is the PowerShell process that started the harness (argument 2).
// R1 the judgement of one observation line (AbnormalReason)        R2 the writer's clean-end mark (RUN_END) and its abnormal form
// R3 the cleanup: deletes only clean logs of dead processes; keeps live, unmarked, abnormal, unknown files; PID reuse; once per process; test-hook guard
// R4 the Current telemetry log: folder, clean / abnormal run-end, disconnect rule, line cap   R5 the Legacy telemetry log: folder, clean / abnormal TEL_RUN_END
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using TSScoringPlugin.DataPlane;
using TSScoringPlugin.Handshake;
using TSScoringPlugin.Telemetry;

internal static class Harness
{
    private static int failures;
    private static int passes;

    private static void Check(string name, bool ok)
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + name);
        if (ok) { passes++; } else { failures++; }
    }

    private static string Slurp(string path)
    {
        using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (StreamReader sr = new StreamReader(fs))
        {
            return sr.ReadToEnd();
        }
    }

    private static string LastLine(string text)
    {
        string[] lines = text.Replace("\r", string.Empty).Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
        return lines.Length == 0 ? string.Empty : lines[lines.Length - 1];
    }

    private static int DeadPid()
    {
        // a block of 16 free process ids (pid, pid + 4, ..., pid + 60): the dead processes of the cleanup cases
        for (int pid = 4000004; pid < 4100000; pid += 64)
        {
            bool free = true;
            for (int k = 0; k < 16 && free; k++)
            {
                try { using (Process.GetProcessById(pid + 4 * k)) { } free = false; }
                catch (ArgumentException) { }
            }

            if (free) { return pid; }
        }

        throw new InvalidOperationException("no free process id found");
    }

    // one observation line as ObservationLog writes it
    private static string Obs(int pid, string source, string evt, string detail)
    {
        return "23:08:24.162 q=29387954.0 P=" + pid + " S=" + source + " T=AB th=1 " + evt + (string.IsNullOrEmpty(detail) ? string.Empty : " " + detail);
    }

    private static string ObsFile(int pid, params string[] lines)
    {
        return "# TScoring Phase C1 observation log (diagnostic build, not for production)\r\n# run start 2026-12-02 23:08:28 P=" + pid + " initializedBy=Caller ver=0.14.0.0\r\n" + string.Join("\r\n", lines) + "\r\n";
    }

    private static string[] CleanRun(int pid, bool withBridge)
    {
        List<string> l = new List<string>();
        l.Add(Obs(pid, "Caller", "CALLER_CTOR_BEGIN", "inst=1 ver=0.14.0.0 bitness=32"));
        l.Add(Obs(pid, "Caller", "MONITOR_LOOP_BEGIN", "cycle=1 sinceEnabledMs=0.9"));
        if (withBridge)
        {
            l.Add(Obs(pid, "Bridge", "BRIDGE_CTOR_BEGIN", "inst=1 ver=0.14.0.0 bitness=32"));
            l.Add(Obs(pid, "Bridge", "TICK_GAP", "inst=1 ScenarioGeneration=1 gapMs=1200"));
            l.Add(Obs(pid, "Bridge", "BRIDGE_DISPOSE_END", "inst=1"));
            l.Add(Obs(pid, "Bridge", "RUN_END", "inst=1 result=clean"));
            l.Add(Obs(pid, "Caller", "AVAIL_LOST", "cycle=1 phaseBefore=Connected sinceEnabledMs=143581.6 lostCount=1"));
        }

        l.Add(Obs(pid, "Caller", "APP_STDERR", "cycle=1 line=[MANAGED] event=hud-summary inst=e01f owner=caller pid=" + pid + " coalesced=0 errors=0 failsafes=0 hides=1"));
        l.Add(Obs(pid, "Caller", "APP_STDERR", "cycle=1 line=[MANAGED] event=exit inst=e01f owner=caller pid=" + pid + " code=0 ready_published=true reason=stop-requested"));
        l.Add(Obs(pid, "Caller", "APP_STREAMS", "cycle=1 stderrLines=46 stderrLogged=44 stderrDropped=0 stdoutBytes=0 stderrEnd=yes stdoutEnd=yes"));
        l.Add(Obs(pid, "Caller", "APP_EXITED", "cycle=1 appPid=6164 exitCode=0 exitName=normal killed=no phase=caller-dispose waitedMs=42"));
        l.Add(Obs(pid, "Caller", "APP_SHUTDOWN_END", "cycle=1 state=Exited appPid=6164 exitCode=0 killed=no stopSignals=1 joined=yes"));
        l.Add(Obs(pid, "Caller", "F11_A2_INPUT_DISPOSE_END", "inst=1"));
        l.Add(Obs(pid, "Caller", "RUN_END", "inst=1 result=clean"));
        l.Add(Obs(pid, "Caller", "F11_A2_MSG_RETURN", "inst=1 msg=16 hwnd=0x470A14"));
        return l.ToArray();
    }

    private static string Ctel(int pid, params string[] texts)
    {
        StringBuilder sb = new StringBuilder();
        foreach (string t in texts) { sb.Append("2026-12-02T14:08:24.168Z [CTEL] bve=").Append(pid).Append(' ').Append(t).Append("\r\n"); }
        return sb.ToString();
    }

    private static string Ltel(int pid, params string[] events)
    {
        StringBuilder sb = new StringBuilder();
        foreach (string e in events) { sb.Append("23:08:24.168 P=").Append(pid).Append(" I=1 ").Append(e).Append("\r\n"); }
        return sb.ToString();
    }

    private static int Main(string[] args)
    {
        string root = args[0];
        int livePid = int.Parse(args[1]);
        Directory.CreateDirectory(root);
        int dead = DeadPid();
        int dead2 = dead + 56;

        // ---- R1 the judgement of one observation line ------------------------------------------------------------------------------------------------------
        string[][] normal =
        {
            new[] { "MONITOR_LOOP_BEGIN", "cycle=1 sinceEnabledMs=0.9" }, new[] { "AVAIL_LOST", "cycle=1 phaseBefore=Connected" }, new[] { "TICK_GAP", "inst=1 gapMs=900" },
            new[] { "STARTUP_BRIDGE_DELAY", "cycle=1 startupDiagnosticMs=1000" }, new[] { "READY_LOST", "cycle=1 bridgeStillPresent=Y count=1" },
            new[] { "APP_EXITED", "cycle=1 appPid=1 exitCode=0 exitName=normal killed=no phase=caller-dispose" }, new[] { "APP_SHUTDOWN_END", "cycle=1 state=None processStarted=no stopSignals=0" },
            new[] { "APP_SHUTDOWN_END", "cycle=1 state=Exited appPid=1 exitCode=0 killed=no stopSignals=1 joined=yes" }, new[] { "SUBSCRIBE_DONE", "inst=1 ok=7 failed=0 isCreatedAtCtor=0" },
            new[] { "APP_STREAMS", "cycle=1 stderrLines=46 stderrLogged=44 stderrDropped=3 stdoutBytes=0 stderrEnd=yes stdoutEnd=yes" },
            new[] { "APP_STDERR", "cycle=1 line=[MANAGED] event=stidx-sum pid=1 aa=0 bad=0 final=1 gen=1" }, new[] { "APP_STDERR", "cycle=1 line=[MANAGED] event=exit inst=x owner=caller pid=1 code=0" },
            new[] { "APP_STDERR", "cycle=1 line=[MANAGED] event=state-detached inst=x reads=7634 rejected=0" }, new[] { "APP_STDERR", "cycle=1 line=[MANAGED] event=scoring-abort reason=user" },
            new[] { "INITDEF_EXITED", "pid=5 code=0" }, new[] { "RUN_END", "inst=1 result=clean" }, new[] { "LOG_CLEANUP", "deleted=1 kept=0 live=0" },
        };
        foreach (string[] n in normal)
        {
            Check("R1 not abnormal: " + n[0] + " " + n[1], ObservationLog.AbnormalReason(n[0], n[1]) == null);
        }

        string[][] abnormal =
        {
            new[] { "APP_LAUNCH_FAILED", "reason=x" }, new[] { "SR_PUBLISH_FAIL", "step=publish type=IOException" }, new[] { "APP_EXCEPTION", "type=NullReferenceException" },
            new[] { "DRIVING_EXCEPTION", "type=X" }, new[] { "TIMEOUT_REACHED", "timeoutMs=500" }, new[] { "APP_READY_TIMEOUT", "appPid=1" }, new[] { "F11_A2_RESTORE_TIMEOUT", "inst=1" },
            new[] { "APP_EXIT_AFTER_READY", "appPid=1 exitCode=0" }, new[] { "APP_EXIT_BEFORE_READY", "appPid=1 exitCode=1" }, new[] { "NOTICE_SHOW_CALL", "bridgeAtCall=Missing" },
            new[] { "APP_KILLED", "appPid=1" }, new[] { "APP_PROCESS_RESIDUAL", "appPid=1" }, new[] { "SR_E_STALLED", "ticks=50" }, new[] { "LOG_CAP_REACHED", "limitBytes=4194304" },
            new[] { "APP_LAUNCH_CONFIG_ABSENT", "reason=x" }, new[] { "APP_EXITED", "appPid=1 exitCode=1 exitName=runtime-error killed=no" },
            new[] { "APP_EXITED", "appPid=1 exitCode=-1 exitName=killed killed=yes" }, new[] { "APP_SHUTDOWN_END", "state=Exited exitCode=0 killed=no joined=no" },
            new[] { "APP_STREAMS", "stderrLines=3 stderrLogged=1 stderrDropped=0 lastErrorType=ValueError" }, new[] { "SUBSCRIBE_DONE", "inst=1 ok=6 failed=1" },
            new[] { "INITDEF_EXITED", "pid=5 code=4" }, new[] { "RUN_END", "inst=1 result=abnormal first=APP_KILLED" },
            new[] { "APP_STDERR", "cycle=1 line=[MANAGED] event=f11-restore-failed type=OSError" }, new[] { "APP_STDERR", "cycle=1 line=[MANAGED] event=jump-timeout id=ab after=5.0s" },
            new[] { "APP_STDERR", "cycle=1 line=[MANAGED] event=jump-send-refused reason=x" }, new[] { "APP_STDERR", "cycle=1 line=[MANAGED] event=args-invalid reason=x" },
            new[] { "APP_STDERR", "cycle=1 line=[MANAGED] event=exit inst=x owner=caller pid=1 code=1 reason=x" }, new[] { "APP_STDERR", "cycle=1 line=[MANAGED] event=hud-summary errors=2 failsafes=0" },
            new[] { "APP_STDERR", "cycle=1 line=[MANAGED] event=hud-summary errors=0 failsafes=1" }, new[] { "APP_STDERR", "cycle=1 line=[MANAGED] event=jump-summary sent=2 completed=1 outstanding=1" },
        };
        foreach (string[] a in abnormal)
        {
            Check("R1 abnormal: " + a[0] + " " + a[1], ObservationLog.AbnormalReason(a[0], a[1]) != null);
        }

        // ---- R2 the writer's clean-end mark ----------------------------------------------------------------------------------------------------------------
        string r2 = Path.Combine(root, "r2");
        Directory.CreateDirectory(r2);
        ObservationLog.ResetForTests();
        ObservationLog.TestFolder = r2;
        ObservationLog.TestPid = 61001;
        ObservationLog.Write("B", "CALLER_CTOR_BEGIN", "inst=1");
        ObservationLog.Write("A", "APP_EXITED", "appPid=1 exitCode=0 exitName=normal killed=no");
        ObservationLog.WriteRunEnd("inst=1");
        string cleanText = Slurp(ObservationLog.DefaultPathFor(61001));
        Check("R2 a run without an abnormal line ends with RUN_END inst=1 result=clean", LastLine(cleanText).EndsWith(" RUN_END inst=1 result=clean", StringComparison.Ordinal));
        Check("R2 that file is a clean observation run", ObservationLog.IsCleanRun(ObservationLog.LogKind.Observation, cleanText));
        ObservationLog.ResetForTests();
        ObservationLog.TestFolder = r2;
        ObservationLog.TestPid = 61002;
        ObservationLog.Write("B", "CALLER_CTOR_BEGIN", "inst=1");
        ObservationLog.Write("A", "APP_LAUNCH_FAILED", "reason=x");
        ObservationLog.Write("A", "APP_EXITED", "appPid=1 exitCode=0 exitName=normal killed=no");
        ObservationLog.WriteRunEnd("inst=1");
        string abnormalText = Slurp(ObservationLog.DefaultPathFor(61002));
        Check("R2 a run with an abnormal line ends with RUN_END result=abnormal first=<the first reason>", LastLine(abnormalText).EndsWith(" RUN_END inst=1 result=abnormal first=APP_LAUNCH_FAILED", StringComparison.Ordinal));
        Check("R2 that file is not a clean run", !ObservationLog.IsCleanRun(ObservationLog.LogKind.Observation, abnormalText));
        string own = Path.Combine(root, "own");
        Directory.CreateDirectory(own);
        ObservationLog.ResetForTests();
        ObservationLog.TestFolder = own;
        ObservationLog.TestPid = 61003;
        ObservationLog.Write("B", "CALLER_CTOR_BEGIN", "inst=1");
        Check("R2 the log folder is created when it is missing", Directory.Exists(own) && File.Exists(Path.Combine(own, "TSScoring-Phase-C1-Observation-P61003.log")));
        string prod = ObservationLog.DefaultPathFor(4242);
        ObservationLog.TestFolder = null;
        prod = ObservationLog.DefaultPathFor(4242);
        Check("R2 the production path is <profile>\\Downloads\\TScoring-Logs\\TSScoring-Phase-C1-Observation-P<pid>.log", prod != null && prod.EndsWith("\\Downloads\\TScoring-Logs\\TSScoring-Phase-C1-Observation-P4242.log", StringComparison.Ordinal));

        // ---- R3 the cleanup ----------------------------------------------------------------------------------------------------------------------------------
        string r3 = Path.Combine(root, "r3");
        Directory.CreateDirectory(r3);
        Dictionary<string, bool> expectDeleted = new Dictionary<string, bool>();
        Action<string, string, bool> put = delegate (string name, string text, bool deleted)
        {
            File.WriteAllText(Path.Combine(r3, name), text, new UTF8Encoding(false));
            expectDeleted[name] = deleted;
        };
        int selfPid = 61010;
        put("TSScoring-Phase-C1-Observation-P" + dead + ".log", ObsFile(dead, CleanRun(dead, true)), true);
        put("TSScoring-Phase-C1-Observation-P" + dead2 + ".log", ObsFile(dead2, CleanRun(dead2, false)), true);
        List<string> noBridgeMark = new List<string>(CleanRun(dead + 8, true));
        noBridgeMark.RemoveAll(delegate (string s) { return s.Contains("S=Bridge") && s.Contains("RUN_END"); });
        put("TSScoring-Phase-C1-Observation-P" + (dead + 8) + ".log", ObsFile(dead + 8, noBridgeMark.ToArray()), false);
        List<string> killed = new List<string>(CleanRun(dead + 12, false));
        killed.Insert(2, Obs(dead + 12, "Caller", "APP_KILLED", "cycle=1 appPid=6164"));
        put("TSScoring-Phase-C1-Observation-P" + (dead + 12) + ".log", ObsFile(dead + 12, killed.ToArray()), false);
        List<string> abnormalEnd = new List<string>(CleanRun(dead + 16, false));
        abnormalEnd[abnormalEnd.FindIndex(delegate (string s) { return s.Contains("RUN_END"); })] = Obs(dead + 16, "Caller", "RUN_END", "inst=1 result=abnormal first=APP_STDERR:exit");
        put("TSScoring-Phase-C1-Observation-P" + (dead + 16) + ".log", ObsFile(dead + 16, abnormalEnd.ToArray()), false);
        List<string> crashed = new List<string>(CleanRun(dead + 20, true));
        crashed.RemoveRange(crashed.Count - 4, 4);
        put("TSScoring-Phase-C1-Observation-P" + (dead + 20) + ".log", ObsFile(dead + 20, crashed.ToArray()), false);
        List<string> twoCallers = new List<string>(CleanRun(dead + 24, false));
        twoCallers.Insert(1, Obs(dead + 24, "Caller", "CALLER_CTOR_BEGIN", "inst=2"));
        put("TSScoring-Phase-C1-Observation-P" + (dead + 24) + ".log", ObsFile(dead + 24, twoCallers.ToArray()), false);
        put("TSScoring-Phase-C1-Observation-P" + (dead + 28) + ".log", ObsFile(dead + 28, CleanRun(dead + 28, false)) + "23:08:24.240 q=1 P=" + (dead + 28) + " S=Cal\r\n", false);
        // larger than the tail that is checked first: the whole file is read; an abnormal line far from the end still keeps the log (defence in depth)
        List<string> big = new List<string>(CleanRun(dead + 48, true));
        for (int i = 0; i < 2000; i++) { big.Insert(3, Obs(dead + 48, "Bridge", "TICK_GAP", "inst=1 ScenarioGeneration=1 gapMs=" + (900 + i))); }
        put("TSScoring-Phase-C1-Observation-P" + (dead + 48) + ".log", ObsFile(dead + 48, big.ToArray()), true);
        List<string> bigAbnormal = new List<string>(big);
        bigAbnormal.Insert(5, Obs(dead + 52, "Bridge", "SR_PUBLISH_FAIL", "step=publish type=IOException"));
        put("TSScoring-Phase-C1-Observation-P" + (dead + 52) + ".log", ObsFile(dead + 52, bigAbnormal.ToArray()), false);
        put("TSScoring-Phase-C1-Observation-P" + livePid + ".log", ObsFile(livePid, CleanRun(livePid, false)), false);
        put("TSScoring-Phase-C1-Observation-P" + selfPid + ".log", ObsFile(selfPid, CleanRun(selfPid, false)), false);
        put("TSScoring-CurrentTelemetry-P" + dead + ".log", Ctel(dead, "event=init pid=" + dead, "event=endpoint-adopted port=1", "event=summary mode=Managed sendfail=0 toolarge=0 failclosed=81", "event=jump-endpoint-summary accepted=0 rejected=0 reasons=-", CurrentTelemetryLogFile.RunEndClean), true);
        put("TSScoring-CurrentTelemetry-P" + (dead + 8) + ".log", Ctel(dead + 8, "event=init pid=1", CurrentTelemetryLogFile.RunEndClean, "event=first-tick"), false);
        put("TSScoring-CurrentTelemetry-P" + (dead + 12) + ".log", Ctel(dead + 12, "event=init pid=1", "event=run-end result=abnormal first=send-failed"), false);
        put("TSScoring-CurrentTelemetry-P" + (dead + 16) + ".log", Ctel(dead + 16, "event=init pid=1", "event=jump-endpoint-published port=1 gen=2"), false);
        put("TSScoring-LegacyTelemetry-P" + dead + "-T20261202140824.log", Ltel(dead, "TEL_DP event=first-evaluate t=+0ms", "TEL_INIT ver=0.4 bitness=32", "TEL_FINAL udpSent=10 udpFailed=0 mode=managed", "TEL_RUN_END result=clean"), true);
        put("TSScoring-LegacyTelemetry-P" + (dead + 8) + "-T0.log", Ltel(dead + 8, "TEL_INIT ver=0.4", "TEL_RUN_END result=clean", "TEL_INIT ver=0.4", "TEL_FINAL udpFailed=0"), false);
        put("TSScoring-LegacyTelemetry-P" + (dead + 12) + "-T20261202140824.log", Ltel(dead + 12, "TEL_INIT ver=0.4", "TEL_DISCONTINUITY gap=3", "TEL_RUN_END result=abnormal first=TEL_DISCONTINUITY"), false);
        put("TSScoring-LegacyTelemetry-P" + (dead + 16) + "-T20261202140824.log", Ltel(dead + 16, "TEL_INIT ver=0.4", "TEL_RUN_END result=clean") + "23:08:24.168 TEL_LOG_CAP_REACHED\r\n", false);
        // names that are not TScoring per-process logs are never deleted, whatever they hold
        string cleanBody = ObsFile(dead, CleanRun(dead, false));
        put("notes.txt", cleanBody, false);
        put("TSScoring-Phase-C1-Observation-P" + dead + ".log.bak", cleanBody, false);
        put("TSScoring-Phase-C1-Observation-Pabc.log", cleanBody, false);
        put("TSScoring-Phase-C1-Observation-P0.log", cleanBody, false);
        put("TSScoring-B1Probe.log", cleanBody, false);
        put("TSScoring-LegacyTelemetry-P" + dead + "-T123.log", Ltel(dead, "TEL_INIT ver=0.4", "TEL_RUN_END result=clean"), false);
        put("TSScoring-Phase-C1-Observation.log", cleanBody, false);
        Directory.CreateDirectory(Path.Combine(r3, "TSScoring-Phase-C1-Observation-P" + (dead + 40) + ".log"));
        // PID reuse: the live process with this id started AFTER the file was last written
        string reusedName = "TSScoring-CurrentTelemetry-P" + livePid + ".log";
        put(reusedName, Ctel(livePid, "event=init pid=1", CurrentTelemetryLogFile.RunEndClean), true);
        DateTime liveStart;
        using (Process p = Process.GetProcessById(livePid)) { liveStart = p.StartTime.ToUniversalTime(); }
        File.SetLastWriteTimeUtc(Path.Combine(r3, reusedName), liveStart.AddHours(-1));
        // the same live process id with a file written after its start is alive: kept
        put("TSScoring-LegacyTelemetry-P" + livePid + "-T0.log", Ltel(livePid, "TEL_INIT ver=0.4", "TEL_RUN_END result=clean"), false);

        Check("R3 IsProcessGone: a free process id is gone", ObservationLog.IsProcessGone(dead, DateTime.UtcNow));
        Check("R3 IsProcessGone: a live process written after its start is alive", !ObservationLog.IsProcessGone(livePid, DateTime.UtcNow));
        Check("R3 IsProcessGone: a live process that started after the last write is another process (id reused)", ObservationLog.IsProcessGone(livePid, liveStart.AddHours(-1)));

        ObservationLog.ResetForTests();
        ObservationLog.TestFolder = r3;
        ObservationLog.TestPid = selfPid;
        int deletedCount = ObservationLog.CleanUpFinishedRuns();
        int expectedCount = 0;
        foreach (KeyValuePair<string, bool> e in expectDeleted)
        {
            bool exists = File.Exists(Path.Combine(r3, e.Key));
            if (e.Value) { expectedCount++; }
            Check("R3 " + (e.Value ? "deleted: " : "kept: ") + e.Key.Replace(dead.ToString(), "<dead>").Replace(livePid.ToString(), "<live>"), e.Value ? !exists : exists);
        }

        Check("R3 the return value is the number of deleted files (" + deletedCount + ")", deletedCount == expectedCount);
        Check("R3 a directory with a log name is not touched", Directory.Exists(Path.Combine(r3, "TSScoring-Phase-C1-Observation-P" + (dead + 40) + ".log")));
        string selfLog = Slurp(Path.Combine(r3, "TSScoring-Phase-C1-Observation-P" + selfPid + ".log"));
        Check("R3 the cleanup logs one LOG_CLEANUP line with the counts", selfLog.Contains(" LOG_CLEANUP deleted=" + expectedCount + " "));
        put("TSScoring-Phase-C1-Observation-P" + (dead + 44) + ".log", ObsFile(dead + 44, CleanRun(dead + 44, false)), false);
        Check("R3 the cleanup runs once per process (a second call deletes nothing)", ObservationLog.CleanUpFinishedRuns() == 0 && File.Exists(Path.Combine(r3, "TSScoring-Phase-C1-Observation-P" + (dead + 44) + ".log")));
        ObservationLog.ResetForTests();
        ObservationLog.TestFolder = null;   // ResetForTests keeps the test folder
        ObservationLog.TestPath = Path.Combine(root, "hooked.log");
        Check("R3 a test hook without a folder of its own never cleans (no real folder is reached)", ObservationLog.CleanUpFinishedRuns() == 0 && File.Exists(Path.Combine(r3, "TSScoring-Phase-C1-Observation-P" + (dead + 44) + ".log")));
        ObservationLog.ResetForTests();

        // ---- R4 the Current telemetry log ----------------------------------------------------------------------------------------------------------------------
        string r4 = Path.Combine(root, "r4", "TScoring-Logs");
        CurrentTelemetryLogFile c1 = new CurrentTelemetryLogFile(71001, r4);
        c1.Write("event=init pid=71001");
        c1.Write("event=disconnected reason=app-directory-missing t=+5ms");
        c1.Write("event=disconnected reason=app-directory-not-ready t=+723ms");
        c1.Write("event=endpoint-adopted port=53703 gen=1 change=2 inst=8064d37b t=+5ms");
        c1.Write("event=summary mode=Managed plain=0 wrapped=8039 held=0 failclosed=92 sendfail=0 toolarge=0 reasons=-");
        c1.Write("event=jump-endpoint-summary accepted=0 rejected=0 reasons=-");
        c1.WriteRunEnd();
        string c1Text = Slurp(c1.FilePath);
        Check("R4 the Current log folder is created when it is missing", Directory.Exists(r4));
        Check("R4 a clean run (startup disconnects before the endpoint was adopted are normal) ends with event=run-end result=clean", LastLine(c1Text).EndsWith(" " + CurrentTelemetryLogFile.RunEndClean, StringComparison.Ordinal) && ObservationLog.IsCleanRun(ObservationLog.LogKind.CurrentTelemetry, c1Text));
        Check("R4 the mark text equals the one the Caller's cleanup looks for", CurrentTelemetryLogFile.RunEndClean == ObservationLog.CurrentTelemetryCleanEnd);
        string[][] ctelAbnormal =
        {
            new[] { "event=send-failed port=1" }, new[] { "event=sender-init-failed error=X" }, new[] { "event=summary mode=Managed sendfail=3 toolarge=0" },
            new[] { "event=summary mode=Managed sendfail=0 toolarge=1" }, new[] { "event=jump-endpoint-summary accepted=1 rejected=2" }, new[] { "event=current-jump-refused id=1" },
            new[] { "event=current-station-list-rejected scn=1" }, new[] { "event=endpoint-adopted port=1", "event=disconnected reason=app-directory-missing" }, new[] { "event=endpoint-changed port=2" },
        };
        int n4 = 0;
        foreach (string[] seq in ctelAbnormal)
        {
            CurrentTelemetryLogFile c = new CurrentTelemetryLogFile(71100 + n4++, r4);
            c.Write("event=init pid=1");
            foreach (string s in seq) { c.Write(s); }
            c.WriteRunEnd();
            string text = Slurp(c.FilePath);
            Check("R4 abnormal (" + string.Join(" / ", seq) + ") ends with run-end result=abnormal", LastLine(text).Contains(" event=run-end result=abnormal first=") && !ObservationLog.IsCleanRun(ObservationLog.LogKind.CurrentTelemetry, text));
        }

        CurrentTelemetryLogFile capped = new CurrentTelemetryLogFile(71200, r4);
        for (int i = 0; i < CurrentTelemetryLogFile.MaxLines + 5; i++) { capped.Write("event=first-tick"); }
        capped.WriteRunEnd();
        string cappedText = Slurp(capped.FilePath);
        Check("R4 a capped log gets run-end result=abnormal first=log-capped (the mark is written past the cap)", LastLine(cappedText).EndsWith("event=run-end result=abnormal first=log-capped", StringComparison.Ordinal));
        Check("R4 the production folder is <profile>\\Downloads\\TScoring-Logs", CurrentTelemetryLogFile.CreateProduction(4242).FilePath.EndsWith("\\Downloads\\TScoring-Logs\\TSScoring-CurrentTelemetry-P4242.log", StringComparison.Ordinal));

        // ---- R5 the Legacy telemetry log -----------------------------------------------------------------------------------------------------------------------
        string r5 = Path.Combine(root, "r5", "TScoring-Logs");
        DateTime start = new DateTime(2026, 12, 2, 14, 8, 24, DateTimeKind.Utc);
        FileTelemetryDiag l1 = new FileTelemetryDiag(81001, start, r5);
        l1.Event("TEL_DP", "event=disconnected reason=app-directory-missing t=+5ms");
        l1.Event("TEL_DP", "event=endpoint-adopted port=1 gen=2 change=1 inst=abcdefgh t=+700ms");
        l1.Event("TEL_INIT", "ver=0.4.0.0 bitness=32 host=AtsExLegacy");
        l1.Event("TEL_INPUT_UNAVAILABLE", "reason=x");
        l1.Event("TEL_JUMP", "event=jump-plane-final accepted=0");
        l1.Event("TEL_DP", "event=summary mode=Managed sendfail=0 toolarge=0");
        l1.Event("TEL_FINAL", "udpSent=10 udpFailed=0 mode=managed");
        l1.RunEnd();
        string l1Path = Path.Combine(r5, FileTelemetryDiag.NameFor(81001, FileTelemetryDiag.StartStamp(start)));
        string l1Text = Slurp(l1Path);
        Check("R5 the Legacy log folder is created when it is missing", Directory.Exists(r5));
        Check("R5 a clean run ends with TEL_RUN_END result=clean and is a clean Legacy run", LastLine(l1Text).EndsWith(" " + ObservationLog.LegacyTelemetryCleanEnd, StringComparison.Ordinal) && ObservationLog.IsCleanRun(ObservationLog.LogKind.LegacyTelemetry, l1Text));
        Check("R5 the mark text equals the one the Caller's cleanup looks for", FileTelemetryDiag.RunEndName + " " + FileTelemetryDiag.RunEndClean == ObservationLog.LegacyTelemetryCleanEnd);
        string[][] ltelAbnormal =
        {
            new[] { "TEL_DISCONTINUITY", "gap=3" }, new[] { "TEL_DISCONTINUITY_LIMIT", "n=1" }, new[] { "TEL_FINAL", "udpSent=10 udpFailed=2 mode=managed" },
            new[] { "TEL_DP", "event=send-failed port=1" }, new[] { "TEL_JUMP", "event=jump-plane-unavailable type=X" }, new[] { "TEL_JUMP", "event=legacy-jump-refused id=1" },
            new[] { "TEL_JUMP", "event=jump-step-exception type=X" },
        };
        int n5 = 0;
        foreach (string[] ev in ltelAbnormal)
        {
            int lp = 81100 + n5++;
            FileTelemetryDiag l = new FileTelemetryDiag(lp, start, r5);
            l.Event("TEL_INIT", "ver=0.4");
            l.Event(ev[0], ev[1]);
            l.RunEnd();
            string text = Slurp(Path.Combine(r5, FileTelemetryDiag.NameFor(lp, FileTelemetryDiag.StartStamp(start))));
            Check("R5 abnormal (" + ev[0] + " " + ev[1] + ") ends with TEL_RUN_END result=abnormal", LastLine(text).Contains(" TEL_RUN_END result=abnormal first=") && !ObservationLog.IsCleanRun(ObservationLog.LogKind.LegacyTelemetry, text));
        }

        FileTelemetryDiag disc = new FileTelemetryDiag(81200, start, r5);
        disc.Event("TEL_INIT", "ver=0.4");
        disc.Event("TEL_DP", "event=endpoint-adopted port=1");
        disc.Event("TEL_DP", "event=disconnected reason=app-directory-missing");
        disc.RunEnd();
        Check("R5 a disconnect after the endpoint was adopted is abnormal", LastLine(Slurp(Path.Combine(r5, FileTelemetryDiag.NameFor(81200, FileTelemetryDiag.StartStamp(start))))).EndsWith("TEL_RUN_END result=abnormal first=TEL_DP:disconnected-after-adopted", StringComparison.Ordinal));
        string legacyDefault = FileTelemetryDiag.DefaultPath();
        Check("R5 the production folder is <profile>\\Downloads\\TScoring-Logs", legacyDefault != null && Path.GetDirectoryName(legacyDefault).EndsWith("\\Downloads\\TScoring-Logs", StringComparison.Ordinal));

        // ---- optional: how the judgement classifies real logs (read only; information, never a check) ---------------------------------------------------------
        for (int i = 2; i + 1 < args.Length; i += 2)
        {
            if (args[i] == "--samples")
            {
                Samples(args[i + 1], Path.Combine(root, "samples"));
            }
        }

        Console.WriteLine("PASS=" + passes + " FAIL=" + failures);
        return failures == 0 ? 0 : 1;
    }

    private static void Samples(string folder, string scratch)
    {
        Directory.CreateDirectory(scratch);
        int n = 0;
        foreach (string file in Directory.GetFiles(folder, "TSScoring-*.log"))
        {
            string name = Path.GetFileName(file);
            string[] lines = Slurp(file).Replace("\r", string.Empty).Split('\n');
            string reason = null;
            if (name.StartsWith("TSScoring-Phase-C1-Observation-P", StringComparison.Ordinal))
            {
                foreach (string line in lines)
                {
                    if (line.Length == 0 || line[0] == '#') { continue; }
                    int th = line.IndexOf(" th=", StringComparison.Ordinal);
                    int s = th < 0 ? -1 : line.IndexOf(' ', th + 4);
                    if (s < 0) { reason = reason ?? "unparsed"; continue; }
                    int e = line.IndexOf(' ', s + 1);
                    string evt = e < 0 ? line.Substring(s + 1) : line.Substring(s + 1, e - s - 1);
                    string r = ObservationLog.AbnormalReason(evt, e < 0 ? string.Empty : line.Substring(e + 1));
                    if (r != null && reason == null) { reason = r; }
                }
            }
            else if (name.StartsWith("TSScoring-CurrentTelemetry-P", StringComparison.Ordinal))
            {
                CurrentTelemetryLogFile c = new CurrentTelemetryLogFile(900000 + n++, scratch);
                foreach (string line in lines)
                {
                    int at = line.IndexOf(" event=", StringComparison.Ordinal);
                    if (at >= 0) { c.Write(line.Substring(at + 1)); }
                }

                reason = c.FirstAbnormal;
            }
            else if (name.StartsWith("TSScoring-LegacyTelemetry-P", StringComparison.Ordinal))
            {
                int lp = 900000 + n++;
                FileTelemetryDiag d = new FileTelemetryDiag(lp, DateTime.UtcNow, scratch);
                foreach (string line in lines)
                {
                    int at = line.IndexOf(" I=", StringComparison.Ordinal);
                    int s = at < 0 ? -1 : line.IndexOf(' ', at + 3);
                    if (s < 0) { continue; }
                    string rest = line.Substring(s + 1);
                    int sp = rest.IndexOf(' ');
                    d.Event(sp < 0 ? rest : rest.Substring(0, sp), sp < 0 ? string.Empty : rest.Substring(sp + 1));
                }

                d.RunEnd();
                string[] out1 = Slurp(Path.Combine(scratch, FileTelemetryDiag.NameFor(lp, FileTelemetryDiag.StartStamp(DateTime.UtcNow)))).Replace("\r", string.Empty).Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
                string last = out1.Length == 0 ? string.Empty : out1[out1.Length - 1];
                reason = last.EndsWith("result=clean", StringComparison.Ordinal) ? null : last.Substring(last.IndexOf("TEL_RUN_END", StringComparison.Ordinal));
            }

            Console.WriteLine("SAMPLE " + name + " -> " + (reason == null ? "clean" : "abnormal " + reason));
        }
    }
}
