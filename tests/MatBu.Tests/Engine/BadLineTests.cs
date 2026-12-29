using System.Net;
using System.Net.Sockets;
using MatBu.Models;
using MatBu.Services;

namespace MatBu.Tests.Engine;

/// <summary>What a Secondary does on a line that is slow, silent or gone.</summary>
public sealed class BadLineTests
{
    private static readonly Task<HttpResponseMessage?> AsUsual = Task.FromResult<HttpResponseMessage?>(null);

    [Fact]
    public async Task APollThatIsNeverAnsweredIsGivenUpAndAskedAgain()
    {
        var asked = 0;
        await using var secondary = new LoneSecondary(worker => worker.RequestLimit = TimeSpan.FromMilliseconds(200));
        // The connection died without a word.
        secondary.Primary.Instead = async (request, ct) =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/poll", StringComparison.Ordinal) || Interlocked.Increment(ref asked) != 1) return null;
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        };
        await LoneSecondary.UntilAsync(() => Volatile.Read(ref asked) > 2, "It never asked again.");
    }

    [Fact]
    public async Task ABlockTakesAsLongAsASlowLineNeedsAndShowsHowFarItIs()
    {
        await using var secondary = new LoneSecondary(worker => worker.RequestLimit = worker.BlockSilence = TimeSpan.FromMilliseconds(1500));
        var uploads = 0;
        AnswerIncremental(secondary, async (body, ct) =>
        {
            Interlocked.Increment(ref uploads);
            var buffer = new byte[16 * 1024];
            // About four seconds for the block, never long without a byte.
            while (await body.ReadAsync(buffer, ct) > 0) await Task.Delay(15, ct);
        });

        var id = secondary.Primary.Give(SecondaryCommandKind.PrepareIncrementalSource, SourceWith(secondary, 4 * 1024 * 1024));

        var completion = await secondary.Primary.CompletionOf(id);
        Assert.True(completion.Success, completion.Error);
        Assert.Equal(1, uploads);
        Assert.Contains(secondary.Primary.Reports, report => report.Progress.BytesTransferred is > 0 and < 4 * 1024 * 1024);
    }

    /// <summary>A proxy may hold the block back until it has all of it. Then the Primary hears nothing else of the command.</summary>
    [Fact]
    public async Task ABlockOfAnArchiveIsReportedForAsLongAsItMoves()
    {
        await using var secondary = new LoneSecondary();
        var (moving, standing) = (0, 0);
        secondary.Primary.Instead = async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/source-status", StringComparison.Ordinal)) return PlayedPrimary.Answer(HttpStatusCode.OK, new GatewayUploadResult(true, 0, false, ""));
            if (!path.EndsWith("/source", StringComparison.Ordinal)) return null;
            var (body, buffer) = (await request.Content!.ReadAsStreamAsync(ct), new byte[64 * 1024]);
            if (request.Headers.GetValues("X-MatBu-Transfer-Offset").Single() == "0")
            {
                // Every two seconds is the time for a report. The first ones here are about reading the source.
                for (var part = 0; part < 13; part++)
                {
                    if (part == 2) moving = -secondary.Primary.Reports.Count;
                    await body.ReadExactlyAsync(buffer, ct);
                    await Task.Delay(200, ct);
                }
                moving += secondary.Primary.Reports.Count;
                // What has moved since the last one is still reported.
                await Task.Delay(3000, ct);
                standing = -secondary.Primary.Reports.Count;
                await Task.Delay(2400, ct);
                standing += secondary.Primary.Reports.Count;
            }
            await body.CopyToAsync(Stream.Null, ct);
            var isFinal = request.Headers.GetValues("X-MatBu-Transfer-Final").Single() == bool.TrueString;
            var end = long.Parse(request.Headers.GetValues("X-MatBu-Transfer-Offset").Single()) + body.Length;
            return PlayedPrimary.Answer(HttpStatusCode.OK, new GatewayUploadResult(true, end, isFinal, ""));
        };
        var source = SourceWith(secondary, 4 * 1024 * 1024).Source;
        var transferId = Guid.NewGuid().ToString("N");

        var id = secondary.Primary.Give(SecondaryCommandKind.ExportSource, new SecondaryExportPayload(source with { TransferId = transferId }, 4, new BackupConsistencySettings(BackupConsistencyMode.None, "", "", "", 60)), transferId);

        var completion = await secondary.Primary.CompletionOf(id);
        Assert.True(completion.Success, completion.Error);
        Assert.True(moving > 0, "Nothing was reported.");
        Assert.Equal(0, standing);
    }

    [Fact]
    public async Task ABlockThatStandsStillIsSentAgain()
    {
        await using var secondary = new LoneSecondary(worker => worker.BlockSilence = TimeSpan.FromMilliseconds(300));
        var uploads = 0;
        AnswerIncremental(secondary, async (body, ct) =>
        {
            if (Interlocked.Increment(ref uploads) == 1)
            {
                await body.ReadExactlyAsync(new byte[64 * 1024], ct);
                await Task.Delay(Timeout.Infinite, ct);
            }
            await body.CopyToAsync(Stream.Null, ct);
        });

        var id = secondary.Primary.Give(SecondaryCommandKind.PrepareIncrementalSource, SourceWith(secondary, 1024 * 1024));

        var completion = await secondary.Primary.CompletionOf(id);
        Assert.True(completion.Success, completion.Error);
        Assert.Equal(2, uploads);
    }

    [Fact]
    public async Task WhatWasFetchedOfAnotherArchiveIsNotContinued()
    {
        await using var secondary = new LoneSecondary(worker => worker.BlockSilence = TimeSpan.FromMilliseconds(500));
        var target = Directory.CreateDirectory(Path.Combine(secondary.Root, "target")).FullName;
        var (first, second) = (new byte[256 * 1024], new byte[256 * 1024]);
        Random.Shared.NextBytes(first);
        Random.Shared.NextBytes(second);
        var transferId = Guid.NewGuid().ToString("N");
        var (archive, sent) = (first, first.Length / 2);
        secondary.Primary.Instead = (request, _) =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/target", StringComparison.Ordinal)) return AsUsual;
            var offset = int.Parse(System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["offset"]!);
            // The first command gets half of its archive and then to hear that it is over.
            if (archive == first && offset > 0) return Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.NotFound));
            var answer = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(archive, offset, (archive == first ? sent : archive.Length) - offset) };
            answer.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(offset, archive.Length - 1, archive.Length);
            return Task.FromResult<HttpResponseMessage?>(answer);
        };
        SecondaryImportPayload Order(byte[] content)
        {
            return new(new GatewayTargetRequest(3, ObjectKind.LocalFolder, target, null, null, BackupCompression.None, Hash(content)), 4, content.Length, Hash(content));
        }
        Assert.False((await secondary.Primary.CompletionOf(secondary.Primary.Give(SecondaryCommandKind.ImportTarget, Order(first), transferId))).Success);
        archive = second;

        var completion = await secondary.Primary.CompletionOf(secondary.Primary.Give(SecondaryCommandKind.ImportTarget, Order(second), transferId));

        Assert.True(completion.Success, completion.Error);
        Assert.Equal(second, await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(target))));
        Assert.Empty(Directory.GetFiles(Path.Combine(secondary.Root, "data", "transfer-cache"), "gateway-upload-*"));
    }

    /// <summary>A target far away behind a slow line, and a source that has sent its new archive before the target asks again.</summary>
    [Fact]
    public async Task ATargetBeginsAnewWhenTheSourceHasSentAnotherArchiveMeanwhile()
    {
        await using var secondary = new LoneSecondary();
        var target = Directory.CreateDirectory(Path.Combine(secondary.Root, "target")).FullName;
        var (first, second) = (new byte[512 * 1024], new byte[1024 * 1024]);
        Random.Shared.NextBytes(first);
        Random.Shared.NextBytes(second);
        var archive = first;
        var isCutOff = false;
        secondary.Primary.Instead = (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/stream-status", StringComparison.Ordinal))
                return Task.FromResult<HttpResponseMessage?>(PlayedPrimary.Answer(HttpStatusCode.OK, new GatewayStreamStatus(archive.Length, archive == second, archive.Length, archive == second ? Hash(second) : "", isCutOff, "", archive == second ? "b" : "a")));
            if (!path.EndsWith("/stream", StringComparison.Ordinal)) return AsUsual;
            isCutOff = archive == first;
            var offset = int.Parse(System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["offset"]!);
            return Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archive, offset, archive.Length - offset) });
        };
        var transferId = Guid.NewGuid().ToString("N");
        var order = new SecondaryStreamingImportPayload(new GatewayTargetRequest(3, ObjectKind.LocalFolder, target, null, null, BackupCompression.None), 4);
        Assert.False((await secondary.Primary.CompletionOf(secondary.Primary.Give(SecondaryCommandKind.ImportStreamingTarget, order, transferId))).Success);
        (archive, isCutOff) = (second, false);

        var completion = await secondary.Primary.CompletionOf(secondary.Primary.Give(SecondaryCommandKind.ImportStreamingTarget, order, transferId));

        Assert.True(completion.Success, completion.Error);
        Assert.Equal(second, await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(target))));
        Assert.Empty(Directory.GetFiles(Path.Combine(secondary.Root, "data", "transfer-cache"), "stream-target-*"));
    }

    private static string Hash(byte[] content) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content));

    [Fact]
    public void ADeadConnectionIsFoundByTheSystemWithinHalfAMinute()
    {
        using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        MatBuLine.Prepare(socket);
        Assert.NotEqual(0, (int)socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)!);
        Assert.Equal(15, (int)socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime)!);
        Assert.Equal(5, (int)socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval)!);
        Assert.Equal(3, (int)socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount)!);
    }

    private static IncrementalSourceCommandPayload SourceWith(LoneSecondary secondary, int bytes)
    {
        var folder = Directory.CreateDirectory(Path.Combine(secondary.Root, "source")).FullName;
        var content = new byte[bytes];
        new Random(1).NextBytes(content);
        File.WriteAllBytes(Path.Combine(folder, "a.bin"), content);
        return new IncrementalSourceCommandPayload(3, "token", 4, new GatewaySourceRequest("", ObjectKind.LocalFolder, folder, null, null), 1, "key", BackupMethod.ReverseIncremental);
    }

    /// <summary>A Primary that misses every block of a manifest and has <paramref name="receive"/> read the blocks.</summary>
    private static void AnswerIncremental(LoneSecondary secondary, Func<Stream, CancellationToken, Task> receive) => secondary.Primary.Instead = async (request, ct) =>
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("/incremental-manifest", StringComparison.Ordinal))
        {
            var manifest = System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement;
            var hashes = manifest.GetProperty("files").EnumerateArray().SelectMany(file => file.GetProperty("chunks").EnumerateArray()).Select(chunk => chunk.GetProperty("hash").GetString()!).ToList();
            return PlayedPrimary.Answer(HttpStatusCode.OK, new IncrementalManifestUploadResult(true, hashes, 0, 0, 0, ""));
        }
        if (!path.Contains("/incremental-chunks/", StringComparison.Ordinal)) return await AsUsual;
        await receive(await request.Content!.ReadAsStreamAsync(ct), ct);
        return new HttpResponseMessage(HttpStatusCode.OK);
    };
}
