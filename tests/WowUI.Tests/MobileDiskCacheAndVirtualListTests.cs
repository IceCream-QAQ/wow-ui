using Microsoft.Extensions.Logging;
using WowUI.AntDesign.Mobile;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Mobile;
using WowUI.Platform.Abstractions;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;
using WowUI.Style;
using Xunit;

namespace WowUI.Tests;

/// <summary>
/// Verification suite for Milestone MOB-10d:
/// persistent zero-reflection L2 <see cref="ImageDiskCache"/> + <see cref="AsyncImageLoader"/> integration
/// and high-performance mobile virtualized feed <see cref="AdmVirtualList{TItem}"/>.
/// </summary>
public sealed class MobileDiskCacheAndVirtualListTests
{
    // Valid 1x1 red opaque PNG (68 bytes)
    private static readonly byte[] TinyRedPngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    // Valid 1x1 blue opaque PNG (68 bytes)
    private static readonly byte[] TinyBluePngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPj/HwADBwIAMCbHYQAAAABJRU5ErkJggg==");

    // Valid 2x2 BMP (70 bytes, distinct byte size & pixels)
    private static readonly byte[] TinyBmpBytes = CreateSolidBmp2x2(0x20, 0xA0, 0xF0);

    private static byte[] CreateSolidBmp2x2(byte r, byte g, byte b)
    {
        // 14-byte BITMAPFILEHEADER + 40-byte BITMAPINFOHEADER + 2 rows * 8 bytes (2 BGR pixels + 2 padding bytes) = 70 bytes
        var bmp = new byte[70];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BitConverter.TryWriteBytes(bmp.AsSpan(2, 4), 70);
        BitConverter.TryWriteBytes(bmp.AsSpan(10, 4), 54);
        BitConverter.TryWriteBytes(bmp.AsSpan(14, 4), 40);
        BitConverter.TryWriteBytes(bmp.AsSpan(18, 4), 2); // width = 2
        BitConverter.TryWriteBytes(bmp.AsSpan(22, 4), 2); // height = 2
        BitConverter.TryWriteBytes(bmp.AsSpan(26, 2), (ushort)1); // planes
        BitConverter.TryWriteBytes(bmp.AsSpan(28, 2), (ushort)24); // 24-bit RGB
        BitConverter.TryWriteBytes(bmp.AsSpan(34, 4), 16);

        for (var row = 0; row < 2; row++)
        {
            var rowOffset = 54 + (row * 8);
            bmp[rowOffset] = b;
            bmp[rowOffset + 1] = g;
            bmp[rowOffset + 2] = r;
            bmp[rowOffset + 3] = b;
            bmp[rowOffset + 4] = g;
            bmp[rowOffset + 5] = r;
        }
        return bmp;
    }

    private static string CreateTempCacheDirectory()
        => Path.Combine(Path.GetTempPath(), $"wowui-mob10d-{Guid.NewGuid():N}");

    private static void DeleteDirectoryQuietly(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed record FeedItem(int Id, string Title, string PriceLabel);

    private sealed class FeedRowCard(int index, FeedItem item) : AdmComponentBase
    {
        public static readonly ComponentStyleKey RowStyleKey =
            ComponentStyleKey.Register("WowUI.Tests.MobileDiskCacheAndVirtualListTests.FeedRowCard");

        public int Index { get; } = index;
        public FeedItem Item { get; } = item;

        public override ComponentStyleKey StyleKey => RowStyleKey;

        protected override void BuildAdmStyles(StyleSheetBuilder css, in AdmThemeToken token)
        {
            css.Rule(".feed-card")
               .FlexRow()
               .AlignCenter()
               .Padding(8f, 12f)
               .Background(token.ColorBackground)
               .Color(token.ColorText);
        }

        protected override UiNode Render()
        {
            var root = Ui.Div("feed-card", b =>
            {
                b.Text(Item.Title);
                b.Text(Item.PriceLabel);
            });
            return ConfigureRoot(root);
        }
    }

    // =========================================================================
    // 1. ImageDiskCache + AsyncImageLoader L2 Persistence, LRU & Cancellation
    // =========================================================================

    [Fact]
    public async Task AsyncImageLoader_WithImageDiskCache_PersistsFirstHttpLoad_AndHitsDiskWithZeroNetworkAfterMemoryClearAndRestart()
    {
        var cacheDir = CreateTempCacheDirectory();
        try
        {
            var diskCache = new ImageDiskCache(cacheDir, maxBytes: 4L * 1024L * 1024L);
            var registry = new ImageSourceRegistry();
            var networkFetchCount = 0;

            var loader = new AsyncImageLoader(
                registry,
                httpFetcher: (uri, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    Interlocked.Increment(ref networkFetchCount);
                    return ValueTask.FromResult(
                        uri.AbsolutePath.Contains("avatar", StringComparison.Ordinal)
                            ? TinyRedPngBytes
                            : TinyBluePngBytes);
                })
            {
                DiskCache = diskCache
            };

            const string remoteUrl = "https://cdn.wowui.test/mobile/feed/avatar-001.png";
            var key = ImageKey.FromUri(remoteUrl);

            // 1. First load misses both L1 memory and L2 disk -> 1 network request, atomically persisted as <sha256>.img
            var firstDecoded = await loader.LoadFromSourceAsync(key, remoteUrl);
            Assert.Equal(1, firstDecoded.Width);
            Assert.Equal(1, firstDecoded.Height);
            Assert.Equal(1, networkFetchCount);
            Assert.Equal(0, loader.DiskCacheHits);
            Assert.Equal(1, registry.Count);

            var expectedDiskPath = diskCache.GetCachedFilePath(remoteUrl);
            Assert.EndsWith(".img", expectedDiskPath, StringComparison.Ordinal);
            Assert.Equal(64 + 4, Path.GetFileName(expectedDiskPath).Length);
            Assert.True(File.Exists(expectedDiskPath));
            Assert.Equal(TinyRedPngBytes.LongLength, diskCache.TotalCachedBytes);
            Assert.Empty(Directory.GetFiles(cacheDir, "*.tmp"));

            // 2. Evict all L1 memory bitmaps -> second load hits L2 DiskCache directly with ZERO network calls and backfills L1!
            registry.Clear();
            Assert.Equal(0, registry.Count);

            var secondDecoded = await loader.LoadFromSourceAsync(key, remoteUrl);
            Assert.Equal(1, networkFetchCount);
            Assert.Equal(1, loader.DiskCacheHits);
            Assert.Equal(1, registry.Count);
            Assert.Equal(firstDecoded.Width, secondDecoded.Width);
            Assert.Equal(firstDecoded.Height, secondDecoded.Height);
            Assert.True(firstDecoded.Rgba8888Pixels.SequenceEqual(secondDecoded.Rgba8888Pixels));

            // 3. Simulate full cold app restart: new ImageDiskCache hydrating existing directory + fresh Registry & Loader
            var restartedDiskCache = new ImageDiskCache(cacheDir, maxBytes: 4L * 1024L * 1024L);
            Assert.Equal(1, restartedDiskCache.Count);
            Assert.Equal(TinyRedPngBytes.LongLength, restartedDiskCache.TotalCachedBytes);

            var restartedRegistry = new ImageSourceRegistry();
            var restartedLoader = new AsyncImageLoader(
                restartedRegistry,
                httpFetcher: (_, _) =>
                {
                    Interlocked.Increment(ref networkFetchCount);
                    throw new InvalidOperationException("Cold restart hit must be served from persisted ImageDiskCache without network.");
                })
            {
                DiskCache = restartedDiskCache
            };

            var coldRestartDecoded = await restartedLoader.LoadFromSourceAsync(key, remoteUrl);
            Assert.Equal(1, networkFetchCount);
            Assert.Equal(1, restartedLoader.DiskCacheHits);
            Assert.Equal(1, restartedRegistry.Count);
            Assert.True(firstDecoded.Rgba8888Pixels.SequenceEqual(coldRestartDecoded.Rgba8888Pixels));
        }
        finally
        {
            DeleteDirectoryQuietly(cacheDir);
        }
    }

    [Fact]
    public void ImageDiskCache_EnforcesMaxBytesBudget_EvictsLeastRecentlyUsedFiles_AndSupportsClear()
    {
        var cacheDir = CreateTempCacheDirectory();
        try
        {
            // Budget fits exactly 2 images (68 + 68 = 136 <= 150), 3rd image (136 + 70 = 206 > 150) must evict LRU file.
            var budgetBytes = TinyRedPngBytes.LongLength + TinyBluePngBytes.LongLength + 14L;
            var cache = new ImageDiskCache(cacheDir, maxBytes: budgetBytes);

            var uri1 = new Uri("https://cdn.wowui.test/item-1.png");
            var uri2 = new Uri("https://cdn.wowui.test/item-2.png");
            var uri3 = new Uri("https://cdn.wowui.test/item-3.bmp");

            cache.Write(uri1, TinyRedPngBytes);
            cache.Write(uri2, TinyBluePngBytes);
            Assert.Equal(2, cache.Count);
            Assert.Equal(0, cache.EvictCount);
            Assert.Equal(TinyRedPngBytes.LongLength + TinyBluePngBytes.LongLength, cache.TotalCachedBytes);

            // Touch uri1 via TryRead -> promotes uri1 to MRU, leaving uri2 as the oldest LRU entry.
            Assert.True(cache.TryRead(uri1, out var read1));
            Assert.True(read1.AsSpan().SequenceEqual(TinyRedPngBytes));

            // Write uri3 -> pushes occupancy past budgetBytes -> must evict uri2 (NOT uri1!).
            cache.Write(uri3, TinyBmpBytes);
            Assert.Equal(1, cache.EvictCount);
            Assert.Equal(2, cache.Count);
            Assert.True(cache.TotalCachedBytes <= cache.MaxBytes);
            Assert.Equal(TinyRedPngBytes.LongLength + TinyBmpBytes.LongLength, cache.TotalCachedBytes);

            Assert.False(cache.Contains(uri2));
            Assert.False(File.Exists(cache.GetCachedFilePath(uri2)));
            Assert.False(cache.TryRead(uri2, out _));

            Assert.True(cache.Contains(uri1));
            Assert.True(cache.Contains(uri3));
            Assert.True(cache.TryRead(uri1, out _));
            Assert.True(cache.TryRead(uri3, out var read3));
            Assert.True(read3.AsSpan().SequenceEqual(TinyBmpBytes));

            // Verify persisted LRU order also survives hydration in a new ImageDiskCache instance with tighter budget.
            var tighterCache = new ImageDiskCache(cacheDir, maxBytes: TinyBmpBytes.LongLength + 4L);
            Assert.Equal(1, tighterCache.Count);
            Assert.Equal(1, tighterCache.EvictCount);
            Assert.False(tighterCache.Contains(uri1));
            Assert.True(tighterCache.Contains(uri3));

            tighterCache.Clear();
            Assert.Equal(0, tighterCache.Count);
            Assert.Equal(0L, tighterCache.TotalCachedBytes);
            Assert.Empty(Directory.GetFiles(cacheDir, "*.img"));
        }
        finally
        {
            DeleteDirectoryQuietly(cacheDir);
        }
    }

    [Fact]
    public async Task AsyncImageLoader_CancellationToken_ImmediatelyCancelsScrolledOutPendingRequest_AndSupportsMultiCallerSingleFlight()
    {
        var cacheDir = CreateTempCacheDirectory();
        try
        {
            var diskCache = new ImageDiskCache(cacheDir);
            var registry = new ImageSourceRegistry();
            var fetchStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var transportCanceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowComplete = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);

            var loader = new AsyncImageLoader(
                registry,
                httpFetcher: async (_, ct) =>
                {
                    fetchStarted.TrySetResult(true);
                    try
                    {
                        return await allowComplete.Task.WaitAsync(ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        transportCanceled.TrySetResult(true);
                        throw;
                    }
                })
            {
                DiskCache = diskCache
            };

            // 1. Single viewport item starts downloading, then scrolls out and cancels its token:
            const string slowUrl = "https://cdn.wowui.test/mobile/slow-banner.png";
            var slowKey = ImageKey.FromUri(slowUrl);
            using var itemCts = new CancellationTokenSource();

            var loadTask = loader.LoadFromSourceAsync(slowKey, slowUrl, itemCts.Token).AsTask();
            await fetchStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, loader.InFlightCount);

            itemCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loadTask);

            // Underlying HTTP fetcher received cancellation immediately and in-flight slot was released cleanly.
            Assert.True(await transportCanceled.Task.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(0, loader.InFlightCount);
            Assert.Equal(0, registry.Count);
            Assert.Equal(0L, diskCache.TotalCachedBytes);

            // 2. Multi-caller single-flight deduplication: caller A cancels while caller B remains in viewport.
            var sharedStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sharedGate = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sharedFetchCalls = 0;

            var sharedLoader = new AsyncImageLoader(
                registry,
                httpFetcher: async (_, ct) =>
                {
                    Interlocked.Increment(ref sharedFetchCalls);
                    sharedStarted.TrySetResult(true);
                    return await sharedGate.Task.WaitAsync(ct).ConfigureAwait(false);
                })
            {
                DiskCache = diskCache
            };

            const string sharedUrl = "https://cdn.wowui.test/mobile/shared-thumb.png";
            var sharedKey = ImageKey.FromUri(sharedUrl);
            using var ctsA = new CancellationTokenSource();
            using var ctsB = new CancellationTokenSource();

            var taskA = sharedLoader.LoadFromSourceAsync(sharedKey, sharedUrl, ctsA.Token).AsTask();
            await sharedStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var taskB = sharedLoader.LoadFromSourceAsync(sharedKey, sharedUrl, ctsB.Token).AsTask();
            Assert.Equal(1, sharedLoader.DeduplicatedJoins);

            ctsA.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => taskA);

            // Caller B is still waiting, so single-flight download continues and succeeds for B!
            sharedGate.SetResult(TinyBluePngBytes);
            var imageB = await taskB;
            Assert.Equal(1, sharedFetchCalls);
            Assert.Equal(1, imageB.Width);
            Assert.Equal(TinyBluePngBytes.LongLength, diskCache.TotalCachedBytes);
        }
        finally
        {
            DeleteDirectoryQuietly(cacheDir);
        }
    }

    [Fact]
    public void WowUIMobileApplication_KeepsHeadlessDefaultDiskCacheClean_AndSupportsExplicitDiskCacheActivation()
    {
        var previousDefault = AsyncImageLoader.DefaultDiskCache;
        var cacheDir = CreateTempCacheDirectory();
        try
        {
            AsyncImageLoader.DefaultDiskCache = null;

            // Headless desktop test build must NOT pollute global DefaultDiskCache automatically.
            var cleanBuilder = WowUIMobileApplication.CreateBuilder();
            cleanBuilder.Logging.ClearProviders();
            using (var cleanApp = cleanBuilder.Build())
            {
                Assert.Null(AsyncImageLoader.DefaultDiskCache);
                Assert.Null(cleanApp.ImageDiskCache);
                using var cleanSession = cleanApp.CreateSession();
                Assert.Null(cleanSession.Pipeline.ImageLoader.DiskCache);
            }

            // Instance-scoped UseImageDiskCache attaches L2 cache to mobile sessions without mutating global static state.
            var cachedBuilder = WowUIMobileApplication.CreateBuilder();
            cachedBuilder.Logging.ClearProviders();
            cachedBuilder.UseImageDiskCache(cacheDir, maxBytes: 16L * 1024L * 1024L);
            using (var cachedApp = cachedBuilder.Build())
            {
                Assert.Null(AsyncImageLoader.DefaultDiskCache);
                Assert.NotNull(cachedApp.ImageDiskCache);
                Assert.Equal(Path.GetFullPath(cacheDir), cachedApp.ImageDiskCache!.DirectoryPath);

                using var cachedSession = cachedApp.CreateSession();
                Assert.Same(cachedApp.ImageDiskCache, cachedSession.Pipeline.ImageLoader.DiskCache);
            }
        }
        finally
        {
            AsyncImageLoader.DefaultDiskCache = previousDefault;
            DeleteDirectoryQuietly(cacheDir);
        }
    }

    // =========================================================================
    // 2. AdmVirtualList<TItem> 10,000-Item Virtualization, Slot Reuse & Teardown
    // =========================================================================

    [Fact]
    public void AdmVirtualList_10000Items_KeepsActiveNodesUnder120_SlidesWindow_ScrollsToIndex5000_AndUnmountsToZero()
    {
        var scheduler = new ReactiveScheduler();
        using var scope = scheduler.EnterScope();
        var arena = new NodeArena();
        var layout = new FlexLayoutEngine();

        var items = new List<FeedItem>(10_000);
        for (var i = 0; i < 10_000; i++)
        {
            items.Add(new FeedItem(i, $"Product #{i}", $"${i + 9}.99"));
        }

        var list = new AdmVirtualList<FeedItem>
        {
            Items = items,
            Width = 393f,
            Height = 640f,
            ItemHeight = 64f,
            OverscanCount = 2,
            HasMore = true,
            ItemTemplate = static (index, item) => new FeedRowCard(index, item)
        };

        var root = list.Mount(arena, NodeId.None);
        Assert.False(root.IsNone);
        StyleResolver.ResolveTree(arena, root);
        layout.ComputeLayout(arena, root, 393f, 640f);

        // 1. 10,000 items mounted -> O(visible) active arena nodes strictly < 120!
        Assert.True(
            arena.ActiveCount > 10 && arena.ActiveCount < 120,
            $"Expected O(visible) ActiveCount in (10, 120) for 10,000 items, got {arena.ActiveCount}.");
        Assert.Equal(0, list.FirstVisibleIndex);
        Assert.Equal(9, list.LastVisibleIndex);
        Assert.Equal(12, list.RealizedSlotCount); // [0..9] visible + 2 bottom overscan

        // 2. Scroll smoothly into middle -> visible indices slide accurately and slot nodes are recycled from pool!
        list.ScrollToOffset(1_600f * 64f);
        StyleResolver.ResolveDirtyTree(arena, root);
        layout.ComputeLayout(arena, root, 393f, 640f);

        Assert.Equal(1_600, list.FirstVisibleIndex);
        Assert.Equal(1_609, list.LastVisibleIndex);
        Assert.Equal(14, list.RealizedSlotCount); // 2 top overscan + 10 visible + 2 bottom overscan
        Assert.True(list.RecycledSlotCount >= 12, $"Expected slot wrapper recycling, got RecycledSlotCount={list.RecycledSlotCount}.");
        Assert.True(arena.ActiveCount < 120, $"Expected ActiveCount < 120 at middle scroll, got {arena.ActiveCount}.");

        // 3. Programmatic ScrollToIndex(5000) -> exact pixel positioning & index window [5000..5009]
        list.ScrollToIndex(5_000);
        StyleResolver.ResolveDirtyTree(arena, root);
        layout.ComputeLayout(arena, root, 393f, 640f);

        Assert.Equal(5_000, list.FirstVisibleIndex);
        Assert.Equal(5_009, list.LastVisibleIndex);
        Assert.Equal(5_000f * 64f, list.ScrollOffsetY, precision: 2);
        Assert.True(list.TryGetRealizedSlotNode(5_000, out var slot5000));
        var viewportBox = arena.GetBoxModel(list.ScrollContainerNode).BorderBox;
        var slot5000Box = arena.GetBoxModel(slot5000).BorderBox;
        var renderedYInViewport = slot5000Box.Y - viewportBox.Y - list.ScrollOffsetY;
        Assert.Equal(0f, renderedYInViewport, precision: 1);
        Assert.True(arena.ActiveCount < 120);

        // 4. Scroll to bottom end (index 9,999)
        list.ScrollToIndex(9_999);
        StyleResolver.ResolveDirtyTree(arena, root);
        layout.ComputeLayout(arena, root, 393f, 640f);

        Assert.Equal(9_990, list.FirstVisibleIndex);
        Assert.Equal(9_999, list.LastVisibleIndex);
        Assert.Equal(12, list.RealizedSlotCount); // 2 top overscan + 10 visible at bottom
        Assert.True(arena.ActiveCount < 120);

        // 5. Unmount & Dispose -> 100% of slot components and nodes released, ActiveCount == 0!
        list.Unmount(arena);
        list.Dispose();
        Assert.Equal(0, list.RealizedSlotCount);
        Assert.Equal(0, arena.ActiveCount);
    }

    [Fact]
    public void AdmVirtualList_VariableHeights_PrefixSumAndBinarySearch_AccuratelyResolvesVisibleRangeAndUnmountsToZero()
    {
        var scheduler = new ReactiveScheduler();
        using var scope = scheduler.EnterScope();
        var arena = new NodeArena();
        var layout = new FlexLayoutEngine();

        var items = new int[10_000];
        for (var i = 0; i < items.Length; i++)
        {
            items[i] = i;
        }

        // Repeating heights 48, 72, 96 (sum of every 3 items = 216px)
        static float SelectHeight(int index, int _) => (index % 3) switch
        {
            0 => 48f,
            1 => 72f,
            _ => 96f
        };

        var list = new AdmVirtualList<int>
        {
            Items = items,
            Width = 393f,
            Height = 432f, // Exactly 6 variable-height items (2 * 216px = 432px)
            ItemHeightSelector = SelectHeight,
            OverscanCount = 2
        };
        list.SetItemTemplate(static (a, slotNode, idx, val) =>
        {
            var text = a.CreateNode(ElementTag.Text, "row-label");
            a.SetText(text, $"Row-{idx}:{val}");
            a.AppendChild(slotNode, text);
        });

        var root = list.Mount(arena, NodeId.None);
        layout.ComputeLayout(arena, root, 393f, 432f);

        Assert.True(arena.ActiveCount < 60, $"Expected ActiveCount < 60, got {arena.ActiveCount}.");
        Assert.Equal(0, list.FirstVisibleIndex);
        Assert.Equal(5, list.LastVisibleIndex); // 48+72+96+48+72+96 = 432

        // Jump to index 5000 via prefix-sum lookup + binary search
        var expectedOffset5000 = (5000 / 3) * 216f + 48f + 72f; // 5000 = 1666 * 3 + 2 -> precedes 0 (48) and 1 (72)
        list.ScrollToIndex(5_000);
        layout.ComputeLayout(arena, root, 393f, 432f);

        Assert.Equal(expectedOffset5000, list.GetItemOffset(5_000), precision: 1);
        Assert.Equal(96f, list.GetItemHeight(5_000), precision: 1);
        Assert.Equal(5_000, list.FirstVisibleIndex);
        Assert.True(list.LastVisibleIndex >= 5_004 && list.LastVisibleIndex <= 5_006);
        Assert.True(arena.ActiveCount < 60);

        list.Unmount(arena);
        list.Dispose();
        Assert.Equal(0, arena.ActiveCount);
    }

    [Fact]
    public async Task AdmVirtualList_PullToRefresh_And_NearBottomLoadMoreWithReentrancyLock_WorkEndToEnd()
    {
        var builder = WowUIMobileApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.ConfigureMobile(m =>
        {
            m.Platform = TargetPlatformKind.Android;
            m.InitialSafeArea = new SafeAreaInsets(0f, 0f, 0f, 0f);
        });
        builder.UseAntDesignMobile();

        using var app = builder.Build();
        using var session = app.CreateSession();
        session.Platform.OnAppLifecycleChanged(MobileAppLifecycleState.Resumed);
        session.Platform.OnSurfaceCreated(0x7101, physicalWidth: 393, physicalHeight: 640, scaleFactor: 1f);

        var items = new List<string>();
        for (var i = 0; i < 40; i++)
        {
            items.Add($"Order #{i}");
        }

        var refreshCalls = 0;
        var refreshGate = new TaskCompletionSource<bool>();

        var loadMoreCalls = 0;
        var loadMoreGate = new TaskCompletionSource<bool>();

        var list = new AdmVirtualList<string>
        {
            Items = items,
            ItemHeight = 64f,
            OverscanCount = 2,
            EnablePullToRefresh = true,
            PullRefreshThresholdPx = 60f,
            HasMore = true,
            LoadMoreThresholdPx = 160f,
            LoadingMoreText = "正在加载下一页...",
            NoMoreText = "已经到底啦",
            EmptyText = "暂无账单记录",
            OnRefreshAsync = async _ =>
            {
                Interlocked.Increment(ref refreshCalls);
                await refreshGate.Task;
            },
            OnLoadMoreAsync = async _ =>
            {
                Interlocked.Increment(ref loadMoreCalls);
                await loadMoreGate.Task;
            }
        };

        session.Mount(list);
        _ = session.RenderFrame(forceRender: true);

        Assert.Equal(0, refreshCalls);
        Assert.Equal(0, loadMoreCalls);

        // 1. Top Pull-to-Refresh gesture (pointer down -> drag down past threshold -> pointer up)
        session.Arena.DispatchEvent(new RoutedEvent(EventKind.PointerDown, list.ScrollContainerNode)
        {
            PointerId = 1,
            PointerX = 180f,
            PointerY = 80f
        });
        session.Arena.DispatchEvent(new RoutedEvent(EventKind.PointerMove, list.ScrollContainerNode)
        {
            PointerId = 1,
            PointerX = 180f,
            PointerY = 240f // rawDy = 160 -> damped 80 >= 60 threshold -> CanRelease
        });
        Assert.Equal(AdmPullStatus.CanRelease, list.PullStatus);

        session.Arena.DispatchEvent(new RoutedEvent(EventKind.PointerUp, list.ScrollContainerNode)
        {
            PointerId = 1,
            PointerX = 180f,
            PointerY = 240f
        });

        Assert.True(list.IsRefreshing);
        Assert.Equal(1, refreshCalls);

        // Re-entrant refresh trigger while in-flight must be ignored!
        _ = list.TriggerRefreshAsync();
        Assert.Equal(1, refreshCalls);

        refreshGate.SetResult(true);
        if (list.ActiveRefreshTask is { } refreshTask)
        {
            await refreshTask;
        }
        session.Scheduler.FlushFrame();
        Assert.False(list.IsRefreshing);
        Assert.Equal(AdmPullStatus.Complete, list.PullStatus);

        // 2. Scroll near bottom within LoadMoreThresholdPx (40 * 64 = 2560, viewport = 640 -> remaining 120 <= 160)
        list.ScrollToOffset(2_560f - 640f - 120f);
        Assert.True(list.IsLoadingMore);
        Assert.Equal(1, loadMoreCalls);
        Assert.Equal("正在加载下一页...", list.CurrentFooterText);

        // Multiple additional scroll steps near bottom while loading MUST NOT re-enter OnLoadMoreAsync!
        list.ScrollBy(40f);
        list.ScrollBy(40f);
        list.ScrollToIndex(39);
        Assert.Equal(1, loadMoreCalls);

        // Append page 2 items and mark HasMore = false, then complete loadMoreGate
        for (var i = 40; i < 60; i++)
        {
            items.Add($"Order #{i}");
        }
        list.HasMore = false;
        loadMoreGate.SetResult(true);
        if (list.ActiveLoadMoreTask is { } activeLoad)
        {
            await activeLoad;
        }
        session.Scheduler.FlushFrame();
        _ = session.RenderFrame(forceRender: true);

        Assert.False(list.IsLoadingMore);
        Assert.Equal("已经到底啦", list.CurrentFooterText);

        // Scrolling to new bottom (index 59) with HasMore == false does not invoke OnLoadMoreAsync again
        list.ScrollToIndex(59);
        Assert.Equal(59, list.LastVisibleIndex);
        Assert.Equal(1, loadMoreCalls);

        // Empty state footer verification
        list.Items = Array.Empty<string>();
        Assert.Equal(-1, list.FirstVisibleIndex);
        Assert.Equal(-1, list.LastVisibleIndex);
        Assert.Equal(0, list.RealizedSlotCount);
        Assert.Equal("暂无账单记录", list.CurrentFooterText);
    }
}
