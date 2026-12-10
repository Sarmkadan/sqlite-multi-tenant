#nullable enable
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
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
}
