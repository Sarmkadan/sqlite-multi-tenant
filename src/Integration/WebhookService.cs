#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SqliteMultiTenant.Integration;

/// <summary>
/// Manages webhook delivery for asynchronous event notification.
/// Supports event filtering, retry logic, and delivery status tracking.
/// Webhooks are delivered to registered endpoints when events occur.
/// </summary>
public sealed class WebhookService
{
    /// <summary>
    /// Default timeout applied to the HTTP client used for webhook deliveries.
    /// </summary>
    private static readonly TimeSpan DefaultHttpTimeout = TimeSpan.FromSeconds(30);

    private readonly HttpClient _httpClient;
    private readonly ILogger<WebhookService> _logger;
    private readonly Dictionary<string, List<WebhookSubscription>> _subscriptions;
    private readonly SemaphoreSlim _semaphore;

    public WebhookService(ILogger<WebhookService> logger)
    {
        _logger = logger;
        _httpClient = new HttpClient { Timeout = DefaultHttpTimeout };
        _subscriptions = new Dictionary<string, List<WebhookSubscription>>();
        _semaphore = new SemaphoreSlim(1);
    }

    /// <summary>
    /// Creates a service that sends deliveries through the supplied handler; used by tests to stub HTTP.
    /// </summary>
    internal WebhookService(ILogger<WebhookService> logger, HttpMessageHandler handler)
    {
        _logger = logger;
        _httpClient = new HttpClient(handler, disposeHandler: false) { Timeout = DefaultHttpTimeout };
        _subscriptions = new Dictionary<string, List<WebhookSubscription>>();
        _semaphore = new SemaphoreSlim(1);
    }

    /// <summary>
    /// Registers a webhook subscription for specific event types.
    /// Returns subscription ID for future reference or cancellation.
    /// </summary>
    public async Task<string> SubscribeAsync(
        string eventType,
        string webhookUrl,
        Dictionary<string, string>? headers = null,
        string? secret = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(eventType);
        ArgumentException.ThrowIfNullOrEmpty(webhookUrl);

        try
        {
            await _semaphore.WaitAsync();

            var subscription = new WebhookSubscription
            {
                Id = Guid.NewGuid().ToString(),
                EventType = eventType,
                WebhookUrl = webhookUrl,
                Headers = headers ?? new Dictionary<string, string>(),
                Secret = secret,
                CreatedAt = DateTime.UtcNow,
                IsActive = true,
                FailureCount = 0
            };

            if (!_subscriptions.ContainsKey(eventType))
            {
                _subscriptions[eventType] = new List<WebhookSubscription>();
            }

            _subscriptions[eventType].Add(subscription);

            _logger.LogInformation("Webhook subscribed: {EventType} -> {WebhookUrl}", eventType, webhookUrl);
            return subscription.Id;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    /// <summary>
    /// Unsubscribes a webhook by its subscription ID.
    /// </summary>
    public async Task<bool> UnsubscribeAsync(string subscriptionId)
    {
        ArgumentException.ThrowIfNullOrEmpty(subscriptionId);

        try
        {
            await _semaphore.WaitAsync();

            foreach (var subscriptionList in _subscriptions.Values)
            {
                var subscription = subscriptionList.FirstOrDefault(s => s.Id == subscriptionId);
                if (subscription is not null)
                {
                    subscriptionList.Remove(subscription);
                    _logger.LogInformation("Webhook unsubscribed: {SubscriptionId}", subscriptionId);
                    return true;
                }
            }

            return false;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    /// <summary>
    /// Triggers webhook delivery for an event to all registered subscribers.
    /// Executes asynchronously with retry logic for failed deliveries.
    /// </summary>
    /// <param name="eventType">The event type whose subscribers receive the delivery.</param>
    /// <param name="eventData">The data serialised into the payload's Data field.</param>
    /// <param name="cancellationToken">Cancels in-flight requests and pending retry backoff. Cancellation throws <see cref="OperationCanceledException"/>.</param>
    public async Task TriggerWebhooksAsync(string eventType, object eventData, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(eventType);

        try
        {
            if (!_subscriptions.TryGetValue(eventType, out var subscriptions))
            {
                return;
            }

            var tasks = subscriptions
                .Where(s => s.IsActive)
                .Select(s => DeliverWebhookAsync(s, eventData, cancellationToken));

            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError("Webhook trigger error: {Message}", ex.Message);
        }
    }

    private async Task DeliverWebhookAsync(WebhookSubscription subscription, object eventData, CancellationToken cancellationToken)
    {
        const int maxAttempts = 3;
        TimeSpan delayBetweenRetries = TimeSpan.FromSeconds(5);
        string target = RedactUrl(subscription.WebhookUrl);

        // The body is built once per delivery so every retry sends identical bytes and signature;
        // receivers can deduplicate on DeliveryId. The attempt number travels in a header instead.
        var payload = new
        {
            DeliveryId = Guid.NewGuid().ToString(),
            EventType = subscription.EventType,
            Timestamp = DateTime.UtcNow,
            Data = eventData
        };

        var json = JsonSerializer.Serialize(payload);
        var signature = string.IsNullOrEmpty(subscription.Secret)
            ? null
            : GenerateHmacSignature(json, subscription.Secret);

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var content = new StringContent(json, Encoding.UTF8, "application/json");

                // Add headers
                foreach (var header in subscription.Headers)
                {
                    content.Headers.Add(header.Key, header.Value);
                }

                if (signature is not null)
                {
                    content.Headers.Add("X-Signature", signature);
                }

                using var request = new HttpRequestMessage(HttpMethod.Post, subscription.WebhookUrl) { Content = content };
                request.Headers.Add("X-Webhook-Attempt", attempt.ToString(CultureInfo.InvariantCulture));

                using var response = await _httpClient.SendAsync(request, cancellationToken);

                if (response.IsSuccessStatusCode)
                {
                    _logger.LogInformation(
                        "Webhook delivered: {EventType} to {WebhookTarget}",
                        subscription.EventType,
                        target);
                    subscription.LastDeliveryAt = DateTime.UtcNow;
                    subscription.ResetFailureCount();
                    return;
                }

                _logger.LogWarning(
                    "Webhook delivery failed: {EventType} to {WebhookTarget}, Status: {StatusCode}, Attempt: {Attempt}",
                    subscription.EventType,
                    target,
                    response.StatusCode,
                    attempt);

                if (attempt < maxAttempts)
                {
                    await Task.Delay(delayBetweenRetries, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Log the exception type only: exception messages can echo the request URL.
                _logger.LogError(
                    "Webhook delivery exception: {EventType} to {WebhookTarget}, ExceptionType: {ExceptionType}, Attempt: {Attempt}",
                    subscription.EventType,
                    target,
                    ex.GetType().Name,
                    attempt);

                if (attempt < maxAttempts)
                {
                    await Task.Delay(delayBetweenRetries, cancellationToken);
                }
            }
        }

        var failureCount = subscription.RecordFailure();
        _logger.LogError(
            "Webhook delivery failed after {MaxAttempts} attempts: {EventType} to {WebhookTarget}",
            maxAttempts,
            subscription.EventType,
            target);

        // Disable webhook after too many failures
        if (failureCount > 10)
        {
            subscription.Deactivate();
            _logger.LogWarning("Webhook disabled due to excessive failures: {Id}", subscription.Id);
        }
    }

    /// <summary>
    /// Reduces a webhook URL to scheme, host and path so query strings and user info, which may carry tokens, are never logged.
    /// </summary>
    private static string RedactUrl(string webhookUrl)
    {
        return Uri.TryCreate(webhookUrl, UriKind.Absolute, out var uri)
            ? $"{uri.Scheme}://{uri.Host}{uri.AbsolutePath}"
            : "<invalid-url>";
    }

    private string GenerateHmacSignature(string payload, string secret)
    {
        using (var hmac = new System.Security.Cryptography.HMACSHA256(Encoding.UTF8.GetBytes(secret)))
        {
            var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(payload));
            return Convert.ToHexString(hash);
        }
    }

    /// <summary>
    /// Verifies an HMAC-SHA256 signature for a payload using a secret key.
    /// </summary>
    /// <param name="payload">The payload to verify.</param>
    /// <param name="signature">The signature to verify against.</param>
    /// <param name="secret">The secret key used for signing.</param>
    /// <returns>True if the signature is valid; otherwise, false.</returns>
    public static bool VerifySignature(string payload, string signature, string secret)
    {
        ArgumentException.ThrowIfNullOrEmpty(payload);
        ArgumentException.ThrowIfNullOrEmpty(signature);
        ArgumentException.ThrowIfNullOrEmpty(secret);

        byte[] providedSignature;
        try
        {
            providedSignature = Convert.FromHexString(signature);
        }
        catch (FormatException)
        {
            return false;
        }

        using (var hmac = new System.Security.Cryptography.HMACSHA256(Encoding.UTF8.GetBytes(secret)))
        {
            var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(payload));
            if (providedSignature.Length != hash.Length)
            {
                return false;
            }

            return CryptographicOperations.FixedTimeEquals(hash, providedSignature);
        }
    }

    /// <summary>
    /// Gets all active subscriptions for an event type.
    /// </summary>
    public async Task<List<WebhookSubscription>> GetSubscriptionsAsync(string eventType)
    {
        ArgumentException.ThrowIfNullOrEmpty(eventType);

        try
        {
            await _semaphore.WaitAsync();

            if (_subscriptions.TryGetValue(eventType, out var subscriptions))
            {
                return subscriptions.Where(s => s.IsActive).ToList();
            }

            return new List<WebhookSubscription>();
        }
        finally
        {
            _semaphore.Release();
        }
    }
}

public sealed class WebhookSubscription
{
    private int _isActive;
    private int _failureCount;

    public string Id { get; set; } = string.Empty;
    public string EventType { get; set; } = string.Empty;
    public string WebhookUrl { get; set; } = string.Empty;
    public Dictionary<string, string> Headers { get; set; } = new();
    public string? Secret { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? LastDeliveryAt { get; set; }

    public bool IsActive
    {
        get => Volatile.Read(ref _isActive) != 0;
        set => Volatile.Write(ref _isActive, value ? 1 : 0);
    }

    public int FailureCount
    {
        get => Volatile.Read(ref _failureCount);
        set => Volatile.Write(ref _failureCount, value);
    }

    /// <summary>
    /// Atomically increments the failure count and returns the new value.
    /// </summary>
    internal int RecordFailure() => Interlocked.Increment(ref _failureCount);

    /// <summary>
    /// Atomically resets the failure count to zero after a successful delivery.
    /// </summary>
    internal void ResetFailureCount()
    {
        Interlocked.Exchange(ref _failureCount, 0);
    }

    /// <summary>
    /// Atomically marks the subscription inactive so it is skipped by future deliveries.
    /// </summary>
    internal void Deactivate()
    {
        Interlocked.Exchange(ref _isActive, 0);
    }

    /// <summary>
    /// Returns a summary of the subscription: ID, webhook URL, event type and active flag.
    /// Headers and the signing secret are intentionally omitted.
    /// </summary>
    /// <returns>A human-readable summary of the subscription.</returns>
    public override string ToString() => $"WebhookSubscription {{ Id = {Id}, WebhookUrl = {WebhookUrl}, EventType = {EventType}, IsActive = {IsActive} }}";
}
