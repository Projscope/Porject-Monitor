using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ProjectMonitor.Core.Incidents;
using ProjectMonitor.Core.Notifications;
using ProjectMonitor.Core.Notifications.Chat;
using ProjectMonitor.Core.Notifications.WebPush;

namespace ProjectMonitor.Tests.Unit;

public class WebPushCryptoTests
{
    private static byte[] B(string s) => Base64Url.DecodeFromChars(s);

    /// <summary>RFC 8291 §5: the published example must encrypt to the published body byte for byte.</summary>
    [Fact]
    public void Encrypt_matches_the_RFC_8291_example()
    {
        var asPublic = B("BP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8");
        using var asKey = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = B("yfWPiYE-n46HLnH0KqZOF1fJJU3MYrct3AELtAQ-oRw"),
            Q = new ECPoint { X = asPublic[1..33], Y = asPublic[33..] },
        });
        var body = WebPushCrypto.Encrypt(Encoding.UTF8.GetBytes("When I grow up, I want to be a watermelon"),
            B("BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4"),
            B("BTBZMqHH6r4Tts7J_aSIgg"), B("DGv6ra1nlYgDCS1FRnbzlw"), asKey);

        Assert.Equal(
            "DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A_yl95bQpu6cVPTpK4Mqgkf1CXztLVBSt2Ks3oZwbuwXPXLWyouBWLVWGNWQexSgSxsj_Qulcy4a-fN",
            Base64Url.EncodeToString(body));
    }

    [Fact]
    public void Encrypt_round_trips_with_fresh_keys_and_salt()
    {
        using var ua = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var auth = RandomNumberGenerator.GetBytes(16);
        var p256dh = Base64Url.EncodeToString(WebPushCrypto.Uncompressed(ua.ExportParameters(false).Q));
        var payload = Encoding.UTF8.GetBytes("""{"title":"INC-001 opened","body":"/pricing.html returns HTTP 500"}""");

        var a = WebPushCrypto.Encrypt(payload, p256dh, Base64Url.EncodeToString(auth));
        var b = WebPushCrypto.Encrypt(payload, p256dh, Base64Url.EncodeToString(auth));
        Assert.NotEqual(a, b);                                                   // new salt and server key each time
        Assert.Equal(payload, WebPushCrypto.Decrypt(a, ua, auth));
        Assert.Equal(payload, WebPushCrypto.Decrypt(b, ua, auth));
    }

    [Fact]
    public void Vapid_header_is_an_ES256_JWT_for_the_push_service_origin_that_verifies_with_the_public_key()
    {
        var (publicKey, privateKey) = WebPushCrypto.CreateVapidKeys();
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var header = WebPushCrypto.VapidAuthorization("https://fcm.googleapis.com/fcm/send/abc:def", "https://pm.example", publicKey, privateKey, now);

        var parts = header.Split(' ', 3);
        Assert.Equal("vapid", parts[0]);
        var jwt = parts[1].TrimEnd(',')["t=".Length..];
        Assert.Equal("k=" + publicKey, parts[2]);

        var segments = jwt.Split('.');
        var claims = JsonDocument.Parse(B(segments[1])).RootElement;
        Assert.Equal("https://fcm.googleapis.com", claims.GetProperty("aud").GetString());
        Assert.Equal("https://pm.example", claims.GetProperty("sub").GetString());
        var exp = DateTimeOffset.FromUnixTimeSeconds(claims.GetProperty("exp").GetInt64());
        Assert.InRange(exp, now.AddHours(1), now.AddHours(24));
        Assert.Equal("ES256", JsonDocument.Parse(B(segments[0])).RootElement.GetProperty("alg").GetString());

        var q = B(publicKey);
        using var ecdsa = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = q[1..33], Y = q[33..] } });
        Assert.True(ecdsa.VerifyData(Encoding.ASCII.GetBytes(segments[0] + "." + segments[1]), B(segments[2]), HashAlgorithmName.SHA256));
        Assert.DoesNotContain(privateKey, header);
    }
}

public class ChatRenderingTests
{
    private static Incident Sample(IncidentStatus status = IncidentStatus.Open) => new()
    {
        Id = Guid.NewGuid(), Number = 7, ProjectId = Guid.NewGuid(), Module = "page-monitoring", CauseKey = "page:x",
        Title = "<!channel> /pricing & more returns HTTP 500", Observed = "HTTP 500", Expected = "HTTP 200",
        OpenedAt = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero), FailureCount = 3, Status = status,
    };

    [Fact]
    public void Slack_text_is_escaped_so_titles_cannot_ping_or_inject_links()
    {
        Assert.Equal("a&lt;b&gt; &amp;c", SlackApi.Escape("a<b> &c"));
        var view = IncidentChatView.From(Sample(), "Shop <prod>", "https://pm.test/p/shop/incidents/7", DateTimeOffset.UtcNow);
        var text = JsonSerializer.Serialize(SlackApi.Blocks(view));
        Assert.DoesNotContain("<!channel>", text);
        Assert.Contains("&lt;!channel&gt;", JsonDocument.Parse(text).RootElement[0].GetProperty("text").GetProperty("text").GetString());
        Assert.Contains("<https://pm.test/p/shop/incidents/7|Open in Project Monitor>", JsonDocument.Parse(text).RootElement[0].GetProperty("text").GetProperty("text").GetString());
    }

    [Fact]
    public void View_shows_buttons_by_state()
    {
        var now = new DateTimeOffset(2026, 12, 20, 10, 30, 0, TimeSpan.Zero);
        var open = IncidentChatView.From(Sample(), "Shop", "l", now);
        Assert.Equal(("Open", true, true), (open.StateLine, open.ShowAcknowledge, open.ShowMute));

        var mutedIncident = Sample();
        mutedIncident.MutedUntil = now.AddMinutes(30);
        mutedIncident.MutedBy = "alice";
        var muted = IncidentChatView.From(mutedIncident, "Shop", "l", now);
        Assert.Equal(("Open · muted until 11:00 UTC", true, false), (muted.StateLine, muted.ShowAcknowledge, muted.ShowMute));
        Assert.Equal("Open", IncidentChatView.From(mutedIncident, "Shop", "l", now.AddHours(1)).StateLine);   // mute expired

        var resolved = IncidentChatView.From(Sample(IncidentStatus.Resolved), "Shop", "l", now);
        Assert.False(resolved.ShowAcknowledge || resolved.ShowMute);
        Assert.StartsWith("✅ INC-007 · Recovered", resolved.PlainText());
    }

    [Fact]
    public void Backoff_doubles_from_15_seconds_and_caps_at_an_hour()
    {
        Assert.Equal([15, 30, 60, 120, 240], Enumerable.Range(1, 5).Select(n => (int)OutboxDispatcher.Backoff(n).TotalSeconds));
        Assert.Equal(TimeSpan.FromHours(1), OutboxDispatcher.Backoff(20));
    }
}
