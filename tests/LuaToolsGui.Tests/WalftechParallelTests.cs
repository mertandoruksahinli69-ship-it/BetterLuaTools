using System.Collections.Concurrent;
using System.IO;
using LuaToolsGui.Services;
using Xunit;

namespace LuaToolsGui.Tests;

public sealed class WalftechParallelTests
{
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task ThreeDownloadsRunIndependentlyAndTheFourthWaitsForASlot()
    {
        var started = new ConcurrentDictionary<long, TaskCompletionSource>();
        var release = Signal();
        var three = Signal();
        using var service = new WalftechService { RunProvider = async (id, _, ct) =>
        {
            started[id] = Signal();
            if (started.Count == 3) three.TrySetResult();
            await release.Task.WaitAsync(ct);
            return true;
        }};
        var tasks = Enumerable.Range(100, 4).Select(id => service.DownloadAsync(id)).ToArray();
        await three.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, started.Count);
        Assert.All(tasks, task => Assert.False(task.IsCompleted));
        release.SetResult();
        Assert.All(await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5)), state => Assert.True(state.Installed));
        Assert.Equal(4, started.Count);
    }

    [Fact]
    public async Task LaterDownloadsFinishFirstButInstallInRequestOrderWithoutHoldingBrowserSlots()
    {
        var firstEntered = Signal();
        var releaseFirst = Signal();
        var fourthReady = Signal();
        var installed = new ConcurrentQueue<long>();
        WalftechService service = null!;
        service = new WalftechService {
            ImportPackage = (path, _) => { installed.Enqueue(long.Parse(path)); return Task.FromResult(true); },
            RunProvider = async (id, report, ct) =>
            {
                if (id == 100) { firstEntered.SetResult(); await releaseFirst.Task.WaitAsync(ct); }
                if (id == 103) fourthReady.SetResult();
                return await service.ImportInOrderAsync(id, id.ToString(), report, ct);
            }
        };
        using (service)
        {
            var first = service.DownloadAsync(100);
            await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var rest = Enumerable.Range(101, 3).Select(id => service.DownloadAsync(id)).ToArray();
            await fourthReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Empty(installed);
            releaseFirst.SetResult();
            await Task.WhenAll(rest.Append(first)).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(new long[] { 100, 101, 102, 103 }, installed);
        }
    }

    [Fact]
    public async Task CancellingAWaitingImportDoesNotLetLaterImportsOvertakeAnEarlierRequest()
    {
        var firstEntered = Signal();
        var secondReady = Signal();
        var thirdReady = Signal();
        var releaseFirst = Signal();
        var installed = new ConcurrentQueue<long>();
        WalftechService service = null!;
        service = new WalftechService {
            ImportPackage = (path, _) => { installed.Enqueue(long.Parse(path)); return Task.FromResult(true); },
            RunProvider = async (id, report, ct) =>
            {
                if (id == 100) { firstEntered.SetResult(); await releaseFirst.Task.WaitAsync(ct); }
                if (id == 101) secondReady.SetResult();
                if (id == 102) thirdReady.SetResult();
                return await service.ImportInOrderAsync(id, id.ToString(), report, ct);
            }
        };
        using (service)
        {
            var first = service.DownloadAsync(100);
            await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var second = service.DownloadAsync(101);
            await secondReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var third = service.DownloadAsync(102);
            await thirdReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
            service.Cancel(101);
            Assert.False((await second.WaitAsync(TimeSpan.FromSeconds(5))).Installed);
            Assert.Empty(installed);
            Assert.False(third.IsCompleted);
            releaseFirst.SetResult();
            await Task.WhenAll(first, third).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(new long[] { 100, 102 }, installed);
        }
    }

    [Fact]
    public async Task FailedProviderUnblocksLaterReadyPackages()
    {
        var firstEntered = Signal();
        var failFirst = Signal();
        WalftechService service = null!;
        service = new WalftechService {
            ImportPackage = (_, _) => Task.FromResult(true),
            RunProvider = async (id, report, ct) =>
            {
                if (id == 100) { firstEntered.SetResult(); await failFirst.Task; throw new IOException("fixture"); }
                return await service.ImportInOrderAsync(id, "package", report, ct);
            }
        };
        using (service)
        {
            var first = service.DownloadAsync(100);
            await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var second = service.DownloadAsync(101);
            failFirst.SetResult();
            Assert.False((await first.WaitAsync(TimeSpan.FromSeconds(5))).Installed);
            Assert.True((await second.WaitAsync(TimeSpan.FromSeconds(5))).Installed);
        }
    }
}
