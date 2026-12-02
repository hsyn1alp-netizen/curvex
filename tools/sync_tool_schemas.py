"""Add/refresh tool-schemas.json entries from the MCP adapter (server.py) so the contract never drifts.
Existing entries keep their hand-written prose; new tools and new params get a generated line."""
import asyncio, json, os, sys, collections
ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(ROOT, "adapters", "claude"))
import server  # noqa
path = os.path.join(ROOT, "execution", "solidworks", "contracts", "tool-schemas.json")
raw = open(path, encoding="utf-8").read()
data = json.loads(raw, object_pairs_hook=collections.OrderedDict)
def describe(prop, req):
    t = prop.get("type") or ("one of " + ", ".join(map(str, prop["enum"])) if "enum" in prop else "any")
    if "enum" in prop: t = "string — one of " + ", ".join(map(str, prop["enum"]))
    if not req and "default" in prop: t += f" — default {json.dumps(prop['default'], ensure_ascii=False)}"
    return t + (" — required" if req else "")
tools = asyncio.run(server.mcp.list_tools())
added = []
for t in tools:
    sch = t.input_schema or {}
    props, req = sch.get("properties", {}), set(sch.get("required", []))
    entry = data.get(t.name)
    if entry is None:
        entry = data[t.name] = collections.OrderedDict(
            description="Curvex. " + (t.description or "").strip().split("\n")[0],
            input={"params": collections.OrderedDict()})
        added.append(t.name)
    params = entry.setdefault("input", {}).setdefault("params", collections.OrderedDict())
    for k, v in props.items():
        if k not in params: params[k] = describe(v, k in req)
    for k in list(params):
        if k not in props: del params[k]
open(path, "w", encoding="utf-8").write(json.dumps(data, indent=2, ensure_ascii=False) + "\n")
print("added:", added, "| total tools:", len(tools))
