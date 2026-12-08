using System.Net.Http.Json;
using Microsoft.AspNetCore.Components.Forms;

namespace Baat.Client.Pages;

public partial class Home
{
    private Person? profile, viewedProfile;
    private Person[] channelMembers = [];
    private bool showProfile, showMembers, savingProfile;
    private bool uploadingAvatar;
    private Task UploadAvatar(InputFileChangeEventArgs args) => Guard(async () =>
    {
        uploadingAvatar = true;
        try
        {
            if (args.File.Size > 10 * 1024 * 1024) throw new InvalidOperationException("Choose a picture smaller than 10 MB.");
            var image = await args.File.RequestImageFileAsync("image/jpeg", 512, 512);
            await using var stream = image.OpenReadStream(2 * 1024 * 1024, lifetime.Token);
            using var content = new StreamContent(stream);
            content.Headers.ContentType = new("image/jpeg");
            content.Headers.ContentLength = image.Size;
            using var response = await Http.PutAsync("api/profile/avatar", content, lifetime.Token);
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException(await response.Content.ReadAsStringAsync(lifetime.Token));
            await RefreshPeople();
            notice = "Profile picture updated.";
        }
        catch (IOException) { throw new InvalidOperationException("Could not read the picture. Choose another JPEG or PNG."); }
        finally { uploadingAvatar = false; }
    });
    private Task RemoveAvatar() => Guard(async () =>
    {
        uploadingAvatar = true;
        try
        {
            using var response = await Http.DeleteAsync("api/profile/avatar", lifetime.Token);
            response.EnsureSuccessStatusCode();
            await RefreshPeople();
            notice = "Profile picture removed.";
        }
        finally { uploadingAvatar = false; }
    });
    private string profileName = "";
    private int profileStatus = 2;
    private int MyStatus => connected ? profile?.Status ?? 1 : 1;
    private sealed record Receipt(Guid MessageId, int Recipients, int Delivered, int Read);
    private readonly Dictionary<Guid, Receipt> receipts = [];
    private static string StatusName(int status) => status switch { 2 => "Online", 3 => "Away", _ => "Offline" };
    private static string StatusText(Person? person) => person is null ? "Offline" : person.Status == 1 && person.LastSeenAt is { } seen
        ? $"Offline · last seen {seen.ToLocalTime():g}" : StatusName(person.Status);
    private Person? Contact(Guid? id) => id == me ? profile : people.FirstOrDefault(p => p.Id == id);
    private async Task RefreshPeople()
    {
        await LoadPeople();
        profile = await Http.GetFromJsonAsync<Person>("api/profile", lifetime.Token);
        foreach (var chat in chats.Values.Where(c => c.ContactId is not null))
            if (Contact(chat.ContactId) is { } peer) chat.Info = chat.Info with { Name = peer.Name };
        if (active is { } current) await LoadMembers(current.Id);
        if (viewedProfile is { } viewed) viewedProfile = Contact(viewed.Id) ?? viewed;
    }
    private void EditProfile()
    {
        profileName = profile?.Name ?? "";
        profileStatus = profile?.PreferredStatus ?? 2;
        showProfile = true;
    }
    private Task SaveProfile() => Guard(async () =>
    {
        if (savingProfile) return;
        savingProfile = true;
        try
        {
            using var response = await Http.PutAsJsonAsync("api/profile", new { Name = profileName, Status = profileStatus }, lifetime.Token);
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException("Could not save profile. Enter a name of 1–80 characters.");
            profile = await response.Content.ReadFromJsonAsync<Person>(lifetime.Token);
            showProfile = false;
            notice = "Profile updated.";
        }
        finally { savingProfile = false; }
    });
    private async Task LoadMembers(Guid id)
    {
        var members = await Http.GetFromJsonAsync<Person[]>($"api/channels/{id}/members", lifetime.Token) ?? [];
        if (active?.Id == id) channelMembers = members;
    }
    private Task ToggleMembers() => Guard(async () =>
    {
        if (active is not { } current) return;
        await LoadMembers(current.Id);
        showMembers = !showMembers;
    });
    private async Task LoadReceipts(Guid id)
    {
        var rows = await Http.GetFromJsonAsync<Receipt[]>($"api/chats/{id}/receipts", lifetime.Token) ?? [];
        foreach (var row in rows) receipts[row.MessageId] = row;
    }
    private string ReceiptLabel(Guid id)
    {
        if (!receipts.TryGetValue(id, out var r) || r.Recipients == 0) return "Sent";
        if (r.Read == r.Recipients) return "✓✓ Read";
        if (r.Delivered == r.Recipients) return r.Read > 0 ? $"✓✓ Delivered · Read {r.Read}/{r.Recipients}" : "✓✓ Delivered";
        return r.Delivered > 0 || r.Read > 0 ? $"Sent · Delivered {r.Delivered}/{r.Recipients} · Read {r.Read}/{r.Recipients}" : "✓ Sent";
    }
}
