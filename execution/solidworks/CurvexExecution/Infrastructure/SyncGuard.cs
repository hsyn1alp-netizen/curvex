// Curvex — modified from SolidPilot (c) Çağatay Bakan, AGPL-3.0. See NOTICE.md.
//
// SyncGuard — layered protection for running SolidPilot (port 5000) and Curvex (port 5001)
// against the SAME SolidWorks session. This is DETECTION + SERIALISATION, NOT absolute mutual exclusion:
// the original SolidPilot is deliberately left untouched, so it does not take the lock below and cannot
// be blocked by it. What Curvex guarantees:
//
//   1. Named mutex (Local\SolidPilot.SolidWorks.DocumentWrite): two Curvex servers never write at once.
//   2. Read-only probe of the original's GET /api/tool/state before and after every Curvex write.
//      The original bumps its state_version on every successful CAD write, so a change across our write
//      window means both servers modified SolidWorks concurrently.
//   3. Document fingerprint (title/path, feature count, last feature, solid/sheet body counts, face count)
//      remembered after every Curvex operation. A mismatch before the next write means the document
//      was changed outside Curvex (the original MCP, a macro, or the user in the UI).
//   4. On any of these: return FAILED with code CONTENDED (phase before_write|after_write,
//      write_applied no|yes|unknown) and set a VERIFICATION_REQUIRED latch. Every further write is refused
//      until verify_state or analyze_surface(mode='bodies'|'validate') re-reads the document.
//   5. No blind retries anywhere: the adapter only retries ConnectError and INVALID_STATE_VERSION.
using System;
using System.Collections.Generic;
using System.Configuration;
using System.IO;
using System.Net;
using System.Threading;
using Newtonsoft.Json.Linq;
using CurvexExecution.Models;

namespace CurvexExecution.Infrastructure
{
    public sealed class SyncGuard
    {
        public static readonly SyncGuard Instance = new SyncGuard();
        public const string MutexName = @"Local\SolidPilot.SolidWorks.DocumentWrite";

        private static readonly HashSet<string> ReadOnlyTools = new HashSet<string>
        {
            "verify_state", "analyze_model", "analyze_surface", "get_selection"
        };

        // Tools that open/switch/close documents: allowed while latched (they establish a new context);
        // they do NOT clear the latch.
        private static readonly HashSet<string> ContextTools = new HashSet<string>
        {
            "open_new_part", "open_document", "activate_document", "close_document"
        };

        private readonly Mutex _mutex;
        private readonly string _originalStateUrl;
        private readonly int _mutexTimeoutMs;
        private readonly object _lock = new object();
        private string _lastFingerprint;
        private bool _verificationRequired;
        private string _latchReason;

        private SyncGuard()
        {
            _mutex = new Mutex(false, MutexName);
            _originalStateUrl = Setting("OriginalSolidPilotStateUrl", "http://localhost:5000/api/tool/state");
            int t;
            _mutexTimeoutMs = int.TryParse(Setting("SyncMutexTimeoutMs", "3000"), out t) ? t : 3000;
        }

        private static string Setting(string key, string def)
        {
            try { var v = ConfigurationManager.AppSettings[key]; return string.IsNullOrWhiteSpace(v) ? def : v.Trim(); }
            catch { return def; }
        }

        public static bool IsReadOnly(ToolRequest r) { return r != null && ReadOnlyTools.Contains(r.Tool ?? ""); }

        public static bool ClearsLatch(ToolRequest r)
        {
            if (r == null) return false;
            if (r.Tool == "verify_state") return true;
            if (r.Tool != "analyze_surface") return false;
            string mode = ((r.Params as JObject)?.Value<string>("mode") ?? "bodies").ToLowerInvariant();
            return mode == "bodies" || mode == "validate";
        }

        public JObject Status()
        {
            lock (_lock)
                return new JObject
                {
                    ["verification_required"] = _verificationRequired,
                    ["latch_reason"] = _latchReason,
                    ["last_fingerprint"] = _lastFingerprint,
                    ["original_state_url"] = _originalStateUrl,
                    ["mutex"] = MutexName
                };
        }

        // Called after a successful read-only latch-clearing tool.
        public void Acknowledge(string fingerprint)
        {
            lock (_lock)
            {
                _lastFingerprint = fingerprint;
                if (_verificationRequired) ExecLog.Write("sync: VERIFICATION_REQUIRED cleared by state re-read");
                _verificationRequired = false;
                _latchReason = null;
            }
        }

        public void Remember(string fingerprint) { lock (_lock) _lastFingerprint = fingerprint; }

        public sealed class Ticket
        {
            public bool LockTaken;
            public int? OriginalSvBefore;
        }

        // Returns a FAILED response to send instead of executing, or null to proceed (ticket filled).
        public ExecutionResponse Before(ToolRequest req, Func<string> fingerprint, int stateVersion, out Ticket ticket)
        {
            ticket = new Ticket();
            lock (_lock)
            {
                if (_verificationRequired && !ContextTools.Contains(req.Tool))
                    return Fail(req, stateVersion, "VERIFICATION_REQUIRED",
                        $"A previous contention/external change was detected ({_latchReason}). Re-read the document with verify_state or analyze_surface(mode='bodies') before writing again. Nothing was executed.",
                        null);
            }

            try { ticket.LockTaken = _mutex.WaitOne(_mutexTimeoutMs); }
            catch (AbandonedMutexException) { ticket.LockTaken = true; }
            if (!ticket.LockTaken)
                return Fail(req, stateVersion, "CONTENDED",
                    $"phase=before_write write_applied=no — another Curvex server holds {MutexName} for longer than {_mutexTimeoutMs} ms. Nothing was executed.",
                    new JObject { ["phase"] = "before_write", ["write_applied"] = "no", ["source"] = "mutex" });

            ticket.OriginalSvBefore = ProbeOriginal();
            string fp = SafeFp(fingerprint);
            lock (_lock)
            {
                if (_lastFingerprint != null && fp != null && fp != _lastFingerprint && !ContextTools.Contains(req.Tool))
                {
                    _verificationRequired = true;
                    _latchReason = "document changed outside Curvex since its last operation";
                    var resp = Fail(req, stateVersion, "CONTENDED",
                        "phase=before_write write_applied=no — the active document changed outside Curvex since its last operation " +
                        "(original SolidPilot, a macro or a manual edit). Nothing was executed; re-read with verify_state / analyze_surface(mode='bodies').",
                        new JObject { ["phase"] = "before_write", ["write_applied"] = "no", ["source"] = "fingerprint", ["expected"] = _lastFingerprint, ["actual"] = fp });
                    Release(ticket);
                    ExecLog.Write($"sync: CONTENDED before_write fingerprint expected={_lastFingerprint} actual={fp}");
                    return resp;
                }
            }
            return null;
        }

        public ExecutionResponse After(ToolRequest req, ExecutionResponse resp, Func<string> fingerprint, Ticket ticket)
        {
            try
            {
                int? svAfter = ProbeOriginal();
                string fp = SafeFp(fingerprint);
                lock (_lock) _lastFingerprint = fp;
                bool contended = ticket.OriginalSvBefore.HasValue && svAfter.HasValue && svAfter.Value != ticket.OriginalSvBefore.Value;
                if (!contended || resp == null) return resp;

                string applied = resp.Status == "COMPLETED" ? "yes" : "unknown";
                lock (_lock)
                {
                    _verificationRequired = true;
                    _latchReason = $"original SolidPilot state_version moved {ticket.OriginalSvBefore}→{svAfter} during a Curvex write";
                }
                ExecLog.Write($"sync: CONTENDED after_write {req.Tool} applied={applied} original_sv {ticket.OriginalSvBefore}->{svAfter}");
                var c = new JObject
                {
                    ["phase"] = "after_write",
                    ["write_applied"] = applied,
                    ["source"] = "original_state_version",
                    ["original_state_version_before"] = ticket.OriginalSvBefore,
                    ["original_state_version_after"] = svAfter
                };
                return new ExecutionResponse
                {
                    OperationId = resp.OperationId,
                    Status = "FAILED",
                    Verified = false,
                    StateVersion = resp.StateVersion,
                    CadState = resp.CadState,
                    ResultGeometry = resp.ResultGeometry,
                    Contention = c,
                    Error = new ExecutionError
                    {
                        Code = "CONTENDED",
                        Message = $"phase=after_write write_applied={applied} — the original SolidPilot modified SolidWorks while this {req.Tool} ran " +
                                  $"(its state_version {ticket.OriginalSvBefore}→{svAfter}). The result cannot be trusted; re-read with verify_state / analyze_surface(mode='bodies'). Do NOT blindly retry."
                    }
                };
            }
            finally { Release(ticket); }
        }

        private void Release(Ticket t)
        {
            if (t == null || !t.LockTaken) return;
            try { _mutex.ReleaseMutex(); } catch { }
            t.LockTaken = false;
        }

        private static string SafeFp(Func<string> f)
        {
            try { return f(); } catch { return null; }
        }

        // Read-only GET of the original server's state. null = not reachable (not running) or unparseable.
        private int? ProbeOriginal()
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(_originalStateUrl);
                req.Method = "GET";
                req.Timeout = 400;
                req.ReadWriteTimeout = 400;
                req.Proxy = null;
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream()))
                {
                    var o = JObject.Parse(sr.ReadToEnd());
                    return o.Value<int?>("stateVersion");
                }
            }
            catch { return null; }
        }

        private static ExecutionResponse Fail(ToolRequest req, int sv, string code, string msg, JObject contention)
        {
            return new ExecutionResponse
            {
                OperationId = req.OperationId,
                Status = "FAILED",
                Verified = false,
                StateVersion = sv,
                Contention = contention,
                Error = new ExecutionError { Code = code, Message = msg }
            };
        }
    }
}
