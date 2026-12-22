using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;

namespace MatBu.Services;

/// <summary>
/// The volumes of the Docker engine on this computer, reached through small containers that have the volume mounted. Such a container lives exactly as long as MatBu
/// is connected to it: its only program reads from the connection and ends with it, so nothing is left behind when MatBu crashes. Its output is not written to a log
/// of Docker - that would be the content of the volume.
/// </summary>
public sealed class DockerVolumes(ILogger<DockerVolumes> logger)
{
    private const string Api = "/v1.41";
    private const string Image = "busybox";

    public async Task<bool> ExistsAsync(string volume, CancellationToken cancellationToken)
    {
        using var client = ArchiveService.CreateDockerClient();
        using var answer = await client.GetAsync($"{Api}/volumes/{Uri.EscapeDataString(volume)}", cancellationToken);
        if (answer.StatusCode == HttpStatusCode.NotFound) return false;
        await EnsureSuccessAsync(answer, cancellationToken);
        return true;
    }

    /// <summary>
    /// Whether the engine unpacks symbolic links that lead out of the volume. Before 29.7 it stops at the first one, and everything behind it in the archive is missing.
    /// </summary>
    public async Task<bool> TakesLinksOutAsync(CancellationToken cancellationToken)
    {
        using var client = ArchiveService.CreateDockerClient();
        using var answer = await client.GetAsync($"{Api}/version", cancellationToken);
        await EnsureSuccessAsync(answer, cancellationToken);
        var version = (await answer.Content.ReadFromJsonAsync<EngineVersion>(cancellationToken))?.Version ?? "";
        return Version.TryParse(version.Split('-', '+')[0], out var number) && number >= new Version(29, 7);
    }

    /// <summary>A shell in a container with the volume (read only) below /source; it runs one command after the other.</summary>
    internal async Task<VolumeShell> OpenShellAsync(string volume, CancellationToken cancellationToken)
    {
        var client = ArchiveService.CreateDockerClient();
        string? container = null;
        try
        {
            var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            var separator = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            container = await CreateContainerAsync(client, volume, "/source", isReadOnly: true, ["sh", "-c", VolumeShell.Script, "sh", token, separator], cancellationToken);
            // Attached before it starts, or the program would find its input closed.
            var request = new HttpRequestMessage(HttpMethod.Post, $"{Api}/containers/{container}/attach?stream=1&stdin=1&stdout=1&stderr=1");
            request.Headers.Connection.Add("Upgrade");
            request.Headers.Upgrade.Add(new ProductHeaderValue("tcp"));
            var answer = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (answer.StatusCode != HttpStatusCode.SwitchingProtocols)
            {
                await EnsureSuccessAsync(answer, cancellationToken);
                throw new IOException("Docker hat keine Verbindung zum Hilfscontainer geöffnet.");
            }
            var connection = await answer.Content.ReadAsStreamAsync(cancellationToken);
            using (var started = await client.PostAsync($"{Api}/containers/{container}/start", null, cancellationToken)) await EnsureSuccessAsync(started, cancellationToken);
            var id = container;
            return new VolumeShell(connection, token, separator, async () =>
            {
                await connection.DisposeAsync();
                await RemoveContainerAsync(client, id);
                client.Dispose();
            });
        }
        catch
        {
            if (container is not null) await RemoveContainerAsync(client, container);
            client.Dispose();
            throw;
        }
    }

    /// <summary>Unpacks the tar stream that <paramref name="write"/> produces into the volume, without a copy of it on this computer.</summary>
    public async Task<T> WriteAsync<T>(string volume, Func<Stream, CancellationToken, Task<T>> write, CancellationToken cancellationToken)
    {
        if (!await ExistsAsync(volume, cancellationToken)) throw new IOException($"Das Docker-Volume „{volume}“ gibt es nicht.");
        using var client = ArchiveService.CreateDockerClient();
        client.Timeout = Timeout.InfiniteTimeSpan;
        // It never has to run: Docker mounts the volume for the time of the unpacking.
        var container = await CreateContainerAsync(client, volume, "/target", isReadOnly: false, ["true"], cancellationToken);
        try
        {
            using var content = new WrittenContent<T>(write);
            using var request = new HttpRequestMessage(HttpMethod.Put, $"{Api}/containers/{container}/archive?path=/target&noOverwriteDirNonDir=true") { Content = content };
            using var answer = await client.SendAsync(request, cancellationToken);
            await EnsureSuccessAsync(answer, cancellationToken);
            return await content.Result;
        }
        finally { await RemoveContainerAsync(client, container); }
    }

    private async Task<string> CreateContainerAsync(HttpClient client, string volume, string folder, bool isReadOnly, string[] command, CancellationToken cancellationToken)
    {
        var description = new
        {
            Image = Image + ":latest",
            Cmd = command,
            OpenStdin = true,
            StdinOnce = true,
            AttachStdin = true,
            AttachStdout = true,
            AttachStderr = true,
            Labels = new Dictionary<string, string> { ["matbu.helper"] = "volume" },
            NetworkDisabled = true,
            HostConfig = new
            {
                AutoRemove = true,
                NetworkMode = "none",
                LogConfig = new { Type = "none" },
                Mounts = new[] { new { Type = "volume", Source = volume, Target = folder, ReadOnly = isReadOnly } }
            }
        };
        for (var isRepeat = false; ; isRepeat = true)
        {
            using var answer = await client.PostAsJsonAsync($"{Api}/containers/create", description, cancellationToken);
            if (answer.StatusCode == HttpStatusCode.NotFound && !isRepeat)
            {
                await PullImageAsync(client, cancellationToken);
                continue;
            }
            await EnsureSuccessAsync(answer, cancellationToken);
            return (await answer.Content.ReadFromJsonAsync<CreatedContainer>(cancellationToken))?.Id is { Length: > 0 } id ? id : throw new IOException("Docker lieferte keine Container-ID.");
        }
    }

    private async Task PullImageAsync(HttpClient client, CancellationToken cancellationToken)
    {
        logger.LogInformation("Docker does not have the image {Image} yet; it is pulled", Image);
        using var answer = await client.PostAsync($"{Api}/images/create?fromImage={Image}&tag=latest", null, cancellationToken);
        if (answer.IsSuccessStatusCode)
        {
            // Ends when the image is there; whether it worked shows when the container is created.
            await answer.Content.CopyToAsync(Stream.Null, cancellationToken);
            return;
        }
        throw new IOException($"Docker hat das Hilfs-Image {Image}:latest nicht und konnte es nicht laden (HTTP {(int)answer.StatusCode}).");
    }

    private async Task RemoveContainerAsync(HttpClient client, string id)
    {
        // It may have removed itself already.
        try { using var answer = await client.DeleteAsync($"{Api}/containers/{id}?force=true", CancellationToken.None); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException) { logger.LogDebug(ex, "Helper container {Container} could not be removed", id); }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage answer, CancellationToken cancellationToken)
    {
        if (answer.IsSuccessStatusCode) return;
        string message;
        try { message = (await answer.Content.ReadFromJsonAsync<DockerError>(cancellationToken))?.Message ?? ""; }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or NotSupportedException or HttpRequestException) { message = ""; }
        throw new IOException($"Docker meldet: {(message.Length > 0 ? message : $"HTTP {(int)answer.StatusCode}")}");
    }

    private sealed record CreatedContainer(string Id);
    private sealed record EngineVersion(string Version);
    private sealed record DockerError(string Message);

    /// <summary>The body of a request that is written while it is sent.</summary>
    private sealed class WrittenContent<T> : HttpContent
    {
        private readonly Func<Stream, CancellationToken, Task<T>> _write;
        private readonly TaskCompletionSource<T> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public WrittenContent(Func<Stream, CancellationToken, Task<T>> write)
        {
            _write = write;
            Headers.ContentType = new MediaTypeHeaderValue("application/x-tar");
        }

        public Task<T> Result => _result.Task;
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) => _result.TrySetResult(await _write(stream, cancellationToken));

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}

/// <summary>What a command in a <see cref="VolumeShell"/> ended with: its exit code, the state of the entry (see the script) and its error message.</summary>
internal readonly record struct VolumeAnswer(int Code, string State, string Error)
{
    public bool IsNotFound => Error.Contains("No such file", StringComparison.Ordinal) || Error.Contains("Not a directory", StringComparison.Ordinal);
}

/// <summary>
/// One command after the other over the connection to a container. Paths travel in octal, so every name is possible; the end of an answer is a random word that
/// cannot occur in it, so the length of a file does not have to be known in advance - it may be growing.
/// </summary>
internal sealed class VolumeShell(Stream connection, string token, string separator, Func<Task> close) : IAsyncDisposable
{
    /// <summary>L = list a folder, S = state of an entry, K = target of a link, R = content of a file and its state afterwards.</summary>
    internal const string Script = """
        T=$1; S=$2; E=/tmp/error; A='%f %s %d %i %h %u %g %t %T|%y|%z'
        while IFS= read -r c; do
          k=${c%% *}; p=$(printf '%bx' "${c#* }"); p=/source${p%x}; n=; : >$E
          case $k in
            L) find "$p" -mindepth 1 -maxdepth 1 -exec stat -c "$S$A|%n" {} + 2>$E; r=$?
               # What disappeared while the folder was listed is not missing in the list, unless it is the folder itself.
               if [ $r != 0 ] && [ -s $E ] && [ -d "$p" ] && ! grep -qv ': No such file or directory$' $E && ! grep -Fxq "find: $p: No such file or directory" $E; then r=0; fi ;;
            S) n=$(stat -c "$A" "$p" 2>$E); r=$? ;;
            K) readlink -n "$p" 2>$E; r=$? ;;
            R) if [ -f "$p" ] && [ ! -L "$p" ]; then cat "$p" 2>$E; r=$?; else echo "No such file" >$E; r=1; fi
               n=$(stat -c "$A" "$p" 2>/dev/null) ;;
          esac
          printf '%s%s#%s#%s\n' "$T" "$r" "$n" "$(tr '\n' ' ' <$E | head -c 500)"
        done
        """;

    private readonly byte[] _token = Encoding.ASCII.GetBytes(token);
    private byte[] _buffer = new byte[256 * 1024];
    private int _start, _end;
    private int _frame;
    private VolumeAnswer? _answer = default(VolumeAnswer);

    public string Separator => separator;
    /// <summary>The last answer was read to its end, so the next command may follow.</summary>
    public bool IsReady => _answer is not null;
    public VolumeAnswer Answer => _answer ?? throw new InvalidOperationException("The answer has not been read to its end.");

    public async Task AskAsync(char command, string path, CancellationToken cancellationToken)
    {
        if (!IsReady) throw new InvalidOperationException("The answer before has not been read to its end.");
        _answer = null;
        var line = new StringBuilder().Append(command).Append(' ');
        if (path.Length > 0) foreach (var value in Encoding.UTF8.GetBytes("/" + path)) line.Append('\\').Append('0').Append(Convert.ToString(value, 8).PadLeft(3, '0'));
        await connection.WriteAsync(Encoding.ASCII.GetBytes(line.Append('\n').ToString()), cancellationToken);
        await connection.FlushAsync(cancellationToken);
    }

    /// <summary>The next piece of the answer, valid until the next call; empty when the answer is through.</summary>
    public async ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken)
    {
        while (_answer is null)
        {
            var found = _buffer.AsSpan(_start, _end - _start).IndexOf(_token);
            // Without the word: everything that cannot be the beginning of it.
            var sure = found >= 0 ? found : _end - _start - _token.Length + 1;
            if (sure > 0)
            {
                var piece = _buffer.AsMemory(_start, sure);
                _start += sure;
                return piece;
            }
            if (found == 0 && TakeEnd() is { } answer)
            {
                _answer = answer;
                break;
            }
            await FillAsync(cancellationToken);
        }
        return default;
    }

    /// <summary>A whole answer that is not the content of a file.</summary>
    public async Task<byte[]> ReadAllAsync(CancellationToken cancellationToken)
    {
        using var all = new MemoryStream();
        while (await ReadAsync(cancellationToken) is { Length: > 0 } piece) all.Write(piece.Span);
        return all.ToArray();
    }

    private VolumeAnswer? TakeEnd()
    {
        var line = _buffer.AsSpan(_start + _token.Length, _end - _start - _token.Length);
        var length = line.IndexOf((byte)'\n');
        if (length < 0) return null;
        var parts = Encoding.UTF8.GetString(line[..length]).Split('#', 3);
        _start += _token.Length + length + 1;
        return new VolumeAnswer(int.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture), parts[1], parts[2].Trim());
    }

    // Docker sends output and errors in one stream, each piece with its kind and length before it.
    private async Task FillAsync(CancellationToken cancellationToken)
    {
        if (_start > 0)
        {
            _buffer.AsSpan(_start, _end - _start).CopyTo(_buffer);
            (_start, _end) = (0, _end - _start);
        }
        var header = new byte[8];
        while (_frame == 0)
        {
            await ReadExactlyAsync(header, cancellationToken);
            var length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4));
            if (header[0] == 1) _frame = length;
            else if (length > 0) await ReadExactlyAsync(new byte[length], cancellationToken);
        }
        var count = await connection.ReadAsync(_buffer.AsMemory(_end, Math.Min(_frame, _buffer.Length - _end)), cancellationToken);
        if (count == 0) throw Broken();
        _frame -= count;
        _end += count;
    }

    private async Task ReadExactlyAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (await connection.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken) < buffer.Length) throw Broken();
    }

    private static IOException Broken() => new("Die Verbindung zum Hilfscontainer ist abgebrochen.");

    public ValueTask DisposeAsync() => new(close());
}
