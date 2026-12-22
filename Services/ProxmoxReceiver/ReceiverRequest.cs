using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http.Features;

namespace MatBu.Services.ProxmoxReceiver;

/// <summary>An answer other than "ok" whose text is meant for the person at the Proxmox host (German).</summary>
internal sealed class ReceiverException(string message, Exception? inner = null, int status = StatusCodes.Status400BadRequest) : Exception(message, inner)
{
    public int Status { get; } = status;
}

/// <summary>
/// A request of a Proxmox client. Its parameters come in three ways, depending on the client: in the address, as a form (Perl) or as JSON (Rust);
/// answers are JSON with everything under "data", errors are plain text.
/// </summary>
internal sealed partial class ReceiverRequest(HttpContext context)
{
    private const int MaximumParameters = 512 * 1024;
    private readonly Dictionary<string, string> _values = context.Request.Query.ToDictionary(pair => pair.Key, pair => pair.Value.ToString());
    private JsonElement _json;

    [GeneratedRegex("^[A-Za-z0-9_][A-Za-z0-9._-]{0,126}$")] private static partial Regex IdPattern();
    [GeneratedRegex("^[A-Za-z0-9_][A-Za-z0-9._-]{0,250}\\.(fidx|didx|blob)$")] private static partial Regex ArchivePattern();

    public HttpContext Context => context;
    public CancellationToken Aborted => context.RequestAborted;
    /// <summary>The connection ended while the body was read. <see cref="Aborted"/> says so too, but often a moment later.</summary>
    public bool IsCutOff { get; private set; }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        try { return await context.Request.Body.ReadAsync(buffer, cancellationToken); }
        catch (Exception ex) when (ex is IOException and not Microsoft.AspNetCore.Http.BadHttpRequestException or ConnectionAbortedException)
        {
            IsCutOff = true;
            throw;
        }
    }

    /// <summary>Reads the parameters in the body. Not for requests whose body is a block.</summary>
    public async Task ReadBodyParametersAsync()
    {
        var type = context.Request.ContentType ?? "";
        if (type.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
        {
            // Read here and not by the form feature, whose limits are made for browsers.
            foreach (var (name, value) in Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(Encoding.UTF8.GetString(await ReadBodyAsync(MaximumParameters)))) _values[name] = value.ToString();
        }
        else if (type.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
        {
            var body = await ReadBodyAsync(MaximumParameters);
            if (body.Length == 0) return;
            try { _json = JsonSerializer.Deserialize<JsonElement>(body); }
            catch (JsonException ex) { throw new ReceiverException("Die Anfrage enthält kein gültiges JSON.", ex); }
            if (_json.ValueKind != JsonValueKind.Object) return;
            foreach (var property in _json.EnumerateObject())
                _values[property.Name] = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString()! : property.Value.GetRawText();
        }
    }

    public async Task<byte[]> ReadBodyAsync(int maximumLength)
    {
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        for (int read; (read = await ReadAsync(buffer, Aborted)) > 0;)
        {
            if (output.Length + read > maximumLength) throw new ReceiverException("Die Anfrage ist zu groß.", status: StatusCodes.Status413PayloadTooLarge);
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    // ---- Parameters ---------------------------------------------------------------------------------------------------------------

    public string? Text(string name) => _values.TryGetValue(name, out var value) && value.Length > 0 ? value : null;
    public string Required(string name) => Text(name) ?? throw new ReceiverException($"Der Parameter '{name}' fehlt.");

    public long? Number(string name) => Text(name) is not { } text ? null
        : long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value
        : throw new ReceiverException($"Der Parameter '{name}' ist keine gültige Zahl.");
    public long RequiredNumber(string name) => Number(name) ?? throw new ReceiverException($"Der Parameter '{name}' fehlt.");

    public bool? Flag(string name) => Text(name)?.ToLowerInvariant() switch
    {
        null => null,
        "1" or "true" or "yes" or "on" => true,
        "0" or "false" or "no" or "off" => false,
        _ => throw new ReceiverException($"Der Parameter '{name}' muss 0 oder 1 sein.")
    };

    public JsonElement[] List(string name) =>
        _json.ValueKind == JsonValueKind.Object && _json.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? [.. list.EnumerateArray()] : throw new ReceiverException($"Die Liste '{name}' fehlt.");

    public string ArchiveName(string parameter)
    {
        var name = Required(parameter);
        return ArchivePattern().IsMatch(name) ? name : throw new ReceiverException($"'{name}' ist kein gültiger Name eines Archivs.");
    }

    /// <summary>"vm/100" and the like.</summary>
    public (string Type, string Id) Guest()
    {
        var type = Required("backup-type");
        var id = Required("backup-id");
        if (type is not ("vm" or "ct" or "host")) throw new ReceiverException($"'{type}' ist keine bekannte Art einer Sicherung.");
        if (!IdPattern().IsMatch(id)) throw new ReceiverException($"'{id}' ist keine gültige Kennung einer Sicherung.");
        return (type, id);
    }

    public (string Type, string Id, long Time) Snapshot()
    {
        var (type, id) = Guest();
        return (type, id, RequiredNumber("backup-time"));
    }

    public void RefuseNamespace()
    {
        if (Text("ns") is not null) throw new ReceiverException("Namespaces gibt es in MatBu nicht. Bitte das Feld im Storage leer lassen und je Cluster einen eigenen Datastore anlegen.");
    }

    public void RefuseEncryption()
    {
        if (Text("crypt-mode") == "encrypt") throw new ReceiverException(ProxmoxBlob.EncryptedMessage);
    }

    // ---- Answers ------------------------------------------------------------------------------------------------------------------

    public Task AnswerAsync(JsonNode? data) => WriteAsync(StatusCodes.Status200OK, "application/json", new JsonObject { ["data"] = data }.ToJsonString());

    public Task RefuseAsync(int status, string message)
    {
        // The Perl client of Proxmox shows only the first line of an answer, never its body.
        if (context.Request.Protocol == HttpProtocol.Http11 && context.Features.Get<IHttpResponseFeature>() is { } response) response.ReasonPhrase = ToAscii(message);
        return WriteAsync(status, "text/plain; charset=utf-8", message);
    }

    private async Task WriteAsync(int status, string contentType, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        context.Response.StatusCode = status;
        context.Response.ContentType = contentType;
        context.Response.ContentLength = bytes.Length;
        await context.Response.Body.WriteAsync(bytes, Aborted);
    }

    internal static string ToAscii(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var letter in text)
        {
            var written = letter switch
            {
                'ä' => "ae", 'ö' => "oe", 'ü' => "ue", 'Ä' => "Ae", 'Ö' => "Oe", 'Ü' => "Ue", 'ß' => "ss", '„' or '“' or '”' => "'", '–' => "-",
                >= ' ' and < '\x7f' => letter.ToString(),
                _ => " "
            };
            if (result.Length + written.Length > 250) break;
            result.Append(written);
        }
        return result.ToString().Trim();
    }
}
