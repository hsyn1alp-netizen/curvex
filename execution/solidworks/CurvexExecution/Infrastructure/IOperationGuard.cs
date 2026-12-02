// Curvex — modified from SolidPilot (c) Çağatay Bakan, AGPL-3.0. See NOTICE.md.
using CurvexExecution.Models;

namespace CurvexExecution.Infrastructure
{
    public interface IOperationGuard
    {
        bool IsDuplicate(string operationId);
        ExecutionResponse GetDuplicate(string operationId);
        bool IsStateVersionValid(int incomingStateVersion);
        void RegisterCompleted(string operationId, ExecutionResponse response);
        int GetCurrentStateVersion();
    }
}
