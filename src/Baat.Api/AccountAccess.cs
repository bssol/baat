using System.Security.Claims;
using Baat.Domain.Entities;
using Baat.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

static class AccountAccess
{
    public const string StampClaim = "baat.session";

    public static async Task<bool> ValidAsync(ClaimsPrincipal? principal, IServiceProvider services)
    {
        if (!Guid.TryParse(principal?.FindFirstValue(ClaimTypes.NameIdentifier), out var id)) return false;
        var stamp = principal?.FindFirstValue(StampClaim);
        if (string.IsNullOrEmpty(stamp)) return false;
        var db = services.GetRequiredService<ChatDb>();
        return await db.Users.AsNoTracking().AnyAsync(u => u.Id == id && u.AccountStatus == "Active" &&
            u.SecurityStamp == stamp);
    }

    public static async Task BootstrapAsync(IServiceProvider services, IConfiguration config)
    {
        var name = config["BootstrapAdmin:UserName"]?.Trim();
        if (string.IsNullOrEmpty(name)) return;
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ChatDb>();
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("""
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource='Baat.UserAdministration', @LockMode='Exclusive',
                @LockOwner='Transaction', @LockTimeout=10000;
            IF @result < 0 THROW 51000, 'Could not acquire administrator setup lock.', 1;
            """);
        // Bootstrap is only available until an administrator has been established.
        if (await db.Users.AnyAsync(u => u.IsAdmin)) return;
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await users.FindByNameAsync(name);
        if (user is null)
        {
            var password = config["BootstrapAdmin:Password"];
            if (string.IsNullOrEmpty(password))
                throw new InvalidOperationException("Set BootstrapAdmin:Password to create the initial administrator.");
            user = new ApplicationUser { Id = Guid.NewGuid(), UserName = name, DisplayName = name };
            var result = await users.CreateAsync(user, password);
            if (!result.Succeeded) throw new InvalidOperationException(string.Join(" ", result.Errors.Select(e => e.Description)));
        }
        user.IsAdmin = true;
        user.AccountStatus = "Active";
        var updated = await users.UpdateAsync(user);
        if (!updated.Succeeded) throw new InvalidOperationException("Could not establish the initial administrator.");
        db.Add(new UserAudit { ActorId = user.Id, UserId = user.Id, Detail = "Initial administrator configured" });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }
}
