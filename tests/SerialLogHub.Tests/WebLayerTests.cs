using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SerialLogHub.Web.Controllers;
using SerialLogHub.Web.Models;
using SerialLogHub.Web.Services;
using Xunit;

namespace SerialLogHub.Tests;

public sealed class WebLayerTests
{
    [Fact]
    public void UserConnectionManager_SupportsMultipleTabsPerUser()
    {
        var manager = new UserConnectionManager();
        manager.AddConnection("demo@serialloghub.local", "conn-tab-1");
        manager.AddConnection("demo@serialloghub.local", "conn-tab-2");

        var all = manager.GetConnectionIds("DEMO@SERIALLOGHUB.LOCAL");
        Assert.Equal(2, all.Count);
        Assert.Contains("conn-tab-1", all);
        Assert.Contains("conn-tab-2", all);

        manager.RemoveConnection("conn-tab-1");
        var remaining = manager.GetConnectionIds("demo@serialloghub.local");
        Assert.Single(remaining);
        Assert.Equal("conn-tab-2", remaining[0]);

        manager.RemoveConnection("conn-tab-2");
        Assert.Empty(manager.GetConnectionIds("demo@serialloghub.local"));
    }

    [Theory]
    [InlineData(40, 10, 20, 80)]
    [InlineData(20, 20, 20, 80)]
    [InlineData(10, 30, -5, 80)]
    [InlineData(10, 30, 20, 105)]
    [InlineData(10, 30, 60, 40)]
    public async Task SettingsController_SetMM_RejectsInvalidThresholds(int minTemp, int maxTemp, int minHum, int maxHum)
    {
        var config = new ConfigurationBuilder().Build();
        var apiClient = new ApiClientService(new HttpClient(), config, NullLogger<ApiClientService>.Instance);
        var controller = new SettingsController(apiClient);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    new[] { new Claim(ClaimTypes.Name, "demo@serialloghub.local") }, "TestAuth"))
            }
        };

        var result = await controller.SetMM(
            new CalibrationModel { SelectedPort = "COM99", SelectedBaudRate = 9600 },
            new ThresholdModel { MinTemp = minTemp, MaxTemp = maxTemp, MinHum = minHum, MaxHum = maxHum },
            CancellationToken.None);

        string json = JsonSerializer.Serialize(result.Value);
        Assert.Contains("\"status\":\"error\"", json);
    }

    [Theory]
    [InlineData("")]
    [InlineData("No COM ports detected")]
    [InlineData("No active session")]
    public async Task HomeController_TestConnection_RejectsPlaceholderPorts(string port)
    {
        var config = new ConfigurationBuilder().Build();
        var apiClient = new ApiClientService(new HttpClient(), config, NullLogger<ApiClientService>.Instance);
        var controller = new HomeController(
            NullLogger<HomeController>.Instance,
            apiClient,
            null!,
            new UserConnectionManager(),
            config);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    new[] { new Claim(ClaimTypes.Name, "demo@serialloghub.local") }, "TestAuth"))
            }
        };

        var result = await controller.TestConnection(
            new SerialPortModel { SelectedPort = port, SelectedBaudRate = 9600 },
            CancellationToken.None);

        string json = JsonSerializer.Serialize(result.Value);
        Assert.Contains("\"status\":\"Error\"", json);
    }

    [Fact]
    public void NotificationHub_EnforcesAuthorizeAttribute_AndIsolatesOperatorAndDeviceGroups()
    {
        var authorizeAttr = typeof(SerialLogHub.Web.Hubs.NotificationHub)
            .GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), inherit: true);
        Assert.NotEmpty(authorizeAttr);

        string aliceUserGroup = SerialLogHub.Web.Hubs.NotificationHub.GetUserGroupName("Alice@Example.com ");
        string bobUserGroup = SerialLogHub.Web.Hubs.NotificationHub.GetUserGroupName("bob@example.com");
        Assert.Equal("user:alice@example.com", aliceUserGroup);
        Assert.NotEqual(aliceUserGroup, bobUserGroup);

        string aliceDeviceGroup = SerialLogHub.Web.Hubs.NotificationHub.GetDeviceGroupName("alice@example.com", "com99");
        string bobDeviceGroup = SerialLogHub.Web.Hubs.NotificationHub.GetDeviceGroupName("bob@example.com", "COM99");
        Assert.Equal("device:alice@example.com:COM99", aliceDeviceGroup);
        Assert.Equal("device:bob@example.com:COM99", bobDeviceGroup);
        Assert.NotEqual(aliceDeviceGroup, bobDeviceGroup);
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, int, HttpResponseMessage> _responder;
        public int CallCount { get; private set; }

        public StubHttpMessageHandler(Func<HttpRequestMessage, int, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(_responder(request, CallCount));
        }
    }

    [Fact]
    public async Task ApiClientService_LoginAsync_RetriesTransient503ColdStartAndSucceeds()
    {
        var handler = new StubHttpMessageHandler((_, attempt) =>
        {
            if (attempt < 3)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"email\":\"demo@serialloghub.local\",\"operatorToken\":\"tok\"}", Encoding.UTF8, "application/json")
            };
        });

        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://example.test/api/") };
        var config = new ConfigurationBuilder().Build();
        var service = new ApiClientService(httpClient, config, NullLogger<ApiClientService>.Instance, retryBaseDelay: TimeSpan.FromMilliseconds(10));

        var (success, content) = await service.LoginAsync(new UserModel
        {
            Email = "demo@serialloghub.local",
            HashedPassword = "Demo1234!"
        });

        Assert.True(success);
        Assert.Equal(3, handler.CallCount);
        Assert.Contains("demo@serialloghub.local", content);
    }

    [Fact]
    public async Task ApiClientService_LoginAsync_DoesNotRetry401Unauthorized()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("Incorrect password.", Encoding.UTF8, "text/plain")
            });

        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://example.test/api/") };
        var config = new ConfigurationBuilder().Build();
        var service = new ApiClientService(httpClient, config, NullLogger<ApiClientService>.Instance, retryBaseDelay: TimeSpan.FromMilliseconds(10));

        var (success, content) = await service.LoginAsync(new UserModel
        {
            Email = "demo@serialloghub.local",
            HashedPassword = "WrongPassword!"
        });

        Assert.False(success);
        Assert.Equal(1, handler.CallCount);
        Assert.Equal("Incorrect password.", content);
    }

    [Fact]
    public async Task ApiClientService_CheckApiHealthAsync_ReportsReadyAndUnreadyAccurately()
    {
        var readyHandler = new StubHttpMessageHandler((req, _) =>
        {
            Assert.EndsWith("/api/health", req.RequestUri?.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"status\":\"Healthy\"}", Encoding.UTF8, "application/json")
            };
        });

        using var readyClient = new HttpClient(readyHandler) { BaseAddress = new Uri("https://example.test/api/") };
        var config = new ConfigurationBuilder().Build();
        var readyService = new ApiClientService(readyClient, config, NullLogger<ApiClientService>.Instance);

        var readyRes = await readyService.CheckApiHealthAsync();
        Assert.True(readyRes.IsReady);
        Assert.Equal(200, readyRes.StatusCode);

        var wakingHandler = new StubHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        using var wakingClient = new HttpClient(wakingHandler) { BaseAddress = new Uri("https://example.test/api/") };
        var wakingService = new ApiClientService(wakingClient, config, NullLogger<ApiClientService>.Instance);

        var wakingRes = await wakingService.CheckApiHealthAsync();
        Assert.False(wakingRes.IsReady);
        Assert.Equal(503, wakingRes.StatusCode);
    }
}
