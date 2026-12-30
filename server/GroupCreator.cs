using System.Security.Cryptography;
using Microsoft.Extensions.Caching.Memory;

// A missing enrollment disables creation, while existing memberships remain usable.
internal sealed class GroupCreator : IDisposable
{
    private readonly ECDsa? publicKey;
    private readonly MemoryCache challenges = new(new MemoryCacheOptions { SizeLimit = 512 });

    public GroupCreator(string path)
    {
        if (!File.Exists(path)) return;
        var data = File.ReadAllBytes(path);
        publicKey = ECDsa.Create();
        publicKey.ImportSubjectPublicKeyInfo(data, out int length);
        if (length != data.Length || publicKey.KeySize != 256)
            throw new InvalidDataException("Invalid creator.pub. Use the enrolled PC's public key.");
    }

    public IResult Issue()
    {
        if (publicKey == null) return Results.StatusCode(403);
        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        challenges.Set(nonce, true, new MemoryCacheEntryOptions
        {
            Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(2)
        });
        return Results.Text(nonce);
    }

    public bool Verify(HttpContext context)
    {
        if (publicKey == null) return false;
        string proof = context.Request.Headers["X-ClipIt-Creator"].ToString();
        if (proof.Length != 153 || proof[64] != '.') return false;
        string nonce = proof[..64];
        lock (challenges)
        {
            if (!challenges.TryGetValue(nonce, out _)) return false;
            Span<byte> signature = stackalloc byte[64];
            if (!Convert.TryFromBase64String(proof[65..], signature, out int size) || size != signature.Length)
                return false;
            if (!publicKey.VerifyData(Convert.FromHexString(nonce), signature, HashAlgorithmName.SHA256))
                return false;
            challenges.Remove(nonce);
            return true;
        }
    }

    public void Dispose()
    {
        publicKey?.Dispose();
        challenges.Dispose();
    }
}
