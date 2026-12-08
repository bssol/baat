using Baat.Domain.Entities;
using Baat.Domain.Enums;
using Baat.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Data.SqlClient;
using Baat.Application;
using Baat.Shared;

void Check(bool condition, string detail)
{
    if (!condition) throw new Exception(detail);
}
var formatted = new RichDocument { Nodes = [new() { Tag = "p", Children = [new() { Tag = "strong", Children = [new() { Text = "Formatted" }] }] }] };
var formattedJson = RichContent.Write(formatted);
Check(RichContent.TryRead(formattedJson, out var parsed, out _) && RichContent.PlainText(parsed!) == "Formatted", "Formatted document validation failed.");
foreach (var bad in new[]
{
    "{\"nodes\":[{\"tag\":\"script\"}]}",
    "{\"nodes\":[{\"tag\":\"a\",\"href\":\"javascript:alert(1)\"}]}",
    "{\"nodes\":[{\"tag\":\"span\",\"styles\":{\"color\":null}}]}",
    "{\"nodes\":[{\"tag\":\"span\",\"styles\":{\"background-color\":\"url(https://example.com)\"}}]}",
    "{\"nodes\":[{\"tag\":\"span\",\"styles\":{\"position\":\"fixed\"}}]}"
}) Check(!RichContent.TryRead(bad, out _, out _), "Unsafe formatted content was accepted.");
RichDocument Table(int count) => new() { Nodes = [new() { Tag = "table", Children = Enumerable.Range(0, count)
    .Select(i => new RichNode { Tag = "tr", Children = [new() { Tag = "td", Children = [new() { Text = i.ToString() }] }] }).ToList() }] };
Check(RichContent.TryRead(RichContent.Write(Table(49)), out _, out _), "49-row table was rejected.");
Check(!RichContent.TryRead(RichContent.Write(Table(50)), out _, out _), "50-row inline table was accepted.");
Console.WriteLine("Rich document, 49/50-row boundary and unsafe-content validation passed.");

Check(VoiceNoteMedia.Detect(new byte[] { 0x1a, 0x45, 0xdf, 0xa3, 0 }, "audio/webm;codecs=opus") == "audio/webm", "WebM voice note was rejected.");
Check(VoiceNoteMedia.Detect("OggS\0\0\0\0"u8, "audio/ogg") == "audio/ogg", "Ogg voice note was rejected.");
Check(VoiceNoteMedia.Detect(new byte[] { 0, 0, 0, 24, 102, 116, 121, 112, 77, 52, 65, 32 }, "audio/mp4") == "audio/mp4", "MP4 voice note was rejected.");
Check(VoiceNoteMedia.Detect("not audio"u8, "audio/webm") is null &&
    VoiceNoteMedia.Detect("OggS"u8, "text/html") is null &&
    VoiceNoteMedia.Detect("OggS"u8, "audio/webm") is null &&
    VoiceNoteMedia.Detect([], "audio/mp4") is null, "Mismatched voice note format was accepted.");
Console.WriteLine("Voice note container and declared-type validation passed.");

Check(AvatarMedia.Detect(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a7WQAAAAASUVORK5CYII=")) == "image/png", "PNG avatar was rejected.");
Check(AvatarMedia.Detect("<svg onload='alert(1)'></svg>"u8) is null &&
    AvatarMedia.Detect(new byte[AvatarMedia.MaxBytes + 1]) is null && AvatarMedia.Detect([]) is null,
    "Unsafe or oversized avatar was accepted.");
var oversizedPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a7WQAAAAASUVORK5CYII=");
System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(oversizedPng.AsSpan(16), 10000);
Check(AvatarMedia.Detect(oversizedPng) is null, "Oversized image dimensions were accepted.");
Check(new ApplicationUser().AccountStatus == "Pending" && !new ApplicationUser().IsAdmin, "New users bypass approval.");
Console.WriteLine("Avatar type, size, dimension and default approval checks passed.");

var tracker = new PresenceTracker();
var trackedUser = Guid.NewGuid();
var legacyUser = new ApplicationUser { Id = trackedUser, PresenceStatus = PresenceStatus.Offline };
Check(tracker.StatusFor(legacyUser) == PresenceStatus.Offline, "Disconnected legacy user appeared online.");
tracker.Add(trackedUser.ToString().ToUpperInvariant(), "tab-1");
Check(tracker.StatusFor(legacyUser) == PresenceStatus.Online, "Connected legacy user remained offline.");
legacyUser.HasPresencePreference = true;
Check(tracker.StatusFor(legacyUser) == PresenceStatus.Offline, "Explicit Offline preference was ignored.");
legacyUser.PresenceStatus = PresenceStatus.Away;
Check(tracker.StatusFor(legacyUser) == PresenceStatus.Away, "Away preference was ignored.");
tracker.Add(trackedUser.ToString(), "tab-2");
Check(tracker.IsOnline(trackedUser), "Connected user appeared offline.");
Check(!tracker.Remove(trackedUser.ToString(), "tab-1") && tracker.IsOnline(trackedUser), "Closing one tab marked another tab offline.");
Check(tracker.Remove(trackedUser.ToString(), "tab-2") && !tracker.IsOnline(trackedUser), "Last disconnect left presence online.");
Console.WriteLine("Multi-tab presence tracking passed.");
var aborted = 0;
tracker.Add(trackedUser.ToString(), "revoked-tab");
tracker.Track(trackedUser, "revoked-tab", () => aborted++);
tracker.Revoke(trackedUser);
Check(aborted == 1 && !tracker.IsOnline(trackedUser), "Revocation left a live session connected.");
tracker.Remove(trackedUser.ToString(), "revoked-tab");
Console.WriteLine("Live session revocation passed.");

var connection = Environment.GetEnvironmentVariable("BAAT_TEST_SQLSERVER");
var database = "baat_test_" + Guid.NewGuid().ToString("N");
var builder = new SqlConnectionStringBuilder(connection ?? @"Server=(localdb)\MSSQLLocalDB;Integrated Security=true") { InitialCatalog = database };
var services = new ServiceCollection();
services.AddLogging();
services.AddBaatInfrastructure(builder.ConnectionString, Path.GetTempPath());
await using var provider = services.BuildServiceProvider();
await using var scope = provider.CreateAsyncScope();
var db = scope.ServiceProvider.GetRequiredService<ChatDb>();
var ddl = db.Database.GenerateCreateScript();
Check(ddl.Contains("CREATE TABLE [DeliveryReceipt]") && ddl.Contains("IX_DeliveryReceipt_MessageId_UserId"), "Delivery receipt schema or unique index is missing.");
Console.WriteLine("SQL Server model and schema generation passed.");
if (connection is null)
{
    Console.WriteLine("Live checks skipped. Set BAAT_TEST_SQLSERVER to a test server connection with create database permission.");
    return;
}

await db.Database.EnsureCreatedAsync();
var storageKeys = new List<Guid>();
try
{
    // Simulate the existing schema and verify the upgrade is repeatable and preserves messages.
    await db.Database.ExecuteSqlRawAsync("ALTER TABLE [dbo].[AspNetUsers] DROP COLUMN [HasPresencePreference]; DROP TABLE [dbo].[DeliveryReceipt]; ALTER TABLE [dbo].[Messages] DROP COLUMN [RichContent]; ALTER TABLE [dbo].[Messages] DROP COLUMN [DeletedAt]; ALTER TABLE [dbo].[Messages] ALTER COLUMN [Content] nvarchar(4000) NOT NULL;");
    await db.Database.ExecuteSqlRawAsync("ALTER TABLE [dbo].[AspNetUsers] DROP COLUMN [AccountStatus], [IsAdmin], [Avatar], [AvatarContentType], [AvatarVersion]; DROP TABLE [dbo].[UserAudit];");
    await MessageSchema.UpgradeAsync(db);
    await MessageSchema.UpgradeAsync(db);
    var users = new[] { "Alice", "Bob", "Cara" }.Select(name => new ApplicationUser
        { Id = Guid.NewGuid(), DisplayName = name, UserName = name, AccountStatus = "Active" }).ToArray();
    db.Users.AddRange(users);
    await db.SaveChangesAsync();
    var (alice, bob, outsider) = (users[0].Id, users[1].Id, users[2].Id);
    async Task<Guid> Open(Guid actor, Guid peer)
    {
        await using var session = provider.CreateAsyncScope();
        var store = session.ServiceProvider.GetRequiredService<Baat.Application.IChatStore>();
        return (await store.OpenDirectAsync(actor, peer, default))!.Id;
    }
    var ids = await Task.WhenAll(Open(alice, bob), Open(bob, alice));
    if (ids[0] != ids[1]) throw new Exception("Concurrent DM creation produced duplicates.");
    var chat = scope.ServiceProvider.GetRequiredService<Baat.Application.IChatStore>();
    var id = ids[0];
    if (await chat.AppendForMemberAsync(new(id, outsider, "blocked"), default) ||
        await chat.ReadForMemberAsync(outsider, id, null, 2, default) is not null)
        throw new Exception("Non-member accessed a DM.");
    foreach (var body in new[] { "first", "second" })
        if (!await chat.AppendForMemberAsync(new(id, alice, body), default)) throw new Exception("Member send failed.");
    var latest = (await chat.ReadForMemberAsync(bob, id, null, 1, default))!.Single();
    var previous = (await chat.ReadForMemberAsync(bob, id, new(latest.CreatedAt, latest.Id), 1, default))!.Single();
    if (latest.Content != "second" || previous.Content != "first") throw new Exception("History pagination failed.");
    var inbox = (await chat.ListForMemberAsync(bob, default)).Single();
    if (inbox.UnreadCount != 2 || inbox.Latest?.Id != latest.Id || inbox.ContactId != alice ||
        (await chat.ListForMemberAsync(alice, default)).Single().UnreadCount != 0)
        throw new Exception("Inbox preview or unread count was incorrect.");
    if (await chat.MarkReadAsync(outsider, id, latest.Id, default) ||
        await chat.MarkReadAsync(bob, Guid.NewGuid(), latest.Id, default))
        throw new Exception("An unauthorized read acknowledgment was accepted.");
    if (!await chat.MarkReadAsync(bob, id, previous.Id, default) ||
        (await chat.ListForMemberAsync(bob, default)).Single().UnreadCount != 1 ||
        !await chat.MarkReadAsync(bob, id, latest.Id, default) ||
        !await chat.MarkReadAsync(bob, id, latest.Id, default) ||
        (await chat.ListForMemberAsync(bob, default)).Single().UnreadCount != 0)
        throw new Exception("Marking messages read did not respect the acknowledged message.");
    Console.WriteLine("Concurrent DM, membership, message persistence and pagination checks passed.");
    db.Add(new DeliveryReceipt(latest.Id, bob));
    await db.SaveChangesAsync();
    Check(await db.Set<DeliveryReceipt>().AnyAsync(r => r.MessageId == latest.Id && r.UserId == bob), "Delivery acknowledgment was not persisted.");
    Console.WriteLine("Inbox metadata and persistent delivery/read acknowledgments passed.");

    var handlers = new ChatHandlers(new TestUser(alice), chat);
    var sent = await handlers.Handle(new SendMessage(id, "fallback", formattedJson));
    Check(sent.Succeeded && sent.Value!.Content == "Formatted" && sent.Value.RichContent is not null, "Sending formatted content failed.");
    var history = (await chat.ReadForMemberAsync(bob, id, null, 1, default))!.Single();
    Check(history.Content == "Formatted" && history.RichContent == sent.Value!.RichContent, "Formatted history was lost.");
    var oversizedTable = await handlers.Handle(new SendMessage(id, "table", RichContent.Write(Table(50))));
    Check(!oversizedTable.Succeeded && oversizedTable.Error!.Code == ErrorCode.Invalid, "Server accepted 50 inline table rows.");
    var longMessage = new string('x', 5000);
    Check((await handlers.Handle(new SendMessage(id, longMessage))).Succeeded, "Existing 4000-character column limit still truncated messages.");
    Console.WriteLine("Existing-schema upgrade, formatted send/history and message size checks passed.");

    var target = sent.Value!;
    var bobHandlers = new ChatHandlers(new TestUser(bob), chat);
    var outsiderHandlers = new ChatHandlers(new TestUser(outsider), chat);
    Check((await bobHandlers.Handle(new EditMessage(id, target.Id, "stolen edit"))).Error?.Code == ErrorCode.NotFound &&
        (await outsiderHandlers.Handle(new EditMessage(id, target.Id, "outsider edit"))).Error?.Code == ErrorCode.NotFound &&
        (await bobHandlers.Handle(new DeleteMessage(id, target.Id))).Error?.Code == ErrorCode.NotFound &&
        (await outsiderHandlers.Handle(new DeleteMessage(id, target.Id))).Error?.Code == ErrorCode.NotFound,
        "A non-sender changed another user's message.");
    Check((await handlers.Handle(new EditMessage(Guid.NewGuid(), target.Id, "wrong chat"))).Error?.Code == ErrorCode.NotFound,
        "Edit accepted the wrong conversation.");
    Check((await handlers.Handle(new EditMessage(id, target.Id, " "))).Error?.Code == ErrorCode.Invalid &&
        (await handlers.Handle(new EditMessage(id, target.Id, "unsafe", "{\"nodes\":[{\"tag\":\"script\"}]}"))).Error?.Code == ErrorCode.Invalid,
        "Invalid edit was accepted.");
    var revisedDocument = new RichDocument { Nodes = [new() { Tag = "strong", Children = [new() { Text = "Revised formatted message" }] }] };
    var edited = await handlers.Handle(new EditMessage(id, target.Id, "fallback", RichContent.Write(revisedDocument)));
    Check(edited.Succeeded && edited.Value!.Content == "Revised formatted message" && edited.Value.RichContent is not null &&
        edited.Value.UpdatedAt is not null && edited.Value.CreatedAt == target.CreatedAt, "Formatted edit failed or changed message order.");
    Check((await handlers.Handle(new EditMessage(id, target.Id, "stale overwrite"))).Error?.Code == ErrorCode.Conflict,
        "Stale edit overwrote a newer edit.");
    var unreadBeforeDelete = (await chat.ListForMemberAsync(bob, default)).Single().UnreadCount;
    var deleted = await handlers.Handle(new DeleteMessage(id, target.Id));
    Check(deleted.Succeeded && deleted.Value!.DeletedAt is not null && deleted.Value.Content == "Message deleted" &&
        deleted.Value.RichContent is null && deleted.Value.Attachment is null, "Deletion retained visible message content.");
    Check((await chat.ListForMemberAsync(bob, default)).Single().UnreadCount == unreadBeforeDelete - 1,
        "Deleted message still counted as unread.");
    Check((await handlers.Handle(new EditMessage(id, target.Id, "resurrect", ExpectedUpdatedAt: deleted.Value!.UpdatedAt))).Error?.Code == ErrorCode.NotFound,
        "Deleted message was editable.");
    var repeated = await handlers.Handle(new DeleteMessage(id, target.Id));
    Check(repeated.Succeeded && repeated.Value!.DeletedAt == deleted.Value!.DeletedAt, "Repeated deletion was not idempotent.");
    var savedTombstone = (await chat.ReadForMemberAsync(bob, id, null, 100, default))!.Single(m => m.Id == target.Id);
    Check(savedTombstone.DeletedAt is not null && savedTombstone.RichContent is null, "Deletion was lost from history.");

    var fileService = scope.ServiceProvider.GetRequiredService<IFileStorageService>();
    var fileKey = await fileService.SaveAsync(new MemoryStream("private file"u8.ToArray()), default);
    storageKeys.Add(fileKey);
    var fileMessage = new Message(id, alice, "", MessageType.File);
    var fileAttachment = new Attachment(fileMessage.Id, "private.txt", fileKey.ToString(), "application/octet-stream", 12);
    fileMessage.Attachments.Add(fileAttachment);
    Check(await chat.AppendForMemberAsync(fileMessage, default), "Attachment setup failed.");
    Check((await handlers.Handle(new EditMessage(id, fileMessage.Id, "replace file"))).Error?.Code == ErrorCode.Invalid,
        "Attachment was editable as text.");
    await using (var openFile = fileService.OpenRead(fileKey))
    {
        Check((await handlers.Handle(new DeleteMessage(id, fileMessage.Id))).Succeeded, "Attachment deletion failed.");
        Check(!await db.Set<Attachment>().AnyAsync(a => a.Id == fileAttachment.Id), "Deleted attachment metadata remains accessible.");
        try { using var remaining = fileService.OpenRead(fileKey); throw new Exception("Deleted attachment file still exists."); }
        catch (FileNotFoundException) { }
    }
    Check((await chat.ListForMemberAsync(bob, default)).Single().Latest?.Content == "Message deleted",
        "Deleted latest message left stale inbox content.");

    var racing = new Message(id, alice, "race before delete");
    Check(await chat.AppendForMemberAsync(racing, default), "Concurrent mutation setup failed.");
    async Task<Result<MessageDto>> Race(bool remove)
    {
        await using var mutationScope = provider.CreateAsyncScope();
        var mutationHandlers = new ChatHandlers(new TestUser(alice), mutationScope.ServiceProvider.GetRequiredService<IChatStore>());
        return remove ? await mutationHandlers.Handle(new DeleteMessage(id, racing.Id)) :
            await mutationHandlers.Handle(new EditMessage(id, racing.Id, "concurrent edit"));
    }
    var raceResults = await Task.WhenAll(Race(false), Race(true));
    Check(raceResults[1].Succeeded && (await chat.ReadForMemberAsync(bob, id, null, 100, default))!
        .Single(m => m.Id == racing.Id).DeletedAt is not null, "Concurrent edit restored a deleted message.");
    Console.WriteLine("Sender-only edits/deletes, formatted updates, stale-edit conflicts, tombstones, unread counts, attachment removal and concurrent deletion passed.");
}
finally
{
    var testFiles = scope.ServiceProvider.GetRequiredService<IFileStorageService>();
    foreach (var key in storageKeys) testFiles.Delete(key);
    await db.Database.EnsureDeletedAsync();
}

sealed record TestUser(Guid Id) : ICurrentUser
{
    public Guid? UserId => Id;
}
