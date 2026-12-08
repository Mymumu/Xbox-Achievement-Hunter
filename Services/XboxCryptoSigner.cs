using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace XboxAchievementHunter.Services;

/// <summary>
/// Implements Xbox Live Proof-of-Possession (ECDSA P-256 / ES256) request signing
/// for device authentication and SISU authorization.
/// </summary>
public sealed class XboxCryptoSigner : IDisposable
{
    private readonly ECDsa _ecdsa;
    public object ProofKey { get; }

    public XboxCryptoSigner()
    {
        _ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var p = _ecdsa.ExportParameters(false);
        ProofKey = new
        {
            kty = "EC",
            x = Base64UrlEncode(p.Q.X ?? Array.Empty<byte>()),
            y = Base64UrlEncode(p.Q.Y ?? Array.Empty<byte>()),
            crv = "P-256",
            alg = "ES256",
            use = "sig"
        };
    }

    public string SignPostRequest(string requestUrl, string authorizationToken, string jsonBody)
    {
        var pathAndQuery = new Uri(requestUrl).PathAndQuery;
        ulong winTimestamp = GetWindowsTimestamp();

        byte[] policyBytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(policyBytes, 1);

        byte[] timeBytes = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(timeBytes, winTimestamp);

        using var ms = new MemoryStream();
        ms.Write(policyBytes);
        ms.WriteByte(0);
        ms.Write(timeBytes);
        ms.WriteByte(0);

        WriteNullTerminatedUtf8(ms, "POST");
        WriteNullTerminatedUtf8(ms, pathAndQuery);
        WriteNullTerminatedUtf8(ms, authorizationToken);
        WriteNullTerminatedUtf8(ms, jsonBody);

        byte[] dataToSign = ms.ToArray();
        byte[] sig = _ecdsa.SignData(
            dataToSign,
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        byte[] header = new byte[12 + sig.Length];
        policyBytes.CopyTo(header, 0);
        timeBytes.CopyTo(header, 4);
        sig.CopyTo(header, 12);

        return Convert.ToBase64String(header);
    }

    private static void WriteNullTerminatedUtf8(Stream s, string value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            s.Write(bytes);
        }
        s.WriteByte(0);
    }

    private static ulong GetWindowsTimestamp()
    {
        ulong unixSeconds = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return (unixSeconds + 11644473600UL) * 10000000UL;
    }

    private static string Base64UrlEncode(byte[] bytes)
    {
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    public void Dispose()
    {
        _ecdsa.Dispose();
    }
}
