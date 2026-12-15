using System.IO.Pipes;
using System.Security.Principal;
using MeowBox.Core.Services;

namespace MeowBox.Worker.Services;

internal static class PipeSecurityFactory
{
    public static PipeSecurity Create(SecurityIdentifier? interactiveUserSid = null)
    {
        return IpcPipeSecurity.CreateWorkerPipeSecurity(interactiveUserSid);
    }
}
