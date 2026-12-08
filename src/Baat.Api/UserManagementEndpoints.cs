using Baat.Application;
using Baat.Domain.Entities;
using Baat.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

static class UserManagementEndpoints
{
    static readonly string[] Statuses = ["Pending", "Active", "Rejected", "Deactivated"];

    public static void MapUserManagement(this RouteGroupBuilder api)
    {
        var admin = api.MapGroup("/admin").RequireAuthorization("Admin");
        admin.MapGet("/users", async (ChatDb db, CancellationToken ct) => Results.Ok(await db.Users.AsNoTracking()
            .OrderBy(u => u.DisplayName).Select(u => new { u.Id, u.UserName, Name = u.DisplayName,
                u.AccountStatus, u.IsAdmin, u.AvatarVersion }).ToArrayAsync(ct)));
        admin.MapGet("/audit", async (ChatDb db, CancellationToken ct) => Results.Ok(await db.Set<UserAudit>()
            .AsNoTracking().OrderByDescending(a => a.At).Take(100).Select(a => new {
                a.Id, a.At, a.ActorId, a.UserId, a.Detail,
                ActorName = db.Users.Where(u => u.Id == a.ActorId).Select(u => u.DisplayName).FirstOrDefault(),
                UserName = db.Users.Where(u => u.Id == a.UserId).Select(u => u.DisplayName).FirstOrDefault()
            }).ToArrayAsync(ct)));
        admin.MapDelete("/users/{id:guid}", async (Guid id, ChatDb db, ICurrentUser actor,
            UserManager<ApplicationUser> users, CancellationToken ct) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await LockAsync(db, ct);
            if (!await db.Users.AsNoTracking().AnyAsync(u => u.Id == actor.UserId && u.IsAdmin && u.AccountStatus == "Active", ct))
                return Results.Forbid();
            var user = await users.FindByIdAsync(id.ToString());
            if (user is null) return Results.NotFound();
            if (user.AccountStatus != "Pending" || user.IsAdmin || user.Id == actor.UserId)
                return Results.BadRequest("Only pending account requests can be deleted.");
            // Older accounts may become Pending during upgrade. Preserve their chat history.
            if (await db.Members.AnyAsync(m => m.UserId == id, ct) ||
                await db.Messages.AnyAsync(m => m.SenderId == id, ct) ||
                await db.Conversations.AnyAsync(c => c.CreatedById == id, ct) ||
                await db.Set<DeliveryReceipt>().AnyAsync(r => r.UserId == id, ct) ||
                await db.Set<ReadReceipt>().AnyAsync(r => r.UserId == id, ct))
                return Results.BadRequest("This account has chat history. Deactivate it instead of deleting it.");
            var result = await users.DeleteAsync(user);
            if (!result.Succeeded) return Results.BadRequest(string.Join(" ", result.Errors.Select(e => e.Description)));
            db.Add(new UserAudit { ActorId = actor.UserId!.Value, UserId = id,
                Detail = $"Deleted pending request: {user.DisplayName} (@{user.UserName})" });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Results.NoContent();
        });
        admin.MapPut("/users/{id:guid}", async (Guid id, AdminUserUpdate input, ChatDb db, ICurrentUser actor,
            UserManager<ApplicationUser> users, PresenceTracker presence, IHubContext<ChatHub> hub, CancellationToken ct) =>
        {
            var name = input.Name?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > 80 || name.Any(char.IsControl) || !Statuses.Contains(input.AccountStatus))
                return Results.BadRequest("Enter a name of 1–80 characters and a valid account status.");
            if (input.IsAdmin && input.AccountStatus != "Active") return Results.BadRequest("An administrator must be active. Change the role to Member first.");
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await LockAsync(db, ct);
            if (!await db.Users.AsNoTracking().AnyAsync(u => u.Id == actor.UserId && u.IsAdmin && u.AccountStatus == "Active", ct))
                return Results.Forbid();
            var user = await users.FindByIdAsync(id.ToString());
            if (user is null) return Results.NotFound();
            if (user.IsAdmin && (!input.IsAdmin || input.AccountStatus != "Active") &&
                !await db.Users.AnyAsync(u => u.Id != id && u.IsAdmin && u.AccountStatus == "Active", ct))
                return Results.BadRequest("The last active administrator cannot be deactivated or changed to Member.");
            var before = $"{user.AccountStatus}/{(user.IsAdmin ? "Admin" : "Member")}";
            var previousName = user.DisplayName;
            var revoke = user.AccountStatus != input.AccountStatus || user.IsAdmin != input.IsAdmin;
            user.DisplayName = name;
            user.AccountStatus = input.AccountStatus;
            user.IsAdmin = input.IsAdmin;
            if (revoke) user.SecurityStamp = Guid.NewGuid().ToString();
            var result = await users.UpdateAsync(user);
            if (!result.Succeeded) return Results.BadRequest(string.Join(" ", result.Errors.Select(e => e.Description)));
            db.Add(new UserAudit { ActorId = actor.UserId!.Value, UserId = id,
                Detail = $"Updated profile ({previousName} → {name}); {before} → {user.AccountStatus}/{(user.IsAdmin ? "Admin" : "Member")}" });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            if (revoke) presence.Revoke(id);
            await hub.Clients.All.SendAsync("PeopleChanged", ct);
            return Results.Ok();
        });
        admin.MapPost("/users/{id:guid}/password-reset", async (Guid id, ChatDb db, ICurrentUser actor,
            UserManager<ApplicationUser> users, PresenceTracker presence, CancellationToken ct) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await LockAsync(db, ct);
            if (!await db.Users.AsNoTracking().AnyAsync(u => u.Id == actor.UserId && u.IsAdmin && u.AccountStatus == "Active", ct))
                return Results.Forbid();
            var user = await users.FindByIdAsync(id.ToString());
            if (user is null) return Results.NotFound();
            if (user.AccountStatus != "Active") return Results.BadRequest("Activate the user before creating a reset link.");
            var updated = await users.UpdateSecurityStampAsync(user);
            if (!updated.Succeeded) return Results.BadRequest("Could not revoke existing sessions.");
            var token = await users.GeneratePasswordResetTokenAsync(user);
            db.Add(new UserAudit { ActorId = actor.UserId!.Value, UserId = id, Detail = "Created password reset link; existing sessions revoked" });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            presence.Revoke(id);
            return Results.Ok(new { UserId = id, Token = token });
        });
    }

    static Task LockAsync(ChatDb db, CancellationToken ct) => db.Database.ExecuteSqlRawAsync("""
        DECLARE @result int;
        EXEC @result = sys.sp_getapplock @Resource='Baat.UserAdministration', @LockMode='Exclusive',
            @LockOwner='Transaction', @LockTimeout=10000;
        IF @result < 0 THROW 51000, 'Could not acquire user administration lock.', 1;
        """, ct);
}
record AdminUserUpdate(string Name, string AccountStatus, bool IsAdmin);
