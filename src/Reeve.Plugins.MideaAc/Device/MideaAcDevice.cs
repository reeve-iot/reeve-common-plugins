using Microsoft.Extensions.Logging;
using Reeve.Plugins.MideaAc.Protocol;

namespace Reeve.Plugins.MideaAc.Device;

internal sealed class MideaAcDevice
{
    private readonly MideaConnection connection;
    private readonly ILogger logger;

    public MideaAcDevice(MideaConnection connection, ILogger logger)
    {
        this.connection = connection ?? throw new ArgumentNullException(nameof(connection));
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<MideaAcState> QueryStateAsync(CancellationToken cancellationToken)
    {
        var reply = await connection
            .RequestAsync(MideaFrameType.Query, MideaAcCommands.QueryState, MideaAcCommands.QueryStateBody.ToArray(), cancellationToken,
                MideaAcCommands.StateResponseId)
            .ConfigureAwait(false);

        return ParseState(reply);
    }

    public async Task<MideaAcCapabilities> QueryCapabilitiesAsync(CancellationToken cancellationToken)
    {
        var reply = await connection
            .RequestAsync(MideaFrameType.Query, MideaAcCommands.QueryCapabilities, MideaAcCommands.QueryCapabilitiesBody.ToArray(), cancellationToken,
                MideaAcCommands.CapabilitiesResponseId)
            .ConfigureAwait(false);

        if (reply.CommandId != MideaAcCommands.CapabilitiesResponseId)
        {
            throw new MideaProtocolException(
                $"Expected a capabilities reply (0x{MideaAcCommands.CapabilitiesResponseId:X2}), got 0x{reply.CommandId:X2}.");
        }

        if (!MideaAcCapabilities.TryParse(reply.Payload, out var capabilities, out var error))
        {
            throw new MideaProtocolException($"Capabilities reply could not be decoded: {error}");
        }

        if (capabilities!.UnknownCapabilityIds.Count > 0)
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation(
                    "The air conditioner reported {Count} capability id(s) this driver does not decode: {Ids}. " +
                    "They are ignored rather than guessed at.",
                    capabilities.UnknownCapabilityIds.Count,
                    string.Join(", ", capabilities.UnknownCapabilityIds.Select(id => $"0x{id:X4}")));
            }
        }

        return capabilities;
    }

    public async Task<MideaAcState> ApplyAsync(MideaAcSetpoint setpoint, CancellationToken cancellationToken)
    {
        var body = MideaAcCommands.BuildSetStateBody(setpoint);

        var reply = await connection
            .RequestAsync(MideaFrameType.Control, MideaAcCommands.SetState, body, cancellationToken, MideaAcCommands.StateResponseId)
            .ConfigureAwait(false);

        return ParseState(reply);
    }

    public async Task<MideaAcState> ToggleDisplayAsync(CancellationToken cancellationToken)
    {
        var reply = await connection
            .RequestAsync(MideaFrameType.Query, MideaAcCommands.QueryState, MideaAcCommands.ToggleDisplayBody.ToArray(), cancellationToken,
                MideaAcCommands.StateResponseId)
            .ConfigureAwait(false);

        return ParseState(reply);
    }

    private static MideaAcState ParseState(MideaParsedFrame reply)
    {
        if (reply.CommandId != MideaAcCommands.StateResponseId)
        {
            throw new MideaProtocolException(
                $"Expected a state reply (0x{MideaAcCommands.StateResponseId:X2}), got 0x{reply.CommandId:X2}.");
        }

        if (!MideaAcState.TryParse(reply.Payload, out var state, out var error))
        {
            throw new MideaProtocolException($"State reply could not be decoded: {error}");
        }

        return state!;
    }
}
