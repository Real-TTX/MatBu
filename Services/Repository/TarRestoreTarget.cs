namespace MatBu.Services.Repository;

/// <summary>
/// A tar archive (PAX), for a download or a Docker volume. The stream is only written to, in one go, and stays open; <see cref="FinishAsync"/> writes the end mark, without
/// which the archive counts as incomplete.
/// <para>The size of a file stands before its content. A file of up to 16 MiB is therefore fetched completely first, and left out when it is damaged; in a longer one
/// zeros take the place of a damaged block, and the error says so.</para>
/// </summary>
public sealed class TarRestoreTarget(Stream output) : IRestoreTarget, IRestoreTargetDetails
{
    private const int FetchedBefore = 16 * 1024 * 1024;
    private const int BatchCount = 32;
    private const int OwnerAccess = 0x1C0;
    private readonly TarItemWriter _tar = new(output);
    private FolderList? _folders;

    /// <summary>One entry after the other: that is how an archive is made.</summary>
    public int Parallelism => 1;
    public Action<ManifestEntry, long>? Advanced { get; set; }
    public IReadOnlyList<string> Notes => [];

    /// <summary>
    /// Folders come twice: here, so nothing lies in a folder that is more open than it should be, and once more at the end. The content of a folder does not follow
    /// it directly, and GNU tar sets rights and time as soon as something else comes: what follows later would change the time, or could not be written at all.
    /// </summary>
    public async Task WriteFolderAsync(ManifestEntry entry, CancellationToken cancellationToken)
    {
        await WriteHeaderAsync(entry with { Mode = entry.Mode | OwnerAccess }, TarItem.Folder, cancellationToken);
        (_folders ??= new FolderList()).Add(entry);
    }

    public Task WriteLinkAsync(ManifestEntry entry, CancellationToken cancellationToken) => WriteHeaderAsync(entry, entry.Type switch
    {
        EntryType.SymbolicLink => TarItem.SymbolicLink,
        EntryType.HardLink => TarItem.HardLink,
        EntryType.Pipe => TarItem.Pipe,
        EntryType.Device => ((entry.Mode ?? 0) & LinuxFileStatus.TypeMask) == LinuxFileStatus.BlockDevice ? TarItem.BlockDevice : TarItem.CharacterDevice,
        _ => throw new NotSupportedException("Das ist kein Link")
    }, cancellationToken);

    public async Task<bool> WriteFileAsync(ManifestEntry entry, RepositoryReader reader, CancellationToken cancellationToken)
    {
        RestoreContent.EnsureSafe(entry.Path, forWindows: false);
        if (entry.Size <= FetchedBefore)
        {
            var content = new byte[entry.Size];
            await RestoreContent.WriteAsync(entry, reader, old: null, (offset, piece, _) =>
            {
                piece.CopyTo(content.AsMemory((int)offset));
                return ValueTask.CompletedTask;
            }, advanced: null, cancellationToken);
            await WriteHeaderAsync(entry, TarItem.File, cancellationToken);
            await GuardAsync(() => _tar.WriteDataAsync(content, cancellationToken));
            return false;
        }

        await WriteHeaderAsync(entry, TarItem.File, cancellationToken);
        long missing = 0;
        var batch = new List<ChunkRef>(BatchCount);
        try
        {
            long length = 0;
            await foreach (var chunk in reader.ContentAsync(entry, cancellationToken))
            {
                // More than the header has announced: the version contradicts itself, and what is too much has no place.
                if ((length += chunk.Length) > entry.Size) throw new InvalidDataException();
                batch.Add(chunk);
                if (batch.Count < BatchCount) continue;
                missing += await WriteBatchAsync(batch, reader, cancellationToken);
                Advanced?.Invoke(entry, length);
            }
        }
        // A list of blocks is lost, and with it everything that stands in it and behind it.
        catch (Exception ex) when (ex is RepositoryDamagedException or InvalidDataException) { }
        missing += await WriteBatchAsync(batch, reader, cancellationToken);
        await GuardAsync(async () => missing += await _tar.FillAsync(cancellationToken));
        return missing == 0 ? false : throw new InvalidDataException($"Im Repository fehlen Blöcke der Datei oder sind beschädigt; im Archiv stehen dafür {missing} Byte Nullen");
    }

    /// <summary>Returns how many bytes had to be replaced by zeros.</summary>
    private async Task<long> WriteBatchAsync(List<ChunkRef> batch, RepositoryReader reader, CancellationToken cancellationToken)
    {
        var done = 0;
        long missing = 0;
        try
        {
            await foreach (var content in reader.ReadAsync([.. batch.Select(chunk => chunk.Id)], isMetadata: false, cancellationToken))
            {
                if (content.Length != batch[done].Length) break;
                await GuardAsync(() => _tar.WriteDataAsync(content, cancellationToken));
                done++;
            }
        }
        catch (RepositoryDamagedException) { /* spoils the answer for all blocks behind it: they are asked for one by one */ }
        for (; done < batch.Count; done++)
        {
            ReadOnlyMemory<byte> content = default;
            try { content = await reader.ReadOneAsync(batch[done].Id, isMetadata: false, cancellationToken); }
            catch (RepositoryDamagedException) { }
            if (content.Length != batch[done].Length)
            {
                content = new byte[batch[done].Length];
                missing += content.Length;
            }
            await GuardAsync(() => _tar.WriteDataAsync(content, cancellationToken));
        }
        batch.Clear();
        return missing;
    }

    private async Task WriteHeaderAsync(ManifestEntry entry, char type, CancellationToken cancellationToken)
    {
        RestoreContent.EnsureSafe(entry.Path, forWindows: false);
        if (type == TarItem.HardLink) RestoreContent.EnsureSafe(entry.Link ?? "", forWindows: false);
        var item = new TarItem
        {
            Name = type == TarItem.Folder ? entry.Path + "/" : entry.Path,
            Type = type,
            Size = type == TarItem.File ? entry.Size : 0,
            Modified = entry.Modified,
            // A version from Windows or a share knows no rights: the usual ones.
            Mode = entry.Mode & 0xFFF ?? (type == TarItem.Folder ? 0x1ED : 0x1A4),
            UserId = entry.UserId ?? 0,
            GroupId = entry.GroupId ?? 0,
            Link = type is TarItem.HardLink or TarItem.SymbolicLink ? entry.Link ?? "" : "",
            Major = (uint)((entry.Type == EntryType.Device ? entry.Device ?? 0 : 0) >> 32),
            Minor = (uint)(entry.Type == EntryType.Device ? entry.Device ?? 0 : 0),
            Attributes = entry.ExtendedAttributes is { Count: > 0 } attributes ? new Dictionary<string, byte[]>(attributes) : null
        };
        await GuardAsync(() => _tar.WriteAsync(item, cancellationToken));
    }

    /// <summary>Nothing more can be written after an error of the stream: half an entry already lies in it.</summary>
    private static async Task GuardAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { throw new RestoreTargetException($"Das Archiv konnte nicht geschrieben werden: {FileErrors.Explain(ex)}.", ex); }
    }

    public async Task FinishAsync(CancellationToken cancellationToken)
    {
        foreach (var entry in _folders?.Backwards() ?? []) await WriteHeaderAsync(entry, TarItem.Folder, cancellationToken);
        await GuardAsync(() => _tar.FinishAsync(cancellationToken));
    }

    public ValueTask DisposeAsync()
    {
        _folders?.Dispose();
        return ValueTask.CompletedTask;
    }
}
