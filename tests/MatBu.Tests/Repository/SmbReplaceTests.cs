using MatBu.Services;

namespace MatBu.Tests.Repository;

/// <summary>A finished file on a share gets its name: that survives a power failure of the server, and a file it replaces is never lost on the way.</summary>
public sealed class SmbReplaceTests : IDisposable
{
    private readonly string _local = Path.GetTempFileName();

    private async Task UploadAsync(SmbTestShare share, string path, string content)
    {
        await File.WriteAllTextAsync(_local, content);
        await share.Smb.UploadRelativeFileAsync(share.Location, _local, path, share.Credential, default);
    }

    private async Task<string> ReadAsync(SmbTestShare share, string path)
    {
        await share.Smb.DownloadRelativeFileAsync(share.Location, path, _local, share.Credential, default);
        return await File.ReadAllTextAsync(_local);
    }

    [Theory, Shares, RealShare]
    public async Task The_new_name_is_flushed_as_well(bool isReal)
    {
        await using var share = new SmbTestShare(isReal);
        await UploadAsync(share, "x/a.bin", "eins");
        share.CountFromHere();

        await UploadAsync(share, "x/a.bin", "zwei");

        Assert.Equal(["flush"], share.Operations.SkipWhile(name => name != "rename").Where(name => name is "flush" or "write"));
        Assert.Equal("zwei", await ReadAsync(share, "x/a.bin"));
    }

    [Fact]
    public async Task A_server_that_does_not_flush_a_name_is_no_error()
    {
        await using var share = new SmbTestShare(false);
        share.Fault = (operation, _) =>
        {
            if (operation == "rename") share.Memory.RefusesFlush = true;
            return SmbFault.None;
        };

        await UploadAsync(share, "x/a.bin", "eins");

        Assert.Equal("eins", await ReadAsync(share, "x/a.bin"));
    }

    [Fact]
    public async Task A_file_that_somebody_copies_from_the_share_is_replaced_all_the_same()
    {
        await using var share = new SmbTestShare(false);
        await UploadAsync(share, "x/a.bin", "eins");
        // As Windows does it: such a file cannot be written or replaced, but renamed and deleted.
        share.Memory.CannotReplace = true;
        share.Memory.IsReadByOthers = path => path.EndsWith("a.bin", StringComparison.Ordinal);

        await UploadAsync(share, "x/a.bin", "zwei");

        Assert.Equal("zwei", await ReadAsync(share, "x/a.bin"));
        Assert.Single(share.Memory.Files("a.bin"));
    }

    [Fact]
    public async Task On_a_server_that_cannot_replace_the_previous_file_comes_back_after_a_crash()
    {
        await using var share = new SmbTestShare(false);
        await UploadAsync(share, "x/a.bin", "eins");
        share.Memory.CannotReplace = true;
        await UploadAsync(share, "x/a.bin", "zwei");
        Assert.Single(share.Memory.Files("a.bin"));
        // The line goes after "zwei" was set aside and before "drei" has its name.
        var renames = 0;
        share.Fault = (operation, _) =>
        {
            if (operation == "rename" && ++renames == 3) share.IsDown = true;
            return share.IsDown ? SmbFault.RequestLost : SmbFault.None;
        };
        await Assert.ThrowsAnyAsync<Exception>(() => UploadAsync(share, "x/a.bin", "drei"));
        (share.IsDown, share.Fault) = (false, (_, _) => SmbFault.None);
        Assert.False(await share.Smb.RelativeFileExistsAsync(share.Location, "x/a.bin", share.Credential, default));

        Assert.True(await share.Smb.ReplacedFileExistsAsync(share.Location, "x/a.bin", share.Credential, default));

        Assert.Equal("zwei", await ReadAsync(share, "x/a.bin"));
        Assert.False(await share.Smb.ReplacedFileExistsAsync(share.Location, "x/b.bin", share.Credential, default));
        Assert.False(await share.Smb.ReplacedFileExistsAsync(share.Location, "y/a.bin", share.Credential, default));
    }

    public void Dispose() => File.Delete(_local);
}
