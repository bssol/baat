using Baat.Domain.Common;

namespace Baat.Domain.Entities;

public class Attachment : BaseEntity
{
    public Guid MessageId { get; private set; }
    public Message Message { get; private set; } = null!;
    public string FileName { get; private set; } = string.Empty;
    public string StoragePath { get; private set; } = string.Empty;
    public string ContentType { get; private set; } = string.Empty;
    public long FileSize { get; private set; }
    private Attachment() { }
    public Attachment(Guid messageId, string fileName, string storagePath, string contentType, long fileSize)
    { MessageId = messageId; FileName = fileName; StoragePath = storagePath; ContentType = contentType; FileSize = fileSize; }
}
