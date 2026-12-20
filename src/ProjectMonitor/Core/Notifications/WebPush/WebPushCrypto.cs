using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ProjectMonitor.Core.Notifications.WebPush;

/// <summary>
/// Standard Web Push without a vendor SDK: VAPID authentication (RFC 8292, ES256 JWT) and message encryption
/// with the "aes128gcm" content coding (RFC 8188 + RFC 8291), using only .NET's built-in cryptography.
/// </summary>
public static class WebPushCrypto
{
    private const int RecordSize = 4096;

    public static (string PublicKey, string PrivateKey) CreateVapidKeys()
    {
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var p = ec.ExportParameters(includePrivateParameters: true);
        return (Base64Url.EncodeToString(Uncompressed(p.Q)), Base64Url.EncodeToString(p.D!));
    }

    /// <summary>The Authorization header value for one push service (RFC 8292 "vapid" scheme).</summary>
    public static string VapidAuthorization(string endpoint, string subject, string publicKey, string privateKey, DateTimeOffset now)
    {
        var audience = new Uri(endpoint).GetLeftPart(UriPartial.Authority);
        var header = Base64Url.EncodeToString("""{"typ":"JWT","alg":"ES256"}"""u8);
        var claims = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new
        {
            aud = audience,
            exp = now.AddHours(12).ToUnixTimeSeconds(),
            sub = subject,
        }));
        var signingInput = $"{header}.{claims}";

        var q = Base64Url.DecodeFromChars(publicKey);
        using var ec = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = Base64Url.DecodeFromChars(privateKey),
            Q = new ECPoint { X = q[1..33], Y = q[33..65] },
        });
        // .NET signs in the IEEE P1363 (r || s) form JWS requires.
        var signature = ec.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256);
        return $"vapid t={signingInput}.{Base64Url.EncodeToString(signature)}, k={publicKey}";
    }

    /// <summary>Encrypts a payload for one subscription (keys as given by the browser, base64url).</summary>
    public static byte[] Encrypt(ReadOnlySpan<byte> payload, string p256dh, string auth)
    {
        using var asKey = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        return Encrypt(payload, Base64Url.DecodeFromChars(p256dh), Base64Url.DecodeFromChars(auth), RandomNumberGenerator.GetBytes(16), asKey);
    }

    /// <summary>RFC 8291 section 3.4, with the salt and the sender key supplied (for the RFC test vector).</summary>
    internal static byte[] Encrypt(ReadOnlySpan<byte> payload, byte[] uaPublic, byte[] authSecret, byte[] salt, ECDiffieHellman asKey)
    {
        if (uaPublic.Length != 65 || uaPublic[0] != 0x04) throw new ArgumentException("p256dh must be an uncompressed P-256 point");
        if (authSecret.Length != 16) throw new ArgumentException("auth must be 16 bytes");
        if (payload.Length > RecordSize - 16 - 1 - 86) throw new ArgumentException("payload too large for one record");

        var asPublic = Uncompressed(asKey.ExportParameters(false).Q);
        var (cek, nonce) = DeriveKeys(asKey, uaPublic, uaPublic, asPublic, authSecret, salt);

        var plaintext = new byte[payload.Length + 1];
        payload.CopyTo(plaintext);
        plaintext[^1] = 0x02; // last-record padding delimiter
        var body = new byte[16 + 4 + 1 + 65 + plaintext.Length + 16];
        salt.CopyTo(body, 0);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(16), RecordSize);
        body[20] = 65;
        asPublic.CopyTo(body, 21);
        using var gcm = new AesGcm(cek, 16);
        gcm.Encrypt(nonce, plaintext, body.AsSpan(86, plaintext.Length), body.AsSpan(86 + plaintext.Length, 16));
        return body;
    }

    /// <summary>The user agent's side: used by the test push service to prove messages decrypt.</summary>
    public static byte[] Decrypt(byte[] body, ECDiffieHellman uaKey, byte[] authSecret)
    {
        var salt = body[..16];
        var idLen = body[20];
        var asPublic = body[21..(21 + idLen)];
        var uaPublic = Uncompressed(uaKey.ExportParameters(false).Q);
        var (cek, nonce) = DeriveKeys(uaKey, asPublic, uaPublic, asPublic, authSecret, salt);
        var start = 21 + idLen;
        var cipher = body[start..^16];
        var plaintext = new byte[cipher.Length];
        using var gcm = new AesGcm(cek, 16);
        gcm.Decrypt(nonce, cipher, body[^16..], plaintext);
        var end = Array.LastIndexOf(plaintext, (byte)0x02);
        return plaintext[..end];
    }

    private static (byte[] Cek, byte[] Nonce) DeriveKeys(ECDiffieHellman ownKey, byte[] peerPublic, byte[] uaPublic, byte[] asPublic,
        byte[] authSecret, byte[] salt)
    {
        using var peer = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = peerPublic[1..33], Y = peerPublic[33..65] },
        });
        var ecdhSecret = ownKey.DeriveRawSecretAgreement(peer.PublicKey);

        // IKM = HKDF(auth_secret, ecdh_secret, "WebPush: info" || 0x00 || ua_public || as_public, 32)
        byte[] keyInfo = [.. "WebPush: info"u8, 0x00, .. uaPublic, .. asPublic, 0x01];
        var ikm = HMACSHA256.HashData(HMACSHA256.HashData(authSecret, ecdhSecret), keyInfo);
        var prk = HMACSHA256.HashData(salt, ikm);
        byte[] cekInfo = [.. "Content-Encoding: aes128gcm"u8, 0x00, 0x01];
        byte[] nonceInfo = [.. "Content-Encoding: nonce"u8, 0x00, 0x01];
        var cek = HMACSHA256.HashData(prk, cekInfo)[..16];
        var nonce = HMACSHA256.HashData(prk, nonceInfo)[..12];
        return (cek, nonce);
    }

    internal static byte[] Uncompressed(ECPoint q) => [0x04, .. q.X!, .. q.Y!];
}
