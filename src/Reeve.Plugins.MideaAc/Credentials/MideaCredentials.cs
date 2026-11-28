namespace Reeve.Plugins.MideaAc.Credentials;

internal enum MideaCredentialOrigin
{
    Manual,

    Stored,

    Cloud,
}

internal sealed record MideaCredentials
{
    public required ulong DeviceId { get; init; }

    public required string Token { get; init; }

    public required string Key { get; init; }

    public required MideaCredentialOrigin Origin { get; init; }

    public bool IsManual => Origin == MideaCredentialOrigin.Manual;

    public override string ToString() =>
        $"MideaCredentials {{ DeviceId = {DeviceId}, Token = (set, redacted), Key = (set, redacted), Origin = {Origin} }}";
}
