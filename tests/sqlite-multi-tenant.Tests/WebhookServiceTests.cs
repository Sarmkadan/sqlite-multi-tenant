#nullable enable
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using SqliteMultiTenant.Integration;
using Xunit;

namespace SqliteMultiTenant.Tests.Integration;

/// <summary>
/// Contains unit tests for the static WebhookService.VerifySignature method.
/// Tests cover valid signatures in both hex casings, tampered payloads, malformed and wrong-length signatures.
/// </summary>
public class WebhookServiceTests
{
    private const string Secret = "webhook-test-secret";
    private const string Payload = "{\"event\":\"tenant.created\",\"tenantId\":\"abc\"}";

    /// <summary>
    /// Computes the uppercase hex HMAC-SHA256 of the payload using the secret, matching the signing scheme.
    /// </summary>
    private static string ComputeSignature(string payload, string secret)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload)));
    }

    /// <summary>
    /// Tests that a correct uppercase hex signature is accepted.
    /// </summary>
    [Fact]
    public void VerifySignature_WithValidUppercaseSignature_ReturnsTrue()
    {
        // Arrange
        var signature = ComputeSignature(Payload, Secret);

        // Act
        var isValid = WebhookService.VerifySignature(Payload, signature, Secret);

        // Assert
        isValid.Should().BeTrue();
    }

    /// <summary>
    /// Tests that a correct lowercase hex signature is accepted.
    /// </summary>
    [Fact]
    public void VerifySignature_WithValidLowercaseSignature_ReturnsTrue()
    {
        // Arrange
        var signature = ComputeSignature(Payload, Secret).ToLowerInvariant();

        // Act
        var isValid = WebhookService.VerifySignature(Payload, signature, Secret);

        // Assert
        isValid.Should().BeTrue();
    }

    /// <summary>
    /// Tests that a signature computed over a different payload is rejected.
    /// </summary>
    [Fact]
    public void VerifySignature_WithTamperedPayload_ReturnsFalse()
    {
        // Arrange
        var signature = ComputeSignature(Payload, Secret);
        var tamperedPayload = Payload.Replace("abc", "xyz");

        // Act
        var isValid = WebhookService.VerifySignature(tamperedPayload, signature, Secret);

        // Assert
        isValid.Should().BeFalse();
    }

    /// <summary>
    /// Tests that a signature computed with a different secret is rejected.
    /// </summary>
    [Fact]
    public void VerifySignature_WithWrongSecret_ReturnsFalse()
    {
        // Arrange
        var signature = ComputeSignature(Payload, "some-other-secret");

        // Act
        var isValid = WebhookService.VerifySignature(Payload, signature, Secret);

        // Assert
        isValid.Should().BeFalse();
    }

    /// <summary>
    /// Tests that a signature containing non-hex characters is rejected without throwing.
    /// </summary>
    [Fact]
    public void VerifySignature_WithNonHexSignature_ReturnsFalse()
    {
        // Arrange
        var signature = new string('z', 64);

        // Act
        var isValid = WebhookService.VerifySignature(Payload, signature, Secret);

        // Assert
        isValid.Should().BeFalse();
    }

    /// <summary>
    /// Tests that a signature with an odd number of hex digits is rejected without throwing.
    /// </summary>
    [Fact]
    public void VerifySignature_WithOddLengthHex_ReturnsFalse()
    {
        // Arrange
        var signature = ComputeSignature(Payload, Secret)[..63];

        // Act
        var isValid = WebhookService.VerifySignature(Payload, signature, Secret);

        // Assert
        isValid.Should().BeFalse();
    }

    /// <summary>
    /// Tests that a valid hex signature shorter than the HMAC-SHA256 digest is rejected.
    /// </summary>
    [Fact]
    public void VerifySignature_WithWrongLength_ReturnsFalse()
    {
        // Arrange
        var signature = ComputeSignature(Payload, Secret)[..32];

        // Act
        var isValid = WebhookService.VerifySignature(Payload, signature, Secret);

        // Assert
        isValid.Should().BeFalse();
    }

    /// <summary>
    /// Tests that a valid hex signature longer than the HMAC-SHA256 digest is rejected.
    /// </summary>
    [Fact]
    public void VerifySignature_WithSignatureLongerThanDigest_ReturnsFalse()
    {
        // Arrange
        var signature = ComputeSignature(Payload, Secret) + "00";

        // Act
        var isValid = WebhookService.VerifySignature(Payload, signature, Secret);

        // Assert
        isValid.Should().BeFalse();
    }

    private const string EventType = "tenant.created";
    private const string WebhookUrl = "https://hooks.example.test/receive?token=query-secret";
    private const string SigningSecret = "delivery-signing-secret";

    /// <summary>
    /// Stub handler that records what each delivery attempt sent and answers with the status chosen for that call number (1-based).
    /// </summary>
    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<int, HttpStatusCode> _statusFor;

        public RecordingHandler(Func<int, HttpStatusCode> statusFor)
        {
            _statusFor = statusFor;
        }

        public List<CapturedRequest> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            request.Content.Headers.TryGetValues("X-Signature", out var signatures);
            request.Headers.TryGetValues("X-Webhook-Attempt", out var attempts);

            Requests.Add(new CapturedRequest(body, attempts?.SingleOrDefault(), signatures?.SingleOrDefault()));
            return new HttpResponseMessage(_statusFor(Requests.Count));
        }
    }

    private sealed record CapturedRequest(string Body, string? Attempt, string? Signature);

    /// <summary>
    /// Tests that a delivery which fails twice is retried and stops once the server accepts it.
    /// </summary>
    [Fact]
    public async Task TriggerWebhooksAsync_WhenServerFailsTwice_RetriesUntilSuccess()
    {
        // Arrange
        var handler = new RecordingHandler(call => call < 3 ? HttpStatusCode.InternalServerError : HttpStatusCode.OK);
        var service = new WebhookService(NullLogger<WebhookService>.Instance, handler);
        await service.SubscribeAsync(EventType, WebhookUrl);

        // Act
        await service.TriggerWebhooksAsync(EventType, new { TenantId = "abc" });

        // Assert
        handler.Requests.Select(r => r.Attempt).Should().Equal("1", "2", "3");
        var subscription = (await service.GetSubscriptionsAsync(EventType)).Single();
        subscription.FailureCount.Should().Be(0);
        subscription.LastDeliveryAt.Should().NotBeNull();
    }

    /// <summary>
    /// Tests that every retry of one delivery sends the same body and signature, so receivers can deduplicate it.
    /// </summary>
    [Fact]
    public async Task TriggerWebhooksAsync_AcrossRetries_SendsIdenticalBodyAndSignature()
    {
        // Arrange
        var handler = new RecordingHandler(call => call < 3 ? HttpStatusCode.InternalServerError : HttpStatusCode.OK);
        var service = new WebhookService(NullLogger<WebhookService>.Instance, handler);
        await service.SubscribeAsync(EventType, WebhookUrl, secret: SigningSecret);

        // Act
        await service.TriggerWebhooksAsync(EventType, new { TenantId = "abc" });

        // Assert
        handler.Requests.Should().HaveCount(3);
        handler.Requests.Select(r => r.Body).Distinct().Should().HaveCount(1);
        handler.Requests.Select(r => r.Signature).Distinct().Should().HaveCount(1);
        handler.Requests.Should().OnlyContain(r => WebhookService.VerifySignature(r.Body, r.Signature!, SigningSecret));
    }

    /// <summary>
    /// Tests that cancelling during the retry backoff stops the delivery and throws OperationCanceledException.
    /// </summary>
    [Fact]
    public async Task TriggerWebhooksAsync_WhenCancelledDuringBackoff_ThrowsAndSkipsRetry()
    {
        // Arrange
        using var cts = new CancellationTokenSource();
        var handler = new RecordingHandler(_ =>
        {
            // Cancel after the first failed attempt, so the service is about to wait out its backoff.
            cts.Cancel();
            return HttpStatusCode.InternalServerError;
        });
        var service = new WebhookService(NullLogger<WebhookService>.Instance, handler);
        await service.SubscribeAsync(EventType, WebhookUrl);

        // Act
        var act = () => service.TriggerWebhooksAsync(EventType, new { TenantId = "abc" }, cts.Token);

        // Assert
        await act.Should().ThrowAsync<OperationCanceledException>();
        handler.Requests.Should().HaveCount(1);
    }

    /// <summary>
    /// Tests that a subscription is deactivated once its failure count exceeds ten.
    /// </summary>
    [Fact]
    public async Task TriggerWebhooksAsync_WhenFailuresExceedTen_DisablesSubscription()
    {
        // Arrange
        // Start at the threshold so one exhausted delivery pushes the count past 10 without waiting through ten backoff cycles.
        var handler = new RecordingHandler(_ => HttpStatusCode.ServiceUnavailable);
        var service = new WebhookService(NullLogger<WebhookService>.Instance, handler);
        await service.SubscribeAsync(EventType, WebhookUrl);
        var subscription = (await service.GetSubscriptionsAsync(EventType)).Single();
        subscription.FailureCount = 10;

        // Act
        await service.TriggerWebhooksAsync(EventType, new { TenantId = "abc" });

        // Assert
        subscription.FailureCount.Should().Be(11);
        subscription.IsActive.Should().BeFalse();
        (await service.GetSubscriptionsAsync(EventType)).Should().BeEmpty();
    }
}
