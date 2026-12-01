namespace SerialLogHub.Web.Services;

/// <summary>
/// Keeps the backend SerialLogHub.Api warm and wakes it up immediately when
/// SerialLogHub.Web boots or when an operator visits the Login page.
/// </summary>
public sealed class ApiWarmupHostedService : BackgroundService
{
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan TriggerDebounce = TimeSpan.FromSeconds(10);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<ApiWarmupHostedService> _logger;
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);
    private long _lastTriggerTicks;

    public ApiWarmupHostedService(
        IHttpClientFactory httpClientFactory,
        ILogger<ApiWarmupHostedService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public bool IsApiReady { get; private set; }
    public DateTime? LastHealthyUtc { get; private set; }

    /// <summary>
    /// Requests an immediate background health ping (debounced to avoid burst spam).
    /// </summary>
    public void TriggerImmediateWarmup()
    {
        long nowTicks = DateTime.UtcNow.Ticks;
        long prevTicks = Interlocked.Read(ref _lastTriggerTicks);
        if (nowTicks - prevTicks < TriggerDebounce.Ticks)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastTriggerTicks, nowTicks, prevTicks) != prevTicks)
        {
            return;
        }

        try
        {
            if (_wakeSignal.CurrentCount == 0)
            {
                _wakeSignal.Release();
            }
        }
        catch (SemaphoreFullException)
        {
            // Already queued
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Trigger an initial warmup ping immediately as the Web host boots
        await PingApiHealthAsync(stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _wakeSignal.WaitAsync(KeepAliveInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            if (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            await PingApiHealthAsync(stoppingToken);
        }
    }

    private async Task PingApiHealthAsync(CancellationToken stoppingToken)
    {
        try
        {
            var client = _httpClientFactory.CreateClient("ApiWarmup");
            using var response = await client.GetAsync("health", stoppingToken);
            if (response.IsSuccessStatusCode)
            {
                if (!IsApiReady)
                {
                    _logger.LogInformation("Backend API warmup check succeeded (HTTP {StatusCode}).", (int)response.StatusCode);
                }

                IsApiReady = true;
                LastHealthyUtc = DateTime.UtcNow;
            }
            else
            {
                IsApiReady = false;
                _logger.LogWarning("Backend API warmup check returned HTTP {StatusCode}.", (int)response.StatusCode);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Application shutting down
        }
        catch (Exception ex)
        {
            IsApiReady = false;
            _logger.LogDebug(ex, "Backend API warmup ping did not succeed yet (service may still be waking up).");
        }
    }
}
