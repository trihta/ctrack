using System.Security.Cryptography;
using System.Text;

namespace Ctrack.Core;

/// <summary>A sealed secret can't be opened: another key, another purpose, or damaged.</summary>
public sealed class SealBrokenException(string message) : Exception(message);

/// <summary>
/// Secrets that one program writes and only another can read. The console seals the secret of a sign-in method with the public half
/// of a key pair; the private half is in the API only. So whoever takes over the console can't open what was saved before.
/// ECDH on P-256 with a new key for every secret, HKDF-SHA256, AES-256-GCM. What the secret is for is authenticated with it, so it
/// can't be moved to a method that would send it somewhere else.
/// </summary>
public static class SealedBox
{
    private const byte Version = 1;
    private const int KeyIdSize = 4, PointSize = 65, NonceSize = 12, TagSize = 16, Head = 1 + KeyIdSize + PointSize + NonceSize;

    /// <param name="publicKey">SubjectPublicKeyInfo in base64 (CTRACK_SIGNIN_PUBLIC_KEY).</param>
    public static byte[] Seal(string publicKey, string secret, string purpose)
    {
        using var theirs = ReadPublic(publicKey);
        using var once = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var plain = Encoding.UTF8.GetBytes(secret);
        var box = new byte[Head + plain.Length + TagSize];
        box[0] = Version;
        KeyId(theirs).CopyTo(box, 1);
        Point(once).CopyTo(box, 1 + KeyIdSize);
        var nonce = box.AsSpan(1 + KeyIdSize + PointSize, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        var key = Key(once, theirs, box.AsSpan(1 + KeyIdSize, PointSize).ToArray(), Point(theirs));
        using (var aes = new AesGcm(key, TagSize)) aes.Encrypt(nonce, plain, box.AsSpan(Head, plain.Length), box.AsSpan(Head + plain.Length), Encoding.UTF8.GetBytes(purpose));
        CryptographicOperations.ZeroMemory(key);
        CryptographicOperations.ZeroMemory(plain);
        return box;
    }

    public static string Open(ECDiffieHellman mine, byte[] box, string purpose)
    {
        if (box.Length < Head + TagSize || box[0] != Version) throw new SealBrokenException("damaged");
        if (!box.AsSpan(1, KeyIdSize).SequenceEqual(KeyId(mine))) throw new SealBrokenException("sealed for another key");
        var point = box.AsSpan(1 + KeyIdSize, PointSize).ToArray();
        var plain = new byte[box.Length - Head - TagSize];
        try
        {
            if (point[0] != 4) throw new SealBrokenException("damaged");
            using var once = ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = point[1..33], Y = point[33..65] } });
            var key = Key(mine, once, point, Point(mine));
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(box.AsSpan(1 + KeyIdSize + PointSize, NonceSize), box.AsSpan(Head, plain.Length), box.AsSpan(Head + plain.Length), plain, Encoding.UTF8.GetBytes(purpose));
            CryptographicOperations.ZeroMemory(key);
        }
        catch (CryptographicException) { throw new SealBrokenException("damaged, or meant for something else"); }
        return Encoding.UTF8.GetString(plain);
    }

    /// <summary>Whether this is the public half of a key pair as ensure-settings.sh makes it.</summary>
    public static bool IsPublicKey(string? publicKey)
    {
        try { using var key = ReadPublic(publicKey ?? ""); return true; }
        catch (Exception e) when (e is CryptographicException or FormatException) { return false; }
    }

    /// <summary>The private half (PKCS#8 in base64, CTRACK_SIGNIN_KEY).</summary>
    public static ECDiffieHellman ReadPrivate(string privateKey) => Read(k => k.ImportPkcs8PrivateKey(Convert.FromBase64String(privateKey.Trim()), out _));
    private static ECDiffieHellman ReadPublic(string publicKey) => Read(k => k.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey.Trim()), out _));

    private static ECDiffieHellman Read(Action<ECDiffieHellman> import)
    {
        var key = ECDiffieHellman.Create();
        try
        {
            import(key);
            if (key.KeySize != 256) throw new CryptographicException("not a key on P-256");
            return key;
        }
        catch { key.Dispose(); throw; }
    }

    private static byte[] Key(ECDiffieHellman mine, ECDiffieHellman theirs, byte[] oncePoint, byte[] fixedPoint)
    {
        var shared = mine.DeriveRawSecretAgreement(theirs.PublicKey);
        try { return HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, salt: [.. oncePoint, .. fixedPoint], info: "ctrack sealed box 1"u8.ToArray()); }
        finally { CryptographicOperations.ZeroMemory(shared); }
    }

    private static byte[] Point(ECDiffieHellman key)
    {
        var q = key.ExportParameters(false).Q;
        return [4, .. q.X!, .. q.Y!];
    }

    private static byte[] KeyId(ECDiffieHellman key) => SHA256.HashData(Point(key))[..KeyIdSize];
}
