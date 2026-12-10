#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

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
    public async Task TriggerWebhooksAsync(string eventType, object eventData)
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
                .Select(s => DeliverWebhookAsync(s, eventData));

            await Task.WhenAll(tasks);
        }
        catch (Exception ex)
        {
            _logger.LogError("Webhook trigger error: {Message}", ex.Message);
        }
    }

    private async Task DeliverWebhookAsync(WebhookSubscription subscription, object eventData)
    {
        int maxAttempts = 3;
        int attempt = 0;
        TimeSpan delayBetweenRetries = TimeSpan.FromSeconds(5);

        while (attempt < maxAttempts)
        {
            try
            {
                attempt++;

                var payload = new
                {
                    EventType = subscription.EventType,
                    Timestamp = DateTime.UtcNow,
                    Data = eventData,
                    Attempt = attempt
                };

                var json = JsonSerializer.Serialize(payload);
                var content = new StringContent(json, Encoding.UTF8, "application/json");

                // Add headers
                foreach (var header in subscription.Headers)
                {
                    content.Headers.Add(header.Key, header.Value);
                }

                // Add signature if secret is configured
                if (!string.IsNullOrEmpty(subscription.Secret))
                {
                    var signature = GenerateHmacSignature(json, subscription.Secret);
                    content.Headers.Add("X-Signature", signature);
                }

                var response = await _httpClient.PostAsync(subscription.WebhookUrl, content);

                if (response.IsSuccessStatusCode)
                {
                    _logger.LogInformation(
                        $"Webhook delivered: {subscription.EventType} to {subscription.WebhookUrl}");
                    subscription.LastDeliveryAt = DateTime.UtcNow;
                    subscription.FailureCount = 0;
                    return;
                }

                _logger.LogWarning(
                    $"Webhook delivery failed: {subscription.EventType}, Status: {response.StatusCode}, Attempt: {attempt}");

                if (attempt < maxAttempts)
                {
                    await Task.Delay(delayBetweenRetries);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    $"Webhook delivery exception: {subscription.EventType}, Error: {ex.Message}, Attempt: {attempt}");

                if (attempt < maxAttempts)
                {
                    await Task.Delay(delayBetweenRetries);
                }
            }
        }

        subscription.FailureCount++;
        _logger.LogError(
            $"Webhook delivery failed after {maxAttempts} attempts: {subscription.EventType}");

        // Disable webhook after too many failures
        if (subscription.FailureCount > 10)
        {
            subscription.IsActive = false;
            _logger.LogWarning("Webhook disabled due to excessive failures: {Id}", subscription.Id);
        }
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
    public string Id { get; set; } = string.Empty;
    public string EventType { get; set; } = string.Empty;
    public string WebhookUrl { get; set; } = string.Empty;
    public Dictionary<string, string> Headers { get; set; } = new();
    public string? Secret { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? LastDeliveryAt { get; set; }
    public bool IsActive { get; set; }
    public int FailureCount { get; set; }

    /// <summary>
    /// Returns a summary of the subscription: ID, webhook URL, event type and active flag.
    /// Headers and the signing secret are intentionally omitted.
    /// </summary>
    /// <returns>A human-readable summary of the subscription.</returns>
    public override string ToString() => $"WebhookSubscription {{ Id = {Id}, WebhookUrl = {WebhookUrl}, EventType = {EventType}, IsActive = {IsActive} }}";
}
