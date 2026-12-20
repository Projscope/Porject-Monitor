using ProjectMonitor.Core.AiAccess;

namespace ProjectMonitor.Tests.Unit;

public class AiTokenFormatTests
{
    [Fact]
    public void Created_tokens_parse_and_verify_only_against_their_own_hash()
    {
        var (id, secret, token) = AiTokenFormat.Create();
        Assert.Matches("^pm_[a-z0-9]{12}_[A-Za-z0-9_-]{43}$", token);
        Assert.True(AiTokenFormat.TryParse(token, out var parsedId, out var parsedSecret));
        Assert.Equal((id, secret), (parsedId, parsedSecret));
        Assert.True(AiTokenFormat.Verify(parsedSecret, AiTokenFormat.Hash(secret)));
        Assert.False(AiTokenFormat.Verify(AiTokenFormat.Create().Secret, AiTokenFormat.Hash(secret)));
        Assert.NotEqual(token, AiTokenFormat.Create().Token);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("pm_short_secret")]
    [InlineData("xx_abcdefghijkl_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("pm_ABCDEFGHIJKL_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]   // upper-case ID
    [InlineData("pm_abcdefghijkl-AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]   // wrong separator
    [InlineData("pm_abcdefghijkl_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]   // padding is not Base64Url
    public void Malformed_tokens_are_rejected(string? token) => Assert.False(AiTokenFormat.TryParse(token, out _, out _));
}
