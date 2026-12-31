using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using MatBu.Models;
using MatBu.Services.ProxmoxReceiver;

namespace MatBu.Services;

/// <summary>How MatBu reaches the API of a Proxmox. It is kept as one address; the form asks for its parts.</summary>
/// <param name="Node">Only the guests of this node; empty = the whole cluster.</param>
/// <param name="Storage">Only for dump files: where vzdump writes, and with <paramref name="ExportPath"/> where MatBu finds them.</param>
public sealed record ProxmoxLocation(Uri Endpoint, string Node, string Storage, string ExportPath, bool VerifyTls)
{
    public const int DefaultPort = 8006;

    /// <summary>The address as it is kept, from what a person enters: "pve.lan" is enough.</summary>
    public static string Compose(string? address, string? node, string? storage, string? path, bool verifyTls) =>
        AddressText.Compose(address, DefaultPort, ("node", node), ("storage", storage), ("path", path), ("verifyTls", verifyTls ? null : "false"));

    public bool Includes(ProxmoxGuest guest) => Node.Length == 0 || guest.Node.Equals(Node, StringComparison.OrdinalIgnoreCase);

    public static ProxmoxLocation Parse(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new FormatException("Die Adresse ist ungültig. Beispiel: pve.lan oder https://pve.lan:8006");
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .ToDictionary(part => Uri.UnescapeDataString(part[0]), part => part.Length > 1 ? Uri.UnescapeDataString(part[1]) : "", StringComparer.OrdinalIgnoreCase);
        query.TryGetValue("node", out var node);
        query.TryGetValue("storage", out var storage);
        query.TryGetValue("path", out var path);
        query.TryGetValue("verifyTls", out var verifyTlsText);
        var hasStorage = !string.IsNullOrWhiteSpace(storage);
        var hasPath = !string.IsNullOrWhiteSpace(path);
        var isAbsolutePath = hasPath && (path!.StartsWith('/') || Path.IsPathFullyQualified(path!));
        if (hasStorage != hasPath || hasPath && !isAbsolutePath)
            throw new FormatException("Für Dump-Dateien braucht es den Storage in Proxmox und einen absoluten Pfad, unter dem MatBu ihn sieht.");
        var endpoint = new Uri(uri.GetLeftPart(UriPartial.Authority).TrimEnd('/') + "/");
        return new ProxmoxLocation(endpoint, node?.Trim() ?? "", storage?.Trim() ?? "", path?.Trim() ?? "", !bool.TryParse(verifyTlsText, out var verifyTls) || verifyTls);
    }
}

public sealed record ProxmoxGuest(string Type, int Id, string Name, string Node, string Status)
{
    public string SelectionPath => $"{Type}/{Id}";
}

public sealed record ProxmoxNativeGuestBackup(string GuestType, int GuestId, string GuestName, DateTimeOffset StartedDate, DateTimeOffset CompletedDate);

public sealed partial class ProxmoxService(ILogger<ProxmoxService> logger)
{
    /// <summary>How often the state of a running vzdump is asked for (a test does not wait that long).</summary>
    public TimeSpan TaskPollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>How long the API may be away while a vzdump runs: a restart of pveproxy or a broken line does not end the dump itself.</summary>
    public TimeSpan StatusPatience { get; set; } = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan StatusTimeout = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(15);

    [GeneratedRegex(@"\.(vma|tar)(\.(zst|gz|lzo|bz2|xz))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DumpFile();

    [GeneratedRegex(@"^WARNINGS: (\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WarningsExit();

    public async Task<GatewayObjectTestResult> TestAsync(string location, string? tokenId, string? tokenSecret, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var settings = ProxmoxLocation.Parse(location);
            if (!string.IsNullOrWhiteSpace(settings.ExportPath) && !Directory.Exists(settings.ExportPath))
                throw new DirectoryNotFoundException($"Proxmox dump path is not mounted on this MatBu instance: {settings.ExportPath}");
            using var client = CreateClient(settings, tokenId, tokenSecret);
            using var version = await GetDataAsync(client, "api2/json/version", cancellationToken);
            var guests = await ListGuestsAsync(client, cancellationToken);
            return new GatewayObjectTestResult(true, $"Proxmox API erreichbar · {guests.Count} VM/CT gefunden{(settings.Node.Length > 0 ? $" · Node {settings.Node}" : "")}.", stopwatch.ElapsedMilliseconds);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or FormatException or UnauthorizedAccessException or IOException)
        {
            return new GatewayObjectTestResult(false, $"Proxmox-Verbindung fehlgeschlagen: {exception.Message}", stopwatch.ElapsedMilliseconds);
        }
    }

    public async Task<SourceBrowseResult> BrowseGuestsAsync(string location, string? path, string? tokenId, string? tokenSecret, CancellationToken cancellationToken)
    {
        var normalized = SourceSelection.Normalize(string.IsNullOrWhiteSpace(path) ? [] : [path]).FirstOrDefault() ?? "";
        if (!string.IsNullOrEmpty(normalized)) return new SourceBrowseResult(normalized, []);
        var settings = ProxmoxLocation.Parse(location);
        using var client = CreateClient(settings, tokenId, tokenSecret);
        var guests = await ListGuestsAsync(client, cancellationToken);
        return new SourceBrowseResult("", guests.Where(settings.Includes).Select(guest =>
            new SourceBrowseEntry($"{guest.Id} · {guest.Name} · {guest.Type.ToUpperInvariant()} · {guest.Status}", guest.SelectionPath, false)).ToList());
    }

    public async Task<IReadOnlyList<string>> CreateBackupFilesAsync(string location, string? tokenId, string? tokenSecret, IReadOnlyList<string> selectedGuests, CancellationToken cancellationToken)
    {
        var settings = ProxmoxLocation.Parse(location);
        if (string.IsNullOrWhiteSpace(settings.Storage) || string.IsNullOrWhiteSpace(settings.ExportPath))
            throw new InvalidOperationException("Für ein Proxmox-Dateibackup müssen storage und der gemountete path konfiguriert sein.");
        if (!Directory.Exists(settings.ExportPath))
            throw new DirectoryNotFoundException($"Der Proxmox-Dump-Pfad ist auf dieser MatBu-Instanz nicht gemountet: {settings.ExportPath}");
        using var client = CreateClient(settings, tokenId, tokenSecret);
        var available = await ListGuestsAsync(client, cancellationToken);
        var selected = selectedGuests.Count == 0
            ? available.Where(settings.Includes).ToList()
            : available.Where(guest => selectedGuests.Contains(guest.SelectionPath, StringComparer.OrdinalIgnoreCase)).ToList();
        if (selected.Count == 0) throw new InvalidOperationException("Keine passende Proxmox-VM oder kein Container wurde ausgewählt.");

        var files = new List<string>();
        try
        {
            foreach (var guest in selected) files.Add(await DumpGuestAsync(client, settings, guest, cancellationToken));
            return files;
        }
        catch
        {
            // Nobody gets to know these files any more, and each is as large as its guest.
            CleanupBackupFiles(files);
            throw;
        }
    }

    private async Task<string> DumpGuestAsync(HttpClient client, ProxmoxLocation settings, ProxmoxGuest guest, CancellationToken cancellationToken)
    {
        if (!settings.Includes(guest))
            throw new InvalidOperationException($"Guest {guest.Id} läuft auf Node '{guest.Node}', das Object ist aber für '{settings.Node}' konfiguriert.");
        var started = DateTimeOffset.UtcNow.AddMinutes(-1);
        using var response = await client.PostAsync($"api2/json/nodes/{Uri.EscapeDataString(guest.Node)}/vzdump", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["vmid"] = guest.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), ["storage"] = settings.Storage, ["mode"] = "snapshot", ["compress"] = "0"
        }), cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        var upid = document.RootElement.GetProperty("data").GetString() ?? throw new InvalidDataException("Proxmox lieferte keine Task-ID.");
        await WaitForTaskAsync(client, guest.Node, upid, guest.SelectionPath, null, cancellationToken);
        var prefix = $"vzdump-{guest.Type}-{guest.Id}-";
        // vzdump writes a log, and for some storages notes, next to the archive; they are the newer files.
        var file = Directory.EnumerateFiles(settings.ExportPath, prefix + "*", SearchOption.TopDirectoryOnly)
            .Where(path => DumpFile().IsMatch(path))
            .Select(path => new FileInfo(path)).Where(info => info.LastWriteTimeUtc >= started.UtcDateTime)
            .OrderByDescending(info => info.LastWriteTimeUtc).FirstOrDefault()
            ?? throw new FileNotFoundException($"Proxmox meldete Erfolg, aber im gemounteten Dump-Pfad fehlt das Archiv {prefix}*.vma oder *.tar.");
        logger.LogInformation("Proxmox vzdump completed for {Type}/{GuestId}: {File}", guest.Type, guest.Id, file.Name);
        return file.FullName;
    }

    public async Task<IReadOnlyList<ProxmoxNativeGuestBackup>> CreateNativePbsBackupsAsync(
        string location,
        string? tokenId,
        string? tokenSecret,
        IReadOnlyList<string> selectedGuests,
        string pveStorage,
        Func<CancellationToken, Task>? heartbeat,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(pveStorage)) throw new ArgumentException("Die PVE-Storage-ID für PBS fehlt.", nameof(pveStorage));
        var settings = ProxmoxLocation.Parse(location);
        using var client = CreateClient(settings, tokenId, tokenSecret);
        var available = await ListGuestsAsync(client, cancellationToken);
        var selected = selectedGuests.Count == 0
            ? available.Where(settings.Includes).ToList()
            : available.Where(guest => selectedGuests.Contains(guest.SelectionPath, StringComparer.OrdinalIgnoreCase)).ToList();
        if (selected.Count == 0) throw new InvalidOperationException("Keine passende Proxmox-VM oder kein Container wurde ausgewählt.");

        var results = new List<ProxmoxNativeGuestBackup>();
        foreach (var guest in selected)
        {
            if (!settings.Includes(guest))
                throw new InvalidOperationException($"Guest {guest.Id} läuft auf Node '{guest.Node}', erwartet wird '{settings.Node}'.");
            var started = DateTimeOffset.UtcNow;
            await BackUpToStorageAsync(client, guest.Node, guest, pveStorage.Trim(), heartbeat, cancellationToken);
            results.Add(new ProxmoxNativeGuestBackup(guest.Type, guest.Id, guest.Name, started, DateTimeOffset.UtcNow));
        }
        return results;
    }

    private async Task BackUpToStorageAsync(HttpClient client, string node, ProxmoxGuest guest, string storage, Func<CancellationToken, Task>? heartbeat, CancellationToken cancellationToken)
    {
        using var response = await client.PostAsync($"api2/json/nodes/{Uri.EscapeDataString(node)}/vzdump", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["vmid"] = guest.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["storage"] = storage,
            ["mode"] = "snapshot"
        }), cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        var upid = document.RootElement.GetProperty("data").GetString() ?? throw new InvalidDataException("Proxmox lieferte keine Task-ID.");
        await WaitForTaskAsync(client, node, upid, guest.SelectionPath, heartbeat, cancellationToken);
    }

    /// <summary>
    /// Has Proxmox back up guests, one after the other, to the storage behind which a receiver of MatBu listens. One guest that fails does not keep the others from
    /// being saved. In a cluster each guest is backed up where it runs at the moment.
    /// </summary>
    public async Task<ProxmoxTriggerResult> BackUpToReceiverAsync(ProxmoxTriggerRequest request, Func<string, CancellationToken, Task>? heartbeat, CancellationToken cancellationToken)
    {
        var settings = ProxmoxLocation.Parse(request.Location);
        using var client = CreateClient(settings, request.TokenId, request.TokenSecret);
        var (storage, datastore) = await FindReceiverStorageAsync(client, request.Datastores, cancellationToken);
        var available = await ListGuestsAsync(client, cancellationToken);
        var selected = request.SelectedGuests.Count == 0
            ? available.Where(settings.Includes).ToList()
            : available.Where(guest => request.SelectedGuests.Contains(guest.SelectionPath, StringComparer.OrdinalIgnoreCase)).ToList();
        // A guest that was deleted in Proxmox must not go unnoticed: its backups end here.
        var missing = request.SelectedGuests.Where(path => available.All(guest => !guest.SelectionPath.Equals(path, StringComparison.OrdinalIgnoreCase))).ToList();
        if (selected.Count == 0 && missing.Count == 0) throw new InvalidOperationException($"{(settings.Node.Length > 0 ? $"Auf dem Proxmox-Node '{settings.Node}'" : "In Proxmox")} gibt es keine VM und keinen Container, den dieses Token sehen darf (Recht VM.Audit).");

        var results = missing.Select(path => new ProxmoxTriggeredGuest { Guest = ReceiverName(path), Error = "Diese VM oder diesen Container gibt es in Proxmox nicht mehr, oder das Token darf ihn nicht sehen (Recht VM.Audit)." }).ToList();
        foreach (var guest in selected)
        {
            var name = ReceiverName(guest.SelectionPath);
            if (request.SkippedGuests.Contains(name, StringComparer.Ordinal)) continue;
            var error = "";
            try { await BackUpToStorageAsync(client, guest.Node, guest, storage, heartbeat is null ? null : token => heartbeat($"{guest.Name} ({name})", token), cancellationToken); }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Proxmox could not back up {Guest}", guest.SelectionPath);
                error = ex.Message;
            }
            results.Add(new ProxmoxTriggeredGuest { Guest = name, Name = guest.Name, Error = error });
        }
        return new ProxmoxTriggerResult { Datastore = datastore, Storage = storage, Guests = results };
    }

    private static string ReceiverName(string selectionPath) => selectionPath.Replace("qemu/", "vm/", StringComparison.OrdinalIgnoreCase).Replace("lxc/", "ct/", StringComparison.OrdinalIgnoreCase);

    /// <summary>The storage of Proxmox that was set up with one of these accesses; nobody has to tell MatBu its name.</summary>
    private static async Task<(string Storage, string Datastore)> FindReceiverStorageAsync(HttpClient client, IReadOnlyList<ProxmoxDatastore> datastores, CancellationToken cancellationToken)
    {
        using var document = await GetDataAsync(client, "api2/json/storage?type=pbs", cancellationToken);
        foreach (var item in document.RootElement.GetProperty("data").EnumerateArray())
        {
            if (Text(item, "type") != "pbs" || Text(item, "disable") == "1") continue;
            if (datastores.FirstOrDefault(access => access.Name == Text(item, "datastore") && access.TokenId == Text(item, "username")) is { } match) return (Text(item, "storage"), match.Name);
        }
        throw new InvalidOperationException($"In Proxmox ist MatBu noch nicht als Storage eingetragen (Zugang {string.Join(" oder ", datastores.Select(item => $"„{item.Name}“"))}). Den fertigen Befehl dafür zeigt der Job unter „Verbinden“; das API-Token braucht das Recht Datastore.Audit auf dem Storage.");

        static string Text(JsonElement item, string name) => item.TryGetProperty(name, out var value) ? value.ToString() : "";
    }

    public static void CleanupBackupFiles(IEnumerable<string> files)
    {
        foreach (var file in files) try { File.Delete(file); } catch { }
    }

    private static async Task<IReadOnlyList<ProxmoxGuest>> ListGuestsAsync(HttpClient client, CancellationToken cancellationToken)
    {
        using var document = await GetDataAsync(client, "api2/json/cluster/resources?type=vm", cancellationToken);
        return document.RootElement.GetProperty("data").EnumerateArray()
            .Where(item => item.TryGetProperty("vmid", out _) && item.TryGetProperty("type", out var type) && type.GetString() is "qemu" or "lxc")
            .Select(item => new ProxmoxGuest(item.GetProperty("type").GetString()!, item.GetProperty("vmid").GetInt32(),
                item.TryGetProperty("name", out var name) ? name.GetString() ?? "Ohne Name" : "Ohne Name",
                item.TryGetProperty("node", out var node) ? node.GetString() ?? "" : "",
                item.TryGetProperty("status", out var status) ? status.GetString() ?? "unknown" : "unknown"))
            .OrderBy(guest => guest.Id).ToList();
    }

    private async Task WaitForTaskAsync(HttpClient client, string node, string upid, string guest, Func<CancellationToken, Task>? heartbeat, CancellationToken cancellationToken)
    {
        var task = $"api2/json/nodes/{Uri.EscapeDataString(node)}/tasks/{Uri.EscapeDataString(upid)}";
        var answered = Stopwatch.GetTimestamp();
        try
        {
            while (true)
            {
                var (ended, exit) = (false, (string?)null);
                try
                {
                    (ended, exit) = await ReadTaskAsync(client, task, cancellationToken);
                    answered = Stopwatch.GetTimestamp();
                }
                catch (Exception ex) when (ex is HttpRequestException or JsonException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                {
                    if (Stopwatch.GetElapsedTime(answered) >= StatusPatience)
                        throw new IOException($"Der Stand des Proxmox-Backups von {guest} ist seit {StatusPatience.TotalMinutes:0} Minuten nicht abrufbar: {ex.Message}", ex);
                    logger.LogWarning(ex, "State of the vzdump of {Guest} could not be read; asking again", guest);
                }
                if (ended)
                {
                    // Guest agent without an answer, a disk left out by configuration and the like: the backup itself is complete.
                    if (WarningsExit().Match(exit ?? "") is { Success: true } warnings) logger.LogWarning("Proxmox vzdump of {Guest} ended with {Warnings} warning(s); see the task log in Proxmox", guest, warnings.Groups[1].Value);
                    else if (!string.Equals(exit, "OK", StringComparison.OrdinalIgnoreCase)) throw new IOException($"Proxmox-vzdump endete mit '{exit ?? "unbekannt"}'.");
                    return;
                }
                if (heartbeat is not null) await heartbeat(cancellationToken);
                await Task.Delay(TaskPollInterval, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            await StopTaskAsync(client, task, guest);
            throw;
        }
    }

    private static async Task<(bool Ended, string? Exit)> ReadTaskAsync(HttpClient client, string task, CancellationToken cancellationToken)
    {
        // The timeout of the client is meant for a slow answer to vzdump; one query that hangs must not use up the patience.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(StatusTimeout);
        using var document = await GetDataAsync(client, $"{task}/status", limit.Token);
        if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) throw new JsonException("Die Antwort enthält keinen Task-Status.");
        return (data.TryGetProperty("status", out var status) && status.GetString() == "stopped", data.TryGetProperty("exitstatus", out var exit) ? exit.GetString() : null);
    }

    /// <summary>A cancelled run stops the dump too: it would go on for hours, keep the guest locked and leave a file nobody knows.</summary>
    private async Task StopTaskAsync(HttpClient client, string task, string guest)
    {
        using var limit = new CancellationTokenSource(StopTimeout);
        try
        {
            using var response = await client.DeleteAsync(task, limit.Token);
            await EnsureSuccessAsync(response, limit.Token);
            logger.LogInformation("Proxmox vzdump of {Guest} was stopped", guest);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { logger.LogWarning(ex, "Proxmox vzdump of {Guest} could not be stopped", guest); }
    }

    private static HttpClient CreateClient(ProxmoxLocation settings, string? tokenId, string? tokenSecret)
    {
        if (string.IsNullOrWhiteSpace(tokenId) || string.IsNullOrWhiteSpace(tokenSecret)) throw new UnauthorizedAccessException("Proxmox API Token-ID und Token-Secret fehlen.");
        var handler = new HttpClientHandler();
        if (!settings.VerifyTls) handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        var client = new HttpClient(handler) { BaseAddress = settings.Endpoint, Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("PVEAPIToken", $"{tokenId.Trim()}={tokenSecret}");
        return client;
    }

    private static async Task<JsonDocument> GetDataAsync(HttpClient client, string path, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(path, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        throw new HttpRequestException($"Proxmox API {(int)response.StatusCode}: {body[..Math.Min(body.Length, 300)]}");
    }
}
