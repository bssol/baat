using Baat.Application;

namespace Baat.Infrastructure;

public sealed class LocalFiles(string directory) : IFileStorageService
{
    private readonly string root = Path.GetFullPath(directory);
    public async Task<Guid> SaveAsync(Stream content, CancellationToken ct)
    {
        Directory.CreateDirectory(root);
        var key = Guid.NewGuid();
        var path = FilePath(key);
        var temp = path + ".part";
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 65536, true))
                await content.CopyToAsync(output, ct);
            File.Move(temp, path);
            return key;
        }
        finally { File.Delete(temp); }
    }

    public Stream OpenRead(Guid key) => new FileStream(FilePath(key), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
    public void Delete(Guid key) => File.Delete(FilePath(key));
    private string FilePath(Guid key) => Path.Combine(root, key.ToString("N"));
}
