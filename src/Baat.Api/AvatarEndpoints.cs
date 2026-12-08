using Baat.Application;
using Baat.Infrastructure;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

static class AvatarEndpoints
{
    public static void MapAvatars(this RouteGroupBuilder api)
    {
        api.MapGet("/users/{id:guid}/avatar", async (Guid id, ChatDb db, HttpContext context, CancellationToken ct) =>
        {
            var image = await db.Users.AsNoTracking().Where(u => u.Id == id)
                .Select(u => new { u.Avatar, u.AvatarContentType }).SingleOrDefaultAsync(ct);
            if (image?.Avatar is null || image.AvatarContentType is null) return Results.NotFound();
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers.CacheControl = "private, no-store";
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
            return Results.File(image.Avatar, image.AvatarContentType);
        });
        api.MapPut("/profile/avatar", async (HttpContext context, ChatDb db, ICurrentUser actor,
            IHubContext<ChatHub> hub, CancellationToken ct) =>
        {
            if (context.Request.ContentLength is not > 0 or > AvatarMedia.MaxBytes)
                return Results.BadRequest("Choose a JPEG or PNG picture smaller than 2 MB.");
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = await context.Request.Body.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + read > AvatarMedia.MaxBytes) return Results.BadRequest("Picture must be smaller than 2 MB.");
                buffer.Write(chunk, 0, read);
            }
            var bytes = buffer.ToArray();
            var type = AvatarMedia.Detect(bytes);
            if (type is null) return Results.BadRequest("Choose a valid JPEG or PNG, up to 2048 × 2048 pixels.");
            var user = await db.Users.SingleAsync(u => u.Id == actor.UserId, ct);
            user.Avatar = bytes;
            user.AvatarContentType = type;
            user.AvatarVersion = Guid.NewGuid();
            await db.SaveChangesAsync(ct);
            await hub.Clients.All.SendAsync("PeopleChanged", ct);
            return Results.Ok();
        });
        api.MapDelete("/profile/avatar", async (ChatDb db, ICurrentUser actor, IHubContext<ChatHub> hub, CancellationToken ct) =>
        {
            var user = await db.Users.SingleAsync(u => u.Id == actor.UserId, ct);
            user.Avatar = null;
            user.AvatarContentType = null;
            user.AvatarVersion = null;
            await db.SaveChangesAsync(ct);
            await hub.Clients.All.SendAsync("PeopleChanged", ct);
            return Results.Ok();
        });
    }
}
