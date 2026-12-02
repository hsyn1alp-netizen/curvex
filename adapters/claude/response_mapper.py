# Curvex — modified from SolidPilot (c) Çağatay Bakan, AGPL-3.0. See NOTICE.md.
"""
Maps execution/solidworks ExecutionResponse payloads to MCP tool result strings.

COMPLETED → success text with state summary
FAILED    → raises ToolError (the SDK surfaces this as isError=True WITH the message)
DUPLICATE → success text noting idempotent result
"""
import json
import os

try:  # MCP SDK v2: only ToolError's message reaches the model; any other exception is masked as
    # "Error executing tool <name>" (mcp/server/mcpserver/tools/base.py, SDK 2.3 — measured in the
    # Curvex stdio smoke test). CAD failures MUST carry their code/message to the model.
    from mcp.server.mcpserver.exceptions import ToolError as _ToolError
except Exception:  # noqa: BLE001 - older SDKs
    _ToolError = RuntimeError


# Token efficiency: a successful write echoes only what CHANGED (body/face/volume/area deltas) instead of
# two full before/after count blocks. Failures keep the full evidence. CURVEX_VERBOSE=1 restores the full
# echo (debugging). The execution layer and the IR path (_call_raw) are untouched — they get raw dicts.
_VERBOSE = os.environ.get("CURVEX_VERBOSE", "").strip() not in ("", "0", "false", "False")


def _compact(rg):
    if _VERBOSE or not isinstance(rg, dict):
        return rg
    before, after = rg.get("bodies_before"), rg.get("bodies_after")
    if not isinstance(before, dict) or not isinstance(after, dict):
        return rg
    out = {k: v for k, v in rg.items() if k not in ("bodies_before", "bodies_after", "new_features")}
    changed = {k: [before.get(k), after[k]] for k in after if before.get(k) != after[k]}
    out["changed"] = changed or "nothing measurable"
    h = rg.get("health")
    if isinstance(h, dict) and h.get("ok") and not h.get("is_warning") and not h.get("suppressed"):
        out["health"] = {"ok": True, "type": h.get("type")}
    if "new_features" in rg and rg.get("new_features") != [rg.get("feature")]:
        out["new_features"] = rg["new_features"]
    return out


def map_response(response: dict) -> str:
    """
    Convert an ExecutionResponse dict into a MCP-compatible result string.

    Raises ToolError for FAILED responses so the SDK marks the call as an error and keeps the text.
    """
    status = response.get("status")

    if status == "COMPLETED":
        state = response.get("cadState") or {}
        text = (
            f"COMPLETED | state_version={response.get('stateVersion')} | "
            f"document={state.get('activeDocument')} | "
            f"sketch={state.get('activeSketch')} | "
            f"features={state.get('features', [])}"
        )
        # In-band echo of the REAL geometry a create tool just produced (read back from SW,
        # not the input) so the host can self-verify without a separate analyze round-trip.
        # Read-only — does not affect state_version. Only present on tools that populate it.
        result_geometry = response.get("result_geometry")
        if result_geometry is not None:
            text += f" | result_geometry={json.dumps(_compact(result_geometry), ensure_ascii=False)}"
        return text

    if status == "DUPLICATE":
        return (
            f"DUPLICATE | operation already executed | "
            f"last_known_state_version={response.get('last_known_state_version')}"
        )

    if status == "FAILED":
        error = response.get("error") or {}
        text = (f"CAD operation failed | code={error.get('code')} | "
                f"message={error.get('message')}")
        # Curvex: CONTENDED carries {phase, write_applied, ...}; surface it verbatim so the model
        # knows whether the write happened. Never retried by the adapter.
        if response.get("contention") is not None:
            text += f" | contention={json.dumps(response.get('contention'))}"
        # A post-condition failure can carry the evidence (feature health, body counts).
        if error.get("code") in ("POSTCONDITION_FAILED",) and response.get("result_geometry") is not None:
            text += f" | result_geometry={json.dumps(response.get('result_geometry'))}"
        raise _ToolError(text)

    raise _ToolError(f"Unknown execution response status: {status}")
