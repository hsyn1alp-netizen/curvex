// Curvex — modified from SolidPilot (c) Çağatay Bakan, AGPL-3.0. See NOTICE.md.
//
// SwEnum: resolves SolidWorks enum values AT RUNTIME from the installed SolidWorks.Interop.swconst.dll,
// by enum name + member name. Used for the values that could not be verified offline (fill curvature
// control, ruled surface type, untrim types, boundary type). The compile-time SwLit value is only the
// fallback when the DLL or the member cannot be found, and every resolution is logged with its source,
// so a wrong guess is visible in execution.log instead of silently producing a broken feature.
//
// On first use it also writes swconst_dump.txt (every enum and value of the installed swconst) next to
// the executable, as ground truth for diagnosing API calls.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using SolidWorks.Interop.sldworks;
using CurvexExecution.Infrastructure;

namespace CurvexExecution.Services
{
    internal static class SwEnum
    {
        private static readonly object _lock = new object();
        private static Assembly _asm;
        private static bool _tried;
        private static string _source = "not loaded";
        private static readonly Dictionary<string, int> _cache = new Dictionary<string, int>();

        public static string Source { get { return _source; } }

        public static void EnsureLoaded(ISldWorks app)
        {
            lock (_lock)
            {
                if (_tried) return;
                _tried = true;
                var candidates = new List<string>();
                try
                {
                    string exeDir = app?.GetExecutablePath();
                    if (!string.IsNullOrEmpty(exeDir))
                    {
                        candidates.Add(Path.Combine(exeDir, "api", "redist", "SolidWorks.Interop.swconst.dll"));
                        candidates.Add(Path.Combine(exeDir, "SolidWorks.Interop.swconst.dll"));
                    }
                }
                catch { }
                try
                {
                    foreach (var pr in System.Diagnostics.Process.GetProcessesByName("SLDWORKS"))
                    {
                        string d = Path.GetDirectoryName(pr.MainModule.FileName);
                        candidates.Add(Path.Combine(d, "api", "redist", "SolidWorks.Interop.swconst.dll"));
                    }
                }
                catch { }
                candidates.Add(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "SolidWorks.Interop.swconst.dll"));
                foreach (var c in candidates.Distinct())
                {
                    try
                    {
                        if (!File.Exists(c)) continue;
                        _asm = Assembly.LoadFrom(c);
                        _source = c;
                        break;
                    }
                    catch (Exception ex) { ExecLog.Write($"SwEnum: could not load {c}: {ex.Message}"); }
                }
                if (_asm == null)
                {
                    try { _asm = Assembly.Load("SolidWorks.Interop.swconst"); _source = "GAC"; } catch { }
                }
                ExecLog.Write(_asm != null ? $"SwEnum: swconst loaded from {_source} ({_asm.GetName().Version})"
                                           : "SwEnum: swconst NOT found; compile-time fallbacks will be used");
                if (_asm != null) WriteDump();
            }
        }

        private static void WriteDump()
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("# swconst " + _asm.GetName().Version + " from " + _source);
                foreach (var t in _asm.GetTypes().Where(t => t.IsEnum).OrderBy(t => t.Name))
                {
                    sb.AppendLine("ENUM " + t.Name);
                    foreach (var n in Enum.GetNames(t))
                        sb.AppendLine("  " + n + " = " + Convert.ToInt64(Enum.Parse(t, n)));
                }
                File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "swconst_dump.txt"), sb.ToString(), Encoding.UTF8);
            }
            catch (Exception ex) { ExecLog.Write("SwEnum: dump failed: " + ex.Message); }
        }

        /// <summary>
        /// Like <see cref="Get"/>, for an enum whose exact name is not known: tries every swconst enum whose
        /// name contains <paramref name="enumFragment"/> (shortest name first).
        /// </summary>
        public static int GetLike(string enumFragment, int fallback, params string[] members)
        {
            List<string> enums;
            lock (_lock)
            {
                enums = _asm == null ? new List<string>()
                    : _asm.GetTypes().Where(t => t.IsEnum && t.Name.IndexOf(enumFragment, StringComparison.OrdinalIgnoreCase) >= 0)
                          .Select(t => t.Name).OrderBy(n => n.Length).ToList();
            }
            foreach (var e in enums)
            {
                int v = Get(e, int.MinValue, members);
                if (v != int.MinValue) return v;
            }
            ExecLog.Write($"SwEnum: no enum like '{enumFragment}' with member like {string.Join("/", members)}; fallback {fallback}");
            return fallback;
        }

        /// <summary>
        /// Value of the first member (exact name, case-insensitive) found in the enum; then the first member
        /// whose name CONTAINS one of the candidate fragments. Falls back to <paramref name="fallback"/>.
        /// </summary>
        public static int Get(string enumName, int fallback, params string[] members)
        {
            string key = enumName + ":" + string.Join("|", members);
            lock (_lock)
            {
                if (_cache.TryGetValue(key, out int cached)) return cached;
                int value = fallback; string how = "FALLBACK (swconst not loaded)";
                Type t = null;
                if (_asm != null)
                {
                    t = _asm.GetType("SolidWorks.Interop.swconst." + enumName, false, true);
                    if (t == null) how = $"FALLBACK (enum {enumName} not in swconst)";
                }
                if (t != null)
                {
                    var names = Enum.GetNames(t);
                    string hit = null;
                    foreach (var m in members)
                    {
                        hit = names.FirstOrDefault(n => string.Equals(n, m, StringComparison.OrdinalIgnoreCase));
                        if (hit != null) break;
                    }
                    if (hit == null)
                        foreach (var m in members)
                        {
                            hit = names.FirstOrDefault(n => n.IndexOf(m, StringComparison.OrdinalIgnoreCase) >= 0);
                            if (hit != null) break;
                        }
                    if (hit != null) { value = Convert.ToInt32(Enum.Parse(t, hit)); how = $"swconst {enumName}.{hit}"; }
                    else how = $"FALLBACK (no member like {string.Join("/", members)} in {enumName}: {string.Join(",", names)})";
                }
                ExecLog.Write($"SwEnum: {enumName} [{string.Join("|", members)}] = {value} via {how}");
                _cache[key] = value;
                return value;
            }
        }
    }
}
