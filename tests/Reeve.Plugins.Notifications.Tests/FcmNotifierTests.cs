using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Notifications;
using System.Net;
using System.Text.Json;

namespace Reeve.Plugins.Notifications.Tests;

public sealed class FcmNotifierTests
{
    [Theory]
    [InlineData(HttpStatusCode.NotFound, """{"error":{"code":404,"message":"Requested entity was not found.","status":"NOT_FOUND","details":[{"@type":"type.googleapis.com/google.firebase.fcm.v1.FcmError","errorCode":"UNREGISTERED"}]}}""", true)]
    [InlineData(HttpStatusCode.NotFound, """{"error":{"code":404,"message":"Project not found.","status":"NOT_FOUND"}}""", false)]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"details":[{"errorCode":"UNREGISTERED"}]}}""", false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "", false)]
    public void Only_a_404_naming_UNREGISTERED_marks_the_device_unregistered(HttpStatusCode status, string body, bool expected)
    {
        FcmNotifier.IsUnregisteredResponse(status, body).Should().Be(expected);
    }

    [Fact]
    public async Task SendAsync_logs_error_when_token_retrieval_fails_gracefully()
    {
        var logger = new CapturingLogger();
        var handler = new FcmFakeHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"name": "projects/test/messages/123"}""")
            });
        var httpClient = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(httpClient);

        var notifier = new FcmNotifier(new TestHttpEgress(factory), logger);
        var serviceAccountJson = CreateValidServiceAccountJson();
        var devices = new List<PushDeviceInfo>
        {
            new PushDeviceInfo { Id = Guid.NewGuid(), Platform = "Android", Token = "token-1" },
            new PushDeviceInfo { Id = Guid.NewGuid(), Platform = "iOS", Token = "token-2" }
        };

        await notifier.SendAsync(serviceAccountJson, devices, "Test Title", "Test Message", CancellationToken.None);

        handler.CallCount.Should().Be(0);
        logger.Entries.Should().Contain(e => e.Level == LogLevel.Error && e.Message.Contains("Failed"));
    }

    [Fact]
    public async Task SendAsync_logs_error_when_service_account_json_invalid()
    {
        var logger = new CapturingLogger();
        var factory = Substitute.For<IHttpClientFactory>();
        var notifier = new FcmNotifier(new TestHttpEgress(factory), logger);
        var devices = new List<PushDeviceInfo>
        {
            new PushDeviceInfo { Id = Guid.NewGuid(), Platform = "Android", Token = "token-1" }
        };

        await notifier.SendAsync("invalid json", devices, "Title", "Message", CancellationToken.None);

        logger.Entries.Should().Contain(e => e.Level == LogLevel.Error && e.Message.Contains("Invalid service account"));
    }

    [Fact]
    public async Task SendAsync_skips_empty_device_list()
    {
        var logger = new CapturingLogger();
        var factory = Substitute.For<IHttpClientFactory>();
        var notifier = new FcmNotifier(new TestHttpEgress(factory), logger);
        var serviceAccountJson = CreateValidServiceAccountJson();

        await notifier.SendAsync(serviceAccountJson, new List<PushDeviceInfo>(), "Title", "Message", CancellationToken.None);

        factory.DidNotReceive().CreateClient(Arg.Any<string>());
        logger.Entries.Should().NotContain(e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task SendAsync_logs_error_and_handles_multiple_devices_when_token_retrieval_fails()
    {
        var logger = new CapturingLogger();
        var responses = new Queue<HttpResponseMessage>();
        responses.Enqueue(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        responses.Enqueue(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"name": "projects/test/messages/123"}""")
        });

        var handler = new FcmFakeHttpMessageHandler(responses);
        var httpClient = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(httpClient);

        var notifier = new FcmNotifier(new TestHttpEgress(factory), logger);
        var serviceAccountJson = CreateValidServiceAccountJson();
        var devices = new List<PushDeviceInfo>
        {
            new PushDeviceInfo { Id = Guid.NewGuid(), Platform = "Android", Token = "token-1" },
            new PushDeviceInfo { Id = Guid.NewGuid(), Platform = "Android", Token = "token-2" }
        };

        await notifier.SendAsync(serviceAccountJson, devices, "Title", "Message", CancellationToken.None);

        handler.CallCount.Should().Be(0);
        logger.Entries.Should().Contain(e => e.Level == LogLevel.Error && e.Message.Contains("Failed"));
    }

    [Fact]
    public async Task SendAsync_does_not_log_fcm_tokens()
    {
        var logger = new CapturingLogger();
        var handler = new FcmFakeHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"name": "projects/test/messages/123"}""")
            });
        var httpClient = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(httpClient);

        var notifier = new FcmNotifier(new TestHttpEgress(factory), logger);
        var serviceAccountJson = CreateValidServiceAccountJson();
        var secretToken = "super-secret-token-12345";
        var devices = new List<PushDeviceInfo>
        {
            new PushDeviceInfo { Id = Guid.NewGuid(), Platform = "Android", Token = secretToken }
        };

        await notifier.SendAsync(serviceAccountJson, devices, "Title", "Message", CancellationToken.None);

        logger.Entries.SelectMany(e => e.Message.Split(' ')).Should().NotContain(secretToken);
    }

    [Fact]
    public async Task SendAsync_handles_network_timeout_gracefully()
    {
        var logger = new CapturingLogger();
        var handler = new FcmFakeHttpMessageHandler(new InvalidOperationException("Timeout"));
        var httpClient = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(httpClient);

        var notifier = new FcmNotifier(new TestHttpEgress(factory), logger);
        var serviceAccountJson = CreateValidServiceAccountJson();
        var devices = new List<PushDeviceInfo>
        {
            new PushDeviceInfo { Id = Guid.NewGuid(), Platform = "Android", Token = "token-1" }
        };

        await notifier.SendAsync(serviceAccountJson, devices, "Title", "Message", CancellationToken.None);

        logger.Entries.Should().Contain(e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task SendAsync_sec003_service_account_json_not_logged()
    {
        var logger = new CapturingLogger();
        var factory = Substitute.For<IHttpClientFactory>();
        var notifier = new FcmNotifier(new TestHttpEgress(factory), logger);
        const string distinctiveValue = "SENTINEL_KEY_ID_12345";
        var serviceAccountJson = JsonSerializer.Serialize(new
        {
            type = "service_account",
            project_id = "test-project",
            private_key_id = distinctiveValue,
            private_key = "-----BEGIN RSA PRIVATE KEY-----\nFAKEKEY\n-----END RSA PRIVATE KEY-----\n",
            client_email = "sa@test.iam.gserviceaccount.com",
            client_id = "999",
            token_uri = "https://oauth2.googleapis.com/token"
        });
        var devices = new List<PushDeviceInfo>
        {
            new PushDeviceInfo { Id = Guid.NewGuid(), Platform = "Android", Token = "t1" }
        };

        await notifier.SendAsync(serviceAccountJson, devices, "T", "M", CancellationToken.None);

        logger.Entries.Should().NotContain(e => e.Message.Contains(distinctiveValue),
            "service-account JSON content must not be echoed to logs");
    }

    private static string CreateValidServiceAccountJson()
    {
        return JsonSerializer.Serialize(new
        {
            type = "service_account",
            project_id = "test-project",
            private_key_id = "key-123",
            private_key = "-----BEGIN RSA PRIVATE KEY-----\nMIIEowIBAAKCAQEA2a2rwplBOYxU0HwS...\n-----END RSA PRIVATE KEY-----\n",
            client_email = "firebase-adminsdk@test-project.iam.gserviceaccount.com",
            client_id = "123456789",
            auth_uri = "https://accounts.google.com/o/oauth2/auth",
            token_uri = "https://oauth2.googleapis.com/token",
            auth_provider_x509_cert_url = "https://www.googleapis.com/oauth2/v1/certs",
            client_x509_cert_url = "https://www.googleapis.com/robot/v1/metadata/x509/firebase-adminsdk%40test-project.iam.gserviceaccount.com"
        });
    }
}

internal sealed class FcmFakeHttpMessageHandler : HttpMessageHandler
{
    private readonly Queue<HttpResponseMessage> responses;
    private readonly Exception? exceptionToThrow;

    public int CallCount { get; private set; }
    public System.Net.Http.Headers.AuthenticationHeaderValue? LastRequestAuthorization { get; private set; }

    public FcmFakeHttpMessageHandler(HttpResponseMessage response)
    {
        responses = new Queue<HttpResponseMessage>();
        responses.Enqueue(response);
    }

    public FcmFakeHttpMessageHandler(Queue<HttpResponseMessage> responses)
    {
        this.responses = responses;
    }

    public FcmFakeHttpMessageHandler(Exception exception)
    {
        exceptionToThrow = exception;
        responses = new Queue<HttpResponseMessage>();
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        CallCount++;
        LastRequestAuthorization = request.Headers.Authorization;

        if (exceptionToThrow != null)
        {
            return Task.FromException<HttpResponseMessage>(exceptionToThrow);
        }

        if (responses.TryDequeue(out var response))
        {
            return Task.FromResult(response);
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"name": "projects/test/messages/123"}""")
        });
    }
}
