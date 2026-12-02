"""Log folder + retention (Owner decision 2026-12-02), static part.

Point 1: every product diagnostic log goes to <user profile>\\Downloads\\TScoring-Logs (created when missing) instead of the Downloads root.
Point 2: only the logs of abnormal runs are kept. Each writer writes a clean-end mark at its normal end only when nothing abnormal was logged; at the next BVE start the
Caller deletes the CLEAN logs of BVE processes that are no longer alive (Process.GetProcessById + start time, never a name or os.kill).

The behaviour is proved offline by TsScoringPlugin/Handshake/Tests/Test-LogRetention.ps1 (compiled harness, temp folders only). This file holds the shape: the folder of the
three writers and of the recovery tool, the call sites of the marks and of the cleanup, the Caller-only cleanup, and that tests/log_retention_undo.py undoes exactly the edits
(so the older byte-identity guards keep holding everything else). Files are only read; no process, no socket, no Downloads.
"""
import os
import re
import subprocess
import sys
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import log_retention_undo  # noqa: E402
ROOT = os.path.dirname(HERE)
HS = os.path.join(ROOT, "TsScoringPlugin", "Handshake")
OBS = os.path.join(HS, "Shared", "ObservationLog.cs")
SESSION = os.path.join(HS, "Caller", "src", "HandshakeSession.cs")
INPUT = os.path.join(HS, "Caller", "src", "TsScoringCallerInputDevice.cs")
BRIDGE_B = os.path.join(HS, "Bridge", "src", "TsScoringBridgePrototype.cs")
BRIDGE_A = os.path.join(HS, "Bridge", "Legacy", "src", "TsScoringLegacyBridge.cs")
CTEL = os.path.join(ROOT, "TsScoringPlugin", "TsScoringPlugin", "CurrentDataPlane.cs")
CLASS1 = os.path.join(ROOT, "TsScoringPlugin", "TsScoringPlugin", "Class1.cs")
LTEL = os.path.join(HS, "Telemetry", "Legacy", "src", "LegacyTelemetryExtension.cs")
TOOL = os.path.join(HS, "Tools", "Classify-Observation.ps1")
BEFORE = "9a61c1f"   # the commit the change started from


def read(path):
    with open(path, encoding="utf-8-sig") as fh:
        return fh.read().replace("\r\n", "\n")


def code(path):
    text = re.sub(r"/\*.*?\*/", " ", read(path), flags=re.S)
    return re.sub(r"//[^\n]*", "", text)


def git_show(rel):
    try:
        out = subprocess.run(["git", "-C", ROOT, "show", BEFORE + ":" + rel], capture_output=True, timeout=60)
    except (OSError, subprocess.SubprocessError):
        return None
    return out.stdout.decode("utf-8", "replace").replace("\r\n", "\n") if out.returncode == 0 else None


class A_Folder(unittest.TestCase):
    def test_A1_the_observation_log_lives_in_Downloads_TScoring_Logs(self):
        src = code(OBS)
        self.assertIn('LogFolderName = "TScoring-Logs"', src)
        self.assertRegex(src, r"Path\.Combine\(Path\.Combine\(profile, FolderName\), LogFolderName\)")
        self.assertIn("Directory.CreateDirectory(Path.GetDirectoryName(path))", src)

    def test_A2_the_current_telemetry_log_lives_in_Downloads_TScoring_Logs(self):
        src = code(CTEL)
        self.assertIn('LogFolderName = "TScoring-Logs"', src)
        self.assertIn('Path.Combine(Path.Combine(profile, "Downloads"), LogFolderName)', src)
        self.assertIn("Directory.CreateDirectory(Path.GetDirectoryName(path))", src)

    def test_A3_the_legacy_telemetry_log_lives_in_Downloads_TScoring_Logs(self):
        src = code(LTEL)
        self.assertIn('LogFolderName = "TScoring-Logs"', src)
        self.assertIn('System.IO.Path.Combine(System.IO.Path.Combine(profile, "Downloads"), LogFolderName)', src)
        self.assertIn("System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path))", src)

    def test_A4_no_product_writer_names_the_Downloads_root_any_more(self):
        for path in (OBS, CTEL, LTEL):
            src = code(path)
            self.assertNotRegex(src, r'Path\.Combine\(profile, "Downloads"\), (NameFor|"TSScoring)', path)

    def test_A5_the_recovery_tool_reads_the_new_folder_by_default(self):
        self.assertIn("(Join-Path (Join-Path ([Environment]::GetFolderPath('UserProfile')) 'Downloads') 'TScoring-Logs')", read(TOOL))


class B_Marks(unittest.TestCase):
    def test_B1_the_caller_and_both_bridges_write_RUN_END_at_the_end_of_their_Dispose(self):
        self.assertRegex(read(INPUT), r'"F11_A2_INPUT_DISPOSE_END", "inst=" \+ instNo\);\n\s*ObservationLog\.WriteRunEnd\("inst=" \+ instNo\);')
        for path in (BRIDGE_B, BRIDGE_A):
            self.assertRegex(read(path), r'Obs\("AB", "BRIDGE_DISPOSE_END", string\.Empty\);\n\s*ObservationLog\.WriteRunEnd\("inst=" \+ instNo\);[^\n]*\n\s*\}', path)

    def test_B2_the_mark_is_clean_only_without_an_abnormal_line(self):
        src = code(OBS)
        self.assertRegex(src, r"first == null \? CleanResult : \"result=abnormal first=\" \+ first")
        self.assertRegex(src, r"NoteAbnormal\(evt, detail\);\s*if \(Thread\.CurrentThread\.GetApartmentState\(\) == ApartmentState\.STA\)")
        self.assertIn('NoteAbnormal("LOG_CAP_REACHED", null);', src)

    def test_B3_the_telemetry_writers_write_their_marks_last(self):
        self.assertRegex(read(CLASS1), r"jumpEndpoint\.Dispose\(\); jumpEndpoint = null; \} \} catch \{ \}\n\s*try \{ if \(diagnostics != null\) diagnostics\.WriteRunEnd\(\); \} catch \{ \}[^\n]*\n\s*\}")
        self.assertRegex(read(LTEL), r'diag\.Event\("TEL_FINAL", [^\n]*\n\s*diag\.RunEnd\(\);[^\n]*\n\s*\}')
        self.assertIn('RunEndClean = "event=run-end result=clean"', code(CTEL))
        self.assertIn('RunEndName = "TEL_RUN_END"', code(LTEL))


class C_Cleanup(unittest.TestCase):
    def test_C1_the_cleanup_is_caller_only_and_runs_once_on_the_monitor_thread(self):
        src = read(OBS)
        start = src.index("#if CALLER_DLL\n        internal const int MaxCleanupFiles")
        self.assertIn("internal static int CleanUpFinishedRuns()", src[start:src.index("#endif", start)])
        self.assertEqual(code(OBS).count("CleanUpFinishedRuns"), 1)
        self.assertRegex(read(SESSION), r'Obs\("MONITOR_LOOP_BEGIN", [^\n]*\n\s*ObservationLog\.CleanUpFinishedRuns\(\);')
        self.assertIn("Interlocked.Exchange(ref cleanupStarted, 1) != 0", src)

    def test_C2_liveness_is_the_process_id_and_its_start_time_never_a_name(self):
        src = code(OBS)
        self.assertIn("Process.GetProcessById(processId)", src)
        self.assertIn("process.StartTime.ToUniversalTime() > lastWriteUtc", src)
        self.assertNotIn("GetProcessesByName", src)
        self.assertNotIn("Kill(", src)

    def test_C3_only_the_three_exact_log_names_are_ever_deleted(self):
        src = code(OBS)
        self.assertEqual(src.count("File.Delete("), 1)
        self.assertIn('Directory.GetFiles(folder, "TSScoring-*.log", SearchOption.TopDirectoryOnly)', src)
        self.assertRegex(src, r"if \(kind == LogKind\.None \|\| filePid == self\)")
        for prefix in ('CurrentTelemetryPrefix = "TSScoring-CurrentTelemetry-P"', 'LegacyTelemetryPrefix = "TSScoring-LegacyTelemetry-P"'):
            self.assertIn(prefix, src)

    def test_C4_an_offline_test_hook_never_reaches_the_real_folder(self):
        self.assertRegex(code(OBS), r"if \(TestPath != null \|\| TestPid != 0\)\s*\{\s*return null;")

    def test_C5_no_python_liveness_check_by_signal(self):
        for name in os.listdir(ROOT):
            if name.endswith(".py"):
                self.assertNotRegex(read(os.path.join(ROOT, name)), r"os\.kill\([^)]*,\s*0\)", name)


class D_Undo(unittest.TestCase):
    """tests/log_retention_undo.py undoes EXACTLY the log-retention edits: applied to the current files it gives back their text before the change."""

    def check(self, rel, undo):
        before = git_show(rel)
        if before is None:
            self.skipTest("git or %s is not available" % BEFORE)
        self.assertEqual(undo(read(os.path.join(ROOT, rel))), before, rel)

    def test_D1_observation_log(self):
        self.check("TsScoringPlugin/Handshake/Shared/ObservationLog.cs", log_retention_undo.undo_observation_log)

    def test_D2_caller_session(self):
        self.check("TsScoringPlugin/Handshake/Caller/src/HandshakeSession.cs", log_retention_undo.undo_caller_session)


if __name__ == "__main__":
    unittest.main()
