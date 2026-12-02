# Curvex (c) 2026, derived from SolidPilot (c) Çağatay Bakan — AGPL-3.0-only.
# Curvex — offline test runner (everything that does not need SOLIDWORKS).
#   python tests/run_tests.py [--csc-cmd "mono /path/csc.exe"] [--mono mono] [--net48-ref DIR] [--bin DIR]
#                              [--swconst-stub DLL] [--pwsh pwsh] [--skip-smoke]
# Each stage prints PASS / FAIL / SKIP; exit code 1 when any stage FAILS.
import argparse
import os
import shlex
import subprocess
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ENV = dict(os.environ, PYTHONDONTWRITEBYTECODE="1")
results = []


def run(name, cmd, cwd=ROOT, ok_text=None):
    try:
        p = subprocess.run(cmd, cwd=cwd, env=ENV, capture_output=True, text=True, timeout=900)
    except FileNotFoundError as ex:
        results.append((name, "SKIP")); print(f"SKIP {name}: {ex}"); return None
    out = (p.stdout or "") + (p.stderr or "")
    ok = p.returncode == 0 and (ok_text is None or ok_text in out)
    results.append((name, "PASS" if ok else "FAIL"))
    tail = [l for l in out.strip().splitlines() if l.strip()][-3:]
    print(("PASS " if ok else "FAIL ") + name + ("" if ok else "\n    " + "\n    ".join(out.strip().splitlines()[-25:])))
    if ok and tail:
        print("     " + tail[-1][:160])
    return out


def has_pytest():
    return subprocess.run([sys.executable, "-c", "import pytest"], capture_output=True).returncode == 0


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--csc-cmd", default="")
    ap.add_argument("--mono", default="")
    ap.add_argument("--net48-ref", default="")
    ap.add_argument("--bin", default="", help="dir with the bundled NuGet + sldworks interop DLLs")
    ap.add_argument("--swconst-stub", default="")
    ap.add_argument("--pwsh", default="")
    ap.add_argument("--skip-smoke", action="store_true")
    a = ap.parse_args()
    py = sys.executable
    pt = [py, "-m", "pytest", "-q", "-p", "no:cacheprovider"] if has_pytest() else None

    # 1. adapter: contract (tools <-> tool-schemas.json, resources <-> recipe) + HTTP client
    run("adapter contract (43 tools, resources)", [py, "tests/test_schema_contract.py"], cwd=os.path.join(ROOT, "adapters", "claude"), ok_text="OK -")
    if pt:
        run("adapter test suite (pytest)", pt + ["tests"], cwd=os.path.join(ROOT, "adapters", "claude"))
    # 2. compiler
    run("curvex_compiler unit + schema contract", [py, "-m", "unittest", "discover", "-s", "curvex_compiler/tests", "-t", "."],
        cwd=os.path.join(ROOT, "compiler", "solidworks"))
    # 3. swconst literal table in sync with SwLit.cs
    run("swconst-literals.json in sync", [py, "tools/gen_swconst_literals.py", "--check"])
    # 4. PowerShell scripts parse
    if a.pwsh:
        files = ["build.ps1", "install.ps1", "verify-installation.ps1", "uninstall.ps1", "tools/curvex-common.ps1", "tools/check-swconst.ps1"]
        script = ";".join("$e=$null;[void][System.Management.Automation.Language.Parser]::ParseFile('%s',[ref]$null,[ref]$e);if($e.Count){'ERR %s';$e|%%{$_.Message};$bad=1}" % (os.path.join(ROOT, f), f) for f in files)
        script += ";if($bad){exit 1}else{'all PowerShell scripts parse'}"
        run("PowerShell scripts parse", [a.pwsh, "-NoLogo", "-NoProfile", "-Command", script])
    else:
        results.append(("PowerShell scripts parse", "SKIP")); print("SKIP PowerShell parse (--pwsh not given)")
    # 5. C# compile + SyncGuard contract
    if a.csc_cmd and a.net48_ref and a.bin and a.swconst_stub:
        proj = os.path.join(ROOT, "execution", "solidworks", "CurvexExecution")
        srcs = [os.path.join(dp, f) for dp, _, fs in os.walk(proj) for f in fs if f.endswith(".cs") and "/bin/" not in dp and "/obj/" not in dp]
        out_dir = os.path.join("/tmp", "curvex_test_build"); os.makedirs(out_dir, exist_ok=True)
        refs = ["mscorlib.dll", "System.dll", "System.Core.dll", "System.Xml.dll", "System.Configuration.dll", "System.Net.Http.dll",
                "Microsoft.CSharp.dll", "System.Runtime.Serialization.dll", "Facades/System.Runtime.dll", "Facades/netstandard.dll"]
        bins = ["Microsoft.Owin.dll", "Microsoft.Owin.Hosting.dll", "Microsoft.Owin.Host.HttpListener.dll", "Owin.dll", "Newtonsoft.Json.dll",
                "System.Net.Http.Formatting.dll", "System.Web.Http.dll", "System.Web.Http.Owin.dll", "SolidWorks.Interop.sldworks.dll"]
        exe = os.path.join(out_dir, "CurvexExecution.exe")
        cmd = shlex.split(a.csc_cmd) + ["-nologo", "-noconfig", "-nostdlib", "-target:exe", "-langversion:7.3", "-nowarn:1701,1702", "-out:" + exe] + \
              ["-r:" + os.path.join(a.net48_ref, r) for r in refs] + ["-r:" + os.path.join(a.bin, b) for b in bins] + ["-r:" + a.swconst_stub] + srcs
        out = run("C# execution server compiles (Roslyn, .NET 4.8 refs, SW2026 interop)", cmd)
        if out is not None and os.path.exists(exe):
            import shutil
            for b in bins: shutil.copy(os.path.join(a.bin, b), out_dir)
            shutil.copy(a.swconst_stub, out_dir)
            t = os.path.join(out_dir, "SyncGuardTests.exe")
            run("SyncGuard test compiles", shlex.split(a.csc_cmd) + ["-nologo", "-out:" + t, "-r:" + exe, "-r:" + os.path.join(out_dir, "Newtonsoft.Json.dll"),
                                                                     os.path.join(ROOT, "tests", "csharp", "SyncGuardTests.cs")])
            svf = os.path.join(out_dir, "origsv")
            open(svf, "w").write("7")
            fake = subprocess.Popen([py, os.path.join(ROOT, "tests", "fake_original.py"), svf, "5000"])
            try:
                import time; time.sleep(1)
                run("SyncGuard contract (CONTENDED / VERIFICATION_REQUIRED)", ([a.mono] if a.mono else []) + [t, svf], cwd=out_dir, ok_text="ALL SYNCGUARD TESTS PASSED")
            finally:
                fake.terminate()
    else:
        results.append(("C# compile + SyncGuard", "SKIP")); print("SKIP C# compile (pass --csc-cmd --net48-ref --bin --swconst-stub); on Windows use build.ps1")
    # 6. MCP stdio smoke (needs a reachable execution server, SOLIDWORKS optional)
    if not a.skip_smoke:
        run("MCP stdio smoke (handshake, 43 tools, REST round trip)", [py, "tests/smoke_mcp_stdio.py"], ok_text="SMOKE OK")
    print("\nSUMMARY: " + ", ".join(f"{n}={s}" for n, s in results))
    sys.exit(1 if any(s == "FAIL" for _, s in results) else 0)


if __name__ == "__main__":
    main()
