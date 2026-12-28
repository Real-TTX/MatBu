using System.Text;
using MatBu.Services.Repository;

namespace MatBu.Tests.Repository;

public class RepositoryKeyTests
{
    /// <summary>The key 00 01 02 … 1f and its recovery key, worked out by another program after docs/REPOSITORY-FORMAT.md.</summary>
    internal static readonly RepositoryKey Known = RepositoryKey.FromBytes([.. Enumerable.Range(0, 32).Select(value => (byte)value)]);
    private const string KnownText = "000G-40R4-0M30-E209-185G-R38E-1W81-24GK-2GAH-C5RR-34D1-P70X-3RFS-0W7N";

    [Fact]
    public void The_recovery_key_looks_as_it_is_described()
    {
        Assert.Equal(KnownText, Known.ToRecoveryText());
        Assert.Equal("f4af743801306fa5ec41cccbdfcf426a", Known.Id);
    }

    [Fact]
    public void Every_key_comes_back_from_its_text_and_no_two_are_alike()
    {
        var keys = Enumerable.Range(0, 200).Select(_ => RepositoryKey.Create()).ToList();
        Assert.All(keys, key => Assert.Equal(key, RepositoryKey.Parse(key.ToRecoveryText())));
        Assert.Equal(200, keys.Select(key => key.Id).Distinct().Count());
    }

    [Theory]
    [InlineData("000g40r40m30e209185gr38e1w8124gk2gahc5rr34d1p70x3rfs0w7n")]
    [InlineData("  OOOG 4OR4-oM30 E2O9-l85G R38E-iW8L 24GK 2GAH C5RR 34D1 P70X 3RFS 0W7N \r\n")]
    [InlineData("\uFEFF# Wiederherstellungsschlüssel für „NAS“\r\n# Kennung: 123\r\n000G-40R4-0M30-E209-185G-R38E-1W81\r\n24GK-2GAH-C5RR-34D1-P70X-3RFS-0W7N\r\n")]
    public void How_somebody_writes_it_down_does_not_matter(string text) => Assert.Equal(Known, RepositoryKey.Parse(text));

    [Fact]
    public void A_typing_error_is_noticed_at_every_place_and_the_message_does_not_repeat_the_key()
    {
        for (var index = 0; index < KnownText.Length; index++)
        {
            if (KnownText[index] == '-') continue;
            var text = new StringBuilder(KnownText) { [index] = KnownText[index] == 'A' ? 'B' : 'A' }.ToString();
            var error = Assert.Throws<FormatException>(() => RepositoryKey.Parse(text));
            Assert.Equal("Der Schlüssel enthält einen Tippfehler.", error.Message);
        }
        Assert.Contains("55", Assert.Throws<FormatException>(() => RepositoryKey.Parse(KnownText[1..])).Message);
        Assert.Contains("Zeichen, das es darin nicht gibt", Assert.Throws<FormatException>(() => RepositoryKey.Parse(KnownText.Replace('G', 'U'))).Message);
        Assert.Contains("Bitte", Assert.Throws<FormatException>(() => RepositoryKey.Parse(" ")).Message);
        Assert.Contains("Bitte", Assert.Throws<FormatException>(() => RepositoryKey.Parse(null)).Message);
    }

    [Fact]
    public void Neither_the_key_nor_a_target_with_it_shows_it_in_a_log()
    {
        var target = new RepositoryTarget { Encrypted = true, Key = KnownText, Location = "/ziel" };
        foreach (var text in new[] { $"{Known}", $"{target}", $"{new { Known, target }}" })
        {
            Assert.DoesNotContain("000G", text);
            Assert.DoesNotContain("000102", text.ToLowerInvariant());
        }
    }

    [Fact]
    public void A_sealed_value_opens_only_with_its_key_and_in_its_place()
    {
        var seal = new LocalSeal(Known);
        var sealed_ = seal.Seal("Gehälter 2026.xlsx"u8, "info/1");
        Assert.Equal("Gehälter 2026.xlsx", Encoding.UTF8.GetString(seal.Open(sealed_, "info/1")));
        Assert.Equal(-1, sealed_.AsSpan().IndexOf("2026"u8));
        Assert.NotEqual(sealed_, seal.Seal("Gehälter 2026.xlsx"u8, "info/1"));
        Assert.Throws<InvalidDataException>(() => seal.Open(sealed_, "info/2"));
        Assert.Throws<InvalidDataException>(() => new LocalSeal(RepositoryKey.Create()).Open(sealed_, "info/1"));
        Assert.Throws<InvalidDataException>(() => seal.Open(sealed_.AsSpan(0, 20), "info/1"));
        for (var index = 0; index < sealed_.Length; index++)
        {
            var changed = (byte[])sealed_.Clone();
            changed[index] ^= 1;
            Assert.Throws<InvalidDataException>(() => seal.Open(changed, "info/1"));
        }
    }
}
