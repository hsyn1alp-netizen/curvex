// Curvex — modified from SolidPilot (c) Çağatay Bakan, AGPL-3.0. See NOTICE.md.
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Web.Http;
using CurvexExecution.Infrastructure;
using CurvexExecution.Models;
using CurvexExecution.Services;

namespace CurvexExecution.Controllers
{
    [RoutePrefix("api/tool")]
    public class ToolController : ApiController
    {
        private readonly SolidWorksService _service;
        private readonly IOperationGuard _guard;

        public ToolController() : this(OperationGuard.Instance) { }

        public ToolController(IOperationGuard guard)
        {
            _guard = guard;
            _service = new SolidWorksService(guard);
        }

        // Read-only resync endpoint: returns the current authoritative state_version
        // WITHOUT a state_version check or increment. The adapter calls this to recover
        // from a desync (e.g. the execution server was restarted after a rebuild).
        [HttpGet]
        [Route("state")]
        public HttpResponseMessage GetState()
        {
            return Request.CreateResponse(HttpStatusCode.OK, new
            {
                stateVersion = _guard.GetCurrentStateVersion()
            });
        }

        // Health endpoint (P0.6). `~/` escapes the api/tool prefix → GET /health. Reports the server is
        // up, the current state_version, and whether SolidWorks COM is currently attachable (probed on the
        // STA thread — COM_ATTACH is lazy/per-request, so this is a fresh attach attempt) plus the active
        // document. Never 500s: a COM probe failure is reported as comAttached=false, not an error status.
        [HttpGet]
        [Route("~/health")]
        public HttpResponseMessage Health()
        {
            var info = new Dictionary<string, object>
            {
                ["status"] = "UP",
                ["stateVersion"] = _guard.GetCurrentStateVersion(),
                ["serverTimeUtc"] = DateTime.UtcNow.ToString("o"),
            };
            try
            {
                var com = StaExecutor.Instance.Run(() => _service.GetHealthInfo());
                foreach (var kv in com) info[kv.Key] = kv.Value;
            }
            catch (Exception ex)
            {
                info["comAttached"] = false;
                info["comError"] = ex.Message;
            }
            object attached;
            info.TryGetValue("comAttached", out attached);
            ExecLog.Write($"<- health UP comAttached={attached}");
            return Request.CreateResponse(HttpStatusCode.OK, info);
        }

        // Lifecycle bootstrap (ensure_ready). `~/` escapes the api/tool prefix → POST /ensure_ready.
        // POST because it is side-effecting: it launches SolidWorks via COM if it isn't running.
        // Distinct from /health (a read-only probe) — this one makes the environment ready. Does NOT
        // open/create a document. Runs on the STA thread (touches COM) and never 500s (a launch
        // failure is reported as comAttached=false). Not part of the state_version/idempotency
        // envelope — it's a lifecycle call, not a CAD operation.
        [HttpPost]
        [Route("~/ensure_ready")]
        public HttpResponseMessage EnsureReady()
        {
            var info = new Dictionary<string, object>
            {
                ["status"] = "UP",
                ["stateVersion"] = _guard.GetCurrentStateVersion(),
                ["serverTimeUtc"] = DateTime.UtcNow.ToString("o"),
            };
            try
            {
                var com = StaExecutor.Instance.Run(() => _service.EnsureReady());
                foreach (var kv in com) info[kv.Key] = kv.Value;
            }
            catch (Exception ex)
            {
                info["comAttached"] = false;
                info["ensureError"] = ex.Message;
            }
            object attached, launched;
            info.TryGetValue("comAttached", out attached);
            info.TryGetValue("swLaunched", out launched);
            ExecLog.Write($"<- ensure_ready UP comAttached={attached} swLaunched={launched}");
            return Request.CreateResponse(HttpStatusCode.OK, info);
        }

        [HttpPost]
        [Route("execute")]
        public HttpResponseMessage Execute([FromBody] ToolRequest request)
        {
            if (request == null || string.IsNullOrEmpty(request.OperationId) || string.IsNullOrEmpty(request.Tool))
                return Request.CreateResponse(HttpStatusCode.BadRequest,
                    new { error = "operation_id and tool are required." });

            ExecLog.Write($"-> {request.Tool} op={request.OperationId} sv={request.StateVersion}");

            ExecutionResponse response;

            try
            {
                // All COM-touching work runs on the single dedicated STA thread (P0.1) — OWIN request
                // threads are MTA, which made sheet-metal calls return null and add_edge_feature deadlock.
                response = StaExecutor.Instance.Run(() => DispatchGuarded(request));
            }
            catch (System.Exception ex)
            {
                ExecLog.Write($"<- {request.Tool} UNHANDLED {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
                return Request.CreateResponse(HttpStatusCode.InternalServerError,
                    new { error = ex.Message });
            }

            if (response == null)
            {
                ExecLog.Write($"<- {request.Tool} UNKNOWN_TOOL");
                return Request.CreateResponse(HttpStatusCode.BadRequest,
                    new { error = $"Unknown tool: {request.Tool}" });
            }

            if (response.Status == "FAILED")
                ExecLog.Write($"<- {request.Tool} FAILED {response.Error?.Code}: {response.Error?.Message}");
            else
                ExecLog.Write($"<- {request.Tool} {response.Status} sv={response.StateVersion}");

            return Request.CreateResponse(HttpStatusCode.OK, response);
        }

        // Curvex: every request passes the SyncGuard (Infrastructure/SyncGuard.cs) on the STA thread.
        // Read-only tools run unguarded; verify_state / analyze_surface(bodies|validate) clear the
        // VERIFICATION_REQUIRED latch. Write tools take the cross-process mutex, are checked against the
        // remembered document fingerprint and the original SolidPilot's state_version, and are rewritten to
        // FAILED/CONTENDED when a concurrent or external modification is detected. Duplicates bypass it.
        private ExecutionResponse DispatchGuarded(ToolRequest request)
        {
            if (_guard.IsDuplicate(request.OperationId)) return Dispatch(request);
            var sync = SyncGuard.Instance;
            if (SyncGuard.IsReadOnly(request))
            {
                var r = Dispatch(request);
                if (r != null && r.Status == "COMPLETED" && SyncGuard.ClearsLatch(request))
                    sync.Acknowledge(_service.DocumentFingerprint());
                return r;
            }
            if (!IsKnownTool(request.Tool)) return null;
            SyncGuard.Ticket ticket;
            var pre = sync.Before(request, _service.DocumentFingerprint, _guard.GetCurrentStateVersion(), out ticket);
            if (pre != null) return pre;
            ExecutionResponse resp = null;
            try { resp = Dispatch(request); }
            finally { resp = sync.After(request, resp, _service.DocumentFingerprint, ticket); }
            return resp;
        }

        private static readonly HashSet<string> _known = new HashSet<string>
        {
            "open_new_part", "open_document", "create_sketch", "add_sketch_entity", "add_sketch_entities",
            "add_dimension", "add_sketch_constraint", "save_document", "export_document", "verify_state",
            "close_document", "analyze_model", "get_selection", "edit_sketch", "add_reference_geometry",
            "modify_dimension", "edit_feature", "activate_document",
            "analyze_surface", "create_curve", "modify_spline", "create_surface", "sweep_surface",
            "loft_surface", "boundary_surface", "fill_surface", "trim_surface", "extend_surface",
            "untrim_surface", "knit_surface", "edit_face", "fillet_surface", "split_surface", "thicken_surface",
            "solid_feature", "solid_modify", "surface_to_solid", "body_ops", "reference_image", "set_appearance"
        };

        private static bool IsKnownTool(string tool) { return tool != null && _known.Contains(tool); }

        // Read-only view of the two-server synchronisation state (no COM, no state_version change).
        [HttpGet]
        [Route("sync")]
        public HttpResponseMessage GetSync()
        {
            return Request.CreateResponse(HttpStatusCode.OK, SyncGuard.Instance.Status().ToObject<Dictionary<string, object>>());
        }

        // Routes a tool request to its service method. Runs on the STA thread (see Execute).
        // Returns null for an unknown tool so the caller can emit the BadRequest response.
        private ExecutionResponse Dispatch(ToolRequest request)
        {
            switch (request.Tool)
            {
                case "open_new_part":          return _service.OpenNewPart(request);
                case "open_document":          return _service.OpenDocument(request);
                case "create_sketch":          return _service.CreateSketch(request);
                case "add_sketch_entity":      return _service.AddSketchEntity(request);
                case "add_sketch_entities":    return _service.AddSketchEntities(request);
                case "add_dimension":          return _service.AddDimension(request);
                case "add_sketch_constraint":  return _service.AddSketchConstraint(request);
                case "save_document":          return _service.SaveDocument(request);
                case "export_document":        return _service.ExportDocument(request);
                case "verify_state":           return _service.VerifyState(request);
                case "close_document":         return _service.CloseDocument(request);
                case "analyze_model":          return _service.AnalyzeModel(request);
                case "get_selection":          return _service.GetSelection(request);
                case "edit_sketch":            return _service.EditSketch(request);
                case "add_reference_geometry": return _service.AddReferenceGeometry(request);
                case "modify_dimension":       return _service.ModifyDimension(request);
                case "edit_feature":           return _service.EditFeature(request);
                case "activate_document":      return _service.ActivateDocument(request);
                // --- Curvex surface layer ---
                case "analyze_surface":        return _service.AnalyzeSurface(request);
                case "create_curve":           return _service.CreateCurve(request);
                case "modify_spline":          return _service.ModifySpline(request);
                case "create_surface":         return _service.CreateSurface(request);
                case "sweep_surface":          return _service.SweepSurface(request);
                case "loft_surface":           return _service.LoftSurface(request);
                case "boundary_surface":       return _service.BoundarySurface(request);
                case "fill_surface":           return _service.FillSurface(request);
                case "trim_surface":           return _service.TrimSurface(request);
                case "extend_surface":         return _service.ExtendSurface(request);
                case "untrim_surface":         return _service.UntrimSurface(request);
                case "knit_surface":           return _service.KnitSurface(request);
                case "edit_face":              return _service.EditFace(request);
                case "fillet_surface":         return _service.FilletSurface(request);
                case "split_surface":          return _service.SplitSurface(request);
                case "thicken_surface":        return _service.ThickenSurface(request);
                case "solid_feature":          return _service.SolidFeature(request);
                case "solid_modify":           return _service.SolidModify(request);
                case "surface_to_solid":       return _service.SurfaceToSolid(request);
                case "body_ops":               return _service.BodyOps(request);
                case "reference_image":        return _service.ReferenceImage(request);
                case "set_appearance":         return _service.SetAppearance(request);
                default:                       return null;
            }
        }
    }
}
