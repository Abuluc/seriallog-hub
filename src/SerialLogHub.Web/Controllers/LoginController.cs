using Microsoft.AspNetCore.Mvc;
using SerialLogHub.Web.Services;

namespace SerialLogHub.Web.Controllers;

public class LoginController : Controller
{
    private readonly IConfiguration _configuration;
    private readonly ApiWarmupHostedService? _warmupService;

    public LoginController(IConfiguration configuration, ApiWarmupHostedService? warmupService = null)
    {
        _configuration = configuration;
        _warmupService = warmupService;
    }

    public IActionResult Index()
    {
        if (User.Identity?.IsAuthenticated == true)
        {
            return RedirectToAction("Index", "Home");
        }

        _warmupService?.TriggerImmediateWarmup();

        ViewBag.DemoModeEnabled = _configuration.GetValue("DemoMode:Enabled", false);
        ViewBag.DemoEmail = _configuration["DemoMode:DemoEmail"] ?? "demo@serialloghub.local";
        ViewBag.DemoUsername = _configuration["DemoMode:DemoUsername"] ?? "demo_operator";
        return View();
    }
}
