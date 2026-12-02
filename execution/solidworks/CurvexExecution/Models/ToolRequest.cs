// Curvex — modified from SolidPilot (c) Çağatay Bakan, AGPL-3.0. See NOTICE.md.
namespace CurvexExecution.Models
{
    public class ToolRequest
    {
        public string OperationId { get; set; }
        public string Tool { get; set; }
        public int StateVersion { get; set; }
        public object Params { get; set; }
    }
}
