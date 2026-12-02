"""Log folder + retention (on purpose, Owner decision 2026-12-02): the logs go to <user profile>\\Downloads\\TScoring-Logs and only abnormal runs keep their logs.

Older byte-identity guards (LC-2 season-2 files, LC-5 shutdown set) compare ObservationLog.cs / HandshakeSession.cs with a base commit and allow only named
differences. This helper undoes EXACTLY the log-retention edits (and nothing else), so everything else in those files is still held byte for byte; it is applied
before pid_s3_undo. tests/test_log_folder_retention.py proves that the undo of the current files gives back their text at the commit before the change.
"""

_RETENTION_MARK = "\n\n        // ---- Log retention (Owner decision 2026-12-02) ----"
_CLASS_END = "\n    }\n}\n"

_OBS = (
    # (new text, old text)
    ("// by a successful write is not visible in the log.\n"
     "//\n"
     "// Log folder and retention (Owner decision 2026-12-02): the per-PID file lives in <user profile>\\Downloads\\TScoring-Logs (created when missing), not in the\n"
     "// Downloads root, and only the logs of runs where something abnormal happened are kept. Each DLL judges every line it writes or drops (AbnormalReason) and, at\n"
     "// its normal end (Caller / Bridge Dispose), writes RUN_END result=clean only when none of its own lines was abnormal (else RUN_END result=abnormal first=<reason>).\n"
     "// A crashed or hung run never writes RUN_END, so its log is kept. The Caller (the first TScoring component of a BVE start) deletes, once per process on its\n"
     "// monitor thread, the CLEAN logs of BVE processes that are no longer alive (CleanUpFinishedRuns, Caller build only).\n",
     "// by a successful write is not visible in the log.\n"),
    ('        internal const string LogFolderName = "TScoring-Logs";          // Owner 2026-12-02: <user profile>\\Downloads\\TScoring-Logs\n'
     '        internal const string RunEndEvent = "RUN_END";\n'
     '        internal const string CleanResult = "result=clean";\n', ""),
    ("        private static string firstAbnormal;   // the first abnormal line this DLL wrote or dropped in this process (null = none so far)\n", ""),
    ("\n"
     "                string folder = ProductionFolder();\n"
     "                return folder == null ? null : Path.Combine(folder, FileNamePrefix + processId + FileNameSuffix);\n"
     "            }\n"
     "            catch\n"
     "            {\n"
     "                return null;\n"
     "            }\n"
     "        }\n"
     "\n"
     "        /// <summary>&lt;user profile&gt;\\Downloads\\TScoring-Logs (the folder comes from the OS at run time). Pure: creates nothing. null when there is no profile.</summary>\n"
     "        internal static string ProductionFolder()\n"
     "        {\n"
     "            try\n"
     "            {\n"
     "                string profile", "\n                string profile"),
    ("return Path.Combine(Path.Combine(profile, FolderName), LogFolderName);", "return Path.Combine(Path.Combine(profile, FolderName), FileNamePrefix + processId + FileNameSuffix);"),
    ("                firstAbnormal = null;\n"
     "#if CALLER_DLL\n"
     "                cleanupStarted = 0;\n"
     "#endif\n", ""),
    ("                NoteAbnormal(evt, detail);   // judged before the write: a line that is dropped below still counts\n", ""),
    ("                    try { Directory.CreateDirectory(Path.GetDirectoryName(path)); } catch { }   // Owner 2026-12-02: the log folder is created when it is missing\n", ""),
    ("                    NoteAbnormal(\"LOG_CAP_REACHED\", null);   // the run can not be judged any more (and no RUN_END can follow): kept\n", ""),
)

_CALLER = (
    ("                ObservationLog.CleanUpFinishedRuns();   // Owner 2026-12-02: once per BVE process, on this thread (never the UI thread): the clean logs of finished runs go\n", ""),
)


def _undo(text, pairs):
    for new, old in pairs:
        text = text.replace(new, old)
    return text


def undo_observation_log(text):
    """ObservationLog.cs (LF) without the log-retention edits: the small edits by exact pairs, the retention section (from its marker to the end of the class) cut."""
    text = text.replace("\r\n", "\n")
    at = text.find(_RETENTION_MARK)
    if at >= 0 and text.endswith(_CLASS_END):
        text = text[:at] + _CLASS_END
    return _undo(text, _OBS)


def undo_caller_session(text):
    """HandshakeSession.cs (LF) without the one cleanup call after MONITOR_LOOP_BEGIN."""
    return _undo(text.replace("\r\n", "\n"), _CALLER)
