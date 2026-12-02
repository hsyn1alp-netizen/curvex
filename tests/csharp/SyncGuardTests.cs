// Curvex (c) 2026, derived from SolidPilot (c) Çağatay Bakan — AGPL-3.0-only.
// Curvex — SyncGuard contract test (no SolidWorks needed).
// Build: csc /r:CurvexExecution.exe /r:Newtonsoft.Json.dll SyncGuardTests.cs   (see tests/run_tests.py)
// Needs a fake "original SolidPilot" answering GET http://localhost:5000/api/tool/state with
// {"stateVersion": N}, where N is read from the file passed as args[0] (tests/fake_original.py).
using System;
using System.IO;
using CurvexExecution.Infrastructure;
using CurvexExecution.Models;

static class SyncGuardTests
{
    static int failures = 0;
    static void Check(bool cond, string name)
    {
        Console.WriteLine((cond ? "PASS " : "FAIL ") + name);
        if (!cond) failures++;
    }

    static ToolRequest Req(string tool) { return new ToolRequest { OperationId = Guid.NewGuid().ToString(), Tool = tool, StateVersion = 0 }; }
    static ExecutionResponse Ok(ToolRequest r) { return new ExecutionResponse { OperationId = r.OperationId, Status = "COMPLETED", Verified = true, StateVersion = 1 }; }

    static int Main(string[] args)
    {
        string svFile = args[0];
        Action<int> setOriginal = n => File.WriteAllText(svFile, n.ToString());
        var g = SyncGuard.Instance;
        string fp = "Part1|f10|s0|h1|F3";
        SyncGuard.Ticket t;

        setOriginal(7);
        // 1. clean write: no contention
        var r1 = Req("create_surface");
        Check(g.Before(r1, () => fp, 0, out t) == null, "clean write passes Before");
        var after1 = g.After(r1, Ok(r1), () => fp, t);
        Check(after1.Status == "COMPLETED", "clean write passes After unchanged");

        // 2. external modification between our ops -> CONTENDED before_write, nothing executed
        var r2 = Req("trim_surface");
        var pre2 = g.Before(r2, () => "Part1|f11|s0|h2|F5", 0, out t);
        Check(pre2 != null && pre2.Error.Code == "CONTENDED" && pre2.Error.Message.Contains("before_write") && pre2.Error.Message.Contains("write_applied=no"),
              "fingerprint mismatch -> CONTENDED before_write write_applied=no");

        // 3. latch: every further write refused with VERIFICATION_REQUIRED
        var r3 = Req("knit_surface");
        var pre3 = g.Before(r3, () => "Part1|f11|s0|h2|F5", 0, out t);
        Check(pre3 != null && pre3.Error.Code == "VERIFICATION_REQUIRED", "latched -> VERIFICATION_REQUIRED");
        Check(SyncGuard.IsReadOnly(Req("analyze_surface")) && SyncGuard.ClearsLatch(Req("verify_state")), "verify_state clears; analyze_surface is read-only");

        // 4. acknowledge (verify_state / analyze_surface bodies) -> writes allowed again
        g.Acknowledge("Part1|f11|s0|h2|F5");
        var r4 = Req("extend_surface");
        Check(g.Before(r4, () => "Part1|f11|s0|h2|F5", 0, out t) == null, "after acknowledge, Before passes");

        // 5. original SolidPilot writes DURING our write -> CONTENDED after_write write_applied=yes
        setOriginal(8);
        var after4 = g.After(r4, Ok(r4), () => "Part1|f12|s0|h2|F6", t);
        Check(after4.Status == "FAILED" && after4.Error.Code == "CONTENDED" && after4.Error.Message.Contains("after_write")
              && after4.Error.Message.Contains("write_applied=yes"), "original state_version moved -> CONTENDED after_write write_applied=yes");
        Check(after4.StateVersion == 1, "after_write keeps the real (incremented) state_version");

        // 6. failed write during contention -> write_applied=unknown
        g.Acknowledge("Part1|f12|s0|h2|F6");
        var r6 = Req("fill_surface");
        Check(g.Before(r6, () => "Part1|f12|s0|h2|F6", 0, out t) == null, "Before passes again");
        setOriginal(9);
        var failed = new ExecutionResponse { OperationId = r6.OperationId, Status = "FAILED", StateVersion = 1, Error = new ExecutionError { Code = "FEATURE_NOT_CREATED", Message = "x" } };
        var after6 = g.After(r6, failed, () => "Part1|f12|s0|h2|F6", t);
        Check(after6.Error.Code == "CONTENDED" && after6.Error.Message.Contains("write_applied=unknown"), "failed write under contention -> write_applied=unknown");

        // 7. context tools allowed while latched; original not running -> no contention
        var r7 = Req("open_document");
        Check(g.Before(r7, () => "Other|f3|s1|h0|F6", 0, out t) == null, "open_document allowed while latched");
        File.Delete(svFile);   // fake original answers 503 -> probe null -> no contention
        var after7 = g.After(r7, Ok(r7), () => "Other|f3|s1|h0|F6", t);
        Check(after7.Status == "COMPLETED", "original not reachable -> no false contention");

        Console.WriteLine(failures == 0 ? "ALL SYNCGUARD TESTS PASSED" : failures + " SYNCGUARD TEST(S) FAILED");
        return failures == 0 ? 0 : 1;
    }
}
