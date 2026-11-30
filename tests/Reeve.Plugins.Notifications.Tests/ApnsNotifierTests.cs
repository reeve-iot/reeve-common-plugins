using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Notifications;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Reeve.Plugins.Notifications.Tests;

public sealed class ApnsNotifierTests
{
    internal static readonly string TestP8Key = Convert.ToBase64String(ECDsa.Create(ECCurve.NamedCurves.nistP256).ExportPkcs8PrivateKey());

    [Fact]
    public async Task SendAsync_filters_for_ios_devices_only()
    {
        var handler = new ApnsFakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK));
        var factory = CreateHttpClientFactory(handler);
        var logger = new CapturingLogger();
        var notifier = new ApnsNotifier(new TestHttpEgress(factory), logger);

        var devices = new List<PushDeviceInfo>
        {
            new() { Id = Guid.NewGuid(), Platform = "Android", Token = "android-token" },
            new() { Id = Guid.NewGuid(), Platform = "ios", Token = "ios-token-1" },
            new() { Id = Guid.NewGuid(), Platform = "Web", Token = "web-token" },
            new() { Id = Guid.NewGuid(), Platform = "iOS", Token = "ios-token-2" }
        };

        await notifier.SendAsync(TestP8Key, "KEY123", "TEAM123", "com.example.app", devices, "Test", "Message");

        handler.CallCount.Should().Be(2);
    }

    [Fact]
    public async Task SendAsync_calls_unregistered_device_callback_on_410_response()
    {
        var handler = new ApnsFakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.Gone));
        var factory = CreateHttpClientFactory(handler);
        var logger = new CapturingLogger();
        var notifier = new ApnsNotifier(new TestHttpEgress(factory), logger);

        var unregisteredDeviceIds = new List<Guid>();
        Func<Guid, Task> onUnregisteredDevice = async (deviceId) =>
        {
            await Task.Run(() => unregisteredDeviceIds.Add(deviceId));
        };

        var deviceId = Guid.NewGuid();
        var devices = new List<PushDeviceInfo>
        {
            new() { Id = deviceId, Platform = "iOS", Token = "ios-token" }
        };

        await notifier.SendAsync(TestP8Key, "KEY123", "TEAM123", "com.example.app", devices, "Test", "Message", onUnregisteredDevice);

        unregisteredDeviceIds.Should().Contain(deviceId);
    }

    [Fact]
    public async Task SendAsync_logs_warning_when_device_is_unregistered()
    {
        var handler = new ApnsFakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.Gone));
        var factory = CreateHttpClientFactory(handler);
        var logger = new CapturingLogger();
        var notifier = new ApnsNotifier(new TestHttpEgress(factory), logger);

        var devices = new List<PushDeviceInfo>
        {
            new() { Id = Guid.NewGuid(), Platform = "iOS", Token = "ios-token" }
        };

        await notifier.SendAsync(TestP8Key, "KEY123", "TEAM123", "com.example.app", devices, "Test", "Message");

        logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains("unregistered"));
    }

    [Fact]
    public async Task SendAsync_logs_error_on_request_failure()
    {
        var handler = new ApnsFakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("Invalid request")
        });
        var factory = CreateHttpClientFactory(handler);
        var logger = new CapturingLogger();
        var notifier = new ApnsNotifier(new TestHttpEgress(factory), logger);

        var devices = new List<PushDeviceInfo>
        {
            new() { Id = Guid.NewGuid(), Platform = "iOS", Token = "ios-token" }
        };

        await notifier.SendAsync(TestP8Key, "KEY123", "TEAM123", "com.example.app", devices, "Test", "Message");

        logger.Entries.Should().Contain(e => e.Level == LogLevel.Error && e.Message.Contains("Failed to send"));
    }

    [Fact]
    public async Task SendAsync_does_nothing_when_no_ios_devices()
    {
        var handler = new ApnsFakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK));
        var factory = CreateHttpClientFactory(handler);
        var logger = new CapturingLogger();
        var notifier = new ApnsNotifier(new TestHttpEgress(factory), logger);

        var devices = new List<PushDeviceInfo>
        {
            new() { Id = Guid.NewGuid(), Platform = "Android", Token = "android-token" }
        };

        await notifier.SendAsync(TestP8Key, "KEY123", "TEAM123", "com.example.app", devices, "Test", "Message");

        handler.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task SendAsync_logs_error_when_p8_key_is_empty()
    {
        var handler = new ApnsFakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK));
        var factory = CreateHttpClientFactory(handler);
        var logger = new CapturingLogger();
        var notifier = new ApnsNotifier(new TestHttpEgress(factory), logger);

        var devices = new List<PushDeviceInfo>
        {
            new() { Id = Guid.NewGuid(), Platform = "iOS", Token = "ios-token" }
        };

        await notifier.SendAsync(string.Empty, "KEY123", "TEAM123", "com.example.app", devices, "Test", "Message");

        logger.Entries.Should().Contain(e => e.Level == LogLevel.Error && e.Message.Contains("P8 key is empty"));
    }

    [Fact]
    public async Task SendAsync_logs_error_when_config_is_missing()
    {
        var handler = new ApnsFakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK));
        var factory = CreateHttpClientFactory(handler);
        var logger = new CapturingLogger();
        var notifier = new ApnsNotifier(new TestHttpEgress(factory), logger);

        var devices = new List<PushDeviceInfo>
        {
            new() { Id = Guid.NewGuid(), Platform = "iOS", Token = "ios-token" }
        };

        await notifier.SendAsync(TestP8Key, string.Empty, "TEAM123", "com.example.app", devices, "Test", "Message");

        logger.Entries.Should().Contain(e => e.Level == LogLevel.Error && e.Message.Contains("Missing required APNs configuration"));
    }

    [Fact]
    public async Task SendAsync_handles_exception_during_send()
    {
        var factory = Substitute.For<IHttpClientFactory>();
        var client = new HttpClient(new ApnsExceptionThrowingHandler());
        factory.CreateClient(Arg.Any<string>()).Returns(client);
        var logger = new CapturingLogger();
        var notifier = new ApnsNotifier(new TestHttpEgress(factory), logger);

        var devices = new List<PushDeviceInfo>
        {
            new() { Id = Guid.NewGuid(), Platform = "iOS", Token = "ios-token" }
        };

        await notifier.SendAsync(TestP8Key, "KEY123", "TEAM123", "com.example.app", devices, "Test", "Message");

        logger.Entries.Should().Contain(e => e.Level == LogLevel.Error && e.Message.Contains("Exception sending"));
    }

    [Fact]
    public void GenerateJwtToken_produces_valid_jwt_with_correct_claims_and_signature()
    {
        const string keyId = "TESTKEY123";
        const string teamId = "TESTTEAM99";

        var token = ApnsNotifier.GenerateJwtToken(TestP8Key, keyId, teamId);

        var parts = token.Split('.');
        parts.Should().HaveCount(3, "JWT must have header.payload.signature format");

        var headerJson = Encoding.UTF8.GetString(Base64UrlDecode(parts[0]));
        var header = JsonSerializer.Deserialize<Dictionary<string, string>>(headerJson)!;
        header["alg"].Should().Be("ES256");
        header["kid"].Should().Be(keyId);

        var payloadJson = Encoding.UTF8.GetString(Base64UrlDecode(parts[1]));
        var payload = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(payloadJson)!;
        payload["iss"].GetString().Should().Be(teamId);

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var iat = payload["iat"].GetInt64();
        var exp = payload["exp"].GetInt64();
        iat.Should().BeCloseTo(now, delta: 5);
        exp.Should().Be(iat + 3600);

        var keyBytes = Convert.FromBase64String(TestP8Key.Replace("\n", "").Trim());
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportPkcs8PrivateKey(keyBytes, out _);

        var signatureInput = Encoding.UTF8.GetBytes($"{parts[0]}.{parts[1]}");
        var signature = Base64UrlDecode(parts[2]);
        ecdsa.VerifyData(signatureInput, signature, HashAlgorithmName.SHA256).Should().BeTrue("JWT signature must be valid");
    }

    private static byte[] Base64UrlDecode(string input)
    {
        var padded = input.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2: padded += "=="; break;
            case 3: padded += "="; break;
        }
        return Convert.FromBase64String(padded);
    }

    private static IHttpClientFactory CreateHttpClientFactory(HttpMessageHandler handler)
    {
        var client = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(client);
        return factory;
    }
}

internal sealed class ApnsFakeHttpMessageHandler(HttpResponseMessage response) : HttpMessageHandler
{
    public int CallCount { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        CallCount++;
        return Task.FromResult(response);
    }
}

internal sealed class ApnsExceptionThrowingHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        throw new InvalidOperationException("Network error");
    }
}
