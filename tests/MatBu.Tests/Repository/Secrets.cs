using System.Text;
using MatBu.Services.Repository;

namespace MatBu.Tests.Repository;

/// <summary>Looks through folders for what must not be found in them.</summary>
internal static class Secrets
{
    /// <summary>What a new server knows about keys: nothing. MatBu itself never forgets a confirmed one, so this goes past it.</summary>
    public static void ForgetKeys(string dataPath)
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(dataPath, "matbu.db")}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM TargetKey";
        command.ExecuteNonQuery();
    }

    /// <summary>Every form in which the key of a repository could lie around.</summary>
    public static Dictionary<string, byte[]> FormsOf(RepositoryKey key)
    {
        var text = key.ToRecoveryText();
        var plain = text.Replace("-", "");
        const string characters = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        var bits = string.Concat(plain.Select(character => Convert.ToString(characters.IndexOf(character), 2).PadLeft(5, '0')));
        byte[] raw = [.. Enumerable.Range(0, 32).Select(index => Convert.ToByte(bits.Substring(index * 8, 8), 2))];
        Assert.Equal(key, RepositoryKey.FromBytes(raw));
        var forms = new Dictionary<string, byte[]>
        {
            ["key"] = raw,
            ["key as base32"] = Encoding.UTF8.GetBytes(text),
            ["key as base32 without hyphens"] = Encoding.UTF8.GetBytes(plain),
            ["key as hex"] = Encoding.UTF8.GetBytes(Convert.ToHexStringLower(raw)),
            ["key as HEX"] = Encoding.UTF8.GetBytes(Convert.ToHexString(raw))
        };
        foreach (var (name, form) in Base64(raw)) forms["key " + name] = form;
        foreach (var (name, form) in Base64(Encoding.UTF8.GetBytes(text))) forms["recovery key " + name] = form;
        return forms;
    }

    /// <summary>A name or a content as itself, in two encodings and as base64.</summary>
    public static Dictionary<string, byte[]> FormsOf(params string[] texts)
    {
        var forms = new Dictionary<string, byte[]>();
        foreach (var text in texts)
        {
            forms[text] = Encoding.UTF8.GetBytes(text);
            forms[text + " (UTF-16)"] = Encoding.Unicode.GetBytes(text);
            foreach (var (name, form) in Base64(Encoding.UTF8.GetBytes(text))) forms[$"{text} {name}"] = form;
        }
        return forms;
    }

    /// <summary>What does not depend on the bytes around it, for each of the three places something can begin at.</summary>
    private static IEnumerable<(string Name, byte[] Form)> Base64(byte[] bytes)
    {
        for (var before = 0; before < 3; before++)
        {
            var text = Convert.ToBase64String([.. new byte[before], .. bytes]);
            var (from, to) = ((before * 8 + 5) / 6, (before + bytes.Length) * 8 / 6);
            yield return ($"as base64 ({before})", Encoding.UTF8.GetBytes(text[from..to]));
        }
    }

    public static void AssertNone(IEnumerable<string> folders, params Dictionary<string, byte[]>[] forms)
    {
        var found = Find(folders, forms);
        Assert.True(found.Count == 0, string.Join(Environment.NewLine, found));
    }

    /// <summary>"file: what was found in it", also for the names of the files themselves.</summary>
    public static List<string> Find(IEnumerable<string> folders, params Dictionary<string, byte[]>[] forms)
    {
        var found = new List<string>();
        var looked = 0;
        foreach (var folder in folders)
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                // Always empty, and nobody else may open it.
                if (Path.GetFileName(file) == "engine.lock") continue;
                byte[] content;
                using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    content = new byte[stream.Length];
                    stream.ReadExactly(content);
                }
                looked++;
                var name = Encoding.UTF8.GetBytes(Path.GetRelativePath(folder, file));
                var blocks = Unpack(content);
                foreach (var (what, form) in forms.SelectMany(item => item))
                    if (content.AsSpan().IndexOf(form) >= 0 || name.AsSpan().IndexOf(form) >= 0 || blocks.Any(block => block.Span.IndexOf(form) >= 0)) found.Add($"{file}: {what}");
            }
        }
        Assert.True(looked > 0, "There was nothing to look through.");
        return found;
    }

    /// <summary>The readable blocks in a file: they are compressed, so a name in them is not seen like this, but anybody can unpack them.</summary>
    private static List<ReadOnlyMemory<byte>> Unpack(byte[] content)
    {
        var head = new byte[PackFormat.RecordHeaderLength];
        PackFormat.WriteRecordHeader(head, new StoredChunk(default, ChunkKind.Data, ChunkEncoding.Raw, 0, default));
        var blocks = new List<ReadOnlyMemory<byte>>();
        for (int at = 0, next; (next = content.AsSpan(at).IndexOf(head.AsSpan(0, 4))) >= 0; at++)
        {
            at += next;
            try
            {
                var header = PackFormat.ReadRecordHeader(content.AsSpan(at));
                blocks.Add(ChunkCodec.Decode(new StoredChunk(header.Id, header.Kind, header.Encoding, header.RawLength, content.AsMemory(at + PackFormat.RecordHeaderLength, header.StoredLength))));
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentOutOfRangeException) { }
        }
        return blocks;
    }

    /// <summary>Every file of a folder with its content and its time.</summary>
    public static Dictionary<string, string> StateOf(string folder) => new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories)
        .ToDictionary(file => Path.GetRelativePath(folder, file.FullName).Replace('\\', '/'), file => $"{file.LastWriteTimeUtc:O} {ChunkId.Of(File.ReadAllBytes(file.FullName))}");
}
