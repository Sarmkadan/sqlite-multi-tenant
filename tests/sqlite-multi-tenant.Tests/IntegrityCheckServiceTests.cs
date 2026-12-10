#nullable enable
using System.Data.SQLite;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using SqliteMultiTenant.Models;
using SqliteMultiTenant.Services;
using Xunit;

namespace SqliteMultiTenant.Tests;

/// <summary>
/// Tests for <see cref="IntegrityCheckService"/> batch checks: parallelism limits, result ordering and cancellation.
/// Each tenant points at a real, empty SQLite file in a temporary directory.
/// </summary>
public sealed class IntegrityCheckServiceTests : IDisposable
{
    private readonly string _directory;
    private readonly ITenantService _tenantService;
    private readonly IntegrityCheckService _service;

    public IntegrityCheckServiceTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "integrity-check-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);

        _tenantService = Substitute.For<ITenantService>();
        _service = new IntegrityCheckService(_tenantService, Substitute.For<ILogger<IntegrityCheckService>>());
    }

    [Fact]
    public async Task CheckTenantsIntegrityAsync_WithParallelism_NeverExceedsMaxDegreeOfParallelism()
    {
        // Arrange
        const int maxDegree = 3;
        var tenantIds = Enumerable.Range(0, 12).Select(i => $"tenant-{i}").ToList();
        var gate = new object();
        var inFlight = 0;
        var peak = 0;

        StubTenants(tenantIds, async (_, cancellationToken) =>
        {
            lock (gate)
            {
                inFlight++;
                peak = Math.Max(peak, inFlight);
            }

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
            }
            finally
            {
                lock (gate)
                {
                    inFlight--;
                }
            }
        });

        // Act
        var results = await _service.CheckTenantsIntegrityAsync(tenantIds, maxDegree);

        // Assert
        peak.Should().BeLessThanOrEqualTo(maxDegree);
        peak.Should().BeGreaterThan(1, "the parallel branch should actually run tenants concurrently");
        results.Should().HaveCount(tenantIds.Count);
        results.Select(r => r.TenantId).Should().Equal(tenantIds);
        results.Should().OnlyContain(r => r.IsOk);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task CheckTenantsIntegrityAsync_WhenCancelledMidRun_ThrowsOperationCanceledException(int maxDegree)
    {
        // Arrange
        using var cancellationSource = new CancellationTokenSource();
        var tenantIds = Enumerable.Range(0, 10).Select(i => $"tenant-{i}").ToList();

        StubTenants(tenantIds, async (_, cancellationToken) =>
        {
            cancellationSource.Cancel();
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
        });

        // Act
        var act = () => _service.CheckTenantsIntegrityAsync(tenantIds, maxDegree, cancellationSource.Token);

        // Assert
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    public void Dispose()
    {
        SQLiteConnection.ClearAllPools();
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private void StubTenants(IEnumerable<string> tenantIds, Func<string, CancellationToken, Task>? onLookup = null)
    {
        foreach (var tenantId in tenantIds)
        {
            var tenant = new Tenant
            {
                TenantId = tenantId,
                Name = tenantId,
                DatabasePath = CreateEmptyDatabase(tenantId)
            };

            _tenantService.GetTenantAsync(tenantId, Arg.Any<CancellationToken>())
                .Returns(callInfo => LookupAsync(tenant, onLookup, callInfo.Arg<CancellationToken>()));
        }
    }

    private static async Task<Tenant?> LookupAsync(
        Tenant tenant,
        Func<string, CancellationToken, Task>? onLookup,
        CancellationToken cancellationToken)
    {
        if (onLookup is not null)
        {
            await onLookup(tenant.TenantId, cancellationToken);
        }

        return tenant;
    }

    private string CreateEmptyDatabase(string tenantId)
    {
        var path = Path.Combine(_directory, $"{tenantId}.db");
        SQLiteConnection.CreateFile(path);
        return path;
    }
}
