using MatBu.Services.Repository;

namespace MatBu.Services.ProxmoxReceiver;

/// <summary>
/// Reads one version: restore, file restore and mounting at the Proxmox host. A block is only given out when it belongs to an index that was downloaded here, so
/// a token cannot reach the blocks of others by guessing. While the session lives, the repository keeps the version.
/// </summary>
internal sealed class ProxmoxReaderSession(ReceiverContext context, IRepositorySession repository, SnapshotDocument snapshot) : RepositoryClientSession(context, repository)
{
    private const string MemoryOwner = "reader";
    private static readonly byte[] SpeedTest = new byte[1024 * 1024];

    private readonly Lock _gate = new();
    private readonly HashSet<ChunkId> _allowed = [];

    public override Task HandleAsync(ReceiverRequest request)
    {
        var http = request.Context.Request;
        return (http.Method, http.Path.Value) switch
        {
            ("GET", "/download") => DownloadAsync(request),
            ("GET", "/chunk") => SendBlockAsync(request),
            ("GET", "/speedtest") => request.Context.Response.Body.WriteAsync(SpeedTest, request.Aborted).AsTask(),
            _ => throw new ReceiverException("Diese Funktion kennt MatBu nicht.", status: StatusCodes.Status404NotFound)
        };
    }

    private async Task DownloadAsync(ReceiverRequest request)
    {
        var name = request.ArchiveName("file-name");
        if (snapshot.Proxmox?.Archives.FirstOrDefault(item => item.Name == name) is not { } archive) throw new ReceiverException($"'{name}' gibt es in dieser Version nicht.", status: StatusCodes.Status404NotFound);
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(Work, request.Aborted);
        await SendArchiveAsync(request, archive, blocks =>
        {
            lock (_gate)
                foreach (var block in blocks) _allowed.Add(block.Id);
        }, ended.Token);
    }

    private async Task SendBlockAsync(ReceiverRequest request)
    {
        if (!ChunkId.TryParse(request.Required("digest"), out var id)) throw new ReceiverException("Die Kennung des Blocks ist ungültig.");
        lock (_gate)
            if (!_allowed.Contains(id)) throw new ReceiverException($"Der Block {id} gehört zu keinem Archiv, das in dieser Sitzung geöffnet wurde.");
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(Work, request.Aborted);
        // A quarter for all readers together: a restore must not take the memory away from guests that are being backed up.
        using var memory = await Context.Memory.AcquireAsync(this, MemoryOwner, ProxmoxIndex.FixedBlockLength, Context.Options.MemoryLimit / 4, ended.Token);
        var chunk = (await Repository.ReadAsync([id], ended.Token)).FirstOrDefault();
        if (chunk is null || chunk.Id != id) throw new RepositoryException("Das Repository hat einen anderen Block geliefert als verlangt.");
        try { ProxmoxBlob.Check(chunk); }
        catch (ReceiverException) { throw new RepositoryDamagedException($"Der Block {id} ist im Repository beschädigt.", [id]); }

        var response = request.Context.Response;
        response.ContentType = "application/octet-stream";
        response.ContentLength = ProxmoxBlob.HeaderLength + chunk.Data.Length;
        await response.Body.WriteAsync(ProxmoxBlob.CreateHeader(chunk.Encoding, chunk.Data.Span), ended.Token);
        await response.Body.WriteAsync(chunk.Data, ended.Token);
    }
}
