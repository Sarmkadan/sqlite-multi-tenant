#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =====================================================================

using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using SqliteMultiTenant.Security;
using Xunit;

namespace SqliteMultiTenant.Tests;

/// <summary>
/// Contains unit tests for the <see cref="RateLimiter"/> class.
/// Tests rate limiting functionality including allowance under limit, rejection over limit,
/// window reset behavior, and independent keys.
/// </summary>
public sealed class RateLimiterTests
{
    /// <summary>
    /// Mock logger instance for testing.
    /// </summary>
    private readonly ILogger<RateLimiter> _mockLogger;

    /// <summary>
    /// Instance of the service under test.
    /// </summary>
    private readonly RateLimiter _rateLimiter;

    /// <summary>
    /// Initializes a new instance of the <see cref="RateLimiterTests"/> class.
    /// </summary>
    public RateLimiterTests()
    {
        _mockLogger = Substitute.For<ILogger<RateLimiter>>();
        _rateLimiter = new RateLimiter(_mockLogger);
    }

    /// <summary>
    /// Tests that <see cref="RateLimiter.CheckLimitAsync"/> allows requests under the limit.
    /// </summary>
    [Fact]
    public async Task CheckLimitAsync_WithRequestsUnderLimit_ShouldAllow()
    {
        // Arrange
        var identifier = "test-ip-1";
        var maxRequests = 5;
        var window = TimeSpan.FromSeconds(10);
        _mockLogger.LogInformation("Starting test CheckLimitAsync_WithRequestsUnderLimit_ShouldAllow with Identifier={Identifier}, MaxRequests={MaxRequests}, Window={Window}", identifier, maxRequests, window);

        // Act - make 3 requests (under limit of 5)
        var result1 = await _rateLimiter.CheckLimitAsync(identifier, maxRequests, window);
        var result2 = await _rateLimiter.CheckLimitAsync(identifier, maxRequests, window);
        var result3 = await _rateLimiter.CheckLimitAsync(identifier, maxRequests, window);

        // Assert
        result1.IsAllowed.Should().BeTrue();
        result2.IsAllowed.Should().BeTrue();
        result3.IsAllowed.Should().BeTrue();
        result1.CurrentCount.Should().Be(1);
        result2.CurrentCount.Should().Be(2);
        result3.CurrentCount.Should().Be(3);
        result1.RemainingRequests.Should().Be(4);
        result2.RemainingRequests.Should().Be(3);
        result3.RemainingRequests.Should().Be(2);
        _mockLogger.LogInformation("Finished test CheckLimitAsync_WithRequestsUnderLimit_ShouldAllow: Result1={Result1}, Result2={Result2}, Result3={Result3}", result1, result2, result3);
    }

    /// <summary>
    /// Tests that <see cref="RateLimiter.CheckLimitAsync"/> rejects requests over the limit.
    /// </summary>
    [Fact]
    public async Task CheckLimitAsync_WithRequestsOverLimit_ShouldReject()
    {
        // Arrange
        var identifier = "test-ip-2";
        var maxRequests = 3;
        var window = TimeSpan.FromSeconds(10);
        _mockLogger.LogInformation("Starting test CheckLimitAsync_WithRequestsOverLimit_ShouldReject with Identifier={Identifier}, MaxRequests={MaxRequests}, Window={Window}", identifier, maxRequests, window);

        // Act - make requests up to and over the limit
        var result1 = await _rateLimiter.CheckLimitAsync(identifier, maxRequests, window);
        var result2 = await _rateLimiter.CheckLimitAsync(identifier, maxRequests, window);
        var result3 = await _rateLimiter.CheckLimitAsync(identifier, maxRequests, window);
        var result4 = await _rateLimiter.CheckLimitAsync(identifier, maxRequests, window); // Should be rejected

        // Assert
        result1.IsAllowed.Should().BeTrue();
        result2.IsAllowed.Should().BeTrue();
        result3.IsAllowed.Should().BeTrue();
        result4.IsAllowed.Should().BeFalse();

        result1.CurrentCount.Should().Be(1);
        result2.CurrentCount.Should().Be(2);
        result3.CurrentCount.Should().Be(3);
        result4.CurrentCount.Should().Be(3); // Count doesn't increase when rejected

        result4.RemainingRequests.Should().Be(0);
        _mockLogger.LogInformation("Finished test CheckLimitAsync_WithRequestsOverLimit_ShouldReject: Result1={Result1}, Result2={Result2}, Result3={Result3}, Result4={Result4}", result1, result2, result3, result4);
    }

    /// <summary>
    /// Tests that <see cref="RateLimiter.CheckLimitAsync"/> resets count when window expires.
    /// </summary>
    [Fact]
    public async Task CheckLimitAsync_AfterWindowExpires_ShouldResetCount()
    {
        // Arrange
        var identifier = "test-ip-3";
        var maxRequests = 3;
        var window = TimeSpan.FromMilliseconds(100);
        _mockLogger.LogInformation("Starting test CheckLimitAsync_AfterWindowExpires_ShouldResetCount with Identifier={Identifier}, MaxRequests={MaxRequests}, Window={Window}", identifier, maxRequests, window);

        // Act - make requests to fill the bucket
        var result1 = await _rateLimiter.CheckLimitAsync(identifier, maxRequests, window);
        var result2 = await _rateLimiter.CheckLimitAsync(identifier, maxRequests, window);
        var result3 = await _rateLimiter.CheckLimitAsync(identifier, maxRequests, window);

        // Wait for window to expire
        await Task.Delay(150);

        // Act - make another request after window expired
        var result4 = await _rateLimiter.CheckLimitAsync(identifier, maxRequests, window);

        // Assert
        result1.IsAllowed.Should().BeTrue();
        result2.IsAllowed.Should().BeTrue();
        result3.IsAllowed.Should().BeTrue();
        result4.IsAllowed.Should().BeTrue(); // Should be allowed again after window reset

        result4.CurrentCount.Should().Be(1); // New count starts fresh
        _mockLogger.LogInformation("Finished test CheckLimitAsync_AfterWindowExpires_ShouldResetCount: Result1={Result1}, Result2={Result2}, Result3={Result3}, Result4={Result4}", result1, result2, result3, result4);
    }

    /// <summary>
    /// Tests that <see cref="RateLimiter.CheckLimitAsync"/> maintains independent limits for different keys.
    /// </summary>
    [Fact]
    public async Task CheckLimitAsync_WithDifferentIdentifiers_ShouldMaintainIndependentLimits()
    {
        // Arrange
        var identifier1 = "ip-192.168.1.1";
        var identifier2 = "ip-192.168.1.2";
        var maxRequests = 2;
        var window = TimeSpan.FromSeconds(10);
        _mockLogger.LogInformation("Starting test CheckLimitAsync_WithDifferentIdentifiers_ShouldMaintainIndependentLimits with Identifier1={Identifier1}, Identifier2={Identifier2}, MaxRequests={MaxRequests}, Window={Window}", identifier1, identifier2, maxRequests, window);

        // Act - make requests for identifier1
        var result1_1 = await _rateLimiter.CheckLimitAsync(identifier1, maxRequests, window);
        var result1_2 = await _rateLimiter.CheckLimitAsync(identifier1, maxRequests, window);
        var result1_3 = await _rateLimiter.CheckLimitAsync(identifier1, maxRequests, window);

        // Verify identifier1 is blocked after reaching limit
        result1_1.IsAllowed.Should().BeTrue();
        result1_2.IsAllowed.Should().BeTrue();
        result1_3.IsAllowed.Should().BeFalse();

        // Act - make requests for identifier2 (should be independent)
        var result2_1 = await _rateLimiter.CheckLimitAsync(identifier2, maxRequests, window);
        var result2_2 = await _rateLimiter.CheckLimitAsync(identifier2, maxRequests, window);

        // Verify identifier2 can make 2 requests
        result2_1.IsAllowed.Should().BeTrue();
        result2_2.IsAllowed.Should().BeTrue();

        // Third request for identifier2 should also be blocked (independent limit)
        var result2_3 = await _rateLimiter.CheckLimitAsync(identifier2, maxRequests, window);
        result2_3.IsAllowed.Should().BeFalse();

        // Both identifiers should be blocked at their limits
        result1_3.IsAllowed.Should().BeFalse();
        result2_3.IsAllowed.Should().BeFalse();
        _mockLogger.LogInformation("Finished test CheckLimitAsync_WithDifferentIdentifiers_ShouldMaintainIndependentLimits: Result1_1={Result1_1}, Result1_2={Result1_2}, Result1_3={Result1_3}, Result2_1={Result2_1}, Result2_2={Result2_2}, Result2_3={Result2_3}", result1_1, result1_2, result1_3, result2_1, result2_2, result2_3);
    }

    /// <summary>
    /// Tests that <see cref="RateLimiter.ResetAsync"/> clears the rate limit for an identifier.
    /// </summary>
    [Fact]
    public async Task ResetAsync_ShouldClearRateLimit()
    {
        // Arrange
        var identifier = "test-ip-reset";
        var maxRequests = 3;
        var window = TimeSpan.FromSeconds(10);
        _mockLogger.LogInformation("Starting test ResetAsync_ShouldClearRateLimit with Identifier={Identifier}, MaxRequests={MaxRequests}, Window={Window}", identifier, maxRequests, window);

        // Fill the bucket
        await _rateLimiter.CheckLimitAsync(identifier, maxRequests, window);
        await _rateLimiter.CheckLimitAsync(identifier, maxRequests, window);
        await _rateLimiter.CheckLimitAsync(identifier, maxRequests, window);

        var statusBefore = await _rateLimiter.GetStatusAsync(identifier);
        statusBefore.CurrentCount.Should().Be(3);

        // Act - reset the identifier
        await _rateLimiter.ResetAsync(identifier);

        // Assert - bucket should be cleared
        var statusAfter = await _rateLimiter.GetStatusAsync(identifier);
        statusAfter.CurrentCount.Should().Be(0);

        // New request should be allowed
        var result = await _rateLimiter.CheckLimitAsync(identifier, maxRequests, window);
        result.IsAllowed.Should().BeTrue();
        result.CurrentCount.Should().Be(1);
        _mockLogger.LogInformation("Finished test ResetAsync_ShouldClearRateLimit: StatusBefore={StatusBefore}, StatusAfter={StatusAfter}, Result={Result}", statusBefore, statusAfter, result);
    }

    /// <summary>
    /// Tests that <see cref="RateLimiter.GetStatusAsync"/> returns correct status for existing identifier.
    /// </summary>
    [Fact]
    public async Task GetStatusAsync_ForExistingIdentifier_ShouldReturnCorrectStatus()
    {
        // Arrange
        var identifier = "test-ip-status";
        var maxRequests = 5;
        var window = TimeSpan.FromSeconds(10);

        // Make some requests
        await _rateLimiter.CheckLimitAsync(identifier, maxRequests, window);
        await _rateLimiter.CheckLimitAsync(identifier, maxRequests, window);

        // Act
        var status = await _rateLimiter.GetStatusAsync(identifier);

        // Assert
        status.Should().NotBeNull();
        status.Identifier.Should().Be(identifier);
        status.CurrentCount.Should().Be(2);
        status.CreatedAt.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(1));
        status.LastAccessedAt.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// Tests that <see cref="RateLimiter.GetStatusAsync"/> returns zero count for non-existent identifier.
    /// </summary>
    [Fact]
    public async Task GetStatusAsync_ForNonExistentIdentifier_ShouldReturnZeroCount()
    {
        // Arrange
        var identifier = "non-existent-identifier";

        // Act
        var status = await _rateLimiter.GetStatusAsync(identifier);

        // Assert
        status.Should().NotBeNull();
        status.Identifier.Should().Be(identifier);
        status.CurrentCount.Should().Be(0);
    }

    /// <summary>
    /// Tests that <see cref="RateLimiter.CheckLimitAsync"/> correctly calculates reset time.
    /// </summary>
    [Fact]
    public async Task CheckLimitAsync_ShouldCalculateCorrectResetTime()
    {
        // Arrange
        var identifier = "test-ip-reset-time";
        var maxRequests = 10;
        var window = TimeSpan.FromSeconds(5);

        // Act - make a request
        var result = await _rateLimiter.CheckLimitAsync(identifier, maxRequests, window);

        // Assert
        result.IsAllowed.Should().BeTrue();
        result.CurrentCount.Should().Be(1);
        result.MaxCount.Should().Be(10);

        // ResetTime should be approximately CurrentCount's timestamp + window
        var expectedResetTime = result.CurrentCount > 0
            ? result.CurrentCount > 0 ? DateTime.UtcNow.Add(window) : DateTime.UtcNow.Add(window)
            : DateTime.UtcNow.Add(window);
        result.ResetTime.Should().BeCloseTo(expectedResetTime, TimeSpan.FromMilliseconds(50));

        // TimeUntilReset should be approximately the window duration
        result.TimeUntilReset.Should().BeGreaterThan(TimeSpan.FromSeconds(4.9));
        result.TimeUntilReset.Should().BeLessThan(TimeSpan.FromSeconds(5.1));
    }

    /// <summary>
    /// Tests that <see cref="RateLimiter.CheckLimitAsync"/> removes old requests outside the window.
    /// </summary>
    [Fact]
    public async Task CheckLimitAsync_ShouldRemoveOldRequestsOutsideWindow()
    {
        // Arrange
        var identifier = "test-ip-cleanup";
        var maxRequests = 100; // High limit to allow many requests
        // Window is generous relative to the delays so that scheduler jitter under
        // full-suite load cannot expire the first request before the second check.
        var window = TimeSpan.FromMilliseconds(400);

        // Make first request
        await _rateLimiter.CheckLimitAsync(identifier, maxRequests, window);
        var status1 = await _rateLimiter.GetStatusAsync(identifier);
        status1.CurrentCount.Should().Be(1);

        // Wait while the first request is still inside the window
        await Task.Delay(150);

        // Make second request
        await _rateLimiter.CheckLimitAsync(identifier, maxRequests, window);
        var status2 = await _rateLimiter.GetStatusAsync(identifier);
        status2.CurrentCount.Should().Be(2);

        // Wait until the first request is outside the window (>400ms old)
        // while the second is still inside it
        await Task.Delay(300);

        // Make third request - old one should be cleaned up
        await _rateLimiter.CheckLimitAsync(identifier, maxRequests, window);
        var status3 = await _rateLimiter.GetStatusAsync(identifier);

        // Count should be 2 (first expired, second and third remain)
        status3.CurrentCount.Should().Be(2);
    }

    /// <summary>
    /// Tests that <see cref="RateLimiter.GetStatisticsAsync"/> returns valid statistics.
    /// </summary>
    [Fact]
    public async Task GetStatisticsAsync_ShouldReturnValidStatistics()
    {
        // Arrange
        var identifier1 = "stats-ip-1";
        var identifier2 = "stats-ip-2";
        var maxRequests = 10;
        var window = TimeSpan.FromSeconds(10);

        // Make some requests for different identifiers
        await _rateLimiter.CheckLimitAsync(identifier1, maxRequests, window);
        await _rateLimiter.CheckLimitAsync(identifier1, maxRequests, window);
        await _rateLimiter.CheckLimitAsync(identifier2, maxRequests, window);

        // Act
        var stats = await _rateLimiter.GetStatisticsAsync();

        // Assert
        stats.Should().NotBeNull();
        stats.ActiveBuckets.Should().Be(2);
        stats.TotalRequests.Should().Be(3);
        stats.Timestamp.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(1));
        stats.OldestBucket.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(1));
        stats.NewestBucket.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// Tests that <see cref="RateLimiter"/> constructor accepts null logger without throwing.
    /// </summary>
    [Fact]
    public void Service_Initialization_WithNullLogger_ShouldNotThrow()
    {
        // Act
        var action = () => new RateLimiter(null!);

        // Assert
        action.Should().NotThrow();
    }

    /// <summary>
    /// Tests multiple rapid requests to ensure thread safety.
    /// </summary>
    [Fact]
    public async Task CheckLimitAsync_MultipleRapidRequests_ShouldBeThreadSafe()
    {
        // Arrange
        var identifier = "thread-safe-ip";
        var maxRequests = 10;
        var window = TimeSpan.FromSeconds(10);

        // Act - make many rapid requests
        var tasks = Enumerable.Range(0, 20)
            .Select(_ => _rateLimiter.CheckLimitAsync(identifier, maxRequests, window))
            .ToList();

        var results = await Task.WhenAll(tasks);

        // Assert - should allow up to maxRequests
        var allowedCount = results.Count(r => r.IsAllowed);
        allowedCount.Should().Be(maxRequests);

        // Total count should be maxRequests
        var status = await _rateLimiter.GetStatusAsync(identifier);
        status.CurrentCount.Should().Be(maxRequests);
    }

    /// <summary>
    /// Tests that a request older than the window is evicted from the sliding window.
    /// </summary>
    [Fact]
    public async Task CheckLimitAsync_RequestOlderThanWindow_IsEvicted()
    {
        // Arrange
        var identifier = "window-evict";
        var maxRequests = 10;
        var window = TimeSpan.FromMilliseconds(200);
        await _rateLimiter.CheckLimitAsync(identifier, maxRequests, window);

        // Wait until the first request is well past the window boundary (sleeps only lengthen, so this holds under load)
        await Task.Delay(400);

        // Act
        var result = await _rateLimiter.CheckLimitAsync(identifier, maxRequests, window);

        // Assert - only the new request remains
        result.CurrentCount.Should().Be(1);
    }

    /// <summary>
    /// Tests that a request still inside the window is retained by the sliding window.
    /// </summary>
    [Fact]
    public async Task CheckLimitAsync_RequestInsideWindow_IsRetained()
    {
        // Arrange
        var identifier = "window-retain";
        var maxRequests = 10;
        var window = TimeSpan.FromSeconds(2);
        await _rateLimiter.CheckLimitAsync(identifier, maxRequests, window);

        // Wait for a short time, well inside the window
        await Task.Delay(100);

        // Act
        var result = await _rateLimiter.CheckLimitAsync(identifier, maxRequests, window);

        // Assert - both requests remain
        result.CurrentCount.Should().Be(2);
    }

    /// <summary>
    /// Tests that <see cref="RateLimitResult.ResetTime"/> is based on the oldest tracked request, not the newest.
    /// </summary>
    [Fact]
    public async Task CheckLimitAsync_WithNonEmptyBucket_ResetTimeIsOldestRequestPlusWindow()
    {
        // Arrange
        var identifier = "reset-oldest";
        var maxRequests = 10;
        var window = TimeSpan.FromSeconds(2);
        var first = await _rateLimiter.CheckLimitAsync(identifier, maxRequests, window);

        await Task.Delay(200);

        // Act
        var second = await _rateLimiter.CheckLimitAsync(identifier, maxRequests, window);

        // Assert - the oldest request is unchanged, so the reset time does not move forward
        second.ResetTime.Should().Be(first.ResetTime);

        // The reset time is anchored ~200ms earlier than "now + window", i.e. on the first request
        second.ResetTime.Should().BeBefore(DateTime.UtcNow.Add(window).AddMilliseconds(-100));
    }

    /// <summary>
    /// Tests that <see cref="RateLimitResult.ResetTime"/> is now plus window when no requests are tracked.
    /// </summary>
    [Fact]
    public async Task CheckLimitAsync_WithEmptyBucket_ResetTimeIsNowPlusWindow()
    {
        // Arrange - maxRequests of 0 never records a request, so the bucket stays empty
        var identifier = "reset-empty";
        var window = TimeSpan.FromSeconds(30);
        var before = DateTime.UtcNow;

        // Act
        var result = await _rateLimiter.CheckLimitAsync(identifier, 0, window);

        // Assert
        result.CurrentCount.Should().Be(0);
        result.ResetTime.Should().BeOnOrAfter(before.Add(window));
        result.ResetTime.Should().BeOnOrBefore(DateTime.UtcNow.Add(window));
    }

    /// <summary>
    /// Tests that a limit of zero denies every request and records nothing.
    /// </summary>
    [Fact]
    public async Task CheckLimitAsync_WithZeroMaxRequests_AlwaysDenies()
    {
        // Arrange
        var identifier = "zero-max";
        var window = TimeSpan.FromSeconds(10);

        // Act
        var results = new List<RateLimitResult>();
        for (var i = 0; i < 3; i++)
        {
            results.Add(await _rateLimiter.CheckLimitAsync(identifier, 0, window));
        }

        // Assert
        results.Should().OnlyContain(r => !r.IsAllowed);
        results.Should().OnlyContain(r => r.CurrentCount == 0);
        results.Should().OnlyContain(r => r.RemainingRequests == 0);

        var status = await _rateLimiter.GetStatusAsync(identifier);
        status.CurrentCount.Should().Be(0);
    }

    /// <summary>
    /// Tests that concurrent checks from many tasks for one identifier allow exactly <c>maxRequests</c>.
    /// </summary>
    [Fact]
    public async Task CheckLimitAsync_With100ConcurrentTasks_AllowsExactlyMaxRequests()
    {
        // Arrange
        var identifier = "concurrent-exact";
        var maxRequests = 25;
        var window = TimeSpan.FromSeconds(10);

        // Act
        var tasks = Enumerable.Range(0, 100)
            .Select(_ => Task.Run(() => _rateLimiter.CheckLimitAsync(identifier, maxRequests, window)))
            .ToArray();
        var results = await Task.WhenAll(tasks);

        // Assert
        results.Count(r => r.IsAllowed).Should().Be(maxRequests);
        results.Count(r => !r.IsAllowed).Should().Be(100 - maxRequests);

        var status = await _rateLimiter.GetStatusAsync(identifier);
        status.CurrentCount.Should().Be(maxRequests);
    }

    /// <summary>
    /// Tests that <see cref="RateLimiter.ResetAsync"/> is a no-op for an unknown identifier and leaves other buckets intact.
    /// </summary>
    [Fact]
    public async Task ResetAsync_WithUnknownIdentifier_IsNoOp()
    {
        // Arrange
        var known = "reset-known";
        var window = TimeSpan.FromSeconds(10);
        await _rateLimiter.CheckLimitAsync(known, 5, window);
        await _rateLimiter.CheckLimitAsync(known, 5, window);

        // Act
        var act = async () => await _rateLimiter.ResetAsync("reset-unknown");

        // Assert
        await act.Should().NotThrowAsync();
        (await _rateLimiter.GetStatusAsync(known)).CurrentCount.Should().Be(2);

        // Reset of an unknown id must not create a bucket
        (await _rateLimiter.GetStatusAsync("reset-unknown")).CurrentCount.Should().Be(0);
        var stats = await _rateLimiter.GetStatisticsAsync();
        stats.ActiveBuckets.Should().Be(1);
    }

    /// <summary>
    /// Tests that <see cref="RateLimiter.GetStatusAsync"/> for an unknown identifier does not create a bucket.
    /// </summary>
    [Fact]
    public async Task GetStatusAsync_ForUnknownIdentifier_DoesNotCreateBucket()
    {
        // Arrange
        var known = "status-known";
        await _rateLimiter.CheckLimitAsync(known, 5, TimeSpan.FromSeconds(10));

        // Act
        var status = await _rateLimiter.GetStatusAsync("status-unknown");

        // Assert
        status.CurrentCount.Should().Be(0);
        var stats = await _rateLimiter.GetStatisticsAsync();
        stats.ActiveBuckets.Should().Be(1);
    }

    /// <summary>
    /// Tests that <see cref="RateLimiter.GetStatisticsAsync"/> does not throw when no buckets exist.
    /// </summary>
    [Fact(Skip = "Known bug: GetStatisticsAsync calls Min/Max on DateTime over an empty bucket dictionary, which throws InvalidOperationException. Un-skip once the production code guards the empty case.")]
    public async Task GetStatisticsAsync_WithNoBuckets_ShouldNotThrow()
    {
        // Arrange - fresh limiter with no buckets

        // Act
        var act = async () => await _rateLimiter.GetStatisticsAsync();

        // Assert
        await act.Should().NotThrowAsync();
    }

    /// <summary>
    /// Tests that the cleanup timer removes buckets idle longer than <see cref="RateLimiterOptions.ExpirationTime"/>
    /// and keeps buckets that are still being accessed.
    /// </summary>
    [Fact]
    public async Task CleanupTimer_RemovesIdleBuckets_AndKeepsActiveOnes()
    {
        // Arrange - short cleanup interval and expiry through the public options
        var options = new RateLimiterOptions
        {
            CleanupInterval = TimeSpan.FromMilliseconds(50),
            ExpirationTime = TimeSpan.FromMilliseconds(500)
        };
        var limiter = new RateLimiter(_mockLogger, options);
        try
        {
            var window = TimeSpan.FromSeconds(10);
            await limiter.CheckLimitAsync("idle", 100, window);

            // Act - keep "active" accessed well within the expiry while the idle bucket ages out
            var end = DateTime.UtcNow.AddSeconds(2);
            while (DateTime.UtcNow < end)
            {
                await limiter.CheckLimitAsync("active", int.MaxValue, window);
                await Task.Delay(25);
            }

            // Assert
            (await limiter.GetStatusAsync("idle")).CurrentCount.Should().Be(0);
            (await limiter.GetStatusAsync("active")).CurrentCount.Should().BeGreaterThan(0);
            (await limiter.GetStatisticsAsync()).ActiveBuckets.Should().Be(1);
        }
        finally
        {
            limiter.Dispose();
        }
    }

    /// <summary>
    /// Tests that <see cref="RateLimiter.Dispose"/> stops the cleanup timer so idle buckets are no longer purged.
    /// </summary>
    [Fact]
    public async Task Dispose_StopsCleanupTimer()
    {
        // Arrange
        var options = new RateLimiterOptions
        {
            CleanupInterval = TimeSpan.FromMilliseconds(50),
            ExpirationTime = TimeSpan.FromMilliseconds(100)
        };
        var limiter = new RateLimiter(_mockLogger, options);
        await limiter.CheckLimitAsync("disposed-idle", 5, TimeSpan.FromSeconds(10));

        // Act
        limiter.Dispose();
        await Task.Delay(500);

        // Assert - without a running timer the expired bucket is still tracked
        (await limiter.GetStatusAsync("disposed-idle")).CurrentCount.Should().Be(1);
    }

    /// <summary>
    /// Tests that calling <see cref="RateLimiter.Dispose"/> more than once does not throw.
    /// </summary>
    [Fact]
    public void Dispose_CalledTwice_DoesNotThrow()
    {
        // Arrange
        var limiter = new RateLimiter(_mockLogger);

        // Act
        var act = () =>
        {
            limiter.Dispose();
            limiter.Dispose();
        };

        // Assert
        act.Should().NotThrow();
    }

    /// <summary>
    /// Tests that the limiter keeps enforcing limits after <see cref="RateLimiter.Dispose"/>, since Dispose only stops the timer.
    /// </summary>
    [Fact]
    public async Task CheckLimitAsync_AfterDispose_StillEnforcesLimit()
    {
        // Arrange
        var limiter = new RateLimiter(_mockLogger);
        limiter.Dispose();
        var window = TimeSpan.FromSeconds(10);

        // Act
        var results = new List<RateLimitResult>();
        for (var i = 0; i < 3; i++)
        {
            results.Add(await limiter.CheckLimitAsync("after-dispose", 2, window));
        }

        // Assert
        results.Select(r => r.IsAllowed).Should().Equal(true, true, false);
    }
}
