using System;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SuitAI;

/// <summary>
/// Encryption for one host-client link. The client makes a fresh RSA key pair and sends the public key;
/// the host picks random AES-256 and HMAC-SHA256 keys and returns them encrypted to that public key.
/// Every later message is AES-CBC encrypted, then authenticated with HMAC over direction, counter, IV and
/// ciphertext. Counters only go up, so a copied message cannot be replayed. This stops anyone listening
/// on the network. It does not stop someone who can alter traffic during the key exchange.
/// </summary>
internal sealed class CryptoSession
{
    private const byte FromHost = 1, FromClient = 2;
    private readonly byte[] _enc, _mac;
    private readonly bool _isHost;
    private long _sendSeq;
    private long _recvSeq = -1;

    private CryptoSession(byte[] enc, byte[] mac, bool isHost)
    {
        _enc = enc; _mac = mac; _isHost = isHost;
    }

    // ---------- key exchange ----------

    /// <summary>Client side: a new RSA key pair. Its public half goes to the host.</summary>
    public static RSA NewClientKey()
    {
        // Size given to the constructor: on the game's Mono runtime, setting KeySize after
        // RSA.Create() keeps the default 1024-bit key.
        var rsa = new RSACryptoServiceProvider(2048);
        var bits = rsa.ExportParameters(false).Modulus.Length * 8; // forces generation now, off the main thread
        if (bits < 2048)
        {
            rsa.Dispose();
            throw new CryptographicException($"RSA key is {bits} bits, need 2048.");
        }
        return rsa;
    }

    public static JObject PublicKeyJson(RSA rsa)
    {
        var p = rsa.ExportParameters(false);
        return new JObject { ["n"] = Convert.ToBase64String(p.Modulus), ["e"] = Convert.ToBase64String(p.Exponent) };
    }

    /// <summary>Host side: new session keys, and the same keys encrypted to the client's public key.</summary>
    public static CryptoSession HostAccept(JObject pub, out string sealedKeys)
    {
        var modulus = Convert.FromBase64String((string)pub["n"] ?? "");
        var exponent = Convert.FromBase64String((string)pub["e"] ?? "");
        if (modulus.Length < 256 || modulus.Length > 512) throw new CryptographicException("RSA key must be 2048 to 4096 bits.");
        if (exponent.Length == 0 || exponent.Length > 8) throw new CryptographicException("Bad RSA exponent.");

        var keys = Random(64);
        using (var rsa = RSA.Create())
        {
            rsa.ImportParameters(new RSAParameters { Modulus = modulus, Exponent = exponent });
            sealedKeys = Convert.ToBase64String(rsa.Encrypt(keys, RSAEncryptionPadding.OaepSHA1));
        }
        return new CryptoSession(Slice(keys, 0, 32), Slice(keys, 32, 32), true);
    }

    /// <summary>Client side: opens the host's reply with the private key.</summary>
    public static CryptoSession ClientAccept(RSA rsa, string sealedKeys)
    {
        var keys = rsa.Decrypt(Convert.FromBase64String(sealedKeys ?? ""), RSAEncryptionPadding.OaepSHA1);
        if (keys.Length != 64) throw new CryptographicException("Bad session keys.");
        return new CryptoSession(Slice(keys, 0, 32), Slice(keys, 32, 32), false);
    }

    // ---------- messages ----------

    public JObject Seal(JObject inner)
    {
        var plain = Encoding.UTF8.GetBytes(inner.ToString(Formatting.None));
        var iv = Random(16);
        byte[] cipher;
        using (var aes = NewAes())
        using (var enc = aes.CreateEncryptor(_enc, iv))
            cipher = enc.TransformFinalBlock(plain, 0, plain.Length);
        long seq = ++_sendSeq;
        var mac = Mac(_isHost ? FromHost : FromClient, seq, iv, cipher);
        return new JObject
        {
            ["op"] = "enc",
            ["n"] = seq,
            ["iv"] = Convert.ToBase64String(iv),
            ["c"] = Convert.ToBase64String(cipher),
            ["m"] = Convert.ToBase64String(mac),
        };
    }

    /// <summary>The inner message, or null if it fails the check, was replayed or is out of order.</summary>
    public JObject Open(JObject outer)
    {
        try
        {
            long seq = (long)outer["n"];
            var iv = Convert.FromBase64String((string)outer["iv"]);
            var cipher = Convert.FromBase64String((string)outer["c"]);
            var mac = Convert.FromBase64String((string)outer["m"]);
            if (iv.Length != 16 || seq <= _recvSeq) return null;
            var expected = Mac(_isHost ? FromClient : FromHost, seq, iv, cipher);
            if (!FixedTimeEquals(mac, expected)) return null;

            byte[] plain;
            using (var aes = NewAes())
            using (var dec = aes.CreateDecryptor(_enc, iv))
                plain = dec.TransformFinalBlock(cipher, 0, cipher.Length);
            _recvSeq = seq;
            return JObject.Parse(Encoding.UTF8.GetString(plain));
        }
        catch { return null; }
    }

    private byte[] Mac(byte direction, long seq, byte[] iv, byte[] cipher)
    {
        using var h = new HMACSHA256(_mac);
        var head = new byte[9];
        head[0] = direction;
        var s = BitConverter.GetBytes(seq);
        if (!BitConverter.IsLittleEndian) Array.Reverse(s);
        Buffer.BlockCopy(s, 0, head, 1, 8);
        h.TransformBlock(head, 0, head.Length, null, 0);
        h.TransformBlock(iv, 0, iv.Length, null, 0);
        h.TransformFinalBlock(cipher, 0, cipher.Length);
        return h.Hash;
    }

    private static Aes NewAes()
    {
        var aes = Aes.Create();
        aes.KeySize = 256;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        return aes;
    }

    private static byte[] Random(int n)
    {
        var b = new byte[n];
        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
        return b;
    }

    private static byte[] Slice(byte[] src, int offset, int count)
    {
        var b = new byte[count];
        Buffer.BlockCopy(src, offset, b, 0, count);
        return b;
    }

    private static bool FixedTimeEquals(byte[] a, byte[] b)
    {
        if (a == null || b == null || a.Length != b.Length) return false;
        int diff = 0;
        for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
        return diff == 0;
    }
}
