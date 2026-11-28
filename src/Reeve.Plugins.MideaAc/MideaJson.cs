using System.Text.Json.Serialization;
using Reeve.Plugins.MideaAc.Credentials;

namespace Reeve.Plugins.MideaAc;

[JsonSerializable(typeof(MideaCredentialStore.StoredCredentials))]
internal sealed partial class MideaStorageJson : JsonSerializerContext;
