# Curvex — modified from SolidPilot (c) Çağatay Bakan, AGPL-3.0. See NOTICE.md.
"""curvex_compiler — deterministic SURFACE Feature Graph IR compiler for Curvex.

An independent package derived from SolidPilot's pycompiler (renamed so an installed original
`pycompiler` can never shadow it). Same architecture and rules:
  - Deterministic. NO LLM, NO MCP, NO COM.
  - Reaches the execution layer ONLY through an injected ExecutionPort (plain REST behind it).
  - validate -> (per node) lower -> execute, threading state_version; stop at the first failure,
    never roll back, report how far it got.

The vocabulary is the Curvex surface set (cad-planner/contracts/feature-graph.schema.json,
version curvex-1.0): reference planes, 2D/3D sketches, curves, surface creation and modification,
and in-graph verification nodes (topology expectation, boundary continuity).
"""

from .compiler import compile_and_run, CompileResult  # noqa: F401
from .ir_schema import validate, IR_VERSION, NODE_TYPES  # noqa: F401
