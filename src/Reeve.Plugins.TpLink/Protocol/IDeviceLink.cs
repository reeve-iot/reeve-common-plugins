using System.Text.Json.Nodes;

namespace Reeve.Plugins.TpLink.Protocol;

internal interface IDeviceLink
{
    Task<JsonObject> AskAsync(JsonObject message, bool maySignIn, CancellationToken cancellationToken);
}
