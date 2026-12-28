using System.Security.Cryptography;
using System.Text;

namespace MatBu.Services.Repository;

/// <summary>
/// The 256 random bits a repository is encrypted with. People see them as the recovery key: 56 characters in groups of four, the last ones of which notice a typing error.
/// Everything else (the key of a file, its salt, the key for what lies on this computer) is derived from them, docs/REPOSITORY-FORMAT.md says how.
/// </summary>
public sealed class RepositoryKey : IEquatable<RepositoryKey>
{
    public const int Size = 32;
    private const int ChecksumLength = 3;
    private const int TextLength = (Size + ChecksumLength) * 8 / 5;
    private const int GroupLength = 4;
    /// <summary>Crockford's: without I, L, O and U, which are mistaken for something else.</summary>
    private const string Characters = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    private readonly byte[] _master;
    private readonly byte[] _saltKey;

    private RepositoryKey(byte[] master)
    {
        _master = master;
        _saltKey = Derive("MatBu salt v1"u8, [], Size);
        Id = Convert.ToHexStringLower(Derive("MatBu key id v1"u8, [], 16));
    }

    /// <summary>Stands readable in "repository.json" and tells which key fits; it says nothing about the key itself.</summary>
    public string Id { get; }

    public static RepositoryKey Create() => new(RandomNumberGenerator.GetBytes(Size));

    public static RepositoryKey FromBytes(ReadOnlySpan<byte> master) =>
        master.Length == Size ? new RepositoryKey(master.ToArray()) : throw new ArgumentException("A key has 32 bytes.", nameof(master));

    /// <summary>
    /// What a person has typed or a file holds; case, spaces, hyphens and lines that begin with "#" do not matter. The message of the error is meant for people and never
    /// quotes the text.
    /// </summary>
    public static RepositoryKey Parse(string? text)
    {
        var digits = new List<int>(TextLength);
        foreach (var character in (text ?? "").Split('\n').Where(line => !line.TrimStart('\uFEFF', ' ', '\t').StartsWith('#')).SelectMany(line => line))
        {
            if (char.IsWhiteSpace(character) || character is '-' or '\uFEFF') continue;
            var digit = Characters.IndexOf(char.ToUpperInvariant(character) switch { 'O' => '0', 'I' or 'L' => '1', var other => other });
            if (digit < 0) throw new FormatException("Der Schlüssel enthält ein Zeichen, das es darin nicht gibt.");
            digits.Add(digit);
        }
        if (digits.Count == 0) throw new FormatException("Bitte den Wiederherstellungsschlüssel eingeben.");
        if (digits.Count != TextLength) throw new FormatException($"Der Schlüssel hat {TextLength} Zeichen, eingegeben sind {digits.Count}.");
        var bytes = new byte[Size + ChecksumLength];
        for (var index = 0; index < digits.Count * 5; index++)
            if ((digits[index / 5] & 16 >> index % 5) != 0) bytes[index / 8] |= (byte)(128 >> index % 8);
        if (!ChecksumOf(bytes.AsSpan(0, Size)).SequenceEqual(bytes.AsSpan(Size))) throw new FormatException("Der Schlüssel enthält einen Tippfehler.");
        return new RepositoryKey(bytes[..Size]);
    }

    /// <summary>The recovery key, for a person and for the way to a Secondary; nobody else ever asks for it.</summary>
    public string ToRecoveryText()
    {
        byte[] bytes = [.. _master, .. ChecksumOf(_master)];
        var text = new StringBuilder();
        for (var index = 0; index < TextLength; index++)
        {
            if (index > 0 && index % GroupLength == 0) text.Append('-');
            var digit = 0;
            for (var bit = index * 5; bit < index * 5 + 5; bit++) digit = digit << 1 | bytes[bit / 8] >> 7 - bit % 8 & 1;
            text.Append(Characters[digit]);
        }
        return text.ToString();
    }

    /// <summary>Which key it is, never the key: this ends up in logs.</summary>
    public override string ToString() => $"RepositoryKey {Id}";

    /// <summary>The same content gives the same salt and so the same file: a write that was interrupted is recognised when it is repeated.</summary>
    internal byte[] SaltOf(ChunkId content) => HMACSHA256.HashData(_saltKey, content.ToArray());

    /// <summary>The key of one file. Its name goes into it, so a file that was put in the place of another cannot be read there.</summary>
    internal byte[] FileKeyOf(ReadOnlySpan<byte> salt, string name) => Derive([.. "MatBu file v1\0"u8, .. Encoding.UTF8.GetBytes(name)], salt, Size);

    /// <summary>The key for what MatBu keeps about the repository on its own computer.</summary>
    internal byte[] LocalKey() => Derive("MatBu local v1"u8, [], Size);

    /// <summary>
    /// A key of its own for the lists of files a computer keeps that only reads or writes the files and does not have the repository open. It opens nothing at the target, and
    /// nobody gets from it to this one.
    /// </summary>
    public RepositoryKey ForState() => new(Derive("MatBu state v1"u8, [], Size));

    private byte[] Derive(ReadOnlySpan<byte> info, ReadOnlySpan<byte> salt, int length)
    {
        var key = new byte[length];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, _master, key, salt, info);
        return key;
    }

    private static ReadOnlySpan<byte> ChecksumOf(ReadOnlySpan<byte> master) => SHA256.HashData([.. "MatBu recovery key v1"u8, .. master]).AsSpan(0, ChecksumLength);

    public bool Equals(RepositoryKey? other) => other is not null && CryptographicOperations.FixedTimeEquals(_master, other._master);
    public override bool Equals(object? obj) => Equals(obj as RepositoryKey);
    public override int GetHashCode() => Id.GetHashCode(StringComparison.Ordinal);
}

/// <summary>
/// Encrypts what this computer keeps about an encrypted repository: often it is the very NAS the repository lies on. Each value is bound to its place, so none can stand
/// in for another.
/// </summary>
public sealed class LocalSeal(RepositoryKey key)
{
    private const byte Version = 1;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private readonly byte[] _key = key.LocalKey();

    /// <summary>Which repository key it comes from.</summary>
    public string KeyId { get; } = key.Id;

    public byte[] Seal(ReadOnlySpan<byte> plain, string place)
    {
        var sealed_ = new byte[1 + NonceLength + plain.Length + TagLength];
        sealed_[0] = Version;
        var nonce = sealed_.AsSpan(1, NonceLength);
        RandomNumberGenerator.Fill(nonce);
        using var cipher = new AesGcm(_key, TagLength);
        cipher.Encrypt(nonce, plain, sealed_.AsSpan(1 + NonceLength, plain.Length), sealed_.AsSpan(1 + NonceLength + plain.Length), Encoding.UTF8.GetBytes(place));
        return sealed_;
    }

    /// <summary>Throws <see cref="InvalidDataException"/> for everything that was not sealed with this key for this place.</summary>
    public byte[] Open(ReadOnlySpan<byte> sealed_, string place)
    {
        if (sealed_.Length < 1 + NonceLength + TagLength || sealed_[0] != Version) throw new InvalidDataException("A sealed value is damaged.");
        var plain = new byte[sealed_.Length - 1 - NonceLength - TagLength];
        using var cipher = new AesGcm(_key, TagLength);
        try { cipher.Decrypt(sealed_.Slice(1, NonceLength), sealed_.Slice(1 + NonceLength, plain.Length), sealed_[^TagLength..], plain, Encoding.UTF8.GetBytes(place)); }
        catch (CryptographicException ex) { throw new InvalidDataException("A sealed value is damaged.", ex); }
        return plain;
    }
}
