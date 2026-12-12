using System.Text;
using Jellyfin.Plugin.Trailhead.Dns;
using Xunit;

namespace Jellyfin.Plugin.Trailhead.Tests.Dns;

/// <summary>Reading the DNS-over-HTTPS JSON answers, in the shapes Cloudflare and Google sent live.</summary>
public sealed class PublicDnsTests
{
    private const string Name = "_acme-challenge.home.example.org";

    private static IReadOnlyList<string> Parse(string json) => DohResolver.Parse(Encoding.UTF8.GetBytes(json), Name);

    [Fact]
    public void Cloudflare_quotes_the_text_and_Google_does_not()
    {
        Assert.Equal(new[] { "abc" }, Parse("{\"Status\":0,\"Answer\":[{\"name\":\"" + Name + "\",\"type\":16,\"TTL\":120,\"data\":\"\\\"abc\\\"\"}]}"));
        Assert.Equal(new[] { "abc" }, Parse("{\"Status\":0,\"Answer\":[{\"name\":\"" + Name + ".\",\"type\":16,\"TTL\":120,\"data\":\"abc\"}]}"));
    }

    [Theory]
    [InlineData("\"a\" \"b\"", "ab")]
    [InlineData("\"say \\\"hi\\\"\"", "say \"hi\"")]
    [InlineData("\"back\\\\slash\"", "back\\slash")]
    [InlineData("\"\\065\"", "A")]
    [InlineData("plain text", "plain text")]
    public void Quoted_strings_are_joined_and_unescaped(string data, string text)
    {
        Assert.Equal(text, DohResolver.TxtData(data));
    }

    [Fact]
    public void Records_for_another_name_or_type_are_ignored()
    {
        var json = "{\"Status\":0,\"Answer\":[{\"name\":\"other.example.org\",\"type\":16,\"data\":\"x\"},{\"name\":\"" + Name + "\",\"type\":5,\"data\":\"y\"},{\"name\":\"" + Name.ToUpperInvariant() + "\",\"type\":16,\"data\":\"z\"}]}";

        Assert.Equal(new[] { "z" }, Parse(json));
    }

    [Fact]
    public void No_such_name_is_an_empty_answer_and_SERVFAIL_is_an_error()
    {
        Assert.Empty(Parse("{\"Status\":3,\"Authority\":[]}"));
        Assert.Throws<InvalidOperationException>(() => Parse("{\"Status\":2}"));
    }

    [Fact]
    public void An_answer_with_no_status_is_an_error_not_an_empty_answer()
    {
        Assert.Throws<FormatException>(() => Parse("{}"));
        Assert.Throws<FormatException>(() => Parse("[]"));
    }

    [Fact]
    public void The_defaults_are_Cloudflare_and_Google_over_HTTPS_and_Google_gets_no_part_of_the_address()
    {
        Assert.Equal(new[] { "https://cloudflare-dns.com/dns-query", "https://dns.google/resolve" }, PublicResolver.Defaults.Select(r => r.Endpoint.AbsoluteUri));
        Assert.Equal("&edns_client_subnet=0.0.0.0/0", PublicResolver.Defaults[1].ExtraQuery);
    }
}
