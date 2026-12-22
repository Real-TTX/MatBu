using System.Diagnostics;
using System.Security.Cryptography;
using MatBu.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatBu.Tests;

/// <summary>Needs a share: MATBU_TEST_SMB = \\server\share|user|password (the CI starts a Samba container). Without it these tests are skipped.</summary>
public sealed class SmbFactAttribute : FactAttribute
{
    public SmbFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MATBU_TEST_SMB"))) Skip = "MATBU_TEST_SMB is not set";
    }
}

/// <summary>Single files on a real share: what is resumed, what is checked, and that nothing damaged gets its final name.</summary>
public sealed class SmbFileTests : IDisposable
{
    private const int MiB = 1024 * 1024;
    private readonly string _root = Directory.CreateTempSubdirectory("matbu-smb-").FullName;
    private readonly string _share;
    private readonly string _location;
    private readonly (string Username, string Password) _credential;
    private readonly SmbClientService _smb = new(NullLogger<SmbClientService>.Instance);
    private readonly byte[] _content = RandomNumberGenerator.GetBytes(10 * MiB + 123);
    private readonly string _local;

    public SmbFileTests()
    {
        var parts = (Environment.GetEnvironmentVariable("MATBU_TEST_SMB") ?? @"\\none\none||").Split('|');
        _share = parts[0];
        _location = $@"{_share}\{Guid.NewGuid():N}\Ordner ä";
        _credential = (parts[1], parts[2]);
        _local = Path.Combine(_root, "local.bin");
        File.WriteAllBytes(_local, _content);
    }

    [SmbFact]
    public async Task Upload_continues_a_partial_file_at_its_real_size()
    {
        await _smb.WriteRemoteChunkAsync(_location, "a.bin.x", 0, _content, 3 * MiB + 7, _credential, default);
        await _smb.WriteRemoteChunkAsync(_location, "a.bin", 0, _content, 3 * MiB + 7, _credential, default);

        await _smb.UploadFileAsync(_location, _local, "a.bin", _credential, default);

        Assert.Equal(_content, await DownloadAsync("a.bin"));
        Assert.Equal(0, await _smb.GetRemoteFileSizeAsync(_location, "a.bin.partial", _credential, default));
    }

    [SmbFact]
    public async Task Upload_writes_again_when_the_partial_file_belongs_to_other_content()
    {
        await _smb.WriteRemoteChunkAsync(_location, "b.bin", 0, RandomNumberGenerator.GetBytes(2 * MiB), 2 * MiB, _credential, default);

        await _smb.UploadFileAsync(_location, _local, "b.bin", _credential, default);

        Assert.Equal(_content, await DownloadAsync("b.bin"));
    }

    [SmbFact]
    public async Task Upload_replaces_a_longer_partial_file_and_a_previous_version()
    {
        await _smb.UploadFileAsync(_location, _local, "c.bin", _credential, default);
        var next = RandomNumberGenerator.GetBytes(MiB);
        await File.WriteAllBytesAsync(_local, next);
        await _smb.WriteRemoteChunkAsync(_location, "c.bin", 0, _content, 5 * MiB, _credential, default);

        await _smb.UploadFileAsync(_location, _local, "c.bin", _credential, default);

        Assert.Equal(next, await DownloadAsync("c.bin"));
    }

    [SmbFact]
    public async Task Damaged_content_is_deleted_and_never_published()
    {
        await _smb.WriteRemoteChunkAsync(_location, "d.bin", 0, _content, MiB, _credential, default);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(_content.AsSpan(1, MiB)));

        await Assert.ThrowsAsync<InvalidDataException>(() => _smb.FinalizePartialFileAsync(_location, "d.bin", MiB, sha256, _credential, default));

        Assert.False(await _smb.RelativeFileExistsAsync(_location, "d.bin", _credential, default));
        Assert.False(await _smb.RelativeFileExistsAsync(_location, "d.bin.partial", _credential, default));
    }

    [SmbFact]
    public async Task A_block_sent_twice_is_written_once_and_a_gap_is_refused()
    {
        var block = _content[..(4 * MiB)];
        Assert.Equal(4 * MiB, await _smb.WriteRemoteChunkAsync(_location, "e.bin", 0, block, block.Length, _credential, default));
        Assert.Equal(4 * MiB, await _smb.WriteRemoteChunkAsync(_location, "e.bin", 0, block, block.Length, _credential, default));
        await Assert.ThrowsAsync<SmbOperationException>(() => _smb.WriteRemoteChunkAsync(_location, "e.bin", 5 * MiB, block, block.Length, _credential, default));

        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(block)), await _smb.ComputeRemoteSha256Async(_location, "e.bin.partial", 4 * MiB, _credential, default));
        Assert.Null(await _smb.ComputeRemoteSha256Async(_location, "e.bin.partial", 4 * MiB + 1, _credential, default));
    }

    [SmbFact]
    public async Task Finishing_twice_is_the_same_as_once()
    {
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(_content));
        await _smb.SyncPartialFileAsync(_location, _local, "f.bin", _credential, default);
        await _smb.FinalizePartialFileAsync(_location, "f.bin", _content.Length, sha256, _credential, default);
        await _smb.FinalizePartialFileAsync(_location, "f.bin", _content.Length, sha256, _credential, default);

        Assert.True(await _smb.RelativeFileMatchesAsync(_location, "f.bin", _content.Length, sha256, _credential, default));
        Assert.False(await _smb.RelativeFileMatchesAsync(_location, "f.bin", _content.Length, new string('0', 64), _credential, default));
    }

    [SmbFact]
    public async Task Download_ignores_what_an_earlier_run_left_locally()
    {
        await _smb.UploadFileAsync(_location, _local, "g.bin", _credential, default);
        await File.WriteAllBytesAsync(Path.Combine(_root, "download.bin"), RandomNumberGenerator.GetBytes(MiB));

        Assert.Equal(_content, await DownloadAsync("g.bin"));
    }

    [SmbFact]
    public async Task Empty_files_and_deleting_work()
    {
        await File.WriteAllBytesAsync(_local, []);
        await _smb.UploadRelativeFileAsync(_location, _local, "tief/unten/leer.txt", _credential, default);
        Assert.True(await _smb.RelativeFileExistsAsync(_location, "tief/unten/leer.txt", _credential, default));

        await _smb.DeleteRelativeFileAsync(_location, "tief/unten/leer.txt", _credential, default);
        await _smb.DeleteRelativeFileAsync(_location, "tief/unten/leer.txt", _credential, default);
        Assert.False(await _smb.RelativeFileExistsAsync(_location, "tief/unten/leer.txt", _credential, default));
    }

    [SmbFact]
    public async Task Many_small_files_share_a_connection()
    {
        await File.WriteAllTextAsync(_local, "klein");
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 100; i++) await _smb.UploadRelativeFileAsync(_location, _local, $"viele/{i}.txt", _credential, default);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"100 files took {watch.Elapsed}");
    }

    [SmbFact]
    public async Task A_wrong_password_fails_at_once_and_says_so()
    {
        var watch = Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<SmbOperationException>(() => _smb.UploadFileAsync(_location, _local, "h.bin", (_credential.Username, "falsch"), default));

        Assert.Contains("NT_STATUS_LOGON_FAILURE", error.Message);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
    }

    private async Task<byte[]> DownloadAsync(string name)
    {
        var path = Path.Combine(_root, "download.bin");
        await _smb.DownloadFileAsync(_location, name, path, _credential, default);
        return await File.ReadAllBytesAsync(path);
    }

    public void Dispose()
    {
        _smb.Dispose();
        Directory.Delete(_root, recursive: true);
    }
}
