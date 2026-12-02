// Curvex — modified from SolidPilot (c) Çağatay Bakan, AGPL-3.0. See NOTICE.md.
using System.Collections.Generic;

namespace CurvexExecution.Models
{
    public class CadState
    {
        public int StateVersion { get; set; }
        public string ActiveDocument { get; set; }
        public string DocumentType { get; set; }
        public string ActiveSketch { get; set; }
        public List<string> Features { get; set; }
        public List<string> Dimensions { get; set; }
    }
}
