using MatBu.Models;

namespace MatBu.Services.Repository;

/// <summary>One restore as the computer with the target gets it.</summary>
public sealed record RestoreOrder
{
    public string SnapshotId { get; init; } = "";
    public IReadOnlyList<string> Paths { get; init; } = [];
    public GatewayTargetRequest Target { get; init; } = new(0, ObjectKind.LocalFolder, "", null, null);
    /// <summary>The new folder in the target that takes everything.</summary>
    public string FolderName { get; init; } = "";
    /// <summary>The repository is elsewhere: the session the Primary has opened.</summary>
    public string SessionId { get; init; } = "";
    public RepositoryTarget? Repository { get; init; }
    /// <summary>For the lists of files this computer keeps, when an encrypted target has to do with it (<see cref="RepositoryAccess.StateKeyFor"/>); null = readable.</summary>
    public string? StateKey { get; init; }

    public override string ToString() => $"RestoreOrder {SnapshotId}";
}

/// <summary>Writes files of a version where the target is, reading from a repository that may be anywhere. Nothing is packed or cached on the way.</summary>
public sealed class RestoreRunner(RepositoryHost host, VersionRestorer restorer, DockerVolumes volumes, SmbClientService smb, string dataPath)
{
    private readonly MetadataCaches _caches = new(Path.Combine(dataPath, "source-state", "restore-metadata"));

    /// <summary>The longest silence in a session: comparing what is there already may take hours in which nothing is asked for.</summary>
    public TimeSpan KeepAlive { get; init; } = TimeSpan.FromSeconds(60);

    public async Task<RestoreReport> RunLocalAsync(RestoreOrder order, IProgress<RestoreProgress>? progress, CancellationToken cancellationToken)
    {
        var repository = order.Repository ?? throw new InvalidOperationException("Der Auftrag nennt kein Repository.");
        await using var session = await host.OpenSessionAsync(repository, SessionOf(order), cancellationToken);
        return await RunAsync(order, session, progress, cancellationToken);
    }

    /// <summary>With the cache for lists of files that all restores of this computer share. With a key (<see cref="RestoreOrder.StateKey"/>) what is kept is encrypted.</summary>
    public RepositoryReader CreateReader(IRepositorySession session, string? stateKey = null) =>
        new(session, _caches.For(string.IsNullOrEmpty(stateKey) ? null : new LocalSeal(RepositoryKey.Parse(stateKey))));

    public static SessionRequest SessionOf(RestoreOrder order) => new() { Purpose = SessionPurpose.Read, SnapshotId = order.SnapshotId };

    public async Task<RestoreReport> RunAsync(RestoreOrder order, IRepositorySession session, IProgress<RestoreProgress>? progress, CancellationToken cancellationToken)
    {
        await using var watched = new WatchedSession(session, KeepAlive);
        var snapshot = await watched.GetSnapshotAsync(order.SnapshotId, cancellationToken) ?? throw new RepositoryException("Diese Version gibt es im Repository nicht mehr.");
        if (snapshot.Kind != SnapshotDocument.FilesKind) throw new RepositoryException("Eine VM oder ein Container wird in Proxmox wiederhergestellt; dort steht MatBu als Storage.");
        var reader = CreateReader(watched, order.StateKey);

        async Task<RestoreReport> WriteAsync(IRestoreTarget target)
        {
            await using (target) return await restorer.RunAsync(snapshot, reader, order.Paths, target, progress, cancellationToken);
        }

        switch (order.Target.Kind)
        {
            case ObjectKind.LocalFolder:
                if (!Directory.Exists(order.Target.Location)) throw new DirectoryNotFoundException($"Der Zielordner '{order.Target.Location}' ist nicht da. Ist die Freigabe eingehängt?");
                return await WriteAsync(new LocalRestoreTarget(Path.Combine(order.Target.Location, order.FolderName)));
            case ObjectKind.Smb:
                (string, string)? credential = string.IsNullOrWhiteSpace(order.Target.SmbUsername) ? null : (order.Target.SmbUsername, order.Target.SmbPassword ?? "");
                return await WriteAsync(new SmbRestoreTarget(smb, order.Target.Location, order.FolderName, credential));
            case ObjectKind.DockerVolume:
                var takesLinksOut = await volumes.TakesLinksOutAsync(cancellationToken);
                return await volumes.WriteAsync(order.Target.Location, (output, _) => WriteAsync(new SubfolderTarget(new TarRestoreTarget(output), order.FolderName, takesLinksOut)), cancellationToken);
            default:
                throw new RepositoryException($"In Ziele vom Typ {order.Target.Kind} kann MatBu nicht wiederherstellen.");
        }
    }

    /// <summary>Puts everything into a folder of the archive.</summary>
    private sealed class SubfolderTarget(TarRestoreTarget inner, string folder, bool takesLinksOut) : IRestoreTarget, IRestoreTargetDetails
    {
        public int Parallelism => inner.Parallelism;
        public Action<ManifestEntry, long>? Advanced { get; set; }
        public IReadOnlyList<string> Notes => inner.Notes;

        private ManifestEntry Move(ManifestEntry entry) => entry with
        {
            Folder = entry.Folder.Length == 0 ? folder : folder + "/" + entry.Folder,
            Link = entry.Type == EntryType.HardLink ? folder + "/" + entry.Link : entry.Link
        };

        public Task WriteFolderAsync(ManifestEntry entry, CancellationToken cancellationToken) => inner.WriteFolderAsync(Move(entry), cancellationToken);

        public Task<bool> WriteFileAsync(ManifestEntry entry, RepositoryReader reader, CancellationToken cancellationToken)
        {
            // The entry as the version knows it, not where it lies in the archive.
            inner.Advanced = (_, position) => Advanced?.Invoke(entry, position);
            return inner.WriteFileAsync(Move(entry), reader, cancellationToken);
        }

        public Task WriteLinkAsync(ManifestEntry entry, CancellationToken cancellationToken)
        {
            var moved = Move(entry);
            if (!takesLinksOut && moved.Type == EntryType.SymbolicLink && LeadsOut(moved))
                throw new IOException($"Der Link auf „{moved.Link}“ führt aus dem Volume hinaus; das nimmt Docker erst ab Version 29.7 an");
            return inner.WriteLinkAsync(moved, cancellationToken);
        }

        /// <summary>As Docker looks at it: the target joined with the folder of the link, also an absolute one, and only by the names.</summary>
        private static bool LeadsOut(ManifestEntry link)
        {
            var depth = link.Folder.Split('/').Length;
            foreach (var name in (link.Link ?? "").Split('/'))
            {
                if (name == ".." && --depth < 0) return true;
                if (name is not ("" or "." or "..")) depth++;
            }
            return false;
        }

        public Task FinishAsync(CancellationToken cancellationToken) => inner.FinishAsync(cancellationToken);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
