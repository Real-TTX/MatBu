using System.Runtime.CompilerServices;
using MatBu.Services.ProxmoxReceiver;

namespace MatBu.Services.Repository;

/// <summary>The disks, archives and small files of a Proxmox version as ordinary files: what still helps when there is no Proxmox left to restore with.</summary>
public static class ProxmoxExport
{
    /// <summary>A longer file is handed out as Proxmox packed it, because unpacking it takes that much memory.</summary>
    private const int UnpackLimit = 16 * 1024 * 1024;

    /// <summary>"drive-scsi0.img.fidx" is offered as "drive-scsi0.img".</summary>
    public static string NameOf(ProxmoxArchive archive) => IsPacked(archive) ? archive.Name : Path.GetFileNameWithoutExtension(archive.Name);

    public static string Describe(ProxmoxArchive archive) => archive.Form switch
    {
        ProxmoxIndex.Fixed => "Festplatte als Rohabbild",
        ProxmoxIndex.Dynamic => archive.Name.Contains("pxar", StringComparison.Ordinal) ? "Dateien des Containers als Proxmox-Archiv (pxar)" : "Datenstrom",
        _ => "Konfiguration oder Protokoll"
    };

    private static bool IsPacked(ProxmoxArchive archive) => archive.Form == ProxmoxIndex.Blob && archive.Size > UnpackLimit;

    public static async Task<(IAsyncEnumerable<ReadOnlyMemory<byte>> Content, long Length, string Name)> OpenAsync(ProxmoxArchive archive, RepositoryReader reader, CancellationToken cancellationToken)
    {
        if (archive.Form != ProxmoxIndex.Blob) return (ReadBlocksAsync(archive, reader), archive.Size, NameOf(archive));
        if (IsPacked(archive)) return (reader.ReadAsync(archive.Parts, isMetadata: false), archive.Size, NameOf(archive));
        using var packed = new MemoryStream();
        // Small ones lie with the metadata, longer ones with the data; the reader checks both in the same way.
        await foreach (var part in reader.ReadAsync(archive.Parts, isMetadata: false, cancellationToken)) packed.Write(part.Span);
        var content = ProxmoxBlob.Unpack(packed.ToArray(), 16 * UnpackLimit);
        return (Once(content), content.Length, NameOf(archive));
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadBlocksAsync(ProxmoxArchive archive, RepositoryReader reader, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var (_, chunk, content) in reader.ReadPlacesAsync(PlacesAsync(), cancellationToken)) yield return content ?? throw RepositoryReader.Damaged(chunk.Id);

        async IAsyncEnumerable<(long, ChunkRef)> PlacesAsync()
        {
            await foreach (var list in reader.ReadAsync(archive.Lists, isMetadata: true, cancellationToken))
                foreach (var chunk in ChunkList.Decode(list.Span))
                    yield return (0, chunk);
        }
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> Once(ReadOnlyMemory<byte> content)
    {
        await Task.CompletedTask;
        if (content.Length > 0) yield return content;
    }
}
