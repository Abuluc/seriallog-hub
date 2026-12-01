using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using SerialLogHub.Web.Models;

namespace SerialLogHub.Web.Services;

public class ApiClientService
{
    private const string DefaultRouteCulture = "en-US";
    private const string OperatorEmailHeaderName = "X-OPERATOR-EMAIL";
    private const int MaxColdStartAttempts = 4;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;
    private readonly ILogger<ApiClientService> _logger;
    private readonly IHttpContextAccessor? _httpContextAccessor;
    private readonly TimeSpan _retryBaseDelay;

    public ApiClientService(
        HttpClient httpClient,
        IConfiguration configuration,
        ILogger<ApiClientService> logger,
        IHttpContextAccessor? httpContextAccessor = null,
        TimeSpan? retryBaseDelay = null)
    {
        _httpClient = httpClient;
        _configuration = configuration;
        _logger = logger;
        _httpContextAccessor = httpContextAccessor;
        _retryBaseDelay = retryBaseDelay ?? TimeSpan.FromSeconds(2);
    }

    public async Task<(bool IsReady, int? StatusCode, string Message)> CheckApiHealthAsync(CancellationToken ct = default)
    {
        try
        {
            using var response = await _httpClient.GetAsync("health", ct);
            if (response.IsSuccessStatusCode)
            {
                return (true, (int)response.StatusCode, "Backend API Online");
            }

            return (false, (int)response.StatusCode, "Waking up backend API...");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (false, null, "Waking up backend API...");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogDebug(ex, "Backend API health probe not ready yet.");
            return (false, null, "Waking up backend API...");
        }
    }

    private static bool IsTransientColdStartStatus(HttpStatusCode statusCode)
    {
        return statusCode is HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout
            or HttpStatusCode.RequestTimeout;
    }

    private async Task<HttpResponseMessage> SendWithColdStartRetryAsync(
        Func<HttpRequestMessage> requestFactory,
        CancellationToken ct)
    {
        HttpResponseMessage? lastResponse = null;

        for (int attempt = 1; attempt <= MaxColdStartAttempts; attempt++)
        {
            try
            {
                using var req = requestFactory();
                var response = await _httpClient.SendAsync(req, ct);

                if (!IsTransientColdStartStatus(response.StatusCode) || attempt == MaxColdStartAttempts)
                {
                    return response;
                }

                _logger.LogWarning(
                    "Backend API returned transient cold-start HTTP {StatusCode} on attempt {Attempt}/{MaxAttempts}. Retrying...",
                    (int)response.StatusCode, attempt, MaxColdStartAttempts);

                lastResponse = response;
            }
            catch (HttpRequestException ex) when (attempt < MaxColdStartAttempts && !ct.IsCancellationRequested)
            {
                _logger.LogWarning(
                    ex,
                    "Transient network error reaching Backend API on attempt {Attempt}/{MaxAttempts}. Retrying...",
                    attempt, MaxColdStartAttempts);
            }
            catch (TaskCanceledException ex) when (attempt < MaxColdStartAttempts && !ct.IsCancellationRequested)
            {
                _logger.LogWarning(
                    ex,
                    "Per-attempt timeout reaching Backend API on attempt {Attempt}/{MaxAttempts}. Retrying...",
                    attempt, MaxColdStartAttempts);
            }

            if (lastResponse != null)
            {
                lastResponse.Dispose();
                lastResponse = null;
            }

            TimeSpan delay = TimeSpan.FromTicks(_retryBaseDelay.Ticks * attempt);
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, ct);
            }
        }

        // Unreachable in practice because loop returns on final attempt or throws on final exception
        using var finalReq = requestFactory();
        return await _httpClient.SendAsync(finalReq, ct);
    }

    private HttpRequestMessage CreateScopedRequest(HttpMethod method, string relativeUri, string operatorEmail, HttpContent? content = null)
    {
        var req = new HttpRequestMessage(method, relativeUri)
        {
            Content = content
        };
        if (!string.IsNullOrWhiteSpace(operatorEmail))
        {
            string cleanEmail = operatorEmail.Trim().ToLowerInvariant();
            req.Headers.Add(OperatorEmailHeaderName, cleanEmail);

            // 1. Prefer the operator's database-bound session token from the encrypted auth cookie claim
            string? claimToken = _httpContextAccessor?.HttpContext?.User?.FindFirst("OperatorToken")?.Value;
            if (!string.IsNullOrWhiteSpace(claimToken))
            {
                req.Headers.Add("X-OPERATOR-TOKEN", claimToken.Trim());
            }

            // 2. Also sign with the dedicated WebProxySigningSecret (never the shared ApiKey) if configured
            string? webProxySecret = _configuration["ApiSettings:WebProxySigningSecret"];
            if (!string.IsNullOrWhiteSpace(webProxySecret))
            {
                long unixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                string canonical = $"{cleanEmail}|{unixSeconds}";
                byte[] hmac = System.Security.Cryptography.HMACSHA256.HashData(
                    Encoding.UTF8.GetBytes(webProxySecret.Trim()),
                    Encoding.UTF8.GetBytes(canonical));

                req.Headers.Add("X-OPERATOR-TIMESTAMP", unixSeconds.ToString());
                req.Headers.Add("X-OPERATOR-PROOF", Convert.ToHexString(hmac).ToLowerInvariant());
            }
        }
        return req;
    }

    public async Task<(bool Success, string Content)> LoginAsync(UserModel model, CancellationToken ct = default)
    {
        var payload = new UserModel
        {
            Username = model.Username,
            Email = model.Email,
            HashedPassword = HashHelper.ComputeSha256(model.HashedPassword),
            VerificationToken = "none",
            ResetPasswordToken = "none"
        };

        using var response = await SendWithColdStartRetryAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "Auth/login") { Content = JsonContent.Create(payload) },
            ct);
        string content = await response.Content.ReadAsStringAsync(ct);
        return (response.IsSuccessStatusCode, content);
    }

    public async Task<(bool Success, string Content)> RegisterAsync(UserModel model, CancellationToken ct = default)
    {
        using var response = await SendWithColdStartRetryAsync(
            () => new HttpRequestMessage(HttpMethod.Post, $"auth/{DefaultRouteCulture}/register") { Content = JsonContent.Create(model) },
            ct);
        string content = await response.Content.ReadAsStringAsync(ct);
        return (response.IsSuccessStatusCode, content);
    }

    public async Task<(bool Success, string Content)> UpdateNameAsync(UpdateNameRequestModel request, CancellationToken ct = default)
    {
        var payload = new
        {
            email = request.Email,
            newValue = request.NewValue,
            currentPassword = HashHelper.ComputeSha256(request.CurrentPassword)
        };

        using var req = CreateScopedRequest(HttpMethod.Post, "auth/updatename", request.Email, JsonContent.Create(payload));
        using var response = await _httpClient.SendAsync(req, ct);
        string content = await response.Content.ReadAsStringAsync(ct);
        return (response.IsSuccessStatusCode, content);
    }

    public async Task<UserProfileDto?> GetProfileAsync(string email, CancellationToken ct = default)
    {
        using var req = CreateScopedRequest(HttpMethod.Get, $"Auth/profile?email={Uri.EscapeDataString(email)}", email);
        using var response = await _httpClient.SendAsync(req, ct);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        return await response.Content.ReadFromJsonAsync<UserProfileDto>(JsonOptions, ct);
    }

    public async Task<(bool Success, string Content)> SendResetMailAsync(string email, CancellationToken ct = default)
    {
        string json = JsonSerializer.Serialize(email);
        using var response = await SendWithColdStartRetryAsync(
            () => new HttpRequestMessage(HttpMethod.Post, $"Auth/{DefaultRouteCulture}/SendResetMail")
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            },
            ct);
        string body = await response.Content.ReadAsStringAsync(ct);
        return (response.IsSuccessStatusCode, body);
    }

    public async Task<(bool Success, string Content)> ResendVerificationEmailAsync(string email, CancellationToken ct = default)
    {
        string json = JsonSerializer.Serialize(email);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await _httpClient.PostAsync($"Auth/{DefaultRouteCulture}/resendverificationemail", content, ct);
        string body = await response.Content.ReadAsStringAsync(ct);
        return (response.IsSuccessStatusCode, body);
    }

    public async Task<List<string>> GetPortsAsync(string email, CancellationToken ct = default)
    {
        using var req = CreateScopedRequest(HttpMethod.Get, $"user/getports?email={Uri.EscapeDataString(email)}", email);
        using var response = await _httpClient.SendAsync(req, ct);
        if (!response.IsSuccessStatusCode)
        {
            return new List<string>();
        }

        var result = await response.Content.ReadFromJsonAsync<PortsApiResponse>(JsonOptions, ct);
        return result?.Ports ?? new List<string>();
    }

    public async Task<string> GetCommandHistoryJsonAsync(string email, int take = 25, CancellationToken ct = default)
    {
        using var req = CreateScopedRequest(HttpMethod.Get, $"user/history?email={Uri.EscapeDataString(email)}&take={Math.Clamp(take, 1, 100)}", email);
        using var response = await _httpClient.SendAsync(req, ct);
        if (!response.IsSuccessStatusCode)
        {
            return "[]";
        }

        return await response.Content.ReadAsStringAsync(ct);
    }

    public async Task<string> GetDevicesJsonAsync(string email, CancellationToken ct = default)
    {
        using var req = CreateScopedRequest(HttpMethod.Get, $"telemetry/devices?email={Uri.EscapeDataString(email)}", email);
        using var response = await _httpClient.SendAsync(req, ct);
        return response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(ct) : "[]";
    }

    public async Task<string> GetTelemetryHistoryJsonAsync(
        string email,
        int? deviceId,
        DateTime? fromUtc,
        DateTime? toUtc,
        bool anomaliesOnly,
        CancellationToken ct = default)
    {
        var sb = new StringBuilder($"telemetry/history?email={Uri.EscapeDataString(email)}&anomaliesOnly={anomaliesOnly}&pageSize=500");
        if (deviceId.HasValue) sb.Append($"&deviceId={deviceId.Value}");
        if (fromUtc.HasValue) sb.Append($"&fromUtc={Uri.EscapeDataString(fromUtc.Value.ToString("O"))}");
        if (toUtc.HasValue) sb.Append($"&toUtc={Uri.EscapeDataString(toUtc.Value.ToString("O"))}");

        using var req = CreateScopedRequest(HttpMethod.Get, sb.ToString(), email);
        using var response = await _httpClient.SendAsync(req, ct);
        return response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(ct) : "{}";
    }

    public async Task<string> CompareDevicesJsonAsync(string email, int deviceA, int deviceB, CancellationToken ct = default)
    {
        string url = $"telemetry/compare?email={Uri.EscapeDataString(email)}&deviceA={deviceA}&deviceB={deviceB}";
        using var req = CreateScopedRequest(HttpMethod.Get, url, email);
        using var response = await _httpClient.SendAsync(req, ct);
        return response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(ct) : "{}";
    }

    public async Task<string> IngestTelemetryJsonAsync(string email, string portName, string? deviceName, string rawCsvPayload, CancellationToken ct = default)
    {
        var payload = new
        {
            Email = email,
            PortName = portName,
            DeviceName = deviceName,
            RawCsvPayload = rawCsvPayload
        };

        using var req = CreateScopedRequest(HttpMethod.Post, "telemetry/ingest", email, JsonContent.Create(payload));
        using var response = await _httpClient.SendAsync(req, ct);
        return response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(ct) : "{}";
    }

    public async Task<bool> SendCommandAsync(CommandModel model, CancellationToken ct = default)
    {
        using var req = CreateScopedRequest(HttpMethod.Post, "user/SendCommand", model.Email, JsonContent.Create(model));
        using var response = await _httpClient.SendAsync(req, ct);
        return response.IsSuccessStatusCode;
    }

    public async Task<CommandModel?> GetCommandResponseAsync(string userEmail, string commandId, CancellationToken ct = default)
    {
        string url = $"user/getresponses?email={Uri.EscapeDataString(userEmail)}&CommandID={Uri.EscapeDataString(commandId)}";
        using var req = CreateScopedRequest(HttpMethod.Get, url, userEmail);
        using var response = await _httpClient.SendAsync(req, ct);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        return await response.Content.ReadFromJsonAsync<CommandModel>(JsonOptions, ct);
    }

    public async Task<CommandModel?> SendAndWaitForResponseAsync(CommandModel command, CancellationToken ct = default)
    {
        bool sent = await SendCommandAsync(command, ct);
        if (!sent || string.IsNullOrWhiteSpace(command.CommandID))
        {
            return null;
        }

        int timeoutSeconds = _configuration.GetValue("ApiSettings:CommandTimeoutSeconds", 30);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 3, 120)));

        try
        {
            while (!timeoutCts.Token.IsCancellationRequested)
            {
                var current = await GetCommandResponseAsync(command.Email, command.CommandID, timeoutCts.Token);
                if (current != null &&
                    (current.IsProcessed ||
                     (!string.IsNullOrWhiteSpace(current.Response) &&
                      !string.Equals(current.Response, "Pending", StringComparison.OrdinalIgnoreCase) &&
                      !string.Equals(current.Response, "Response yok", StringComparison.OrdinalIgnoreCase))))
                {
                    return current;
                }

                await Task.Delay(500, timeoutCts.Token);
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Timed out waiting for command {CommandId} response after {Timeout}s.", command.CommandID, timeoutSeconds);
        }

        return null;
    }
}
