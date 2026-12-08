using Baat.Domain.Entities;
using Baat.Domain.Enums;
using FluentValidation;
using Baat.Shared;

namespace Baat.Application;

public sealed class ChatHandlers(ICurrentUser currentUser, IChatStore store)
{
    private static readonly InlineValidator<AddChannelMember> MemberRules = new()
    {
        v => v.RuleFor(x => x.ConversationId).NotEmpty(),
        v => v.RuleFor(x => x.UserId).NotEmpty()
    };
    public Task<Result<bool>> Handle(AddChannelMember request, CancellationToken ct = default) =>
        Run(request, MemberRules, async actor =>
            await store.AddChannelMemberAsync(actor, request.ConversationId, request.UserId, ct)
                ? Result<bool>.Ok(true)
                : Result<bool>.Fail(ErrorCode.NotFound, "Channel or contact unavailable."));
    private static readonly InlineValidator<CreateChannel> ChannelRules = new()
    {
        v => v.RuleFor(x => x.Name).NotEmpty().MaximumLength(80)
    };
    private static readonly InlineValidator<StartDirectMessage> DirectRules = new()
    {
        v => v.RuleFor(x => x.ContactId).NotEmpty()
    };
    private static readonly InlineValidator<SendMessage> SendRules = new()
    {
        v => v.RuleFor(x => x.ConversationId).NotEmpty(),
        v => v.RuleFor(x => x.Content).NotEmpty().MaximumLength(RichContent.MaxTextLength),
        v => v.RuleFor(x => x.RichContent).MaximumLength(RichContent.MaxDocumentLength)
    };
    private static readonly InlineValidator<GetHistory> HistoryRules = new()
    {
        v => v.RuleFor(x => x.ConversationId).NotEmpty(),
        v => v.RuleFor(x => x.Limit).InclusiveBetween(1, 100),
        v => v.RuleFor(x => x.Before).Must(c => c == null || (c.Id != Guid.Empty && c.CreatedAt != default))
    };
    private static readonly InlineValidator<EditMessage> EditRules = new()
    {
        v => v.RuleFor(x => x.ConversationId).NotEmpty(),
        v => v.RuleFor(x => x.MessageId).NotEmpty(),
        v => v.RuleFor(x => x.Content).NotEmpty().MaximumLength(RichContent.MaxTextLength),
        v => v.RuleFor(x => x.RichContent).MaximumLength(RichContent.MaxDocumentLength)
    };
    private static readonly InlineValidator<DeleteMessage> DeleteRules = new()
    {
        v => v.RuleFor(x => x.ConversationId).NotEmpty(),
        v => v.RuleFor(x => x.MessageId).NotEmpty()
    };

    public Task<Result<MessageDto>> Handle(EditMessage request, CancellationToken ct = default) =>
        Run(request, EditRules, async actor =>
        {
            if (!RichContent.TryRead(request.RichContent, out var document, out var error))
                return Result<MessageDto>.Fail(ErrorCode.Invalid, error!);
            var content = document is null ? request.Content : RichContent.PlainText(document);
            if (string.IsNullOrWhiteSpace(content))
                return Result<MessageDto>.Fail(ErrorCode.Invalid, "Enter a message.");
            return await store.EditForSenderAsync(actor, request with
            {
                Content = content, RichContent = document is null ? null : RichContent.Write(document)
            }, ct);
        });

    public Task<Result<MessageDto>> Handle(DeleteMessage request, CancellationToken ct = default) =>
        Run(request, DeleteRules, actor => store.DeleteForSenderAsync(actor, request, ct));

    private async Task<Result<T>> Run<Q,T>(Q request, IValidator<Q>? validator,
        Func<Guid, Task<Result<T>>> execute)
    {
        if (currentUser.UserId is not Guid actor || actor == Guid.Empty)
            return Result<T>.Fail(ErrorCode.Unauthenticated, "Sign in to continue.");
        if (request is null)
            return Result<T>.Fail(ErrorCode.Invalid, "Request is required.");
        var validation = validator?.Validate(request);
        if (validation is { IsValid: false })
            return Result<T>.Fail(ErrorCode.Invalid, validation.ToString());
        return await execute(actor);
    }

    public Task<Result<ConversationDto>> Handle(CreateChannel request, CancellationToken ct = default) =>
        Run(request, ChannelRules, async actor =>
        {
            var channel = new Conversation(request.Name.Trim(), ConversationType.Channel, actor, request.IsPrivate);
            channel.Members.Add(new ConversationMember(channel.Id, actor, isAdmin: true));
            await store.CreateChannelAsync(channel, ct);
            return Result<ConversationDto>.Ok(new(channel.Id, channel.Name, channel.Type, channel.IsPrivate, true));
        });

    public Task<Result<ConversationDto>> Handle(StartDirectMessage request, CancellationToken ct = default) =>
        Run(request, DirectRules, async actor =>
        {
            if (actor == request.ContactId)
                return Result<ConversationDto>.Fail(ErrorCode.Invalid, "Choose another contact.");
            var dm = await store.OpenDirectAsync(actor, request.ContactId, ct);
            return dm is null ? Result<ConversationDto>.Fail(ErrorCode.NotFound, "Contact unavailable.")
                : Result<ConversationDto>.Ok(dm);
        });

    public Task<Result<IReadOnlyList<ConversationDto>>> Handle(ListMyConversations request, CancellationToken ct = default) =>
        Run<ListMyConversations, IReadOnlyList<ConversationDto>>(request, null, async actor =>
            Result<IReadOnlyList<ConversationDto>>.Ok(await store.ListForMemberAsync(actor, ct)));

    public Task<Result<MessageDto>> Handle(SendMessage request, CancellationToken ct = default) =>
        Run(request, SendRules, async actor =>
        {
            if (!RichContent.TryRead(request.RichContent, out var document, out var error))
                return Result<MessageDto>.Fail(ErrorCode.Invalid, error!);
            var content = document is null ? request.Content : RichContent.PlainText(document);
            if (string.IsNullOrWhiteSpace(content))
                return Result<MessageDto>.Fail(ErrorCode.Invalid, "Enter a message.");
            var message = new Message(request.ConversationId, actor, content,
                richContent: document is null ? null : RichContent.Write(document));
            if (!await store.AppendForMemberAsync(message, ct))
                return Result<MessageDto>.Fail(ErrorCode.NotFound, "Conversation unavailable.");
            return Result<MessageDto>.Ok(new(message.Id, message.ConversationId, actor, message.Content, message.CreatedAt,
                RichContent: message.RichContent));
        });

    public Task<Result<HistoryPage>> Handle(GetHistory request, CancellationToken ct = default) =>
        Run(request, HistoryRules, async actor =>
        {
            var rows = await store.ReadForMemberAsync(actor, request.ConversationId, request.Before, request.Limit + 1, ct);
            if (rows is null)
                return Result<HistoryPage>.Fail(ErrorCode.NotFound, "Conversation unavailable.");
            var page = rows.Take(request.Limit).ToArray();
            MessageCursor? next = rows.Count > page.Length ? new(page[^1].CreatedAt, page[^1].Id) : null;
            return Result<HistoryPage>.Ok(new(page, next));
        });
}
