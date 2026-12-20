using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using ProjectMonitor.Core.Security;

namespace ProjectMonitor.Pages.Account;

public sealed class LoginModel(SignInService signIn) : PageModel
{
    /// <summary>One message for unknown users, wrong passwords and locked accounts: it never reveals which.</summary>
    public const string GenericFailure = "Sign-in failed. If this continues, try again later.";

    [BindProperty] public string UserName { get; set; } = "";
    [BindProperty] public string Password { get; set; } = "";
    [BindProperty] public bool Remember { get; set; }
    [BindProperty(SupportsGet = true)] public string? ReturnUrl { get; set; }
    public string? Message { get; private set; }

    public void OnGet() { }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var result = await signIn.PasswordSignInAsync(UserName, Password, Remember, ip, ct);
        Password = "";
        switch (result.Outcome)
        {
            case SignInOutcome.Succeeded:
                return LocalRedirect(Url.IsLocalUrl(ReturnUrl) ? ReturnUrl! : "/");
            case SignInOutcome.SourceLocked:
                Response.StatusCode = StatusCodes.Status429TooManyRequests;
                Response.Headers.RetryAfter = ((int)Math.Ceiling(result.RetryAfter!.Value.TotalSeconds)).ToString();
                Message = $"Too many failed attempts from this network. Try again in {Math.Ceiling(result.RetryAfter.Value.TotalMinutes):0} minutes.";
                return Page();
            default:
                Message = GenericFailure;
                return Page();
        }
    }
}
