namespace MatBu.Services.Repository;

/// <summary>Reading a file: cut it into blocks, hand them over, and look whether it stayed the same meanwhile.</summary>
internal sealed partial class SnapshotRun
{
    private const int ReadLength = 1024 * 1024;

    // Holds the longest block and what was read behind it; one for the whole run, because files are read one after the other.
    private readonly byte[] _buffer = new byte[FastCdc.Maximum + 4 * ReadLength];
    private long _readingBytes;

    /// <summary>The file is gone.</summary>
    private sealed class FileGoneException : Exception;
    /// <summary>The source delivers an error instead of content. Kept apart from the errors of the repository, which end the run.</summary>
    private sealed class FileUnreadableException(string message, Exception inner) : Exception(message, inner);

    private sealed record FileContent(long Length, IReadOnlyList<ChunkRef> Blocks, IReadOnlyList<ChunkId> Lists);

    /// <summary>The entry with its content; null when the file is gone.</summary>
    private async Task<ManifestEntry?> ReadFileAsync(ManifestEntry entry, KnownEntry? previous, KnownEntry? interrupted)
    {
        var open = TakeOpenFile(entry);
        var original = entry;
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                var content = await ReadContentAsync(entry, attempt == 1 ? open : null);
                var now = await AskSourceAsync(() => _source.GetAsync(entry, _cancellationToken));
                if (now is not { Type: EntryType.File }) throw new FileGoneException();
                var isSame = content.Length == entry.Size && IsSameState(now, entry);
                // Still with the old times: the next run sees that the file is another one now.
                if (isSame || attempt == 2) return entry with { Size = content.Length, Content = content.Blocks, Lists = content.Lists, Warning = isSame ? entry.Warning : EntryWarnings.Changed };
                entry = now with { Device = null };
            }
        }
        catch (FileGoneException)
        {
            if (previous?.Entry.Type is not (EntryType.File or EntryType.HardLink)) return null;
            MarkGone(previous.Entry);
            Warn(original.Path, "Während der Sicherung verschwunden, fehlt in dieser Version");
            return null;
        }
        catch (FileUnreadableException ex) { return await ProcessUnreadableAsync(original, ex.Message, previous, interrupted); }
        finally { _readingBytes = 0; }
    }

    /// <summary>Where an interrupted run stopped in this very file, if it has not been touched since.</summary>
    private CheckpointFile? TakeOpenFile(ManifestEntry entry) =>
        _openFiles.Remove(entry.Path, out var open) && open.Size == entry.Size && open.Modified == entry.Modified && open.Changed == entry.Changed && open.FileId == entry.FileId && open.Offset <= entry.Size && !open.Scan.Contains(entry)
            ? open
            : null;

    private async Task<FileContent> ReadContentAsync(ManifestEntry entry, CheckpointFile? open)
    {
        List<ChunkId> lists = [.. open?.Lists ?? []];
        List<ChunkRef> blocks = [.. open?.Rest ?? []];
        var offset = open?.Offset ?? 0;
        _readingBytes = offset;
        var stream = await AskSourceAsync(() => _source.OpenReadAsync(entry, _cancellationToken));
        try
        {
            if (offset > 0) await SkipAsync(stream, offset, entry.Path);
            int start = 0, end = 0;
            var isEnd = false;
            while (true)
            {
                while (!isEnd && end - start < FastCdc.Maximum)
                {
                    if (_buffer.Length - end < ReadLength)
                    {
                        Buffer.BlockCopy(_buffer, start, _buffer, 0, end - start);
                        end -= start;
                        start = 0;
                    }
                    var read = await ReadAsync(stream, _buffer.AsMemory(end, ReadLength));
                    if (read == 0) isEnd = true;
                    end += read;
                    _readBytes += read;
                }
                if (start == end) break;

                var length = FastCdc.FindCut(_buffer.AsSpan(start, end - start), isEnd);
                blocks.Add(await _blocks.AddAsync(_buffer.AsMemory(start, length), ChunkKind.Data));
                start += length;
                offset += length;
                _readingBytes = offset;
                if (blocks.Count == _limits.BlocksInList) await CloseListAsync(lists, blocks);
                await SaveCheckpointIfDueAsync(() => new CheckpointFile
                {
                    Path = entry.Path, Size = entry.Size, Modified = entry.Modified, Changed = entry.Changed, FileId = entry.FileId, Offset = offset, Lists = [.. lists], Rest = [.. blocks]
                });
                Report(entry.Path);
            }
        }
        finally
        {
            try { await stream.DisposeAsync(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _logger.LogDebug(ex, "Closing {File} failed", entry.Path); }
        }
        if (lists.Count == 0 && blocks.Count <= _limits.BlocksInEntry) return new FileContent(offset, blocks, []);
        if (blocks.Count > 0) await CloseListAsync(lists, blocks);
        return new FileContent(offset, [], lists);
    }

    private async Task CloseListAsync(List<ChunkId> lists, List<ChunkRef> blocks)
    {
        var list = ChunkCodec.Encode(ChunkKind.Metadata, ChunkList.Encode(blocks));
        await StoreMetadataAsync(list, _cancellationToken);
        lists.Add(list.Id);
        blocks.Clear();
    }

    /// <summary>A stream that cannot jump (a Docker volume) is read up to there, which takes as long as the first time: that is progress as well.</summary>
    private async Task SkipAsync(Stream stream, long length, string path)
    {
        if (stream.CanSeek)
        {
            stream.Position = length;
            return;
        }
        while (length > 0)
        {
            var read = await ReadAsync(stream, _buffer.AsMemory(0, (int)Math.Min(length, _buffer.Length)));
            // Shorter than before; that is noticed when the file is looked at again.
            if (read == 0) return;
            length -= read;
            _readBytes += read;
            Report(path);
        }
    }

    private Task<int> ReadAsync(Stream stream, Memory<byte> buffer) => AskSourceAsync(() => stream.ReadAsync(buffer, _cancellationToken).AsTask());

    private async Task<T> AskSourceAsync<T>(Func<Task<T>> action)
    {
        try { return await action(); }
        catch (Exception ex) when (FileErrors.IsNotFound(ex)) { throw new FileGoneException(); }
        catch (Exception ex) when (ex is not (SnapshotSourceException or OutOfMemoryException) && !(ex is OperationCanceledException && _cancellationToken.IsCancellationRequested))
        {
            throw new FileUnreadableException(FileErrors.Explain(ex), ex);
        }
    }
}
