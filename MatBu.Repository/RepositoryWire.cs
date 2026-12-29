using System.Buffers.Binary;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Text.Json;

[assembly: InternalsVisibleTo("MatBu.Tests")]

namespace MatBu.Services.Repository;

/// <summary>
/// How the operations of <see cref="IRepositorySession"/> look as bytes on the way to a repository in another MatBu, and how they are carried out there. Names of
/// blocks travel as u32 count + 32 bytes each, blocks in the layout of a pack (<see cref="PackFormat.WriteRecordHeader"/> + data), everything else as JSON.
/// Whatever arrives is measured before memory is allocated for it.
/// </summary>
public static class RepositoryWire
{
    public const string Missing = "missing";
    public const string Put = "put";
    public const string Flush = "flush";
    public const string Commit = "commit";
    public const string Read = "read";
    public const string List = "list";
    public const string Deleted = "deleted";
    public const string Get = "get";
    public const string Delete = "delete";
    public const string Mark = "mark";
    public const string Status = "status";
    public const string Maintain = "maintain";
    public const string KeepAlive = "keepalive";
    public const string Close = "close";
    /// <summary>Only between the Primary and a Secondary that has the repository (<see cref="RepositoryRelay"/>): opens the session all others belong to.</summary>
    public const string Open = "open";

    /// <summary>Requests and answers; a reverse proxy in front of the Primary has to let 33 MiB through (README).</summary>
    public const int MaximumBodyLength = 32 * 1024 * 1024;
    /// <summary>A put holds this much plus one record, whatever is asked for more is split.</summary>
    public const int MaximumPutLength = 8 * 1024 * 1024;
    public const int MaximumMissing = 4096;
    public const int MaximumRead = 256;
    public const int MaximumRecords = 4096;
    // Objects made from JSON are larger than their text; only a version may really be long.
    private const int MaximumSmallJson = 4 * 1024 * 1024;

    private sealed record PutAnswer(long StoredBytes);
    private sealed record ListRequest(string? Group);
    private sealed record GetRequest(string Id);
    private sealed record DeleteRequest(IReadOnlyList<string> Ids);
    private sealed record DeleteAnswer(int Count);
    private sealed record MarkRequest(string Id, string? Notes, bool? Protected);
    private sealed record OpenRequest(SessionRequest Request, string Payload);
    private sealed record WireError(string Type, string Message, IReadOnlyList<ChunkId>? Chunks = null, string? KeyId = null);

    /// <summary>
    /// Carries out one operation. What is wrong with the request is an <see cref="InvalidDataException"/>; everything the repository itself throws comes through
    /// unchanged and is made into bytes by <see cref="EncodeError"/>.
    /// </summary>
    public static async Task<byte[]> HandleAsync(IRepositorySession session, string operation, ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
    {
        if (body.Length > (operation is Commit or Put ? MaximumBodyLength : MaximumSmallJson)) throw new InvalidDataException("Die Anfrage an das Repository ist zu groß.");
        var answer = await RunAsync(session, operation, body, cancellationToken);
        return answer.Length <= MaximumBodyLength ? answer : throw new RepositoryException("Die Antwort des Repositorys ist zu groß für die Verbindung zwischen zwei MatBu.");
    }

    private static async Task<byte[]> RunAsync(IRepositorySession session, string operation, ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
    {
        switch (operation)
        {
            case Missing:
                return EncodeBits(await session.MissingAsync(DecodeIds(body.Span, MaximumMissing), cancellationToken));
            case Put:
                return RepositoryJson.ToBytes(new PutAnswer(await session.PutAsync(DecodeRecords(body), cancellationToken)));
            case Flush:
                await session.FlushAsync(cancellationToken);
                return [];
            case Commit:
                return RepositoryJson.ToBytes(await session.CommitAsync(FromJson<SnapshotDocument>(body.Span), cancellationToken));
            case Read:
                return EncodeRecords(await session.ReadAsync(DecodeIds(body.Span, MaximumRead), cancellationToken));
            case List:
                return RepositoryJson.ToBytes(await session.ListSnapshotsAsync(FromJson<ListRequest>(body.Span).Group, cancellationToken));
            case Deleted:
                return RepositoryJson.ToBytes(await session.ListDeletedSnapshotsAsync(cancellationToken));
            case Get:
                // No version with this id: nothing.
                return await session.GetSnapshotAsync(FromJson<GetRequest>(body.Span).Id ?? "", cancellationToken) is { } snapshot ? RepositoryJson.ToBytes(snapshot) : [];
            case Delete:
                return RepositoryJson.ToBytes(new DeleteAnswer(await session.DeleteSnapshotsAsync(FromJson<DeleteRequest>(body.Span).Ids ?? [], cancellationToken)));
            case Mark:
                var mark = FromJson<MarkRequest>(body.Span);
                await session.MarkSnapshotAsync(mark.Id ?? "", mark.Notes, mark.Protected, cancellationToken);
                return [];
            case Status:
                return RepositoryJson.ToBytes(await session.GetStatusAsync(cancellationToken));
            case Maintain:
                return RepositoryJson.ToBytes(await session.MaintainAsync(FromJson<MaintenanceRequest>(body.Span), cancellationToken));
            case KeepAlive:
                await session.KeepAliveAsync(cancellationToken);
                return [];
            case Close:
                await session.DisposeAsync();
                return [];
            default:
                throw new RepositoryException($"Dieses MatBu kennt die Operation „{(operation.Length > 40 ? operation[..40] : operation)}“ eines Repositorys nicht. Bitte MatBu auf beiden Seiten auf denselben Stand bringen.");
        }
    }

    // ---- The other side ------------------------------------------------------------------------------------------------------------

    internal static byte[] EncodeSnapshotRequest(SnapshotDocument snapshot) => RepositoryJson.ToBytes(snapshot);
    internal static byte[] EncodeListRequest(string? group) => RepositoryJson.ToBytes(new ListRequest(group));
    internal static byte[] EncodeGetRequest(string id) => RepositoryJson.ToBytes(new GetRequest(id));
    internal static byte[] EncodeDeleteRequest(IReadOnlyList<string> ids) => RepositoryJson.ToBytes(new DeleteRequest(ids));
    internal static byte[] EncodeMarkRequest(string id, string? notes, bool? isProtected) => RepositoryJson.ToBytes(new MarkRequest(id, notes, isProtected));
    internal static long DecodePutAnswer(ReadOnlySpan<byte> answer) => FromJson<PutAnswer>(answer).StoredBytes;
    internal static int DecodeDeleteAnswer(ReadOnlySpan<byte> answer) => FromJson<DeleteAnswer>(answer).Count;

    /// <summary><paramref name="payload"/> names the target for the MatBu that opens it (with credentials); it is passed on as it is and never logged.</summary>
    internal static byte[] EncodeOpenRequest(SessionRequest request, string payload) => RepositoryJson.ToBytes(new OpenRequest(request, payload));

    internal static (SessionRequest Request, string Payload) DecodeOpenRequest(ReadOnlySpan<byte> body)
    {
        var (request, payload) = FromJson<OpenRequest>(body);
        return request is null || payload is null ? throw new InvalidDataException("Die Anfrage an das Repository ist unverständlich.") : (request, payload);
    }

    internal static T FromJson<T>(ReadOnlySpan<byte> json)
    {
        try { return RepositoryJson.FromBytes<T>(json); }
        // Without the cause: its text may quote what was sent.
        catch (JsonException) { throw new InvalidDataException("Eine Nachricht zwischen zwei MatBu ist unverständlich."); }
    }

    // ---- Names of blocks -----------------------------------------------------------------------------------------------------------

    public static byte[] EncodeIds(IReadOnlyList<ChunkId> ids, int start, int count)
    {
        var body = new byte[4 + count * ChunkId.Size];
        BinaryPrimitives.WriteUInt32LittleEndian(body, (uint)count);
        for (var index = 0; index < count; index++) ids[start + index].CopyTo(body.AsSpan(4 + index * ChunkId.Size));
        return body;
    }

    public static ChunkId[] DecodeIds(ReadOnlySpan<byte> body, int maximum)
    {
        if (body.Length < 4) throw new InvalidDataException("Eine Liste von Blöcken ist unvollständig.");
        var count = BinaryPrimitives.ReadUInt32LittleEndian(body);
        if (count > maximum || body.Length != 4 + (long)count * ChunkId.Size) throw new InvalidDataException("Eine Liste von Blöcken hat eine falsche Länge.");
        var ids = new ChunkId[count];
        for (var index = 0; index < ids.Length; index++) ids[index] = new ChunkId(body.Slice(4 + index * ChunkId.Size, ChunkId.Size));
        return ids;
    }

    public static byte[] EncodeBits(IReadOnlyList<bool> values)
    {
        var bits = new byte[(values.Count + 7) / 8];
        for (var index = 0; index < values.Count; index++)
            if (values[index]) bits[index / 8] |= (byte)(1 << index % 8);
        return bits;
    }

    public static bool[] DecodeBits(ReadOnlySpan<byte> bits, int count)
    {
        if (bits.Length != (count + 7) / 8) throw new InvalidDataException("Die Antwort des Repositorys hat eine falsche Länge.");
        var values = new bool[count];
        for (var index = 0; index < count; index++) values[index] = (bits[index / 8] & 1 << index % 8) != 0;
        return values;
    }

    // ---- Blocks -------------------------------------------------------------------------------------------------------------------

    public static byte[] EncodeRecords(IReadOnlyList<StoredChunk> chunks) => EncodeRecords(chunks, 0, chunks.Count);

    public static byte[] EncodeRecords(IReadOnlyList<StoredChunk> chunks, int start, int count)
    {
        long length = 0;
        for (var index = start; index < start + count; index++) length += PackFormat.RecordHeaderLength + chunks[index].Data.Length;
        if (length > MaximumBodyLength) throw new RepositoryException("Zu viele Blöcke auf einmal für die Verbindung zwischen zwei MatBu.");
        var body = new byte[length];
        var position = 0;
        for (var index = start; index < start + count; index++)
        {
            PackFormat.WriteRecordHeader(body.AsSpan(position), chunks[index]);
            position += PackFormat.RecordHeaderLength;
            chunks[index].Data.Span.CopyTo(body.AsSpan(position));
            position += chunks[index].Data.Length;
        }
        return body;
    }

    /// <summary>The blocks of a body, which they point into; their content is not checked here.</summary>
    public static List<StoredChunk> DecodeRecords(ReadOnlyMemory<byte> body)
    {
        var chunks = new List<StoredChunk>();
        while (body.Length > 0)
        {
            if (chunks.Count == MaximumRecords) throw new InvalidDataException("Zu viele Blöcke in einer Nachricht.");
            var (id, kind, encoding, rawLength, storedLength) = PackFormat.ReadRecordHeader(body.Span);
            body = body[PackFormat.RecordHeaderLength..];
            if (storedLength > body.Length) throw new InvalidDataException("Ein Block ist unvollständig angekommen.");
            chunks.Add(new StoredChunk(id, kind, encoding, rawLength, body[..storedLength]));
            body = body[storedLength..];
        }
        return chunks;
    }

    // ---- Errors -------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The errors of a repository arrive as what they are; of anything else the other side only learns that it happened, because the text of a foreign
    /// exception is neither German nor meant for people. The details are in the log of this MatBu.
    /// </summary>
    public static byte[] EncodeError(Exception exception, ILogger logger, string operation)
    {
        var error = exception switch
        {
            RepositoryDamagedException damaged => new WireError("damaged", damaged.Message, damaged.Chunks),
            RepositoryOwnershipException => new WireError("ownership", exception.Message),
            RepositoryNotFoundException => new WireError("notFound", exception.Message),
            RepositoryKeyException key => new WireError("key", key.Message, KeyId: key.KeyId),
            RepositoryFullException => new WireError("full", exception.Message),
            RepositoryLimitException => new WireError("limit", exception.Message),
            RepositorySessionLostException => new WireError("sessionLost", exception.Message),
            RepositoryException => new WireError("repository", exception.Message),
            InvalidDataException => new WireError("invalidData", exception.Message),
            OperationCanceledException or ObjectDisposedException => new WireError("sessionLost", "Die Verbindung zum Repository wurde beendet."),
            _ => null
        };
        if (error is null)
        {
            logger.LogError(exception, "Operation {Operation} of a repository session of another MatBu failed", operation);
            error = new WireError("repository", "In dem MatBu, dem das Repository gehört, ist ein Fehler aufgetreten. Einzelheiten stehen dort im Protokoll.");
        }
        return RepositoryJson.ToBytes(error);
    }

    public static Exception DecodeError(ReadOnlySpan<byte> json)
    {
        WireError error;
        try { error = FromJson<WireError>(json); }
        catch (InvalidDataException) { return new RepositoryException("Das andere MatBu hat einen Fehler gemeldet, der sich nicht lesen lässt."); }
        var message = string.IsNullOrEmpty(error.Message) ? "Das andere MatBu hat einen Fehler gemeldet." : error.Message;
        return error.Type switch
        {
            "damaged" => new RepositoryDamagedException(message, error.Chunks),
            "ownership" => new RepositoryOwnershipException(message),
            "notFound" => new RepositoryNotFoundException(message),
            "key" => new RepositoryKeyException(message, error.KeyId ?? ""),
            "full" => new RepositoryFullException(message),
            "limit" => new RepositoryLimitException(message),
            "sessionLost" => new RepositorySessionLostException(message),
            "invalidData" => new InvalidDataException(message),
            _ => new RepositoryException(message)
        };
    }

    // ---- Bodies on a line ---------------------------------------------------------------------------------------------------------

    // Small enough that a slow line shows progress all the time.
    private const int Piece = 16 * 1024;

    /// <summary>Reads a body; <paramref name="moved"/> is called with every piece that arrives. One that is longer than allowed is refused before memory is taken for it.</summary>
    internal static async Task<byte[]> ReceiveAsync(Stream input, long? length, Action moved, CancellationToken cancellationToken)
    {
        if (length > MaximumBodyLength) throw new InvalidDataException("Eine Nachricht zwischen zwei MatBu ist zu groß.");
        if (length is { } known)
        {
            var body = new byte[known];
            for (var position = 0; position < body.Length;)
            {
                var read = await input.ReadAsync(body.AsMemory(position), cancellationToken);
                if (read == 0) throw new EndOfStreamException("Eine Nachricht zwischen zwei MatBu ist unvollständig angekommen.");
                position += read;
                moved();
            }
            return body;
        }

        var collected = new MemoryStream();
        var piece = new byte[4 * Piece];
        while (true)
        {
            var read = await input.ReadAsync(piece, cancellationToken);
            if (read == 0) return collected.ToArray();
            if (collected.Length + read > MaximumBodyLength) throw new InvalidDataException("Eine Nachricht zwischen zwei MatBu ist zu groß.");
            collected.Write(piece, 0, read);
            moved();
        }
    }

    internal static async Task SendAsync(Stream output, ReadOnlyMemory<byte> body, Action moved, CancellationToken cancellationToken)
    {
        while (body.Length > 0)
        {
            var length = Math.Min(Piece, body.Length);
            await output.WriteAsync(body[..length], cancellationToken);
            body = body[length..];
            moved();
        }
    }
}

/// <summary>Ends something in which nothing has moved for a while. The total time has no limit: a slow line takes as long as it takes.</summary>
internal sealed class StallGuard : IDisposable
{
    private readonly CancellationTokenSource _source;
    private readonly TimeSpan _limit;

    public StallGuard(TimeSpan limit, params CancellationToken[] cancellationTokens)
    {
        _limit = limit;
        _source = CancellationTokenSource.CreateLinkedTokenSource(cancellationTokens);
        _source.CancelAfter(limit);
    }

    public CancellationToken Token => _source.Token;

    public void Moved()
    {
        // The rest of a body may still be on its way when nobody waits for it any more.
        try { _source.CancelAfter(_limit); } catch (ObjectDisposedException) { }
    }

    public void Dispose() => _source.Dispose();
}

/// <summary>How long and how much between two MatBu. The defaults are those of the running program; tests make them short.</summary>
public sealed record RepositoryConnectionOptions
{
    /// <summary>An operation that takes longer is answered with "still working" (HTTP 202), so that no proxy in between gives up.</summary>
    public TimeSpan AnswerWithin { get; init; } = TimeSpan.FromSeconds(20);
    /// <summary>How long the Primary holds a poll of a Secondary when there is nothing to do.</summary>
    public TimeSpan PollWait { get; init; } = TimeSpan.FromSeconds(25);
    /// <summary>
    /// A request in which no byte moves for so long is given up and repeated. The longest silence of a healthy one: the last bytes have left the system but not a
    /// slow line yet, and then the other side takes its time to answer (<see cref="AnswerWithin"/>, <see cref="PollWait"/>).
    /// </summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(45);
    /// <summary>How long a request is repeated while the other side cannot be reached.</summary>
    public TimeSpan Patience { get; init; } = TimeSpan.FromMinutes(30);
    public TimeSpan FirstRetryDelay { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan LongestRetryDelay { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>A session nobody used for so long is closed.</summary>
    public TimeSpan SessionIdle { get; init; } = TimeSpan.FromMinutes(30);
    public TimeSpan AnswerLifetime { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan LargeAnswerLifetime { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>How often a Secondary reports a call it is still working on.</summary>
    public TimeSpan AliveInterval { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>A call without an answer or a sign of life for so long is handed out again.</summary>
    public TimeSpan CallSilence { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>How often a call is handed out again before its session counts as lost.</summary>
    public int Redeliveries { get; init; } = 3;
    /// <summary>A Secondary that started anew has lost its sessions; so long after the last sign of the earlier one they are given up.</summary>
    public TimeSpan ReplacedAfter { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>How long the opening of a session waits for a Secondary that is not connected.</summary>
    public TimeSpan OpenPatience { get; init; } = TimeSpan.FromMinutes(2);
    /// <summary>How long a put should take: long enough that the pauses between them do not matter, short enough that a broken one costs little.</summary>
    public TimeSpan PutTime { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>What all sessions over one line share, so that their puts together do not become too much for it.</summary>
    internal LineLoad? Puts { get; init; }
    /// <summary>A Primary that does not know these requests yet is asked again after this time.</summary>
    public TimeSpan UnsupportedPause { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>How long closing a session may take; it closes by itself later (<see cref="SessionIdle"/>).</summary>
    public TimeSpan CloseWithin { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>So many calls a Secondary fetches at the same time while it has a session.</summary>
    public int Pollers { get; init; } = 6;
    /// <summary>Memory for requests on their way to a Secondary and, apart from them, for answers on their way back; together 48 MiB.</summary>
    public long RelayRequestBytes { get; init; } = MemoryShare.Of(32L * 1024 * 1024);
    public long RelayAnswerBytes { get; init; } = MemoryShare.Of(16L * 1024 * 1024);
    /// <summary>Memory for requests to repositories of the Primary itself.</summary>
    public long RequestBytes { get; init; } = MemoryShare.Of(48L * 1024 * 1024);
    /// <summary>Memory for answers that were not fetched yet.</summary>
    public long AnswerBytes { get; init; } = MemoryShare.Of(48L * 1024 * 1024);
}

/// <summary>Buffers are smaller where there is little memory: in a container with a limit, or on a small NAS.</summary>
internal static class MemoryShare
{
    public const long Least = 16L * 1024 * 1024;

    /// <summary>What the runtime takes at most; MatBu.csproj says how much of a container that is.</summary>
    public static long Available => GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
    /// <summary>
    /// Beside a collection in the background the heap grows on, and in a small container over its limit. Where there is more memory MatBu does not stand still for it: that
    /// would cost up to a quarter of the speed.
    /// </summary>
    public static GCLatencyMode CollectionFor(long available) => IsScarce(available) ? GCLatencyMode.Batch : GCLatencyMode.Interactive;
    public static long Of(long bytes) => Math.Min(bytes, Math.Max(Least, Available / 8));
    /// <summary>Too little for three jobs at once with two whole packs each and everything beside them.</summary>
    public static bool IsScarce(long available) => available < 512L * 1024 * 1024;
    /// <summary>What to tell about an error; the runtime has only its own words for a lack of memory.</summary>
    public static string Explain(Exception exception) =>
        exception is OutOfMemoryException ? "Der Arbeitsspeicher hat nicht gereicht. Gib dem Container mehr oder lass weniger Jobs gleichzeitig laufen." : exception.Message;
}
