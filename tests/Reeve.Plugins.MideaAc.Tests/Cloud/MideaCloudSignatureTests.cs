using System.Text.Json;
using AwesomeAssertions;
using Reeve.Plugins.MideaAc.Cloud;

namespace Reeve.Plugins.MideaAc.Tests.Cloud;

public class MideaCloudSignatureTests
{
    private static readonly Lazy<JsonDocument> Vectors = new(() =>
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "cloud-vectors.json");
        if (!File.Exists(path))
        {
            throw new FileNotFoundException(
                $"Cloud vectors not found at '{path}'. Without them these tests would compare the " +
                "implementation against itself, which is not a usable fallback.", path);
        }

        return JsonDocument.Parse(File.ReadAllText(path));
    });

    [Fact]
    public void The_app_key_matches_the_published_constant_the_vectors_were_generated_with()
    {
        var expected = Vectors.Value.RootElement.GetProperty("app_key_is_public_constant").GetString();

        MideaCloudSignature.AppKey.Should().Be(expected,
            "every vector in the file is keyed to this constant; a mismatch invalidates all of them");
    }

    [Fact]
    public void Every_signature_vector_reproduces()
    {
        var vectors = Vectors.Value.RootElement.GetProperty("sign").EnumerateArray().ToList();
        vectors.Should().HaveCountGreaterThan(3);

        foreach (var vector in vectors)
        {
            var url = vector.GetProperty("url").GetString()!;
            var path = new Uri(url).AbsolutePath;
            var body = vector.GetProperty("body").EnumerateObject()
                .Select(p => new KeyValuePair<string, string>(p.Name, p.Value.GetString()!))
                .ToList();

            MideaCloudSignature.Sign(path, body)
                .Should().Be(vector.GetProperty("expected").GetString(), "signing {0}", url);
        }
    }

    [Fact]
    public void Signing_is_independent_of_the_order_the_fields_were_added_in()
    {
        var vector = Vectors.Value.RootElement.GetProperty("sign").EnumerateArray().Last();
        var path = new Uri(vector.GetProperty("url").GetString()!).AbsolutePath;
        var body = vector.GetProperty("body").EnumerateObject()
            .Select(p => new KeyValuePair<string, string>(p.Name, p.Value.GetString()!))
            .ToList();

        var forwards = MideaCloudSignature.Sign(path, body);
        var backwards = MideaCloudSignature.Sign(path, Enumerable.Reverse(body).ToList());

        backwards.Should().Be(forwards, "the server sorts by key, so we must too");
    }

    [Fact]
    public void Every_password_vector_reproduces()
    {
        foreach (var vector in Vectors.Value.RootElement.GetProperty("encrypt_password").EnumerateArray())
        {
            MideaCloudSignature.EncryptPassword(
                    vector.GetProperty("login_id").GetString()!,
                    vector.GetProperty("password").GetString()!)
                .Should().Be(vector.GetProperty("expected").GetString());
        }
    }

    [Fact]
    public void Every_udpid_vector_reproduces_for_both_byte_orders()
    {
        var vectors = Vectors.Value.RootElement.GetProperty("udpid").EnumerateArray().ToList();
        vectors.Should().HaveCount(6);

        foreach (var vector in vectors)
        {
            var deviceId = ulong.Parse(vector.GetProperty("device_id").GetRawText());
            var littleEndian = vector.GetProperty("endian").GetString() == "little";

            MideaCloudSignature.Udpid(deviceId, littleEndian)
                .Should().Be(vector.GetProperty("expected").GetString(),
                    "udpid of {0} ({1}-endian)", deviceId, littleEndian ? "little" : "big");
        }
    }

    [Fact]
    public void The_two_byte_orders_do_not_produce_the_same_udpid()
    {
        MideaCloudSignature.Udpid(123456789012345, littleEndian: true)
            .Should().NotBe(MideaCloudSignature.Udpid(123456789012345, littleEndian: false));
    }

    [Fact]
    public void The_stamp_is_utc_in_the_format_the_api_expects()
    {
        MideaCloudSignature.Stamp(new DateTimeOffset(2026, 7, 31, 12, 0, 0, TimeSpan.FromHours(2)))
            .Should().Be("20260731100000", "the API wants UTC, and a local-time stamp is rejected");
    }
}
