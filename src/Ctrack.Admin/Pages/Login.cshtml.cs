using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Ctrack.Admin.Pages;

public class LoginModel(SignInManager<IdentityUser> signIn) : PageModel
{
    [BindProperty] public string UserName { get; set; } = "";
    [BindProperty] public string Password { get; set; } = "";
    public string? Error { get; private set; }

    public async Task<IActionResult> OnPostAsync()
    {
        var result = await signIn.PasswordSignInAsync(UserName, Password, isPersistent: false, lockoutOnFailure: true);
        if (result.RequiresTwoFactor) return RedirectToPage("/LoginWith2fa");
        if (result.IsLockedOut) { Error = "Too many attempts. Try again in 15 minutes."; return Page(); }
        if (result.Succeeded)
        {
            // An admin without an authenticator must not get in.
            await signIn.SignOutAsync();
            Error = "This administrator has no authenticator. Create the account again on the server.";
            return Page();
        }
        Error = "The user name or password is incorrect.";
        return Page();
    }
}
