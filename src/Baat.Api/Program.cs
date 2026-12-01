using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using Baat.Application;
using Baat.Domain.Entities;
using Baat.Infrastructure;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Baat.Domain.Enums;

var builder = WebApplication.CreateBuilder(args);
var dev = builder.Environment.IsDevelopment();
var connection = builder.Configuration.GetConnectionString("Baat") ?? (dev
    ? @"Server=(localdb)\MSSQLLocalDB;Database=Baat;Integrated Security=true;TrustServerCertificate=true"
    : throw new InvalidOperationException("Configure ConnectionStrings:Baat."));
var secret = builder.Configuration["Jwt:Key"];
var key = new SymmetricSecurityKey(secret != null ? Convert.FromBase64String(secret) :
    dev ? RandomNumberGenerator.GetBytes(32) : throw new InvalidOperationException("Configure Jwt:Key."));
if (key.KeySize < 256) throw new InvalidOperationException("JWT key requires 32 bytes.");
builder.Services.AddBaatInfrastructure(connection, Path.Combine(builder.Environment.ContentRootPath, "App_Data", "files"));
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUser, Actor>();
builder.Services.AddScoped<ChatHandlers>();
builder.Services.AddAuthorization();
builder.Services.AddCors(options => options.AddPolicy("Client", policy => policy
    .WithOrigins("http://localhost:5175", "https://localhost:7242")
    .AllowAnyHeader().AllowAnyMethod().AllowCredentials()));
builder.Services.AddProblemDetails();
if (dev) builder.Services.AddOpenApi();
builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = IdentityConstants.ApplicationScheme;
    options.DefaultChallengeScheme = IdentityConstants.ApplicationScheme;
})
.AddCookie(IdentityConstants.ApplicationScheme, options =>
{
    options.Cookie.Name = ".Baat.Auth";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = dev ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
    options.SlidingExpiration = true;
    options.Events.OnRedirectToLogin = context =>
    {
        if (context.Request.Path.StartsWithSegments("/api") || context.Request.Path.StartsWithSegments("/chat-hub"))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        }
        context.Response.Redirect(context.RedirectUri);
        return Task.CompletedTask;
    };
})
.AddJwtBearer(o =>
{
    o.TokenValidationParameters = new() { ValidIssuer = "Baat", ValidAudience = "Baat.Client",
        IssuerSigningKey = key, ValidateIssuerSigningKey = true, ValidateLifetime = true, ClockSkew = TimeSpan.Zero };
    o.Events = new() { OnMessageReceived = ctx => {
        ctx.Token = ctx.Request.Cookies["baat.jwt"];
        return Task.CompletedTask;
    }};
});
var app = builder.Build();
if (dev)
{
    app.MapOpenApi();
    app.UseSwaggerUI(options => options.SwaggerEndpoint("/openapi/v1.json", "Baat API v1"));
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<ChatDb>();
    await db.Database.EnsureCreatedAsync();
    await MessageSchema.UpgradeAsync(db);
}
app.UseExceptionHandler();
app.UseHttpsRedirection();
app.UseBlazorFrameworkFiles();
app.UseStaticFiles();
app.UseCors("Client");
app.UseAuthentication();
app.UseAuthorization();
app.MapPost("/api/register", async (Credentials input, UserManager<ApplicationUser> users) =>
{
    var name = input.Name?.Trim();
    if (string.IsNullOrEmpty(name) || name.Length > 80 || string.IsNullOrEmpty(input.Password))
        return Results.BadRequest("Enter a username and password.");
    var created = await users.CreateAsync(new ApplicationUser { Id = Guid.NewGuid(), UserName = name, DisplayName = name }, input.Password);
    return created.Succeeded ? Results.Ok() : Results.BadRequest(string.Join(" ", created.Errors.Select(e => e.Description)));
});
app.MapPost("/api/login", async (Credentials input, UserManager<ApplicationUser> users,
    SignInManager<ApplicationUser> signIn, HttpContext ctx) =>
{
    var user = await users.FindByNameAsync(input.Name?.Trim() ?? "");
    if (user == null || await users.IsLockedOutAsync(user)) return Results.Unauthorized();
    if (!await users.CheckPasswordAsync(user, input.Password ?? ""))
    {
        await users.AccessFailedAsync(user);
        return Results.Unauthorized();
    }
    await users.ResetAccessFailedCountAsync(user);
    await signIn.SignInAsync(user, isPersistent: false);
    var expires = DateTime.UtcNow.AddHours(8);
    var jwt = new JwtSecurityToken("Baat", "Baat.Client", [new(JwtRegisteredClaimNames.Sub, user.Id.ToString())],
        expires: expires, signingCredentials: new(key, SecurityAlgorithms.HmacSha256));
    // Keep JWT available for future non-browser clients. Browser requests use the Identity cookie.
    ctx.Response.Cookies.Append("baat.jwt", new JwtSecurityTokenHandler().WriteToken(jwt),
        new() { HttpOnly = true, Secure = !dev || ctx.Request.IsHttps, SameSite = SameSiteMode.Strict, Path = "/", Expires = expires });
    return Results.Ok();
});
var api = app.MapGroup("/api").RequireAuthorization();
api.MapPost("/logout", async (SignInManager<ApplicationUser> signIn, HttpContext ctx) =>
{
    await signIn.SignOutAsync();
    ctx.Response.Cookies.Delete("baat.jwt");
    return Results.Ok();
});
api.MapGet("/me", (ICurrentUser actor) => actor.UserId);
api.MapPeopleFeatures();
api.MapGet("/chats", async (ChatHandlers h, CancellationToken ct) => Reply(await h.Handle(new ListMyConversations(), ct)));
api.MapPost("/chats/{id:guid}/read", async (Guid id, ReadUpTo input, ICurrentUser actor, IChatStore store,
    ChatDb db, Microsoft.AspNetCore.SignalR.IHubContext<ChatHub> hub, CancellationToken ct) =>
{
    if (actor.UserId is not Guid userId) return Results.Unauthorized();
    if (!await store.MarkReadAsync(userId, id, input.MessageId, ct)) return Results.NotFound();
    await PeopleEndpoints.Notify(id, db, hub, ct);
    return Results.NoContent();
});
api.MapPost("/channels", async (CreateChannel cmd, ChatHandlers h, CancellationToken ct) => Reply(await h.Handle(cmd, ct)));
api.MapPost("/channels/{id:guid}/members", async (Guid id, AddMemberRequest input, ChatHandlers h, CancellationToken ct) =>
    Reply(await h.Handle(new AddChannelMember(id, input.UserId), ct)));
api.MapPost("/direct", async (StartDirectMessage cmd, ChatHandlers h, CancellationToken ct) => Reply(await h.Handle(cmd, ct)));
api.MapPost("/messages", async (SendMessage cmd, ChatHandlers h, CancellationToken ct) => Reply(await h.Handle(cmd, ct)));
api.MapPatch("/conversations/{conversationId:guid}/messages/{messageId:guid}", async (Guid conversationId, Guid messageId,
    EditMessageBody input, ChatHandlers h, CancellationToken ct) =>
    Reply(await h.Handle(new EditMessage(conversationId, messageId, input.Content, input.RichContent, input.ExpectedUpdatedAt), ct)));
api.MapDelete("/conversations/{conversationId:guid}/messages/{messageId:guid}", async (Guid conversationId, Guid messageId,
    ChatHandlers h, CancellationToken ct) => Reply(await h.Handle(new DeleteMessage(conversationId, messageId), ct)));
api.MapPost("/conversations/{id:guid}/attachment", async (Guid id, HttpContext context, ICurrentUser actor,
    ChatDb db, IChatStore store, IFileStorageService files, CancellationToken ct) =>
{
    const long limit = 10 * 1024 * 1024;
    if (actor.UserId is not Guid userId) return Results.Unauthorized();
    if (context.Request.ContentLength is not > 0 or > limit) return Results.BadRequest("File must be between 1 byte and 10 MB.");
    if (!await db.Members.AnyAsync(m => m.ConversationId == id && m.UserId == userId, ct)) return Results.NotFound();
    var name = context.Request.Headers["X-File-Name"].ToString();
    try { name = Uri.UnescapeDataString(name); } catch (UriFormatException) { return Results.BadRequest("Invalid file name."); }
    name = Path.GetFileName(name.Replace('\\', '/'));
    if (string.IsNullOrWhiteSpace(name) || name.Length > 180 || name.Any(char.IsControl))
        return Results.BadRequest("Invalid file name.");
    var key = await files.SaveAsync(context.Request.Body, ct);
    var committed = false;
    try
    {
        await using var stream = files.OpenRead(key);
        if (stream.Length == 0 || stream.Length > limit || stream.Length != context.Request.ContentLength)
            return Results.BadRequest("Invalid file size.");
        byte[] header = new byte[12];
        var length = await stream.ReadAsync(header, ct);
        var voice = context.Request.Headers["X-Voice-Note"] == "true";
        var audioType = voice ? VoiceNoteMedia.Detect(header.AsSpan(0, length), context.Request.ContentType) : null;
        if (voice && audioType is null) return Results.BadRequest("Unsupported voice note format. Record the note again.");
        var type = audioType ?? (length >= 8 && header.AsSpan(0, 8).SequenceEqual(new byte[] {137,80,78,71,13,10,26,10}) ? "image/png" :
            length >= 3 && header[0] == 255 && header[1] == 216 && header[2] == 255 ? "image/jpeg" :
            length >= 6 && (System.Text.Encoding.ASCII.GetString(header, 0, 6) is "GIF87a" or "GIF89a") ? "image/gif" :
            "application/octet-stream");
        var message = new Message(id, userId, voice ? "Voice note" : "", type.StartsWith("image/") ? MessageType.Image : MessageType.File);
        var attachment = new Attachment(message.Id, name, key.ToString(), type, stream.Length);
        message.Attachments.Add(attachment);
        if (!await store.AppendForMemberAsync(message, ct)) return Results.NotFound();
        committed = true;
        return Results.Ok(new MessageDto(message.Id, id, userId, message.Content, message.CreatedAt,
            new AttachmentDto(attachment.Id, name, type, attachment.FileSize)));
    }
    finally { if (!committed) files.Delete(key); }
}).DisableAntiforgery();
api.MapGet("/attachments/{id:guid}", async (Guid id, HttpContext context, ICurrentUser actor, ChatDb db,
    IFileStorageService files, CancellationToken ct) =>
{
    var item = await db.Set<Attachment>().AsNoTracking().Where(a => a.Id == id && a.Message.DeletedAt == null &&
        a.Message.Conversation.Members.Any(m => m.UserId == actor.UserId))
        .Select(a => new { a.StoragePath, a.ContentType, a.FileName }).SingleOrDefaultAsync(ct);
    if (item is null || !Guid.TryParse(item.StoragePath, out var key)) return Results.NotFound();
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers.CacheControl = "private, no-store";
    if (item.ContentType.StartsWith("audio/") && context.Request.Query["download"] == "true")
        return Results.File(files.OpenRead(key), item.ContentType, item.FileName, enableRangeProcessing: true);
    if (item.ContentType.StartsWith("image/") || item.ContentType.StartsWith("audio/"))
        return Results.File(files.OpenRead(key), item.ContentType, enableRangeProcessing: true);
    return Results.File(files.OpenRead(key), "application/octet-stream", item.FileName, enableRangeProcessing: true);
});
api.MapGet("/history/{id:guid}", async (Guid id, DateTimeOffset? before, Guid? cursor, ChatHandlers h, CancellationToken ct) =>
    Reply(await h.Handle(new GetHistory(id, before.HasValue ? new(before.Value, cursor ?? Guid.Empty) : null), ct)));
app.MapHub<ChatHub>("/chat-hub", o => o.CloseOnAuthenticationExpiration = true);
app.MapFallbackToFile("index.html");
app.Run();

static IResult Reply<T>(Result<T> result) => result.Error?.Code switch {
    ErrorCode.NotFound => Results.NotFound(), ErrorCode.Unauthenticated => Results.Unauthorized(),
    ErrorCode.Invalid => Results.BadRequest(result.Error.Detail),
    ErrorCode.Conflict => Results.Conflict(result.Error.Detail), _ => Results.Ok(result.Value)
};
record Credentials(string Name, string Password);
record AddMemberRequest(Guid UserId);
record ReadUpTo(Guid MessageId);
record EditMessageBody(string Content, string? RichContent = null, DateTimeOffset? ExpectedUpdatedAt = null);
sealed class Actor(IHttpContextAccessor accessor) : ICurrentUser
{
    public Guid? UserId => Guid.TryParse(accessor.HttpContext?.User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;
}
