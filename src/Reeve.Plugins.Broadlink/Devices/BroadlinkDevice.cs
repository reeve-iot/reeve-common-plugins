using System.Globalization;
using System.Text.Json.Nodes;
using Reeve.Plugins.Broadlink.Protocol;

namespace Reeve.Plugins.Broadlink.Devices;

internal sealed class BroadlinkDevice(BroadlinkSession session, BroadlinkFamily family)
{
    private const byte Read = 1;
    private const byte Write = 2;
    private const long AbsentMeter = -1;

    private const uint RemoteUpdate = 0x01;
    private const uint RemoteSend = 0x02;
    private const uint RemoteEnterLearning = 0x03;
    private const uint RemoteCheckData = 0x04;
    private const uint RemoteSweepFrequency = 0x19;
    private const uint RemoteCheckFrequency = 0x1A;
    private const uint RemoteFindRfPacket = 0x1B;
    private const uint RemoteCancelLearning = 0x1E;
    private const uint Rm4CheckSensors = 0x24;

    public BroadlinkFamily Family => family;

    public async Task<BroadlinkReading> ReadAsync(CancellationToken cancellationToken)
    {
        switch (family)
        {
            case BroadlinkFamily.Sp2:
                return new BroadlinkReading { Channels = [await Sp2PowerAsync(cancellationToken).ConfigureAwait(false) != 0] };
            case BroadlinkFamily.Sp3:
                return new BroadlinkReading { Channels = [(await Sp2PowerAsync(cancellationToken).ConfigureAwait(false) & 1) != 0] };
            case BroadlinkFamily.Sp2s:
            {
                var on = await Sp2PowerAsync(cancellationToken).ConfigureAwait(false) != 0;
                var energy = await session.RequestAsync(BroadlinkPayloads.Sp2sGetEnergy(), cancellationToken).ConfigureAwait(false);
                return new BroadlinkReading { Channels = [on], PowerWatts = BroadlinkPayloads.Sp2sEnergy(energy) };
            }
            case BroadlinkFamily.Sp3s:
            {
                var on = await Sp2PowerAsync(cancellationToken).ConfigureAwait(false) != 0;
                var energy = await session.RequestAsync(BroadlinkPayloads.Sp3sGetEnergy(), cancellationToken).ConfigureAwait(false);
                return new BroadlinkReading { Channels = [on], PowerWatts = BroadlinkPayloads.Sp3sEnergy(energy) };
            }
            case BroadlinkFamily.Sp4:
            {
                var state = await JsonAsync(Read, "{}", cancellationToken).ConfigureAwait(false);
                return new BroadlinkReading { Channels = [Flag(state, "pwr")] };
            }
            case BroadlinkFamily.Sp4b:
            {
                var state = await JsonAsync(Read, "{}", cancellationToken).ConfigureAwait(false);
                return new BroadlinkReading
                {
                    Channels = [Flag(state, "pwr")],
                    PowerWatts = Thousandths(state, "power"),
                    Volts = Thousandths(state, "volt"),
                    Amperes = Thousandths(state, "current"),
                    EnergyKilowattHours = Thousandths(state, "totalconsum"),
                    OverloadAmperes = Thousandths(state, "overload"),
                };
            }
            case BroadlinkFamily.Bg1:
            {
                var state = await JsonAsync(Read, "{}", cancellationToken).ConfigureAwait(false);
                return new BroadlinkReading { Channels = [Flag(state, "pwr1"), Flag(state, "pwr2")] };
            }
            case BroadlinkFamily.Mp1:
                return new BroadlinkReading { Channels = await Mp1SocketsAsync(cancellationToken).ConfigureAwait(false) };
            case BroadlinkFamily.Mp1s:
            {
                var sockets = await Mp1SocketsAsync(cancellationToken).ConfigureAwait(false);
                var state = await session.RequestAsync(BroadlinkPayloads.Mp1sGetState(), cancellationToken).ConfigureAwait(false);
                return BroadlinkPayloads.Mp1sState(state, sockets);
            }
            case BroadlinkFamily.A1:
                return BroadlinkPayloads.A1Sensors(
                    await session.RequestAsync(BroadlinkPayloads.A1CheckSensors(), cancellationToken).ConfigureAwait(false));
            case BroadlinkFamily.A2:
                return BroadlinkPayloads.A2Sensors(
                    await session.RequestAsync(BroadlinkPayloads.JsonRequest(family, Read, string.Empty), cancellationToken)
                        .ConfigureAwait(false));
            case BroadlinkFamily.RmPro:
                return BroadlinkPayloads.RmProSensors(await RemoteAsync(RemoteUpdate, default, cancellationToken).ConfigureAwait(false));
            case BroadlinkFamily.Rm4Mini or BroadlinkFamily.Rm4Pro:
                return BroadlinkPayloads.Rm4Sensors(await RemoteAsync(Rm4CheckSensors, default, cancellationToken).ConfigureAwait(false));
            case BroadlinkFamily.RmMini or BroadlinkFamily.RmMiniB or BroadlinkFamily.Rm5Plus:
                await RemoteAsync(RemoteUpdate, default, cancellationToken).ConfigureAwait(false);
                return new BroadlinkReading();
            default:
                throw new NotSupportedException($"The {family} family is not supported.");
        }
    }

    public async Task SetChannelAsync(int channel, bool on, CancellationToken cancellationToken)
    {
        switch (family)
        {
            case BroadlinkFamily.Sp2 or BroadlinkFamily.Sp2s or BroadlinkFamily.Sp3s:
                await session.RequestAsync(BroadlinkPayloads.Sp2SetPower(on ? (byte)1 : (byte)0), cancellationToken).ConfigureAwait(false);
                break;
            case BroadlinkFamily.Sp3:
            {
                var nightLight = await Sp2PowerAsync(cancellationToken).ConfigureAwait(false) & 2;
                await session.RequestAsync(BroadlinkPayloads.Sp2SetPower((byte)(nightLight | (on ? 1 : 0))), cancellationToken)
                    .ConfigureAwait(false);
                break;
            }
            case BroadlinkFamily.Sp4 or BroadlinkFamily.Sp4b:
                await JsonAsync(Write, on ? "{\"pwr\":1}" : "{\"pwr\":0}", cancellationToken).ConfigureAwait(false);
                break;
            case BroadlinkFamily.Bg1:
                await JsonAsync(
                    Write,
                    string.Create(CultureInfo.InvariantCulture, $"{{\"pwr{channel}\": {(on ? 1 : 0)}}}"),
                    cancellationToken).ConfigureAwait(false);
                break;
            case BroadlinkFamily.Mp1 or BroadlinkFamily.Mp1s:
                await session.RequestAsync(BroadlinkPayloads.Mp1SetPower(channel, on), cancellationToken).ConfigureAwait(false);
                break;
            default:
                throw new NotSupportedException($"The {family} family has no sockets to switch.");
        }
    }

    public Task SendCodeAsync(ReadOnlyMemory<byte> code, CancellationToken cancellationToken) =>
        RemoteAsync(RemoteSend, code, cancellationToken);

    public Task EnterLearningAsync(CancellationToken cancellationToken) =>
        RemoteAsync(RemoteEnterLearning, default, cancellationToken);

    public Task CancelLearningAsync(CancellationToken cancellationToken) =>
        RemoteAsync(RemoteCancelLearning, default, cancellationToken);

    public Task SweepFrequencyAsync(CancellationToken cancellationToken) =>
        RemoteAsync(RemoteSweepFrequency, default, cancellationToken);

    public async Task<(bool Found, double Megahertz)> CheckFrequencyAsync(CancellationToken cancellationToken) =>
        BroadlinkPayloads.Frequency(await RemoteAsync(RemoteCheckFrequency, default, cancellationToken).ConfigureAwait(false));

    public Task FindRfPacketAsync(double megahertz, CancellationToken cancellationToken) =>
        RemoteAsync(RemoteFindRfPacket, BroadlinkPayloads.FrequencyArgument(megahertz), cancellationToken);

    public async Task<byte[]?> CheckDataAsync(CancellationToken cancellationToken)
    {
        try
        {
            var data = await RemoteAsync(RemoteCheckData, default, cancellationToken).ConfigureAwait(false);
            return data.Length == 0 ? null : BroadlinkCodes.RealignRfCapture(data);
        }
        catch (BroadlinkDeviceException ex) when (ex.IsNothingCaptured)
        {
            return null;
        }
    }

    private async Task<byte[]> RemoteAsync(uint command, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        var payload = await session
            .RequestAsync(BroadlinkPayloads.RemoteRequest(family, command, data.Span), cancellationToken)
            .ConfigureAwait(false);
        return BroadlinkPayloads.RemoteReply(family, payload);
    }

    private async Task<byte> Sp2PowerAsync(CancellationToken cancellationToken) =>
        BroadlinkPayloads.PowerByte(
            await session.RequestAsync(BroadlinkPayloads.Sp2CheckPower(), cancellationToken).ConfigureAwait(false));

    private async Task<bool[]> Mp1SocketsAsync(CancellationToken cancellationToken) =>
        BroadlinkPayloads.Mp1Sockets(
            await session.RequestAsync(BroadlinkPayloads.Mp1CheckPower(), cancellationToken).ConfigureAwait(false));

    private async Task<JsonObject> JsonAsync(byte flag, string json, CancellationToken cancellationToken) =>
        BroadlinkPayloads.JsonReply(
            family,
            await session.RequestAsync(BroadlinkPayloads.JsonRequest(family, flag, json), cancellationToken).ConfigureAwait(false));

    private static bool Flag(JsonObject state, string key) =>
        state[key] is JsonValue value && value.TryGetValue<long>(out var number)
            ? number != 0
            : throw new BroadlinkProtocolException($"The device state has no whole number '{key}'.");

    private static double? Thousandths(JsonObject state, string key) =>
        state[key] is JsonValue value && value.TryGetValue<long>(out var number) && number != AbsentMeter
            ? number / 1000.0
            : null;
}
