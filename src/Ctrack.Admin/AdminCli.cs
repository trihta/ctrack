using System.Text;
using Microsoft.AspNetCore.Identity;

namespace Ctrack.Admin;

/// <summary>
/// Admin accounts can only be created on the server:
///   docker compose run --rm admin create-admin &lt;name&gt;
/// There is no sign-up page. Every admin must enrol an authenticator app before the account exists.
/// </summary>
public static class AdminCli
{
    public static async Task<int> CreateAdminAsync(IServiceProvider services, string userName)
    {
        using var scope = services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();

        Console.Write("Password (at least 14 characters): ");
        var password = ReadSecret();
        var user = new IdentityUser(userName);
        var created = await users.CreateAsync(user, password);
        if (!created.Succeeded)
        {
            foreach (var e in created.Errors) Console.Error.WriteLine(e.Description);
            return 1;
        }

        await users.ResetAuthenticatorKeyAsync(user);
        var key = await users.GetAuthenticatorKeyAsync(user);
        Console.WriteLine();
        Console.WriteLine("Add this to your authenticator app (or type the secret in by hand):");
        Console.WriteLine($"  otpauth://totp/ctrack-admin:{Uri.EscapeDataString(userName)}?secret={key}&issuer=ctrack-admin&digits=6");
        Console.WriteLine($"  secret: {key}");
        Console.Write("Enter the 6-digit code it shows: ");
        var code = (Console.ReadLine() ?? "").Replace(" ", "", StringComparison.Ordinal);

        var valid = await users.VerifyTwoFactorTokenAsync(user, users.Options.Tokens.AuthenticatorTokenProvider, code);
        if (!valid)
        {
            await users.DeleteAsync(user);
            Console.Error.WriteLine("Code did not match. Admin was not created; run the command again.");
            return 1;
        }

        await users.SetTwoFactorEnabledAsync(user, true);
        Console.WriteLine($"Admin '{userName}' created with an authenticator.");
        return 0;
    }

    private static string ReadSecret()
    {
        if (Console.IsInputRedirected) return Console.ReadLine() ?? "";
        var sb = new StringBuilder();
        ConsoleKeyInfo key;
        while ((key = Console.ReadKey(intercept: true)).Key != ConsoleKey.Enter)
        {
            if (key.Key == ConsoleKey.Backspace) { if (sb.Length > 0) sb.Length--; }
            else sb.Append(key.KeyChar);
        }
        Console.WriteLine();
        return sb.ToString();
    }
}
