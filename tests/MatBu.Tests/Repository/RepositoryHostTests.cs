using MatBu.Models;
using MatBu.Services.Repository;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatBu.Tests.Repository;

public sealed class RepositoryHostTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "matbu-host-" + Guid.NewGuid().ToString("N"));
    private static readonly Dictionary<string, byte[]> Files = new() { ["a.txt"] = "Hallo"u8.ToArray(), ["b.bin"] = RepositoryFixture.Random(3 * 1024 * 1024, 7) };
    private int _opened;

    private string NewTarget(string name)
    {
        var folder = Path.Combine(_root, name);
        Directory.CreateDirectory(folder);
        return folder;
    }

    private RepositoryHost NewHost(string data = "data") => new(Path.Combine(_root, data), "Test", target =>
    {
        _opened++;
        return new LocalRepositoryStorage(target.Location);
    }, NullLoggerFactory.Instance, options => options with { FirstRetryDelay = TimeSpan.FromMilliseconds(1), Patience = TimeSpan.FromMilliseconds(50) });

    private static RepositoryTarget At(string folder, string? password = null) => new() { Kind = ObjectKind.LocalFolder, Location = folder, Name = "Ziel", Username = password is null ? null : "nas", Password = password };

    private static async Task<string> SaveAsync(RepositoryHost host, RepositoryTarget target, string group = "task/a")
    {
        var run = Guid.NewGuid().ToString("N");
        await using var session = await host.OpenSessionAsync(target, new SessionRequest { Purpose = SessionPurpose.Backup, Group = group, RunId = run }, default);
        return (await RepositoryFixture.SaveAsync(session, Files, group, run)).Id;
    }

    private static async Task<IReadOnlyList<SnapshotInfo>> ListAsync(RepositoryHost host, RepositoryTarget target)
    {
        await using var session = await host.OpenSessionAsync(target, new SessionRequest { Purpose = SessionPurpose.Manage }, default);
        return await session.ListSnapshotsAsync(null, default);
    }

    private static void Copy(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var copy = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy);
        }
    }

    [Fact]
    public async Task The_first_backup_creates_the_repository_and_a_restart_finds_it_again()
    {
        var target = NewTarget("ziel");
        await using (var host = NewHost())
        {
            await Assert.ThrowsAsync<RepositoryNotFoundException>(() => ListAsync(host, At(target)));
            var first = await SaveAsync(host, At(target));
            // The same folder written differently is the same repository, not a second engine.
            Assert.Equal(first, Assert.Single(await ListAsync(host, At(target + Path.DirectorySeparatorChar))).Id);
            Assert.Equal(2, _opened);
        }
        await using var again = NewHost();
        await SaveAsync(again, At(target));
        Assert.Equal(2, (await ListAsync(again, At(target))).Count);
    }

    [Fact]
    public async Task An_encrypted_target_opens_only_with_its_key_also_while_somebody_else_has_it_open()
    {
        var folder = NewTarget("ziel");
        var key = RepositoryKey.Create();
        var target = At(folder) with { Encrypted = true, Key = key.ToRecoveryText() };
        await using var host = NewHost();
        await SaveAsync(host, target);
        await using var open = await host.OpenSessionAsync(target, new SessionRequest { Purpose = SessionPurpose.Manage }, default);

        async Task<RepositoryKeyException> RefusalOfAsync(RepositoryHost from, RepositoryTarget wrong) => await Assert.ThrowsAsync<RepositoryKeyException>(() => ListAsync(from, wrong));
        await using var restarted = NewHost("andere-daten");
        foreach (var from in new[] { host, restarted })
        {
            Assert.Equal(key.Id, (await RefusalOfAsync(from, target with { Key = RepositoryKey.Create().ToRecoveryText() })).KeyId);
            Assert.Equal(key.Id, (await RefusalOfAsync(from, At(folder))).KeyId);
        }
        // Said to be encrypted, but the key did not come with it: nothing is tried at all.
        await RefusalOfAsync(host, At(folder) with { Encrypted = true });
        await RefusalOfAsync(host, target with { Key = "000G-40R4" });
        await SaveAsync(host, target);
        Assert.Equal(2, (await ListAsync(host, target)).Count);
    }

    [Fact]
    public async Task A_target_that_should_be_encrypted_never_starts_a_readable_repository()
    {
        var folder = NewTarget("ziel");
        await using var host = NewHost();
        await Assert.ThrowsAsync<RepositoryKeyException>(() => SaveAsync(host, At(folder) with { Encrypted = true }));
        Assert.Empty(Directory.GetFileSystemEntries(folder));
        await SaveAsync(host, At(folder));
        var error = await Assert.ThrowsAsync<RepositoryKeyException>(() => SaveAsync(host, At(folder) with { Encrypted = true, Key = RepositoryKey.Create().ToRecoveryText() }));
        Assert.Equal("", error.KeyId);
    }

    [Fact]
    public async Task A_share_that_is_not_mounted_never_becomes_an_empty_repository()
    {
        var target = NewTarget("ziel");
        await using (var host = NewHost()) await SaveAsync(host, At(target));
        var away = Path.Combine(_root, "weg");
        Directory.Move(target, away);

        await using var later = NewHost();
        await Assert.ThrowsAsync<RepositoryNotFoundException>(() => SaveAsync(later, At(target)));
        Directory.CreateDirectory(target); // the empty mount point
        await Assert.ThrowsAsync<RepositoryNotFoundException>(() => SaveAsync(later, At(target)));
        Assert.Empty(Directory.EnumerateFileSystemEntries(target));

        Directory.Delete(target);
        Directory.Move(away, target);
        await SaveAsync(later, At(target));
        Assert.Equal(2, (await ListAsync(later, At(target))).Count);
    }

    [Fact]
    public async Task After_forgetting_a_deleted_repository_the_next_backup_starts_a_new_one()
    {
        var target = NewTarget("ziel");
        await using var host = NewHost();
        await SaveAsync(host, At(target));
        await host.ForgetAsync(At(target), default);
        Directory.Delete(Path.Combine(target, "MatBu"), recursive: true);
        await SaveAsync(host, At(target));
        Assert.Single(await ListAsync(host, At(target)));
    }

    [Fact]
    public async Task A_copy_is_refused_and_a_moved_repository_can_be_taken_over()
    {
        var target = NewTarget("ziel");
        var second = NewTarget("zweites");
        await using var host = NewHost();
        await SaveAsync(host, At(target));
        Copy(target, second);
        await Assert.ThrowsAsync<RepositoryOwnershipException>(() => SaveAsync(host, At(second)));
        // Even on purpose not while the original is open: its blocks and those of the copy would be mixed up.
        await Assert.ThrowsAsync<RepositoryOwnershipException>(() => host.OpenAsync(At(second), RepositoryOpenMode.TakeOver, default));

        await host.DisposeAsync();
        await using var later = NewHost();
        await Assert.ThrowsAsync<RepositoryOwnershipException>(() => SaveAsync(later, At(second)));
        await later.OpenAsync(At(second), RepositoryOpenMode.TakeOver, default);
        await SaveAsync(later, At(second));
        Assert.Equal(2, (await ListAsync(later, At(second))).Count);
        await Assert.ThrowsAsync<RepositoryOwnershipException>(() => ListAsync(later, At(target)));
    }

    [Fact]
    public async Task Another_repository_at_a_known_place_needs_a_decision()
    {
        var target = NewTarget("ziel");
        var other = NewTarget("anderes");
        await using (var host = NewHost()) await SaveAsync(host, At(target));
        await using (var stranger = NewHost("fremd")) await SaveAsync(stranger, At(other));
        Directory.Delete(target, recursive: true);
        Directory.Move(other, target);

        await using var later = NewHost();
        await Assert.ThrowsAsync<RepositoryOwnershipException>(() => SaveAsync(later, At(target)));
        await later.OpenAsync(At(target), RepositoryOpenMode.TakeOver, default);
        await SaveAsync(later, At(target));
        Assert.Equal(2, (await ListAsync(later, At(target))).Count);
    }

    [Fact]
    public async Task New_credentials_take_effect_as_soon_as_nobody_uses_the_old_ones()
    {
        var target = NewTarget("ziel");
        await using var host = NewHost();
        await SaveAsync(host, At(target, "alt"));
        var before = _opened;
        await using (await host.OpenSessionAsync(At(target, "alt"), new SessionRequest { Purpose = SessionPurpose.Manage }, default))
        {
            await ListAsync(host, At(target, "neu"));
            Assert.Equal(before, _opened);
        }
        await ListAsync(host, At(target, "neu"));
        Assert.Equal(before + 1, _opened);
        await ListAsync(host, At(target, "neu"));
        Assert.Equal(before + 1, _opened);
    }

    [Fact]
    public async Task The_session_that_answers_Proxmox_does_not_hold_back_new_credentials()
    {
        var target = NewTarget("ziel");
        await using var host = NewHost();
        await SaveAsync(host, At(target, "alt"));
        var before = _opened;
        await using var kept = await host.OpenSessionAsync(At(target, "alt"), new SessionRequest { Purpose = SessionPurpose.Manage, Quick = true }, default);
        await ListAsync(host, At(target, "neu"));
        Assert.Equal(before + 1, _opened);
        await Assert.ThrowsAnyAsync<Exception>(() => kept.ListSnapshotsAsync(null, default));
    }

    [Fact]
    public async Task Many_callers_at_once_get_one_engine()
    {
        var target = NewTarget("ziel");
        await using var host = NewHost();
        var engines = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => host.OpenAsync(At(target), RepositoryOpenMode.CreateIfNew, default)));
        Assert.Single(engines.Distinct());
        Assert.Equal(1, _opened);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
