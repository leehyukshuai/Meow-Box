using System.IO.Pipes;
using System.Security.Principal;
using MeowBox.Core.Services;

namespace MeowBox.Controller.Services;

internal static class ControllerPipeSecurityFactory
{
    public static PipeSecurity Create(SecurityIdentifier? controllerUserSid = null)
    {
        return IpcPipeSecurity.CreateControllerPipeSecurity(controllerUserSid);
    }
}
