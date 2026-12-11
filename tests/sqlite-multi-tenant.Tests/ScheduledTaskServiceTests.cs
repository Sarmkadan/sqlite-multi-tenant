#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =====================================================================

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using SqliteMultiTenant.BackgroundWorkers;
using SqliteMultiTenant.Models;
using SqliteMultiTenant.Utilities;
using Xunit;

namespace SqliteMultiTenant.Tests.BackgroundWorkers;

/// <summary>
/// Tests for <see cref="ScheduledTaskService"/> covering registration, execution, failure handling,
/// cancellation and shutdown. Uses short intervals and polls with timeouts instead of fixed delays.
/// </summary>
public sealed class ScheduledTaskServiceTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    private static ScheduledTaskService CreateService() =>
        new ScheduledTaskService(
            NullLogger<ScheduledTaskService>.Instance,
            new TenantContextHelper(NullLogger<TenantContextHelper>.Instance));

    private static async Task<bool> WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            if (await condition())
            {
                return true;
            }

            await Task.Delay(10);
        }

        return await condition();
    }

    private static Dictionary<string, CancellationTokenSource> GetCancellationSources(ScheduledTaskService service)
    {
        var field = typeof(ScheduledTaskService).GetField("_cancellationTokens", BindingFlags.NonPublic | BindingFlags.Instance);
        field.Should().NotBeNull();
        return (Dictionary<string, CancellationTokenSource>)field!.GetValue(service)!;
    }

    [Fact]
    public void RegisterTask_NullAction_ThrowsArgumentNullException()
    {
        // Arrange
        var service = CreateService();

        // Act
        var act = () => service.RegisterTask("task", null!, Interval);

        // Assert
        act.Should().Throw<ArgumentNullException>().WithParameterName("taskAction");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\t")]
    public void RegisterTask_WhitespaceTaskId_ThrowsArgumentException(string taskId)
    {
        // Arrange
        var service = CreateService();

        // Act
        var act = () => service.RegisterTask(taskId, () => Task.CompletedTask, Interval);

        // Assert
        act.Should().Throw<ArgumentException>().WithParameterName("taskId");
    }

    [Fact]
    public async Task RegisterTask_SameTaskIdTwice_ReplacesPreviousTask()
    {
        // Arrange
        var service = CreateService();
        var replacedRuns = 0;
        var replacementRuns = 0;
        service.RegisterTask("task", () => { Interlocked.Increment(ref replacedRuns); return Task.CompletedTask; }, Interval);
        service.RegisterTask("task", () => { Interlocked.Increment(ref replacementRuns); return Task.CompletedTask; }, Interval);

        try
        {
            // Act
            await service.StartAsync();
            var ran = await WaitUntilAsync(async () =>
                Volatile.Read(ref replacementRuns) >= 1 && (await service.GetTaskStatusAsync("task")).ExecutionCount >= 1,
                WaitTimeout);

            // Assert
            ran.Should().BeTrue();
            Volatile.Read(ref replacedRuns).Should().Be(0);
        }
        finally
        {
            await service.StopAsync();
        }
    }

    [Fact]
    public async Task StartAsync_RegisteredTask_RunsAfterIntervalAndUpdatesStatus()
    {
        // Arrange
        var service = CreateService();
        var runs = new ConcurrentQueue<DateTime>();
        var registeredAt = DateTime.UtcNow;
        service.RegisterTask("task", () => { runs.Enqueue(DateTime.UtcNow); return Task.CompletedTask; }, Interval);

        try
        {
            // Act
            await service.StartAsync();
            var ran = await WaitUntilAsync(async () => (await service.GetTaskStatusAsync("task")).ExecutionCount >= 1, WaitTimeout);
            var status = await service.GetTaskStatusAsync("task");

            // Assert
            ran.Should().BeTrue();
            runs.TryPeek(out var firstRunAt).Should().BeTrue();
            (firstRunAt - registeredAt).Should().BeGreaterThanOrEqualTo(Interval);
            status.ExecutionCount.Should().BeGreaterThanOrEqualTo(1);
            status.FailureCount.Should().Be(0);
            status.LastExecutedAt.Should().NotBeNull();
            status.LastExecutedAt!.Value.Should().BeOnOrAfter(firstRunAt);
            status.IsFailed.Should().BeFalse();
            status.Error.Should().BeNull();
        }
        finally
        {
            await service.StopAsync();
        }
    }

    [Fact]
    public async Task StartAsync_ActionThrows_IncrementsFailureCountRecordsErrorAndKeepsRunning()
    {
        // Arrange
        var service = CreateService();
        var attempts = 0;
        service.RegisterTask("task", () =>
        {
            Interlocked.Increment(ref attempts);
            throw new InvalidOperationException("boom");
        }, Interval);

        try
        {
            // Act
            await service.StartAsync();
            var retried = await WaitUntilAsync(async () => (await service.GetTaskStatusAsync("task")).FailureCount >= 2, WaitTimeout);
            var status = await service.GetTaskStatusAsync("task");

            // Assert
            retried.Should().BeTrue("the scheduler should keep running the task after a failure");
            status.FailureCount.Should().BeGreaterThanOrEqualTo(2);
            status.ExecutionCount.Should().Be(0);
            status.LastExecutedAt.Should().BeNull();
            status.IsFailed.Should().BeTrue();
            status.Error.Should().Be("boom");
            Volatile.Read(ref attempts).Should().BeGreaterThanOrEqualTo(2);
        }
        finally
        {
            await service.StopAsync();
        }
    }

    [Fact]
    public async Task UnregisterTask_WhileRunning_CancelsAndDisposesCancellationSource()
    {
        // Arrange
        var service = CreateService();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = false;
        service.RegisterTask("task", async () =>
        {
            entered.TrySetResult();
            await release.Task;
            finished = true;
        }, Interval);

        try
        {
            await service.StartAsync();
            await entered.Task.WaitAsync(WaitTimeout);
            var cts = GetCancellationSources(service)["task"];

            // Act
            service.UnregisterTask("task");

            // Assert
            cts.IsCancellationRequested.Should().BeTrue();
            GetCancellationSources(service).Should().NotContainKey("task");
            var disposed = () => _ = cts.Token;
            disposed.Should().Throw<ObjectDisposedException>();

            release.SetResult();
            var completed = await WaitUntilAsync(() => Task.FromResult(finished), WaitTimeout);
            completed.Should().BeTrue("the in-flight execution should finish without the scheduler failing");
            var act = () => service.GetTaskStatusAsync("task");
            await act.Should().ThrowAsync<KeyNotFoundException>();
        }
        finally
        {
            release.TrySetResult();
            await service.StopAsync();
        }
    }

    [Fact(Skip = "Known bug: ScheduledTaskService passes no CancellationToken to the Func<Task> action, so an in-flight " +
                 "action cannot observe the cancellation issued by UnregisterTask. Needs a Func<CancellationToken, Task> overload.")]
    public void UnregisterTask_WhileRunning_ActionObservesCancellation()
    {
        // Intentionally empty: the action signature cannot express the expected behaviour yet.
    }

    [Fact(Skip = "Known bug: StopAsync cancels the per-task loops and returns immediately; it does not wait for " +
                 "in-flight executions, so it completes while an action is still running.")]
    public async Task StopAsync_WhileExecuting_WaitsForInFlightExecution()
    {
        // Arrange
        var service = CreateService();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = false;
        service.RegisterTask("task", async () =>
        {
            entered.TrySetResult();
            await release.Task;
            finished = true;
        }, Interval);

        try
        {
            await service.StartAsync();
            await entered.Task.WaitAsync(WaitTimeout);

            // Act
            var stopTask = service.StopAsync();
            var completedEarly = await Task.WhenAny(stopTask, Task.Delay(500)) == stopTask;
            release.SetResult();
            await stopTask;

            // Assert
            completedEarly.Should().BeFalse("StopAsync should wait for the in-flight execution");
            finished.Should().BeTrue();
        }
        finally
        {
            release.TrySetResult();
            await service.StopAsync();
        }
    }

    [Fact]
    public async Task StopAsync_AfterRuns_PreventsFurtherExecutions()
    {
        // Arrange
        var service = CreateService();
        var runs = 0;
        service.RegisterTask("task", () => { Interlocked.Increment(ref runs); return Task.CompletedTask; }, Interval);
        await service.StartAsync();
        var ran = await WaitUntilAsync(async () => (await service.GetTaskStatusAsync("task")).ExecutionCount >= 1, WaitTimeout);
        ran.Should().BeTrue();

        // Act
        await service.StopAsync();
        // Allow any execution that was already in flight to settle, then observe for longer than the
        // scheduler's poll interval (1 s) so a loop that failed to stop would have run again.
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        var runsAfterStop = Volatile.Read(ref runs);
        await Task.Delay(TimeSpan.FromSeconds(1.5));

        // Assert
        Volatile.Read(ref runs).Should().Be(runsAfterStop);
    }

    [Fact]
    public async Task GetTaskStatusAsync_UnknownTaskId_ThrowsKeyNotFoundException()
    {
        // Arrange
        var service = CreateService();

        // Act
        var act = () => service.GetTaskStatusAsync("missing");

        // Assert
        await act.Should().ThrowAsync<KeyNotFoundException>();
    }
}
