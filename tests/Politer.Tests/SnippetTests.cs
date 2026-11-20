using Politer.Core;

namespace Politer.Tests;

public class SnippetTests
{
    [Fact]
    public void Parse_reads_keys_values_and_skips_comments()
    {
        var list = SnippetStore.Parse("# comment\r\n; also\r\n\r\nid=12345678\r\nvpn=\r\nsig=Best regards,\\nAlex\r\nnot a pair\r\n=novalue\r\n");
        Assert.Equal(["id", "vpn", "sig"], list.Select(s => s.Key));
        Assert.Equal("12345678", list[0].Value);
        Assert.True(list[1].IsEmpty);
        Assert.Equal("Best regards,\nAlex", list[2].Value);
    }

    [Fact]
    public void Value_is_everything_after_the_first_equals_sign()
    {
        var s = Assert.Single(SnippetStore.Parse("pwd= a=b=c "));
        Assert.Equal(" a=b=c ", s.Value);
    }

    [Theory]
    [InlineData(@"a\nb", "a\nb")]
    [InlineData(@"a\tb", "a\tb")]
    [InlineData(@"a\\nb", @"a\nb")]       // escaped backslash, not a new line
    [InlineData(@"C:\path\x", @"C:\path\x")] // unknown escapes stay as written
    [InlineData(@"end\", @"end\")]
    public void Unescape(string raw, string expected) => Assert.Equal(expected, SnippetStore.Unescape(raw));

    [Fact]
    public void Save_and_load_round_trip()
    {
        string path = Path.Combine(Path.GetTempPath(), $"politer-snippets-{Guid.NewGuid():N}.ini");
        try
        {
            List<Snippet> input = [new("email", "me@example.com"), new("brb", @"Best regards,\nMe"), new("empty", ""), new("multi", "line1\nline2")];
            SnippetStore.Save(input, path);
            var back = SnippetStore.Load(path);
            Assert.Equal(["email", "brb", "empty", "multi"], back.Select(s => s.Key));
            Assert.Equal("Best regards,\nMe", back[1].Value);
            Assert.Equal(@"line1\nline2", back[3].RawValue); // a real line break is stored as \n
            Assert.StartsWith("# Politer snippets", File.ReadAllText(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Filter_puts_prefix_matches_first()
    {
        List<Snippet> all = [new("pwd_app", "x"), new("vpn_prev", "x"), new("vpn", "x"), new("email", "x")];
        Assert.Equal(["vpn_prev", "vpn"], SnippetStore.Filter(all, "VPN").Select(s => s.Key));
        Assert.Equal(["pwd_app", "vpn_prev", "vpn"], SnippetStore.Filter(all, "p").Select(s => s.Key)); // prefix "p" first, then contains
        Assert.Equal(4, SnippetStore.Filter(all, "  ").Count);
    }
}
