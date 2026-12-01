namespace Baat.Application;

public interface IFileStorageService
{
    Task<Guid> SaveAsync(Stream content, CancellationToken ct);
    Stream OpenRead(Guid key);
    void Delete(Guid key);
}
