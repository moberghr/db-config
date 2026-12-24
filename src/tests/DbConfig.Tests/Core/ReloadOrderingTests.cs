using DbConfig.Core;
using DbConfig.Tests.TestData;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace DbConfig.Tests.Core;

/// <summary>
/// A delete leaves no newer watermark behind, so polling cannot repair a reload that ended with
/// stale rows or did not happen. These tests cover both cases.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ReloadOrderingTests
{
    private const string App = "TestApp";
    private const string Env = "Test";
    private static readonly TimeSpan _interval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _patience = TimeSpan.FromSeconds(5);

    private readonly InMemoryConfigStore _inner = new();
    private readonly FakeTimeProvider _time = new();

    [TimedFact]
    public async Task Trigger_WhileAnOlderReadIsStillRunning_DoesNotBringTheDeletedKeyBack()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new ControlledStore(_inner);
        using var provider = await LoadedProviderAsync(store, ct);

        // The first reload reads the rows, then stops before it can hand them over.
        var release = store.HoldNextRead();
        provider.Trigger();
        await store.Held.WaitAsync(_patience, ct);

        await _inner.DeleteAsync(App, Env, "Key1", ct);
        var readsBefore = store.CompletedReads;
        provider.Trigger();

        // Room for the second reload to overtake the first, which is what must not happen.
        await Task.Delay(TimeSpan.FromMilliseconds(200), ct);
        release.SetResult();

        await WaitUntilAsync(() => store.CompletedReads == readsBefore + 2, ct);
        await WaitUntilAsync(() => !provider.TryGet("Key1", out _), ct);
        await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
        provider.TryGet("Key1", out _).ShouldBeFalse();
    }

    [TimedFact]
    public async Task Trigger_WhenTheReadFails_IsRetriedOnTheNextTick()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new ControlledStore(_inner);
        using var provider = await LoadedProviderAsync(store, ct);

        await _inner.DeleteAsync(App, Env, "Key1", ct);
        var failed = store.FailNextRead();
        provider.Trigger();
        await failed.WaitAsync(_patience, ct);
        provider.TryGet("Key1", out _).ShouldBeTrue();

        // More than one tick, because a tick does nothing while the failed reload is still finishing.
        await WaitUntilAsync(
            () =>
            {
                _time.Advance(_interval);
                return !provider.TryGet("Key1", out _);
            },
            ct);
    }

    [TimedFact]
    public async Task Load_WhileAnOlderReadIsStillRunning_DoesNotBringTheDeletedKeyBack()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new ControlledStore(_inner);
        using var provider = await LoadedProviderAsync(store, ct);

        var release = store.HoldNextRead();
        provider.Trigger();
        await store.Held.WaitAsync(_patience, ct);

        await _inner.DeleteAsync(App, Env, "Key1", ct);
        var load = Task.Run(provider.Load, ct);
        await Task.Delay(TimeSpan.FromMilliseconds(200), ct);
        release.SetResult();

        await load.WaitAsync(_patience, ct);
        await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
        provider.TryGet("Key1", out _).ShouldBeFalse();
    }

    [TimedFact]
    public async Task Trigger_ManyTimesDuringOneReload_LeadsToOneMoreReload()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new ControlledStore(_inner);
        using var provider = await LoadedProviderAsync(store, ct);

        var release = store.HoldNextRead();
        provider.Trigger();
        await store.Held.WaitAsync(_patience, ct);

        await _inner.DeleteAsync(App, Env, "Key1", ct);
        var readsBefore = store.CompletedReads;
        for (var i = 0; i < 200; i++)
        {
            provider.Trigger();
        }

        release.SetResult();

        await WaitUntilAsync(() => !provider.TryGet("Key1", out _), ct);
        await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
        store.CompletedReads.ShouldBe(readsBefore + 2);
        store.WatermarkChecks.ShouldBe(0);
    }

    private async Task<DbConfigConfigurationProvider> LoadedProviderAsync(IConfigPollingStore store, CancellationToken ct)
    {
        await _inner.UpsertAsync(new ConfigEntryRecord(App, Env, string.Empty, "Key1", "value", false, DateTimeOffset.UtcNow, null), ct);

        var options = new DbConfigOptions { Scope = App, Environment = Env, ReloadInterval = _interval };
        var provider = new DbConfigConfigurationProvider(options, store, _time, NullLoggerFactory.Instance);
        provider.Load();
        provider.TryGet("Key1", out _).ShouldBeTrue();
        return provider;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_patience);
        while (!condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token);
        }
    }

    /// <summary>Store wrapper whose next full read can be held after it has its rows, or made to fail.</summary>
    private sealed class ControlledStore(IConfigPollingStore inner) : IConfigPollingStore
    {
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource? _release;
        private TaskCompletionSource? _failure;
        private int _completedReads;
        private int _watermarkChecks;

        public Task Held => _held.Task;

        public int CompletedReads => Volatile.Read(ref _completedReads);

        public int WatermarkChecks => Volatile.Read(ref _watermarkChecks);

        public TaskCompletionSource HoldNextRead()
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _release, release);
            return release;
        }

        public Task FailNextRead()
        {
            var failure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _failure, failure);
            return failure.Task;
        }

        public async Task<IReadOnlyList<ConfigEntryRecord>> GetAllScopedForAllTenantsAsync(
            IReadOnlyList<string> scopes, string environment, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _failure, null) is { } failure)
            {
                failure.SetResult();
                throw new InvalidOperationException("The database is away.");
            }

            var rows = (await inner.GetAllScopedForAllTenantsAsync(scopes, environment, ct)).ToList();
            if (Interlocked.Exchange(ref _release, null) is { } release)
            {
                _held.SetResult();
                await release.Task.WaitAsync(ct);
            }

            Interlocked.Increment(ref _completedReads);
            return rows;
        }

        public Task<IReadOnlyList<ConfigEntryRecord>> GetAllForAllTenantsAsync(string scope, string environment, CancellationToken ct)
            => inner.GetAllForAllTenantsAsync(scope, environment, ct);

        public Task<DateTimeOffset?> GetLatestModifiedUtcAsync(string scope, string environment, CancellationToken ct)
            => inner.GetLatestModifiedUtcAsync(scope, environment, ct);

        public Task<DateTimeOffset?> GetLatestModifiedUtcScopedAsync(IReadOnlyList<string> scopes, string environment, CancellationToken ct)
            => inner.GetLatestModifiedUtcScopedAsync(scopes, environment, ct);

        public Task<DateTimeOffset?> GetLatestModifiedUtcForTenantAsync(string scope, string environment, string tenantId, CancellationToken ct)
            => inner.GetLatestModifiedUtcForTenantAsync(scope, environment, tenantId, ct);

        public Task<DateTimeOffset?> GetLatestModifiedUtcAcrossAllTenantsAsync(string scope, string environment, CancellationToken ct)
            => inner.GetLatestModifiedUtcAcrossAllTenantsAsync(scope, environment, ct);

        public Task<DateTimeOffset?> GetLatestModifiedUtcScopedAcrossAllTenantsAsync(IReadOnlyList<string> scopes, string environment, CancellationToken ct)
        {
            Interlocked.Increment(ref _watermarkChecks);
            return inner.GetLatestModifiedUtcScopedAcrossAllTenantsAsync(scopes, environment, ct);
        }
    }
}
