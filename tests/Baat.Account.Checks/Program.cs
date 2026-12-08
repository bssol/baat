using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Baat.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.SignalR.Client;

var server = Environment.GetEnvironmentVariable("BAAT_TEST_SQLSERVER");
if (string.IsNullOrEmpty(server))
{
    Console.WriteLine("Set BAAT_TEST_SQLSERVER to a dedicated SQL Server with create/drop database permission.");
    return;
}
var database = "baat_account_test_" + Guid.NewGuid().ToString("N");
var connection = new SqlConnectionStringBuilder(server) { InitialCatalog = database }.ConnectionString;
var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
var port = ((IPEndPoint)listener.LocalEndpoint).Port;
listener.Stop();
var origin = new Uri($"http://localhost:{port}/");
var password = "Test!" + Guid.NewGuid().ToString("N") + "9aA";
var logs = new StringBuilder();
var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
    WorkingDirectory = Path.Combine(root, "src/Baat.Api") };
start.ArgumentList.Add(Path.Combine(root, "src/Baat.Api/bin/Debug/net10.0/Baat.Api.dll"));
start.ArgumentList.Add("--urls"); start.ArgumentList.Add(origin.ToString());
start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
start.Environment["ConnectionStrings__Baat"] = connection;
start.Environment["BootstrapAdmin__UserName"] = "testadmin";
start.Environment["BootstrapAdmin__Password"] = password;
start.Environment["Logging__LogLevel__Default"] = "Warning";
using var process = new Process { StartInfo = start };
process.OutputDataReceived += (_, e) => { lock (logs) logs.AppendLine(e.Data); };
process.ErrorDataReceived += (_, e) => { lock (logs) logs.AppendLine(e.Data); };
var options = new DbContextOptionsBuilder<ChatDb>().UseSqlServer(connection).Options;
await using var db = new ChatDb(options);
HttpClient Client(CookieContainer? cookies = null)
{
    var client = new HttpClient(new HttpClientHandler { CookieContainer = cookies ?? new(), AllowAutoRedirect = false }) { BaseAddress = origin };
    client.DefaultRequestHeaders.Add("X-Requested-With", "Baat");
    return client;
}
void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
async Task Expect(HttpResponseMessage response, HttpStatusCode expected, string label)
{
    using (response) Check(response.StatusCode == expected, $"{label}: expected {expected}, got {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
}
try
{
    process.Start(); process.BeginOutputReadLine(); process.BeginErrorReadLine();
    using var anonymous = Client();
    var ready = false;
    for (var i = 0; i < 120; i++)
    {
        if (process.HasExited) throw new Exception("API stopped: " + logs);
        try { using var probe = await anonymous.GetAsync("api/me"); if (probe.StatusCode == HttpStatusCode.Unauthorized) { ready = true; break; } }
        catch (HttpRequestException) { }
        await Task.Delay(250);
    }
    Check(ready, "API did not become ready: " + logs);
    using var admin = Client();
    await Expect(await admin.PostAsJsonAsync("api/login", new { Name = "testadmin", Password = password }), HttpStatusCode.OK, "Bootstrap admin login");
    await Expect(await anonymous.GetAsync("api/admin/users"), HttpStatusCode.Unauthorized, "Anonymous admin access");
    await Expect(await anonymous.PostAsJsonAsync("api/register", new { Name = "member", Password = password, DisplayName = "Team Member", IsAdmin = true, AccountStatus = "Active" }), HttpStatusCode.OK, "Signup");
    var member = await db.Users.AsNoTracking().SingleAsync(u => u.UserName == "member");
    Check(member.AccountStatus == "Pending" && !member.IsAdmin, "Registration bypassed admin approval");
    var memberCookies = new CookieContainer();
    using var user = Client(memberCookies);
    await Expect(await user.PostAsJsonAsync("api/login", new { Name = "member", Password = password }), HttpStatusCode.Forbidden, "Pending login");
    await Expect(await user.GetAsync("api/contacts"), HttpStatusCode.Unauthorized, "Pending contacts access");
    Check(!(await admin.GetStringAsync("api/contacts")).Contains("Team Member"), "Pending user was listed as contact");
    async Task Update(string status, bool isAdmin = false) => await Expect(await admin.PutAsJsonAsync($"api/admin/users/{member.Id}",
        new { Name = "Team Member", AccountStatus = status, IsAdmin = isAdmin }), HttpStatusCode.OK, "Admin user update");
    await Update("Rejected");
    await Expect(await user.PostAsJsonAsync("api/login", new { Name = "member", Password = password }), HttpStatusCode.Forbidden, "Rejected login");
    await Update("Active");
    await Expect(await user.PostAsJsonAsync("api/login", new { Name = "member", Password = password }), HttpStatusCode.OK, "Approved login");
    await Expect(await user.GetAsync("api/admin/users"), HttpStatusCode.Forbidden, "Member admin access");
    await Expect(await user.PutAsJsonAsync($"api/admin/users/{member.Id}", new { Name = "Hacked", AccountStatus = "Active", IsAdmin = true }), HttpStatusCode.Forbidden, "Member privilege escalation");
    await Expect(await anonymous.PostAsJsonAsync("api/register", new { Name = "delete-request", Password = password }), HttpStatusCode.OK, "Deletion test signup");
    var pendingDeletion = await db.Users.AsNoTracking().SingleAsync(u => u.UserName == "delete-request");
    await Expect(await anonymous.DeleteAsync($"api/admin/users/{pendingDeletion.Id}"), HttpStatusCode.Unauthorized, "Anonymous request deletion");
    await Expect(await user.DeleteAsync($"api/admin/users/{pendingDeletion.Id}"), HttpStatusCode.Forbidden, "Member request deletion");
    await Expect(await admin.DeleteAsync($"api/admin/users/{member.Id}"), HttpStatusCode.BadRequest, "Active account deletion");
    await Expect(await admin.DeleteAsync($"api/admin/users/{pendingDeletion.Id}"), HttpStatusCode.NoContent, "Pending request deletion");
    Check(!await db.Users.AnyAsync(u => u.Id == pendingDeletion.Id), "Deleted pending account still exists");
    Check(await db.Set<Baat.Domain.Entities.UserAudit>().AnyAsync(a => a.UserId == pendingDeletion.Id && a.Detail.Contains("delete-request")), "Pending deletion was not audited");
    await Expect(await admin.DeleteAsync($"api/admin/users/{pendingDeletion.Id}"), HttpStatusCode.NotFound, "Already deleted request");
    await Expect(await anonymous.PostAsJsonAsync("api/register", new { Name = "delete-request", Password = password }), HttpStatusCode.OK, "Deleted username can request again");
    var legacyPending = await db.Users.SingleAsync(u => u.UserName == "delete-request");
    db.Conversations.Add(new Baat.Domain.Entities.Conversation("Legacy history", Baat.Domain.Enums.ConversationType.Channel, legacyPending.Id, false));
    await db.SaveChangesAsync();
    await Expect(await admin.DeleteAsync($"api/admin/users/{legacyPending.Id}"), HttpStatusCode.BadRequest, "Pending legacy history protection");
    Check(await db.Users.AnyAsync(u => u.Id == legacyPending.Id), "Legacy account with history was deleted");
    Console.WriteLine("Admin-only pending request deletion, audit, username reuse and chat history protection passed.");
    Console.WriteLine("Bootstrap, pending/rejected/approved accounts and admin authorization passed.");

    var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a7WQAAAAASUVORK5CYII=");
    await Expect(await anonymous.PutAsync("api/profile/avatar", new ByteArrayContent(png)), HttpStatusCode.Unauthorized, "Anonymous avatar upload");
    await Expect(await user.PutAsync("api/profile/avatar", new StringContent("<svg onload='alert(1)'></svg>")), HttpStatusCode.BadRequest, "Unsafe avatar");
    await Expect(await user.PutAsync("api/profile/avatar", new ByteArrayContent(new byte[AvatarMedia.MaxBytes + 1])), HttpStatusCode.BadRequest, "Oversized avatar");
    await Expect(await user.PutAsync("api/profile/avatar", new ByteArrayContent(png)), HttpStatusCode.OK, "Avatar upload");
    var profile = await user.GetFromJsonAsync<JsonElement>("api/profile");
    Check(profile.GetProperty("avatarVersion").ValueKind == JsonValueKind.String, "Avatar version missing");
    using (var image = await admin.GetAsync($"api/users/{member.Id}/avatar"))
    {
        Check(image.IsSuccessStatusCode && image.Content.Headers.ContentType?.MediaType == "image/png" &&
            (await image.Content.ReadAsByteArrayAsync()).SequenceEqual(png), "Avatar response was wrong");
        Check(image.Headers.CacheControl?.NoStore == true && image.Headers.GetValues("X-Content-Type-Options").Single() == "nosniff", "Avatar response headers missing");
    }
    await Expect(await anonymous.GetAsync($"api/users/{member.Id}/avatar"), HttpStatusCode.Unauthorized, "Private avatar access");
    await Expect(await user.DeleteAsync("api/profile/avatar"), HttpStatusCode.OK, "Avatar removal");
    await Expect(await admin.GetAsync($"api/users/{member.Id}/avatar"), HttpStatusCode.NotFound, "Removed avatar");
    Console.WriteLine("Private avatar upload, validation, read and removal passed.");

    await using var hub = new HubConnectionBuilder().WithUrl(new Uri(origin, "chat-hub"), opts => opts.Cookies = memberCookies).Build();
    var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    hub.Closed += _ => { closed.TrySetResult(); return Task.CompletedTask; };
    await hub.StartAsync();
    await Update("Deactivated");
    await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    await Expect(await user.GetAsync("api/chats"), HttpStatusCode.Unauthorized, "Deactivated existing session");
    await Expect(await user.PostAsJsonAsync("api/login", new { Name = "member", Password = password }), HttpStatusCode.Forbidden, "Deactivated login");
    Check(!await db.Members.AnyAsync(m => m.UserId == member.Id), "Unexpected test membership");
    await Update("Active");
    await Expect(await user.GetAsync("api/chats"), HttpStatusCode.Unauthorized, "Reactivation must not restore revoked cookie");
    await Expect(await user.PostAsJsonAsync("api/login", new { Name = "member", Password = password }), HttpStatusCode.OK, "Reactivated login");
    Console.WriteLine("Deactivation revoked existing HTTP and live SignalR sessions.");

    using var resetResponse = await admin.PostAsJsonAsync($"api/admin/users/{member.Id}/password-reset", new { });
    Check(resetResponse.IsSuccessStatusCode, "Reset link creation failed");
    var reset = await resetResponse.Content.ReadFromJsonAsync<JsonElement>();
    var token = reset.GetProperty("token").GetString();
    await Expect(await user.GetAsync("api/me"), HttpStatusCode.Unauthorized, "Password reset issuance revocation");
    var newPassword = password + "Reset";
    await Expect(await anonymous.PostAsJsonAsync("api/reset-password", new { UserId = member.Id, Token = "", Password = "" }), HttpStatusCode.BadRequest, "Missing reset credentials");
    await Expect(await anonymous.PostAsJsonAsync("api/reset-password", new { UserId = member.Id, Token = token + "bad", Password = newPassword }), HttpStatusCode.BadRequest, "Invalid reset token");
    await Expect(await anonymous.PostAsJsonAsync("api/reset-password", new { UserId = member.Id, Token = token, Password = newPassword }), HttpStatusCode.OK, "Password reset");
    await Expect(await anonymous.PostAsJsonAsync("api/reset-password", new { UserId = member.Id, Token = token, Password = newPassword }), HttpStatusCode.BadRequest, "Reset token replay");
    await Expect(await user.PostAsJsonAsync("api/login", new { Name = "member", Password = password }), HttpStatusCode.Unauthorized, "Old password");
    await Expect(await user.PostAsJsonAsync("api/login", new { Name = "member", Password = newPassword }), HttpStatusCode.OK, "New password");
    var adminRow = await db.Users.AsNoTracking().SingleAsync(u => u.UserName == "testadmin");
    await Expect(await admin.PutAsJsonAsync($"api/admin/users/{adminRow.Id}", new { Name = "Admin", AccountStatus = "Active", IsAdmin = false }), HttpStatusCode.BadRequest, "Last admin protection");
    await Update("Active", true);
    await Expect(await user.GetAsync("api/admin/users"), HttpStatusCode.Unauthorized, "Role change must revoke session");
    await Expect(await user.PostAsJsonAsync("api/login", new { Name = "member", Password = newPassword }), HttpStatusCode.OK, "Promoted admin login");
    await Expect(await user.GetAsync("api/admin/users"), HttpStatusCode.OK, "Promoted admin access");
    await Update("Active", false);
    await Expect(await user.GetAsync("api/admin/users"), HttpStatusCode.Unauthorized, "Demoted admin session");
    var audit = await admin.GetFromJsonAsync<JsonElement>("api/admin/audit");
    Check(audit.GetArrayLength() >= 8, "Admin activity was not audited");
    Console.WriteLine("Password reset, replay rejection, role revocation, last-admin protection and audit passed.");
    if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BAAT_TEST_BROWSER")))
    {
        var browserStart = new ProcessStartInfo("node") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root,
            RedirectStandardOutput = true, RedirectStandardError = true };
        browserStart.ArgumentList.Add("tests/browser-accounts.mjs");
        browserStart.ArgumentList.Add(origin.ToString());
        browserStart.Environment["BAAT_TEST_ADMIN_USER"] = "testadmin";
        browserStart.Environment["BAAT_TEST_ADMIN_PASSWORD"] = password;
        using var browserCheck = Process.Start(browserStart)!;
        var browserOutput = browserCheck.StandardOutput.ReadToEndAsync();
        var browserErrors = browserCheck.StandardError.ReadToEndAsync();
        await browserCheck.WaitForExitAsync();
        Console.WriteLine(await browserOutput);
        Console.WriteLine(await browserErrors);
        Check(browserCheck.ExitCode == 0, "Account browser checks failed. Server log: " + logs);
    }
}
finally
{
    if (process.Id != 0 && !process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
    // Only the uniquely named test database created above is removed.
    SqlConnection.ClearAllPools();
    await db.Database.EnsureDeletedAsync();
    Console.WriteLine("Disposable account test database removed.");
}
