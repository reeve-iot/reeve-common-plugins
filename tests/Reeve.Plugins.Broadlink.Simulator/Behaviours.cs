using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Reeve.Plugins.Broadlink.Simulator;

public sealed class PlugBehaviour(PlugGeneration generation) : DeviceBehaviour
{
    public bool On { get; set; }

    public bool NightLight { get; set; }

    public double Watts { get; set; }

    public List<bool> Switched { get; } = [];

    public override Outcome Handle(byte[] request)
    {
        if (generation == PlugGeneration.MeteredS3 && request.Length >= 10 && request[0] == 8 && request[2] == 254)
        {
            return Outcome.Ok(DecimalDigitMeter());
        }

        switch (request[0])
        {
            case 1:
            {
                var reply = new byte[16];
                reply[0] = 1;
                reply[4] = StateBits();
                return Outcome.Ok(reply);
            }
            case 2:
                On = (request[4] & 1) != 0;
                if (generation == PlugGeneration.NightLight)
                {
                    NightLight = (request[4] & 2) != 0;
                }

                Switched.Add(On);
                return Outcome.Ok(new byte[16]);
            case 4 when generation == PlugGeneration.MeteredS2:
            {
                var milliwatts = (int)Math.Round(Watts * 1000);
                var reply = new byte[16];
                reply[4] = (byte)(milliwatts & 0xff);
                reply[5] = (byte)(milliwatts >> 8 & 0xff);
                reply[6] = (byte)(milliwatts >> 16 & 0xff);
                return Outcome.Ok(reply);
            }
            default:
                return Outcome.Refused(-4);
        }
    }

    private byte StateBits()
    {
        var bits = On ? 1 : 0;
        if (generation == PlugGeneration.NightLight && NightLight)
        {
            bits |= 2;
        }

        return (byte)bits;
    }

    private byte[] DecimalDigitMeter()
    {
        var hundredths = ((long)Math.Round(Watts * 100)).ToString("D6", CultureInfo.InvariantCulture);
        var reply = new byte[16];
        reply[7] = Convert.ToByte(hundredths[..2], 16);
        reply[6] = Convert.ToByte(hundredths[2..4], 16);
        reply[5] = Convert.ToByte(hundredths[4..], 16);
        return reply;
    }
}

public enum PlugGeneration
{
    Plain,
    MeteredS2,
    NightLight,
    MeteredS3,
}

public sealed class JsonPlugBehaviour(bool lengthPrefixed) : DeviceBehaviour
{
    public JsonObject State { get; } = [];

    public List<string> Written { get; } = [];

    public override Outcome Handle(byte[] request)
    {
        var at = lengthPrefixed ? 2 : 0;
        if (request.Length < at + 12 || request[at] != 0xa5 || request[at + 1] != 0xa5 || request[at + 2] != 0x5a || request[at + 3] != 0x5a)
        {
            return Outcome.Refused(-6);
        }

        var jsonLength = BitConverter.ToInt32(request, at + 8);
        var framedLength = 12 + jsonLength;
        if (lengthPrefixed && BitConverter.ToUInt16(request, 0) != framedLength)
        {
            return Outcome.Refused(-6);
        }

        var sum = 0xbeaf;
        for (var i = 0; i < framedLength; i++)
        {
            if (i != 4 && i != 5)
            {
                sum += request[at + i];
            }
        }

        if ((sum & 0xffff) != BitConverter.ToUInt16(request, at + 4))
        {
            return Outcome.Refused(-6);
        }

        var flag = request[at + 6];
        if (flag == 2)
        {
            var text = Encoding.UTF8.GetString(request, at + 12, jsonLength);
            Written.Add(text);
            foreach (var (key, value) in JsonNode.Parse(text)!.AsObject())
            {
                State[key] = value!.DeepClone();
            }
        }

        return Outcome.Ok(Frame(flag, Encoding.UTF8.GetBytes(State.ToJsonString())));
    }

    private byte[] Frame(byte flag, byte[] json)
    {
        var at = lengthPrefixed ? 2 : 0;
        var packet = new byte[at + 12 + json.Length];
        if (lengthPrefixed)
        {
            BitConverter.GetBytes((ushort)(12 + json.Length)).CopyTo(packet, 0);
        }

        packet[at] = 0xa5;
        packet[at + 1] = 0xa5;
        packet[at + 2] = 0x5a;
        packet[at + 3] = 0x5a;
        packet[at + 6] = flag;
        packet[at + 7] = 0x0b;
        BitConverter.GetBytes(json.Length).CopyTo(packet, at + 8);
        json.CopyTo(packet, at + 12);
        var sum = 0xbeaf;
        for (var i = at; i < packet.Length; i++)
        {
            sum += packet[i];
        }

        packet[at + 4] = (byte)(sum & 0xff);
        packet[at + 5] = (byte)(sum >> 8 & 0xff);
        return packet;
    }
}

public sealed class StripBehaviour(bool metered) : DeviceBehaviour
{
    public int Sockets { get; set; }

    public double Volts { get; set; }

    public double Amperes { get; set; }

    public double Watts { get; set; }

    public double KilowattHours { get; set; }

    public int? SwitchesBeforeRefusal { get; set; }

    public List<(int Mask, bool On)> Switched { get; } = [];

    public override Outcome Handle(byte[] request)
    {
        if (request.Length < 16 || request[2] != 0xa5 || request[3] != 0xa5 || request[4] != 0x5a || request[5] != 0x5a || request[7] != 0xc0)
        {
            return Outcome.Refused(-6);
        }

        switch (request[0])
        {
            case 0x0a when request[8] == 1:
            {
                var reply = new byte[16];
                reply[0x0e] = (byte)Sockets;
                return Outcome.Ok(reply);
            }
            case 0x0d when Switched.Count >= SwitchesBeforeRefusal:
                return Outcome.Refused(-9);
            case 0x0d when request[8] == 2:
            {
                var mask = request[0x0d];
                var on = request[0x0e] != 0;
                if (request[6] != (byte)(0xb2 + (on ? mask << 1 : mask)))
                {
                    return Outcome.Refused(-6);
                }

                Sockets = on ? Sockets | mask : Sockets & ~mask;
                Switched.Add((mask, on));
                return Outcome.Ok(new byte[16]);
            }
            case 0x0e when metered && request[8] == 1:
            {
                var reply = new byte[32];
                Digits(reply, 17, 2, Volts * 10);
                Digits(reply, 19, 3, Amperes * 10000);
                Digits(reply, 22, 3, Watts * 100);
                Digits(reply, 25, 4, KilowattHours * 100);
                return Outcome.Ok(reply);
            }
            default:
                return Outcome.Refused(-4);
        }
    }

    private static void Digits(byte[] reply, int lowestAt, int bytes, double scaled)
    {
        var text = ((long)Math.Round(scaled)).ToString("D" + bytes * 2, CultureInfo.InvariantCulture);
        for (var i = 0; i < bytes; i++)
        {
            reply[lowestAt + i] = Convert.ToByte(text.Substring(text.Length - 2 * (i + 1), 2), 16);
        }
    }
}

public sealed class ClimateSensorBehaviour : DeviceBehaviour
{
    public double Temperature { get; set; }

    public double Humidity { get; set; }

    public byte Light { get; set; }

    public byte AirQuality { get; set; }

    public byte Noise { get; set; }

    public override Outcome Handle(byte[] request)
    {
        if (request[0] != 1)
        {
            return Outcome.Refused(-4);
        }

        var tenthsOfDegree = (int)Math.Round(Temperature * 10);
        var tenthsOfPercent = (int)Math.Round(Humidity * 10);
        var reply = new byte[16];
        reply[0x04] = (byte)(tenthsOfDegree / 10);
        reply[0x05] = (byte)(tenthsOfDegree % 10);
        reply[0x06] = (byte)(tenthsOfPercent / 10);
        reply[0x07] = (byte)(tenthsOfPercent % 10);
        reply[0x08] = Light;
        reply[0x0a] = AirQuality;
        reply[0x0c] = Noise;
        return Outcome.Ok(reply);
    }
}

public sealed class ParticleSensorBehaviour : DeviceBehaviour
{
    public ushort Temperature { get; set; }

    public ushort Humidity { get; set; }

    public ushort Pm10 { get; set; }

    public ushort Pm25 { get; set; }

    public ushort Pm1 { get; set; }

    public override Outcome Handle(byte[] request)
    {
        if (request.Length < 14 || BitConverter.ToUInt16(request, 0) != 12 || request[2] != 0xa5 || request[8] != 1)
        {
            return Outcome.Refused(-5);
        }

        var reply = new byte[0x18];
        Put(reply, 0x0d, Pm10);
        Put(reply, 0x0f, Pm25);
        Put(reply, 0x11, Pm1);
        Put(reply, 0x13, Temperature);
        Put(reply, 0x15, Humidity);
        return Outcome.Ok(reply);
    }

    private static void Put(byte[] reply, int at, ushort value)
    {
        reply[at] = (byte)(value >> 8);
        reply[at + 1] = (byte)(value & 0xff);
    }
}

public sealed class RemoteBehaviour(bool lengthPrefixed, RemoteSensors sensors, bool radio) : DeviceBehaviour
{
    private const string Idle = "nothing";

    private byte[]? heard;
    private bool sweeping;

    public double Temperature { get; set; }

    public double Humidity { get; set; }

    public string ListeningFor { get; private set; } = Idle;

    public double? ListeningMegahertz { get; private set; }

    public double? HeldRadioMegahertz { get; set; }

    public byte[]? HearsOnNextLearn { get; set; }

    public List<byte[]> Transmitted { get; } = [];

    public void Hear(byte[] code) => heard = code;

    public void StopListening() => ListeningFor = Idle;

    public override Outcome Handle(byte[] request)
    {
        var at = lengthPrefixed ? 2 : 0;
        var command = BitConverter.ToUInt32(request, at);
        var data = lengthPrefixed
            ? request[6..(2 + BitConverter.ToUInt16(request, 0))]
            : request[4..];
        var outcome = Run(command, data);
        if (outcome.Error != 0)
        {
            return outcome;
        }

        var reply = new byte[at + 4 + outcome.Payload.Length];
        if (lengthPrefixed)
        {
            BitConverter.GetBytes((ushort)(4 + outcome.Payload.Length)).CopyTo(reply, 0);
        }

        BitConverter.GetBytes(command).CopyTo(reply, at);
        outcome.Payload.CopyTo(reply, at + 4);
        return Outcome.Ok(reply);
    }

    private Outcome Run(uint command, byte[] data)
    {
        switch (command)
        {
            case 0x01:
            {
                var status = new byte[0x88];
                if (sensors == RemoteSensors.TemperatureTenths)
                {
                    Split(status, 0, Temperature, 10);
                }

                Encoding.UTF8.GetBytes("Simulated remote").CopyTo(status, 0x48);
                return Outcome.Ok(status);
            }
            case 0x02:
                Transmitted.Add(lengthPrefixed ? data : TrimPadding(data));
                ListeningFor = Idle;
                return Outcome.Ok([]);
            case 0x03:
                ListeningFor = "infrared";
                heard = HearsOnNextLearn;
                return Outcome.Ok([]);
            case 0x04:
            {
                if (ListeningFor == Idle || heard is null)
                {
                    return Outcome.Refused(-5);
                }

                var code = heard;
                heard = null;
                ListeningFor = Idle;
                return Outcome.Ok(code);
            }
            case 0x19 when radio:
                sweeping = true;
                return Outcome.Ok([]);
            case 0x1a when radio:
            {
                var found = sweeping && HeldRadioMegahertz is not null;
                var answer = new byte[5];
                answer[0] = found ? (byte)1 : (byte)0;
                BitConverter.GetBytes((uint)Math.Round((HeldRadioMegahertz ?? 0) * 1000)).CopyTo(answer, 1);
                return Outcome.Ok(answer);
            }
            case 0x1b when radio:
                sweeping = false;
                ListeningFor = "radio";
                ListeningMegahertz = data.Length >= 4 && BitConverter.ToUInt32(data, 0) != 0
                    ? BitConverter.ToUInt32(data, 0) / 1000.0
                    : null;
                heard = HearsOnNextLearn;
                return Outcome.Ok([]);
            case 0x1e:
                sweeping = false;
                ListeningFor = Idle;
                return Outcome.Ok([]);
            case 0x24 when sensors == RemoteSensors.TemperatureAndHumidityHundredths:
            {
                var readings = new byte[4];
                Split(readings, 0, Temperature, 100);
                Split(readings, 2, Humidity, 100);
                return Outcome.Ok(readings);
            }
            default:
                return Outcome.Refused(-4);
        }
    }

    private static byte[] TrimPadding(byte[] data)
    {
        if (data.Length < 4)
        {
            return data;
        }

        var length = Math.Min(4 + (data[2] | data[3] << 8), data.Length);
        return data[..length];
    }

    private static void Split(byte[] target, int at, double value, int scale)
    {
        var scaled = (int)Math.Round(value * scale);
        target[at] = unchecked((byte)(sbyte)(scaled / scale));
        target[at + 1] = unchecked((byte)(sbyte)(scaled % scale));
    }
}

public enum RemoteSensors
{
    None,
    TemperatureTenths,
    TemperatureAndHumidityHundredths,
}
