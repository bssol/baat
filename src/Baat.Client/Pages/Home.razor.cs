using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Baat.Client.Layout;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.JSInterop;

namespace Baat.Client.Pages;

public partial class Home
{
    private enum ChatGroup { Channels = 2, Direct = 1 }

    private static readonly ChatGroup[] Groups = [ChatGroup.Channels, ChatGroup.Direct];
    private static readonly TimeSpan NotificationDuration = TimeSpan.FromSeconds(7);
    private const int MaxFileSize = 10 * 1024 * 1024;

    private sealed record Person(Guid Id, string Name, string? UserName = null, int Status = 1, int PreferredStatus = 2, DateTimeOffset? LastSeenAt = null, Guid? AvatarVersion = null, bool IsAdmin = false);
    private sealed record Conversation(Guid Id, string Name, ChatGroup Type, bool CanAddMembers,
        MessagePreview? Latest, int UnreadCount, Guid? ContactId);
    private sealed record MessagePreview(Guid Id, Guid SenderId, string Content, string? FileName, DateTimeOffset CreatedAt,
        DateTimeOffset? UpdatedAt = null);
    private sealed record FileInfoDto(Guid Id, string FileName, string ContentType, long FileSize);
    private sealed record Msg(Guid Id, Guid ConversationId, Guid SenderId, string Content,
        DateTimeOffset CreatedAt, FileInfoDto? Attachment, string? RichContent = null,
        DateTimeOffset? UpdatedAt = null, DateTimeOffset? DeletedAt = null)
    {
        public MessagePreview Preview => new(Id, SenderId, Content, Attachment?.FileName, CreatedAt, UpdatedAt);
        public DateTimeOffset Version => UpdatedAt ?? CreatedAt;
    }
    private sealed record Cursor(DateTimeOffset CreatedAt, Guid Id);
    private sealed record Page(Msg[] Messages, Cursor? Next);
    private sealed record IncomingNotice(Chat Chat, string Preview);

    private sealed class Chat(Conversation row)
    {
        public Conversation Info { get; set; } = row;
        public Guid Id => Info.Id;
        public string Name => Info.Name;
        public ChatGroup Group => Info.Type;
        public bool CanAddMembers => Info.CanAddMembers;
        public Guid? ContactId => Info.ContactId;
        public MessagePreview? Latest { get; set; } = row.Latest;
        public int UnreadCount { get; set; } = row.UnreadCount;
        public Dictionary<Guid, Msg> Messages { get; } = [];
        public SemaphoreSlim HistoryGate { get; } = new(1);
        public Cursor? Next { get; set; }
        public Guid? HistoryHead { get; set; }
        public Guid? LastReadAttempt { get; set; }
        public bool LoadingHistory { get; set; }
        public bool LoadingOlder { get; set; }
        public string Draft { get; set; } = "";
        public string? DraftRichContent { get; set; }
    }

    [SupplyParameterFromQuery(Name = "chat")] public Guid? RequestedChat { get; set; }

    private readonly Dictionary<Guid, Chat> chats = [];
    private readonly HashSet<ChatGroup> collapsed = [];
    private readonly SemaphoreSlim refreshGate = new(1);
    private readonly CancellationTokenSource lifetime = new();
    private Person[] people = [];
    private Chat? active;
    private Guid me;
    private ChatGroup? adding;
    private string search = "", name = "", memberId = "";
    private string? error, notice;
    private IncomingNotice? toast;
    private IBrowserFile? selectedFile;
    private FileInfoDto? expandedImage;
    private HubConnection? hub;
    private Task? connectionTask;
    private ElementReference messageList, messageEditor;
    private IJSObjectReference? browser;
    private IJSObjectReference? composerModule, composerWatcher;
    private Guid? composerChat;
    private string? pastedFileName;
    private int pastedFileRows;
    private bool voiceBusy;
    private Guid? editingId, deletingId, mutationBusyId;
    private DateTimeOffset? editingVersion;
    private ElementReference deleteConfirmation;
    private bool revealDeletePending;
    private IJSObjectReference? visibilityWatcher;
    private DotNetObjectReference<Home>? browserCallback;
    private double? previousScrollHeight;
    private bool jumpPending, desktopAlerts, foreground = true, nearBottom = true;
    private bool loadingChats = true, connected, reconnecting, sidebarCollapsed, sending, creating, addingMember, acknowledging;
    private int filePickerVersion;

    private bool Searching => !string.IsNullOrWhiteSpace(search);
    private int TotalUnread => chats.Values.Sum(chat => chat.UnreadCount);
    private string DocumentTitle => TotalUnread > 0 ? $"({CountLabel(TotalUnread)}) Baat" : "Baat | Inbox";
    private string ConnectionLabel => connected ? "Connected" : reconnecting ? "Reconnecting…" : "Connecting…";
    private string NotificationLabel => desktopAlerts ? "Turn off desktop notifications" : "Enable desktop notifications";

    private static string GroupLabel(ChatGroup group) => group == ChatGroup.Channels ? "Channels" : "Direct Messages";
    private static string Expanded(bool value) => value ? "true" : "false";
    private static string CountLabel(int count) => count > 99 ? "99+" : count.ToString();
    private static string AvatarTone(Guid id) => $"avatar-tone-{id.ToByteArray()[0] % 5}";
    private static string Initials(string name) => string.Concat(name.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Take(2).Select(word => System.Globalization.StringInfo.GetNextTextElement(word).ToUpperInvariant()));
    private string Sender(Guid id) => id == me ? "You" : people.FirstOrDefault(p => p.Id == id)?.Name ?? "Member";

    private static string DateLabel(DateTime date) => date == DateTime.Today ? "Today" :
        date == DateTime.Today.AddDays(-1) ? "Yesterday" : date.ToString(date.Year == DateTime.Today.Year ? "MMMM d" : "MMMM d, yyyy");

    private static string ShortTime(DateTimeOffset time)
    {
        var local = time.ToLocalTime();
        return local.Date == DateTime.Today ? local.ToString("HH:mm") :
            local.Date == DateTime.Today.AddDays(-1) ? "Yesterday" : local.ToString("MMM d");
    }

    private static string MessageText(MessagePreview message)
    {
        if (message.Content == "Voice note") return "Voice note";
        if (message.FileName is { } fileName)
            return $"Attachment: {fileName}";
        var text = message.Content.Trim();
        return text.Length > 120 ? text[..120] + "…" : text;
    }

    private string Preview(Chat chat) => chat.Latest is not { } message ? "No messages yet" :
        message.SenderId == me ? $"You: {MessageText(message)}" :
        chat.Group == ChatGroup.Channels ? $"{Sender(message.SenderId)}: {MessageText(message)}" : MessageText(message);

    private bool Matches(string value) => value.Contains(search.Trim().TrimStart('#').Trim(), StringComparison.OrdinalIgnoreCase);

    private Chat[] ChatsIn(ChatGroup group) => chats.Values.Where(chat => chat.Group == group && Matches(chat.Name))
        .OrderByDescending(chat => chat.Latest?.CreatedAt).ThenBy(chat => chat.Name, StringComparer.OrdinalIgnoreCase).ToArray();

    private Person[] MatchingContacts() => people.Where(person =>
        Matches(person.Name) && !chats.Values.Any(chat => chat.ContactId == person.Id)).ToArray();

    private static IOrderedEnumerable<Msg> OrderedMessages(Chat chat) => chat.Messages.Values
        .OrderBy(message => message.CreatedAt).ThenBy(message => new System.Data.SqlTypes.SqlGuid(message.Id));

    private Uri ApiUri(string path) => new(Http.BaseAddress!, path);
    private string AttachmentUrl(Guid id) => ApiUri($"api/attachments/{id}").AbsoluteUri;

    private void ShowInbox()
    {
        editingId = deletingId = null;
        voiceBusy = false;
        sidebarCollapsed = false;
        active = null;
        expandedImage = null;
        ClearFile();
    }

    private void ToggleSidebar()
    {
        if (sidebarCollapsed)
            sidebarCollapsed = false;
        else if (active is not null)
            sidebarCollapsed = true;
    }

    private void ToggleGroup(ChatGroup group)
    {
        if (!collapsed.Remove(group))
            collapsed.Add(group);
        if (adding == group)
            adding = null;
    }

    private async Task ToggleComposer(ChatGroup group)
    {
        ShowInbox();
        search = "";
        collapsed.Remove(group);
        adding = adding == group ? null : group;
        name = "";
        if (adding == ChatGroup.Direct)
            await Guard(LoadPeople);
    }

    private async Task Guard(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            await AuthSession.RefreshAsync();
            Nav.NavigateTo("/login", replace: true);
        }
        catch (HttpRequestException ex)
        {
            Log.LogWarning(ex, "Chat request failed");
            error = "The request failed. Please try again.";
        }
        catch (InvalidOperationException ex)
        {
            error = ex.Message;
        }
        catch (JSException ex)
        {
            Log.LogWarning(ex, "Could not read pasted content");
            error = "The pasted content could not be read. Please try again.";
        }
    }

    private async Task Post(string url, object body)
    {
        using var response = await Http.PostAsJsonAsync(url, body, lifetime.Token);
        if (response.StatusCode == HttpStatusCode.BadRequest)
            throw new InvalidOperationException(await response.Content.ReadAsStringAsync(lifetime.Token));
        response.EnsureSuccessStatusCode();
    }

    private Task Logout() => Guard(async () =>
    {
        await Post("api/logout", new { });
        await AuthSession.RefreshAsync();
        Nav.NavigateTo("/login", replace: true);
    });

    protected override async Task OnInitializedAsync()
    {
        var session = await AuthSession.GetAuthenticationStateAsync();
        me = Guid.Parse(session.User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
        hub = new HubConnectionBuilder()
            .WithUrl(ApiUri("chat-hub"), options =>
            {
                options.HttpMessageHandlerFactory = inner => new ApiCredentialsHandler { InnerHandler = inner };
            })
            .WithAutomaticReconnect(new Retry()).Build();

        hub.On("PeopleChanged", () => InvokeAsync(async () => { await Guard(RefreshPeople); StateHasChanged(); }));
        hub.On<Guid>("ReceiptsChanged", id => InvokeAsync(async () => { if (active?.Id == id) await Guard(() => LoadReceipts(id)); StateHasChanged(); }));
        hub.On<Msg>("MessageCreated", message => InvokeAsync(() => ReceiveMessage(message)));
        hub.On<Msg>("MessageUpdated", message => InvokeAsync(() => ReceiveUpdated(message)));
        hub.On("ChannelsChanged", () => InvokeAsync(async () =>
        {
            await Guard(async () => { await RefreshConversations(); if (active is { } current) await LoadMembers(current.Id); });
            StateHasChanged();
        }));
        hub.Reconnecting += _ => InvokeAsync(CheckConnectionAccess);
        hub.Closed += _ => InvokeAsync(CheckConnectionAccess);
        hub.Reconnected += _ => InvokeAsync(OnConnected);

        await Guard(Synchronize);
        loadingChats = false;
        if (RequestedChat is Guid id && chats.TryGetValue(id, out var requested))
            await Open(requested);
        if (!lifetime.IsCancellationRequested)
            connectionTask = Connect();
    }

    private async Task Connect()
    {
        var attempt = 0;
        while (!lifetime.IsCancellationRequested)
        {
            try
            {
                await hub!.StartAsync(lifetime.Token);
            }
            catch (Exception ex) when (!lifetime.IsCancellationRequested)
            {
                if (attempt == 0)
                    Log.LogWarning(ex, "Could not connect to the chat hub");
                reconnecting = true;
                StateHasChanged();
                await Task.Delay(Retry.Delay(attempt++), lifetime.Token);
                continue;
            }
            await OnConnected();
            return;
        }
    }

    private async Task CheckConnectionAccess()
    {
        if (lifetime.IsCancellationRequested) return;
        connected = false;
        reconnecting = true;
        await Guard(async () =>
        {
            using var response = await Http.GetAsync("api/me", lifetime.Token);
            response.EnsureSuccessStatusCode();
        });
        StateHasChanged();
    }

    private async Task OnConnected()
    {
        if (lifetime.IsCancellationRequested)
            return;
        connected = true;
        reconnecting = false;
        StateHasChanged();
        await Guard(Synchronize);
        if (active is { UnreadCount: > 0 } chat)
            chat.LastReadAttempt = null;
        StateHasChanged();
    }

    private sealed class Retry : IRetryPolicy
    {
        public static TimeSpan Delay(long attempt) => TimeSpan.FromSeconds(Math.Pow(2, Math.Min(5, attempt)));
        public TimeSpan? NextRetryDelay(RetryContext context) => Delay(context.PreviousRetryCount);
    }

    private async Task LoadPeople()
    {
        var rows = await Http.GetFromJsonAsync<Person[]>("api/contacts", lifetime.Token) ?? [];
        people = rows.OrderBy(person => person.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private async Task Synchronize()
    {
        await Task.WhenAll(RefreshConversations(), RefreshPeople());
        foreach (var row in chats.Values)
            if (row.Latest is { } latest) await Post($"api/chats/{row.Id}/delivered", new { MessageId = latest.Id });
        if (active is { } chat)
        {
            await Recent(chat);
            if (active == chat && nearBottom)
                jumpPending = true;
        }
    }

    private async Task RefreshConversations()
    {
        await refreshGate.WaitAsync(lifetime.Token);
        try
        {
            var rows = await Http.GetFromJsonAsync<Conversation[]>("api/chats", lifetime.Token) ?? [];
            foreach (var row in rows)
            {
                var chat = Track(row);
                chat.Info = row;
                chat.UnreadCount = row.UnreadCount;
                PreferLatest(chat, row.Latest);
            }
        }
        finally
        {
            refreshGate.Release();
        }
    }

    private Chat Track(Conversation row)
    {
        if (chats.TryGetValue(row.Id, out var chat))
            return chat;
        chat = new Chat(row);
        chats.Add(row.Id, chat);
        return chat;
    }

    private static void PreferLatest(Chat chat, MessagePreview? message)
    {
        if (message is not null && (chat.Latest is not { } latest || message.CreatedAt > latest.CreatedAt ||
            (message.CreatedAt == latest.CreatedAt &&
             new System.Data.SqlTypes.SqlGuid(message.Id).CompareTo(new System.Data.SqlTypes.SqlGuid(latest.Id)) > 0) ||
            (message.Id == latest.Id && (message.UpdatedAt ?? message.CreatedAt) >= (latest.UpdatedAt ?? latest.CreatedAt))))
            chat.Latest = message;
    }

    private static bool StoreMessage(Chat chat, Msg message)
    {
        var added = !chat.Messages.TryGetValue(message.Id, out var previous);
        if (previous is not null && (message.Version < previous.Version || previous.DeletedAt is not null && message.DeletedAt is null))
            return false;
        chat.Messages[message.Id] = message;
        PreferLatest(chat, message.Preview);
        return added;
    }

    private async Task ReceiveUpdated(Msg message)
    {
        if (lifetime.IsCancellationRequested) return;
        if (chats.TryGetValue(message.ConversationId, out var chat))
        {
            var previousAttachment = chat.Messages.GetValueOrDefault(message.Id)?.Attachment?.Id;
            if (chat.Messages.Count == 0 || chat.Messages.ContainsKey(message.Id) ||
                message.CreatedAt >= chat.Messages.Values.Min(m => m.CreatedAt)) StoreMessage(chat, message);
            else PreferLatest(chat, message.Preview);
            if (message.DeletedAt is not null)
            {
                if (editingId == message.Id) editingId = null;
                if (deletingId == message.Id) deletingId = null;
                if (previousAttachment is not null && expandedImage?.Id == previousAttachment) expandedImage = null;
            }
            if (toast?.Chat == chat) toast = null;
        }
        StateHasChanged();
        await Guard(RefreshConversations);
        StateHasChanged();
    }

    private async Task ReceiveMessage(Msg message)
    {
        if (lifetime.IsCancellationRequested)
            return;

        await Guard(() => Post($"api/chats/{message.ConversationId}/delivered", new { MessageId = message.Id }));
        var alreadyTracked = chats.TryGetValue(message.ConversationId, out var chat);
        if (!alreadyTracked)
        {
            await Guard(RefreshConversations);
            if (!chats.TryGetValue(message.ConversationId, out chat))
                return;
            if (message.SenderId != me && people.All(person => person.Id != message.SenderId))
                await Guard(LoadPeople);
        }

        if (!StoreMessage(chat!, message))
            return;

        var current = active == chat;
        if (current && nearBottom)
            jumpPending = true;

        if (message.SenderId != me)
        {
            if (alreadyTracked)
                chat!.UnreadCount++;

            if (!current || !foreground)
                ShowIncoming(chat!, message);
        }
        StateHasChanged();

        if (message.SenderId != me && alreadyTracked && (!current || !foreground || !nearBottom))
        {
            await Guard(RefreshConversations);
            StateHasChanged();
        }
        if (message.SenderId != me && desktopAlerts && !foreground && browser is not null)
            await browser.InvokeVoidAsync("notify", lifetime.Token, chat!.Name, chat.Id.ToString());
    }

    private void ShowIncoming(Chat chat, Msg message)
    {
        var preview = chat.Group == ChatGroup.Channels
            ? $"{Sender(message.SenderId)}: {MessageText(message.Preview)}"
            : MessageText(message.Preview);
        var incoming = new IncomingNotice(chat, preview);
        toast = incoming;
        _ = ExpireToast(incoming);
    }

    private async Task ExpireToast(IncomingNotice incoming)
    {
        try
        {
            await Task.Delay(NotificationDuration, lifetime.Token);
            if (toast == incoming)
            {
                toast = null;
                StateHasChanged();
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }

    private Task Open(Chat chat) => Guard(async () =>
    {
        if (active?.Id != chat.Id) editingId = deletingId = null;
        if (active?.Id != chat.Id) voiceBusy = false;
        active = chat;
        adding = null;
        memberId = "";
        expandedImage = null;
        ClearFile();
        if (toast?.Chat == chat)
            toast = null;
        chat.LastReadAttempt = null;
        nearBottom = true;
        previousScrollHeight = null;
        jumpPending = true;
        showMembers = false;
        await LoadMembers(chat.Id);
        await Recent(chat);
        if (active == chat)
            jumpPending = true;
    });

    private async Task<Page> History(Chat chat, Cursor? cursor)
    {
        var url = $"api/history/{chat.Id}";
        if (cursor is not null)
            url += $"?before={Uri.EscapeDataString(cursor.CreatedAt.ToString("O"))}&cursor={cursor.Id}";
        return (await Http.GetFromJsonAsync<Page>(url, lifetime.Token))!;
    }

    private async Task Recent(Chat chat)
    {
        await chat.HistoryGate.WaitAsync(lifetime.Token);
        chat.LoadingHistory = true;
        try
        {
            // Reconcile the loaded range on reopen/reconnect, including edits to older messages.
            var anchor = OrderedMessages(chat).FirstOrDefault()?.Id;
            var firstHistory = chat.HistoryHead is null;
            Guid? newest = null;
            Cursor? cursor = null;
            do
            {
                var page = await History(chat, cursor);
                newest ??= page.Messages.FirstOrDefault()?.Id;
                foreach (var message in page.Messages)
                    StoreMessage(chat, message);
                cursor = page.Next;
                if (firstHistory)
                    chat.Next = cursor;
                if (anchor is null || page.Messages.Any(message => message.Id == anchor))
                    break;
            } while (cursor is not null);
            chat.HistoryHead = newest;
            await LoadReceipts(chat.Id);
            if (newest is Guid received) await Post($"api/chats/{chat.Id}/delivered", new { MessageId = received });
        }
        finally
        {
            chat.LoadingHistory = false;
            chat.HistoryGate.Release();
        }
    }

    private Task Older(Chat chat) => Guard(async () =>
    {
        if (chat.Next is not { } cursor || chat.LoadingOlder)
            return;
        chat.LoadingOlder = true;
        try
        {
            var page = await History(chat, cursor);
            if (active == chat && browser is not null)
                previousScrollHeight = await browser.InvokeAsync<double>("scrollHeight", lifetime.Token, messageList);
            foreach (var message in page.Messages)
                StoreMessage(chat, message);
            chat.Next = page.Next;
        }
        finally
        {
            chat.LoadingOlder = false;
        }
    });

    private Task OpenContact(Guid id) => Create("api/direct", new { ContactId = id });

    private Task CreateConversation() => adding == ChatGroup.Channels
        ? Create("api/channels", new { Name = name })
        : Guid.TryParse(name, out var id) ? OpenContact(id) : Task.CompletedTask;

    private async Task Create(string path, object body)
    {
        if (creating)
            return;
        creating = true;
        error = null;
        try
        {
            await Guard(async () =>
            {
                using var result = await Http.PostAsJsonAsync(path, body, lifetime.Token);
                result.EnsureSuccessStatusCode();
                var row = (await result.Content.ReadFromJsonAsync<Conversation>(lifetime.Token))!;
                await Open(Track(row));
            });
        }
        finally
        {
            creating = false;
        }
    }

    private async Task AddMember()
    {
        if (active is not { } chat || !Guid.TryParse(memberId, out var userId) || addingMember)
            return;
        addingMember = true;
        error = null;
        try
        {
            await Guard(async () =>
            {
                await Post($"api/channels/{chat.Id}/members", new { UserId = userId });
                if (active == chat)
                    memberId = "";
                await LoadMembers(chat.Id);
                notice = "Member added.";
            });
        }
        finally
        {
            addingMember = false;
        }
    }

    private void BeginEdit(Msg message)
    {
        if (mutationBusyId is not null || message.SenderId != me || message.DeletedAt is not null || message.Attachment is not null) return;
        editingId = message.Id;
        editingVersion = message.UpdatedAt;
        deletingId = null;
        error = null;
    }

    private void RequestDelete(Msg message)
    {
        if (mutationBusyId is not null || message.SenderId != me || message.DeletedAt is not null) return;
        deletingId = message.Id;
        revealDeletePending = true;
        if (editingId == message.Id) editingId = null;
        error = null;
    }

    private async Task<bool> SaveEdit(Guid chatId, Guid messageId, DateTimeOffset? expectedVersion, MessageEditor.EditDraft draft)
    {
        if (mutationBusyId is not null || !chats.TryGetValue(chatId, out var chat)) return false;
        mutationBusyId = messageId;
        error = null;
        var completed = false;
        try
        {
            await Guard(async () =>
            {
                using var response = await Http.PatchAsJsonAsync($"api/conversations/{chatId}/messages/{messageId}", new
                {
                    Content = draft.Text, draft.RichContent, ExpectedUpdatedAt = expectedVersion
                }, lifetime.Token);
                await CheckMutation(response);
                StoreMessage(chat, (await response.Content.ReadFromJsonAsync<Msg>(lifetime.Token))!);
                if (editingId == messageId) editingId = null;
                completed = true;
            });
        }
        finally { mutationBusyId = null; StateHasChanged(); }
        return completed;
    }

    private async Task DeleteMessage(Guid chatId, Guid messageId)
    {
        if (mutationBusyId is not null || !chats.TryGetValue(chatId, out var chat)) return;
        mutationBusyId = messageId;
        error = null;
        try
        {
            await Guard(async () =>
            {
                using var response = await Http.DeleteAsync($"api/conversations/{chatId}/messages/{messageId}", lifetime.Token);
                await CheckMutation(response);
                var deleted = (await response.Content.ReadFromJsonAsync<Msg>(lifetime.Token))!;
                await ReceiveUpdated(deleted);
                deletingId = null;
            });
        }
        finally { mutationBusyId = null; StateHasChanged(); }
    }

    private async Task CheckMutation(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new InvalidOperationException("Message is unavailable or was deleted.");
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict)
            throw new InvalidOperationException((await response.Content.ReadAsStringAsync(lifetime.Token)).Trim('"'));
        response.EnsureSuccessStatusCode();
    }

    private async Task Send()
    {
        if (sending || voiceBusy || active is not { } chat || composerWatcher is not { } composer || composerChat != chat.Id)
            return;
        sending = true;
        error = null;
        StateHasChanged();
        var file = selectedFile;
        try
        {
            await Guard(async () =>
            {
                await composer.InvokeVoidAsync("setSending", true);
                var draft = await composer.InvokeAsync<ComposerDraft>("snapshot");
                if (draft.Error is not null) throw new InvalidOperationException(draft.Error);
                using var fileStream = file?.OpenReadStream(MaxFileSize, lifetime.Token);
                await using var pastedReference = draft.FileName is null ? null :
                    await composer.InvokeAsync<IJSStreamReference>("fileStream");
                await using var pastedStream = pastedReference is null ? null :
                    await pastedReference.OpenReadStreamAsync(MaxFileSize, lifetime.Token);
                if (!string.IsNullOrWhiteSpace(draft.Text))
                {
                    using var result = await Http.PostAsJsonAsync("api/messages", new
                    {
                        ConversationId = chat.Id, Content = draft.Text, draft.RichContent
                    }, lifetime.Token);
                    if (result.StatusCode == HttpStatusCode.BadRequest)
                        throw new InvalidOperationException(await result.Content.ReadAsStringAsync(lifetime.Token));
                    result.EnsureSuccessStatusCode();
                    StoreMessage(chat, (await result.Content.ReadFromJsonAsync<Msg>(lifetime.Token))!);
                    chat.Draft = "";
                    chat.DraftRichContent = null;
                    if (composerWatcher == composer)
                        await composer.InvokeVoidAsync("clearText");
                    if (active == chat)
                        JumpToLatest();
                }
                if (file is not null)
                {
                    await Upload(chat, fileStream!, file.Name, file.Size);
                    if (selectedFile == file)
                        ClearFile();
                }
                if (pastedStream is not null)
                {
                    await Upload(chat, pastedStream, draft.FileName!, draft.FileSize);
                    if (composerWatcher == composer)
                        await ClearPastedFile();
                }
            });
        }
        finally
        {
            sending = false;
            if (composerWatcher == composer)
                await composer.InvokeVoidAsync("setSending", false);
        }
    }

    private async Task Upload(Chat chat, Stream stream, string fileName, long size, string? voiceContentType = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"api/conversations/{chat.Id}/attachment");
        request.Headers.Add("X-File-Name", Uri.EscapeDataString(fileName));
        if (voiceContentType is not null) request.Headers.Add("X-Voice-Note", "true");
        request.Content = new StreamContent(stream);
        request.Content.Headers.ContentLength = size;
        if (voiceContentType is not null)
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(voiceContentType);
        using var result = await Http.SendAsync(request, lifetime.Token);
        if (result.StatusCode == HttpStatusCode.BadRequest)
            throw new InvalidOperationException(await result.Content.ReadAsStringAsync(lifetime.Token));
        result.EnsureSuccessStatusCode();
        StoreMessage(chat, (await result.Content.ReadFromJsonAsync<Msg>(lifetime.Token))!);
        if (active == chat) JumpToLatest();
    }

    private void VoiceBusyChanged(Guid chatId, bool busy)
    {
        if (active?.Id == chatId) voiceBusy = busy;
    }

    private async Task<bool> UploadVoice(Guid chatId, VoiceRecorder.VoiceUpload voice)
    {
        if (sending || active is not { } chat || chat.Id != chatId) return false;
        sending = true;
        error = null;
        StateHasChanged();
        var completed = false;
        try
        {
            await Guard(async () =>
            {
                await using var stream = await voice.Stream.OpenReadStreamAsync(MaxFileSize, lifetime.Token);
                await Upload(chat, stream, voice.FileName, voice.Size, voice.ContentType);
                completed = true;
            });
        }
        finally { sending = false; StateHasChanged(); }
        return completed;
    }

    public sealed record ComposerDraft(string Text, string? RichContent, string? FileName,
        long FileSize, int FileRows, string? Error = null);

    [JSInvokable]
    public Task ComposerChanged(Guid chatId, ComposerDraft draft) => InvokeAsync(() =>
    {
        if (lifetime.IsCancellationRequested || !chats.TryGetValue(chatId, out var chat)) return;
        chat.Draft = draft.Text;
        chat.DraftRichContent = draft.RichContent;
        if (active == chat)
        {
            pastedFileName = draft.FileName;
            pastedFileRows = draft.FileRows;
            if (draft.Error is not null) error = draft.Error;
        }
        StateHasChanged();
    });

    [JSInvokable]
    public Task ComposerError(Guid chatId, string detail) => InvokeAsync(() =>
    {
        if (active?.Id == chatId) { error = detail; StateHasChanged(); }
    });

    [JSInvokable]
    public Task SendFromComposer(Guid chatId) => InvokeAsync(async () =>
    {
        if (active?.Id == chatId) { await Send(); StateHasChanged(); }
    });

    private async Task ClearPastedFile()
    {
        if (composerWatcher is not null) await composerWatcher.InvokeVoidAsync("clearFile");
        pastedFileName = null;
        pastedFileRows = 0;
    }

    private void SelectFile(InputFileChangeEventArgs args)
    {
        var file = args.File;
        if (file.Size is 0 or > MaxFileSize)
        {
            ClearFile();
            error = "Choose a file between 1 byte and 10 MB.";
            return;
        }
        selectedFile = file;
        error = null;
    }

    private void ClearFile()
    {
        selectedFile = null;
        filePickerVersion++;
    }

    private void JumpToLatest()
    {
        nearBottom = true;
        previousScrollHeight = null;
        jumpPending = true;
    }

    private void FollowImage()
    {
        if (nearBottom)
            jumpPending = true;
    }

    private async Task OnTimelineScrolled()
    {
        if (browser is not null && active is not null && !jumpPending && previousScrollHeight is null)
            nearBottom = await browser.InvokeAsync<bool>("atBottom", lifetime.Token, messageList);
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            browser = await JS.InvokeAsync<IJSObjectReference>("import", lifetime.Token, "./chat-browser.js");
            composerModule = await JS.InvokeAsync<IJSObjectReference>("import", lifetime.Token, "./chat-composer.js");
            browserCallback = DotNetObjectReference.Create(this);
            visibilityWatcher = await browser.InvokeAsync<IJSObjectReference>("watchVisibility", lifetime.Token, browserCallback);
            foreground = await browser.InvokeAsync<bool>("isForeground", lifetime.Token);
            desktopAlerts = await browser.InvokeAsync<bool>("notificationsEnabled", lifetime.Token);
            StateHasChanged();
        }
        if (lifetime.IsCancellationRequested) return;
        if (composerChat != active?.Id)
        {
            composerChat = active?.Id;
            if (composerWatcher is not null)
            {
                await composerWatcher.InvokeVoidAsync("stop");
                await composerWatcher.DisposeAsync();
                composerWatcher = null;
            }
            pastedFileName = null;
            pastedFileRows = 0;
            if (active is { } chat && composerModule is not null)
            {
                composerWatcher = await composerModule.InvokeAsync<IJSObjectReference>("attach", lifetime.Token,
                    messageEditor, browserCallback, chat.Id, chat.Draft, chat.DraftRichContent);
                await composerWatcher.InvokeVoidAsync("setSending", sending);
            }
            StateHasChanged();
        }
        if (browser is null || active is null)
            return;

        if (revealDeletePending && deletingId is not null)
        {
            revealDeletePending = false;
            await browser.InvokeVoidAsync("reveal", lifetime.Token, deleteConfirmation);
        }

        if (jumpPending)
        {
            jumpPending = false;
            await browser.InvokeVoidAsync("scrollToEnd", lifetime.Token, messageList);
        }
        else if (previousScrollHeight is double height)
        {
            previousScrollHeight = null;
            await browser.InvokeVoidAsync("restoreAfterPrepend", lifetime.Token, messageList, height);
        }
        await AcknowledgeMessages();
    }

    private async Task AcknowledgeMessages()
    {
        if (acknowledging || !foreground || !nearBottom || active is not { UnreadCount: > 0 } chat ||
            OrderedMessages(chat).LastOrDefault() is not { } last || chat.LastReadAttempt == last.Id)
            return;

        acknowledging = true;
        chat.LastReadAttempt = last.Id;
        try
        {
            await Guard(async () =>
            {
                await Post($"api/chats/{chat.Id}/read", new { MessageId = last.Id });
                await RefreshConversations();
            });
        }
        finally
        {
            acknowledging = false;
            StateHasChanged();
        }
    }

    [JSInvokable]
    public Task VisibilityChanged(bool isForeground) => InvokeAsync(() =>
    {
        if (lifetime.IsCancellationRequested)
            return;
        foreground = isForeground;
        if (foreground && toast?.Chat == active)
            toast = null;
        StateHasChanged();
    });

    private async Task ToggleNotifications()
    {
        if (browser is null)
            return;
        var result = await browser.InvokeAsync<string>("setNotifications", lifetime.Token, !desktopAlerts);
        desktopAlerts = result == "granted";
        notice = result switch
        {
            "granted" => "Desktop notifications enabled.",
            "off" => "Desktop notifications turned off.",
            "denied" => "Allow notifications in your browser’s site settings.",
            _ => "Desktop notifications aren’t available in this browser."
        };
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync();
        if (hub is not null)
            await hub.DisposeAsync();
        if (connectionTask is not null)
        {
            try { await connectionTask; }
            catch (OperationCanceledException) { }
        }
        if (visibilityWatcher is not null)
        {
            await visibilityWatcher.InvokeVoidAsync("stop");
            await visibilityWatcher.DisposeAsync();
        }
        if (composerWatcher is not null)
        {
            await composerWatcher.InvokeVoidAsync("stop");
            await composerWatcher.DisposeAsync();
        }
        if (composerModule is not null) await composerModule.DisposeAsync();
        browserCallback?.Dispose();
        if (browser is not null)
            await browser.DisposeAsync();
        lifetime.Dispose();
    }
}
