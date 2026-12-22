using Microsoft.Playwright;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using Soenneker.Asyncs.Locks;
using Soenneker.Asyncs.Semaphores;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Pdfs.Html.Abstract;
using Soenneker.Pdfs.Html.Options;
using Soenneker.Playwrights.Installation.Abstract;
using Soenneker.Utils.File.Abstract;
using Soenneker.Utils.MemoryStream.Abstract;
using Soenneker.Utils.Path.Abstract;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Pdfs.Html;

/// <inheritdoc cref="IHtmlPdfUtil" />
public sealed class HtmlPdfUtil : IHtmlPdfUtil, IDisposable, IAsyncDisposable
{
    private readonly IPlaywrightInstallationUtil _playwrightInstallationUtil;
    private readonly HtmlPdfUtilOptions _options;
    private static readonly Action<ILogger, int, long, Exception?> LogGenerated =
        LoggerMessage.Define<int, long>(LogLevel.Debug, default, "Generated a {PdfSize} byte PDF in {ElapsedMilliseconds} ms");

    private static readonly Action<ILogger, TimeSpan, Exception?> LogTimeout =
        LoggerMessage.Define<TimeSpan>(LogLevel.Warning, default, "PDF generation exceeded the configured timeout of {RenderTimeout}");

    private static readonly Action<ILogger, long, Exception?> LogFailure =
        LoggerMessage.Define<long>(LogLevel.Warning, default, "PDF generation failed after {ElapsedMilliseconds} ms");

    private static readonly Action<ILogger, int, Exception?> LogStarting =
        LoggerMessage.Define<int>(LogLevel.Information, default, "Starting the shared Chromium browser with a maximum PDF concurrency of {MaxConcurrency}");

    private static readonly Action<ILogger, string, Exception?> LogCleanup =
        LoggerMessage.Define<string>(LogLevel.Warning, default, "Unable to remove temporary PDF file {TemporaryPath}");

    private readonly ILogger<HtmlPdfUtil> _logger;
    private readonly IFileUtil _fileUtil;
    private readonly IPathUtil _pathUtil;
    private readonly AsyncSemaphore _concurrencyGate;
    private readonly AsyncLock _initializationLock = new();

    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private int _disposed;

    public HtmlPdfUtil(IPlaywrightInstallationUtil playwrightInstallationUtil, IOptions<HtmlPdfUtilOptions> options, ILogger<HtmlPdfUtil> logger,
        IFileUtil fileUtil, IMemoryStreamUtil memoryStreamUtil, IPathUtil pathUtil)
    {
        _playwrightInstallationUtil = playwrightInstallationUtil;
        _options = options.Value;
        _logger = logger;
        _fileUtil = fileUtil;
        _pathUtil = pathUtil;

        if (_options.MaxConcurrency < 1)
            throw new ArgumentOutOfRangeException(nameof(options), _options.MaxConcurrency, "Maximum concurrency must be at least one.");

        if (_options.RenderTimeout != Timeout.InfiniteTimeSpan && _options.RenderTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), _options.RenderTimeout, "Render timeout must be positive or infinite.");

        ArgumentNullException.ThrowIfNull(_options.LaunchOptions);

        _concurrencyGate = new AsyncSemaphore(_options.MaxConcurrency);
    }

    public async ValueTask<Stream> Generate(string html, HtmlPdfOptions? options = null, CancellationToken cancellationToken = default)
    {
        byte[] bytes = await GenerateBytes(html, options, cancellationToken).NoSync();
        cancellationToken.ThrowIfCancellationRequested();
        // Playwright returns an owned array. The stream can use it directly.
        return new MemoryStream(bytes);
    }

    public async ValueTask GenerateToStream(string html, Stream destination, HtmlPdfOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);

        if (!destination.CanWrite)
            throw new ArgumentException("The destination stream must be writable.", nameof(destination));

        byte[] bytes = await GenerateBytes(html, options, cancellationToken).NoSync();
        await destination.WriteAsync(bytes, cancellationToken).NoSync();
    }

    public async ValueTask GenerateToFile(string html, string outputPath, HtmlPdfOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        byte[] bytes = await GenerateBytes(html, options, cancellationToken).NoSync();
        string fullOutputPath = Path.GetFullPath(outputPath);
        string directory = Path.GetDirectoryName(fullOutputPath)!;
        string temporaryPath = await _pathUtil.GetRandomUniqueFilePath(directory, ".tmp", cancellationToken).NoSync();

        try
        {
            await _fileUtil.Write(temporaryPath, bytes, log: false, cancellationToken).NoSync();
            await _fileUtil.Move(temporaryPath, fullOutputPath, log: false, cancellationToken).NoSync();
        }
        catch
        {
            bool deleted = await _fileUtil.TryDelete(temporaryPath, log: false).NoSync();

            if (!deleted)
                LogCleanup(_logger, temporaryPath, null);
            throw;
        }
    }

    private async ValueTask<byte[]> GenerateBytes(string html, HtmlPdfOptions? options, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(html);

        ThrowIfDisposed();
        using SemaphoreLease lease = await _concurrencyGate.Acquire(cancellationToken).NoSync();
        ThrowIfDisposed();

        IBrowser browser = await GetBrowser(cancellationToken).NoSync();

        using CancellationTokenSource? renderTimeoutSource = _options.RenderTimeout == Timeout.InfiniteTimeSpan
            ? null
            : cancellationToken.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) : new CancellationTokenSource();
        renderTimeoutSource?.CancelAfter(_options.RenderTimeout);
        CancellationToken renderToken = renderTimeoutSource?.Token ?? cancellationToken;
        long startedAt = Environment.TickCount64;

        try
        {
            await using IBrowserContext context = await AwaitOwnedResource(browser.NewContextAsync(options?.ContextOptions), renderToken,
                static value => value.DisposeAsync()).NoSync();

            if (options?.BlockNetworkRequests == true)
            {
                await context.RouteAsync("http://**/*", route => route.AbortAsync()).WaitAsync(renderToken).NoSync();
                await context.RouteAsync("https://**/*", route => route.AbortAsync()).WaitAsync(renderToken).NoSync();
            }

            IPage page = await context.NewPageAsync()
                                      .WaitAsync(renderToken)
                                      .NoSync();

            await page.SetContentAsync(html, options?.ContentOptions)
                      .WaitAsync(renderToken)
                      .NoSync();

            if (options?.WaitForFonts != false && options?.ContextOptions?.JavaScriptEnabled != false)
            {
                await page.EvaluateAsync<object?>("() => document.fonts.ready")
                          .WaitAsync(renderToken)
                          .NoSync();
            }

            byte[] bytes = await page.PdfAsync(options?.PdfOptions)
                                     .WaitAsync(renderToken)
                                     .NoSync();

            LogGenerated(_logger, bytes.Length, Environment.TickCount64 - startedAt, null);
            return bytes;
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested && renderTimeoutSource?.IsCancellationRequested == true)
        {
            LogTimeout(_logger, _options.RenderTimeout, null);
            throw new TimeoutException($"PDF generation exceeded the configured timeout of {_options.RenderTimeout}.", exception);
        }
        catch (Exception exception)
        {
            LogFailure(_logger, Environment.TickCount64 - startedAt, exception);
            throw;
        }
    }

    private async ValueTask<IBrowser> GetBrowser(CancellationToken cancellationToken)
    {
        if (_browser is { IsConnected: true })
            return _browser;

        using (await _initializationLock.Lock(cancellationToken).NoSync())
        {
            ThrowIfDisposed();

            if (_browser is { IsConnected: true })
                return _browser;

            if (_browser != null)
            {
                _logger.LogWarning("The shared Chromium browser disconnected; starting a replacement");
                await _browser.DisposeAsync().NoSync();
            }

            _playwright?.Dispose();

            await _playwrightInstallationUtil.EnsureInstalled(cancellationToken).NoSync();
            cancellationToken.ThrowIfCancellationRequested();

            LogStarting(_logger, _options.MaxConcurrency, null);

            IPlaywright playwright = await AwaitOwnedResource(Playwright.CreateAsync(), cancellationToken, static value =>
            {
                value.Dispose();
                return ValueTask.CompletedTask;
            }).NoSync();

            try
            {
                IBrowser browser = await AwaitOwnedResource(playwright.Chromium.LaunchAsync(_options.LaunchOptions), cancellationToken,
                    static value => value.DisposeAsync()).NoSync();

                _playwright = playwright;
                _browser = browser;
                return browser;
            }
            catch
            {
                playwright.Dispose();
                throw;
            }
        }
    }

    private static async ValueTask<T> AwaitOwnedResource<T>(Task<T> task, CancellationToken cancellationToken, Func<T, ValueTask> dispose)
    {
        try
        {
            return await task.WaitAsync(cancellationToken).NoSync();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Playwright acquisition continues after WaitAsync is canceled. Retain ownership of its eventual result.
            _ = DisposeAbandonedResource(task, dispose);
            throw;
        }
    }

    private static async Task DisposeAbandonedResource<T>(Task<T> task, Func<T, ValueTask> dispose)
    {
        try
        {
            T resource = await task.NoSync();
            await dispose(resource).NoSync();
        }
        catch
        {
            // Observe failures from the abandoned acquisition or cleanup; the caller already received cancellation.
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        var leases = new SemaphoreLease[_options.MaxConcurrency];
        var acquired = 0;

        try
        {
            for (; acquired < leases.Length; acquired++)
                leases[acquired] = await _concurrencyGate.Acquire().NoSync();

            using (await _initializationLock.Lock().NoSync())
            {
                if (_browser != null)
                    await _browser.DisposeAsync().NoSync();

                _playwright?.Dispose();
                _browser = null;
                _playwright = null;
            }
        }
        finally
        {
            for (var i = 0; i < acquired; i++)
                leases[i].Dispose();
        }

        await _initializationLock.DisposeAsync().NoSync();
    }
}
