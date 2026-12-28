using System.Collections.Concurrent;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Shared.Mqtt;

internal sealed class MqttNetBroker(IPluginHostServices host, Guid instanceId) : IMqttBroker
{
    public IMqttConnection Open(MqttConnectionOptions options) =>
        new MqttNetConnection(
            options,
            MqttNetConnection.ClientId(host.ReplicaId, instanceId, options.Role),
            host.Logger,
            host.TryGet<IHostTlsTrust>(),
            new MqttClientFactory().CreateMqttClient(),
            host.TryGet<TimeProvider>() ?? TimeProvider.System);
}

internal sealed partial class MqttNetConnection : IMqttConnection
{
    private static readonly TimeSpan BaseReconnectDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxReconnectDelay = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ConnectionStabilityWindow = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FirstSubscribeRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxSubscribeRetryDelay = TimeSpan.FromMinutes(5);
    private const MqttClientConnectResultCode VersionRefusedByBrokerFromBeforeMqtt5 = (MqttClientConnectResultCode)1;
    private const string ServerAuthenticationOid = "1.3.6.1.5.5.7.3.1";

    private readonly MqttConnectionOptions _options;
    private readonly string _clientId;
    private readonly ILogger _logger;
    private readonly IHostTlsTrust? _hostTlsTrust;
    private readonly IMqttClient _client;
    private readonly TimeProvider _time;
    private readonly MqttClientOptions _clientOptions;
    private readonly bool _answersLateWill;
    private readonly ConcurrentDictionary<string, MqttSubscription> _subscriptions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SubscribeRetry> _subscribeRetries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _refusedSubscriptions = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private Task? _connectLoop;
    private int _disposed;
    private volatile MqttConnectRefusal _connectRefusal;
    private volatile bool _isLinkLost;

    internal MqttNetConnection(
        MqttConnectionOptions options,
        string clientId,
        ILogger logger,
        IHostTlsTrust? hostTlsTrust,
        IMqttClient client,
        TimeProvider time)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Host);
        if (options.Will is { } will && options.Birth is { } birth && will.Topic == birth.Topic && will.Payload == birth.Payload)
            throw new ArgumentException($"The birth and the will carry the same payload on '{will.Topic}'.", nameof(options));
        if (options.UseTls && options.CaFilePath is null && hostTlsTrust is null)
            throw new InvalidOperationException("TLS to the broker needs the host's TLS trust or a CA file.");

        _options = options;
        _clientId = clientId;
        _logger = logger;
        _hostTlsTrust = hostTlsTrust;
        _client = client;
        _time = time;
        _clientOptions = BuildClientOptions();
        _answersLateWill = options.Will is { } statusWill && options.Birth?.Topic == statusWill.Topic;
        _client.ApplicationMessageReceivedAsync += OnMessageAsync;
        _client.ConnectedAsync += OnConnectedAsync;
        _client.DisconnectedAsync += OnDisconnectedAsync;
    }

    internal static string ClientId(string replicaId, Guid instanceId, string role) =>
        $"{replicaId}-{instanceId:N}-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(role)))[..8]}";

    public bool IsConnected => _client.IsConnected;

    public MqttConnectRefusal ConnectRefusal => _connectRefusal;

    public int RefusedSubscriptions => _refusedSubscriptions.Keys.Count(_subscriptions.ContainsKey);

    public Task ConnectAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        _connectLoop ??= Task.Run(() => RunConnectLoopAsync(_lifetimeCts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task PublishAsync(MqttOutboundMessage message, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        var builder = new MqttApplicationMessageBuilder()
            .WithTopic(message.Topic)
            .WithPayload(message.Payload)
            .WithQualityOfServiceLevel(ToQos(message.Reliability))
            .WithRetainFlag(message.Retain);
        if (_options.UseMqtt5 && message.ExpirySeconds is > 0 and var expiry)
            builder.WithMessageExpiryInterval((uint)expiry);
        await PublishAllowedAsync(builder.Build(), cancellationToken).ConfigureAwait(false);
    }

    public async Task SubscribeAsync(MqttSubscription subscription, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        _subscriptions[subscription.TopicFilter] = subscription;
        if (!_client.IsConnected) return;

        _subscribeRetries.TryRemove(subscription.TopicFilter, out _);
        try
        {
            await ApplySubscriptionAsync(subscription, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            ScheduleRetry(subscription.TopicFilter, ex);
            throw;
        }
    }

    public async Task UnsubscribeAsync(string topicFilter, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        _subscribeRetries.TryRemove(topicFilter, out _);
        _refusedSubscriptions.TryRemove(topicFilter, out _);
        if (_subscriptions.TryRemove(topicFilter, out _) && _client.IsConnected)
        {
            await _client.UnsubscribeAsync(
                new MqttClientUnsubscribeOptionsBuilder().WithTopicFilter(topicFilter).Build(),
                cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        await _lifetimeCts.CancelAsync().ConfigureAwait(false);
        if (_connectLoop is not null)
        {
            try
            {
                await _connectLoop.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogConnectLoopFailed(_logger, ex, _clientId);
            }
            catch (OperationCanceledException)
            {
            }
        }

        if (_client.IsConnected)
        {
            if (_options.Will is { } will)
                await TryPublishAsync(will.Topic, will.Payload, will.Reliability, will.Retain, CancellationToken.None).ConfigureAwait(false);
            try
            {
                await _client.DisconnectAsync(new MqttClientDisconnectOptions(), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogDisconnectIncomplete(_logger, ex, _clientId);
            }
        }

        _client.Dispose();
        _lifetimeCts.Dispose();
        _wake.Dispose();
    }

    private sealed class ConnectLoopState
    {
        public int Attempt { get; set; }

        public long? ConnectedAt { get; set; }
    }

    private async Task RunConnectLoopAsync(CancellationToken ct)
    {
        var state = new ConnectLoopState();
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await RunConnectStepAsync(state, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!await BackOffAfterFailureAsync(state, ex, ct).ConfigureAwait(false))
                    break;
            }
        }
    }

    private async Task RunConnectStepAsync(ConnectLoopState state, CancellationToken ct)
    {
        if (!_client.IsConnected)
        {
            if (await WaitOutUnstableDropAsync(state, ct).ConfigureAwait(false))
                return;

            await ConnectToBrokerAsync(state, ct).ConfigureAwait(false);
        }
        else
        {
            if (state.ConnectedAt is { } since && _time.GetElapsedTime(since) >= ConnectionStabilityWindow)
                state.Attempt = 0;
            await RetryDueSubscriptionsAsync(ct).ConfigureAwait(false);
        }

        await IdleAsync(ct).ConfigureAwait(false);
    }

    private async Task<bool> WaitOutUnstableDropAsync(ConnectLoopState state, CancellationToken ct)
    {
        if (state.ConnectedAt is not { } since)
            return false;

        state.ConnectedAt = null;
        if (_time.GetElapsedTime(since) >= ConnectionStabilityWindow)
        {
            state.Attempt = 0;
            return false;
        }

        state.Attempt++;
        var dropDelay = Backoff(state.Attempt);
        _logger.LogWarning("[Mqtt:{ClientId}] The connection dropped before it became stable (attempt {Attempt}); retrying in {Delay:F1}s.",
            _clientId, state.Attempt, dropDelay.TotalSeconds);
        await ReportLinkLostAsync(ct).ConfigureAwait(false);
        await Task.Delay(dropDelay, _time, ct).ConfigureAwait(false);
        return true;
    }

    private async Task ConnectToBrokerAsync(ConnectLoopState state, CancellationToken ct)
    {
        MqttClientConnectResult? result = null;
        try
        {
            result = await _client.ConnectAsync(_clientOptions, ct).ConfigureAwait(false);
        }
        finally
        {
            _connectRefusal = result?.ResultCode switch
            {
                MqttClientConnectResultCode.NotAuthorized or MqttClientConnectResultCode.BadUserNameOrPassword => MqttConnectRefusal.Login,
                MqttClientConnectResultCode.UnsupportedProtocolVersion or VersionRefusedByBrokerFromBeforeMqtt5 => MqttConnectRefusal.ProtocolVersion,
                _ => MqttConnectRefusal.None,
            };
        }
        if (result.ResultCode != MqttClientConnectResultCode.Success)
            throw new InvalidOperationException($"The broker refused the connection ({result.ResultCode}).");
        state.ConnectedAt = _time.GetTimestamp();
        LogConnected(_logger, _clientId);
    }

    private async Task<bool> BackOffAfterFailureAsync(ConnectLoopState state, Exception failure, CancellationToken ct)
    {
        state.Attempt++;
        var delay = Backoff(state.Attempt);
        if (state.Attempt <= 5 || state.Attempt % 20 == 0)
            _logger.LogWarning(failure, "[Mqtt:{ClientId}] Connecting failed (attempt {Attempt}); retrying in {Delay:F1}s.",
                _clientId, state.Attempt, delay.TotalSeconds);
        try
        {
            await ReportLinkLostAsync(ct).ConfigureAwait(false);
            await Task.Delay(delay, _time, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }

        return true;
    }

    private static TimeSpan Backoff(int attempt)
    {
        var seconds = Math.Min(BaseReconnectDelay.TotalSeconds * Math.Pow(2, Math.Min(attempt - 1, 6)), MaxReconnectDelay.TotalSeconds);
        return TimeSpan.FromSeconds(seconds + Random.Shared.NextDouble() * 5);
    }

    private async Task IdleAsync(CancellationToken ct)
    {
        using var idle = new CancellationTokenSource(IdleDelay(), _time);
        using var wake = CancellationTokenSource.CreateLinkedTokenSource(ct, idle.Token);
        await _wake.WaitAsync(wake.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        ct.ThrowIfCancellationRequested();
    }

    private TimeSpan IdleDelay()
    {
        if (_subscribeRetries.IsEmpty) return BaseReconnectDelay;
        var now = _time.GetTimestamp();
        var due = _subscribeRetries.Values.Min(retry => retry.DueAt);
        var untilDue = due > now ? _time.GetElapsedTime(now, due) : TimeSpan.Zero;
        return TimeSpan.FromTicks(Math.Clamp(untilDue.Ticks, TimeSpan.FromMilliseconds(50).Ticks, BaseReconnectDelay.Ticks));
    }

    private void Wake()
    {
        try
        {
            if (_disposed == 0 && _wake.CurrentCount == 0) _wake.Release();
        }
        catch (Exception ex) when (ex is SemaphoreFullException or ObjectDisposedException)
        {
        }
    }

    private Task OnDisconnectedAsync(MqttClientDisconnectedEventArgs args)
    {
        if (args.ClientWasConnected && _disposed == 0)
            LogDisconnected(_logger, args.Exception, _clientId, args.Reason);
        Wake();
        return Task.CompletedTask;
    }

    private async Task ReportLinkLostAsync(CancellationToken ct)
    {
        if (_isLinkLost || _client.IsConnected) return;
        _isLinkLost = true;
        await NotifyLinkAsync(_options.LinkLost, ct).ConfigureAwait(false);
    }

    private async Task ReportLinkRestoredAsync(CancellationToken ct)
    {
        if (!_isLinkLost) return;
        _isLinkLost = false;
        await NotifyLinkAsync(_options.LinkRestored, ct).ConfigureAwait(false);
    }

    private async Task NotifyLinkAsync(Func<CancellationToken, Task>? notify, CancellationToken ct)
    {
        if (notify is null) return;
        try
        {
            await notify(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "[Mqtt:{ClientId}] Reporting the state of the broker link failed.", _clientId);
        }
    }

    private async Task OnConnectedAsync(MqttClientConnectedEventArgs _)
    {
        await ReportLinkRestoredAsync(_lifetimeCts.Token).ConfigureAwait(false);
        foreach (var subscription in _subscriptions.Values)
            await TryApplyAsync(subscription, _lifetimeCts.Token).ConfigureAwait(false);
        if (_options.Birth is { } birth)
            await TryPublishAsync(birth.Topic, birth.Payload, birth.Reliability, birth.Retain, _lifetimeCts.Token).ConfigureAwait(false);
        if (_answersLateWill && _options.Will is { } will)
            await TryApplyAsync(new MqttSubscription(will.Topic, will.Reliability, (_, _) => Task.CompletedTask), _lifetimeCts.Token).ConfigureAwait(false);
    }

    private void AnswerLateWill()
    {
        if (_options.Birth is not { } birth) return;
        var token = _lifetimeCts.Token;
        _ = Task.Run(() => TryPublishAsync(birth.Topic, birth.Payload, birth.Reliability, birth.Retain, token), CancellationToken.None);
    }

    private async Task PublishAllowedAsync(MqttApplicationMessage message, CancellationToken ct)
    {
        var result = await _client.PublishAsync(message, ct).ConfigureAwait(false);
        if (result is { IsSuccess: false })
            throw new MqttPublishRefusedException(result.ReasonCode.ToString());
    }

    private async Task TryPublishAsync(string topic, string payload, MqttReliability reliability, bool retain, CancellationToken ct)
    {
        try
        {
            await PublishAllowedAsync(new MqttApplicationMessageBuilder()
                .WithTopic(topic)
                .WithPayload(payload)
                .WithQualityOfServiceLevel(ToQos(reliability))
                .WithRetainFlag(retain)
                .Build(), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "[Mqtt:{ClientId}] Publishing to {Topic} failed.", _clientId, topic);
        }
    }

    private async Task RetryDueSubscriptionsAsync(CancellationToken ct)
    {
        var now = _time.GetTimestamp();
        foreach (var (filter, retry) in _subscribeRetries.ToArray())
        {
            if (retry.DueAt > now) continue;
            if (_subscriptions.TryGetValue(filter, out var subscription))
                await TryApplyAsync(subscription, ct).ConfigureAwait(false);
            else
                _subscribeRetries.TryRemove(filter, out _);
        }
    }

    private async Task TryApplyAsync(MqttSubscription subscription, CancellationToken ct)
    {
        try
        {
            await ApplySubscriptionAsync(subscription, ct).ConfigureAwait(false);
            _subscribeRetries.TryRemove(subscription.TopicFilter, out _);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ScheduleRetry(subscription.TopicFilter, ex);
        }
    }

    private async Task ApplySubscriptionAsync(MqttSubscription subscription, CancellationToken ct)
    {
        var result = await _client.SubscribeAsync(
            new MqttClientSubscribeOptionsBuilder().WithTopicFilter(subscription.TopicFilter, ToQos(subscription.Reliability)).Build(),
            ct).ConfigureAwait(false);
        var refused = result.Items.FirstOrDefault(item => item.ResultCode > MqttClientSubscribeResultCode.GrantedQoS2);
        if (refused is null)
        {
            _refusedSubscriptions.TryRemove(subscription.TopicFilter, out _);
            return;
        }

        _refusedSubscriptions[subscription.TopicFilter] = 0;
        throw new InvalidOperationException($"The broker refused the subscription '{subscription.TopicFilter}' ({refused.ResultCode}).");
    }

    private void ScheduleRetry(string filter, Exception failure)
    {
        var retry = _subscribeRetries.AddOrUpdate(
            filter,
            _ => new SubscribeRetry(1, DueAfter(SubscribeRetryDelay(1))),
            (_, previous) => new SubscribeRetry(previous.Failures + 1, DueAfter(SubscribeRetryDelay(previous.Failures + 1))));
        _logger.LogWarning("[Mqtt:{ClientId}] Subscribing to {Filter} failed (attempt {Attempt}): {Reason} Retrying in {Delay}.",
            _clientId, filter, retry.Failures, failure.Message, SubscribeRetryDelay(retry.Failures));
    }

    private long DueAfter(TimeSpan delay) =>
        _time.GetTimestamp() + (long)(delay.TotalSeconds * _time.TimestampFrequency);

    private static TimeSpan SubscribeRetryDelay(int failures) =>
        TimeSpan.FromSeconds(Math.Min(
            FirstSubscribeRetryDelay.TotalSeconds * Math.Pow(2, Math.Min(failures - 1, 16)),
            MaxSubscribeRetryDelay.TotalSeconds));

    private async Task OnMessageAsync(MqttApplicationMessageReceivedEventArgs args)
    {
        var topic = args.ApplicationMessage.Topic;
        if (topic is null) return;
        string payload;
        try
        {
            payload = args.ApplicationMessage.ConvertPayloadToString() ?? string.Empty;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Mqtt:{ClientId}] A payload on {Topic} could not be decoded and was dropped.", _clientId, topic);
            return;
        }

        if (_answersLateWill && _options.Will is { } will && topic == will.Topic && payload == will.Payload && _disposed == 0)
            AnswerLateWill();

        var inbound = new MqttInboundMessage(topic, payload) { Retain = args.ApplicationMessage.Retain };
        foreach (var subscription in _subscriptions.Values)
        {
            if (MqttTopicFilterComparer.Compare(topic, subscription.TopicFilter) != MqttTopicFilterCompareResult.IsMatch)
                continue;
            try
            {
                await subscription.Handler(inbound, _lifetimeCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Mqtt:{ClientId}] The handler for {Filter} failed on {Topic}.", _clientId, subscription.TopicFilter, topic);
            }
        }
    }

    private MqttClientOptions BuildClientOptions()
    {
        var builder = new MqttClientOptionsBuilder()
            .WithClientId(_clientId)
            .WithTcpServer(_options.Host, _options.Port)
            .WithProtocolVersion(_options.UseMqtt5 ? MqttProtocolVersion.V500 : MqttProtocolVersion.V311)
            .WithCleanSession()
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(15))
            .WithTimeout(TimeSpan.FromSeconds(15));
        if (!string.IsNullOrEmpty(_options.Username))
            builder.WithCredentials(_options.Username, _options.Password ?? string.Empty);
        if (_options.UseTls)
        {
            builder.WithTlsOptions(tls =>
            {
                tls.UseTls();
                if (_options.CaFilePath is { } caFile)
                {
                    var ca = X509CertificateLoader.LoadCertificateFromFile(caFile);
                    tls.WithCertificateValidationHandler(ctx => ChainsToCa(ctx.Certificate, ctx.Chain, ctx.SslPolicyErrors, ca));
                }
                else
                {
                    tls.WithCertificateValidationHandler(ctx => IsHostTrusted(ctx.Certificate, ctx.Chain, ctx.SslPolicyErrors));
                }
            });
        }

        if (_options.Will is { } will)
        {
            builder
                .WithWillTopic(will.Topic)
                .WithWillPayload(will.Payload)
                .WithWillQualityOfServiceLevel(ToQos(will.Reliability))
                .WithWillRetain(will.Retain);
        }

        return builder.Build();
    }

    private bool IsHostTrusted(X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        var full = certificate as X509Certificate2;
        if (certificate is null || full is not null)
            return _hostTlsTrust!.IsTrusted(full, chain, errors);
        using var copy = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        return _hostTlsTrust!.IsTrusted(copy, chain, errors);
    }

    internal static bool ChainsToCa(X509Certificate? certificate, X509Chain? presented, SslPolicyErrors errors, X509Certificate2 ca)
    {
        if (certificate is null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
            return false;

        using var chain = new X509Chain
        {
            ChainPolicy =
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                RevocationMode = X509RevocationMode.NoCheck,
            },
        };
        chain.ChainPolicy.CustomTrustStore.Add(ca);
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerAuthenticationOid));
        if (presented is not null)
        {
            chain.ChainPolicy.ExtraStore.AddRange(presented.ChainPolicy.ExtraStore);
            foreach (var element in presented.ChainElements.Skip(1))
                chain.ChainPolicy.ExtraStore.Add(element.Certificate);
        }

        if (certificate is X509Certificate2 server)
            return chain.Build(server);
        using var copy = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        return chain.Build(copy);
    }

    private static MqttQualityOfServiceLevel ToQos(MqttReliability reliability) => reliability switch
    {
        MqttReliability.AtLeastOnce => MqttQualityOfServiceLevel.AtLeastOnce,
        MqttReliability.ExactlyOnce => MqttQualityOfServiceLevel.ExactlyOnce,
        _ => MqttQualityOfServiceLevel.AtMostOnce,
    };

    private readonly record struct SubscribeRetry(int Failures, long DueAt);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[Mqtt:{ClientId}] The connect loop ended with an exception.")]
    private static partial void LogConnectLoopFailed(ILogger logger, Exception exception, string clientId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[Mqtt:{ClientId}] The disconnect did not complete.")]
    private static partial void LogDisconnectIncomplete(ILogger logger, Exception exception, string clientId);

    [LoggerMessage(Level = LogLevel.Information, Message = "[Mqtt:{ClientId}] Connected to the broker.")]
    private static partial void LogConnected(ILogger logger, string clientId);

    [LoggerMessage(Level = LogLevel.Information, Message = "[Mqtt:{ClientId}] Disconnected from the broker ({Reason}).")]
    private static partial void LogDisconnected(ILogger logger, Exception? exception, string clientId, MqttClientDisconnectReason reason);
}
