using Microsoft.UI.Dispatching;

namespace Yomori.ViewModels;

internal sealed partial class HostSession
{
    internal HostSession(Guid workspaceId, DispatcherQueue dispatcher)
        : this(workspaceId, action => dispatcher.TryEnqueue(() => action()), id => new WindowsEndpoint(id))
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
    }
}
