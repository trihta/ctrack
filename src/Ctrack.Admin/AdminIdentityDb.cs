using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Ctrack.Admin;

/// <summary>Admin accounts live in their own database (ctrack_admin), never in the user database.</summary>
public sealed class AdminIdentityDb(DbContextOptions<AdminIdentityDb> options) : IdentityDbContext<IdentityUser>(options);
