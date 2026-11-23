using System.Security.Cryptography;
using System.Text;

namespace Contoso.Atlas.Core.Chunking;

public static class TextUnitId
{
    public static string ContentHash(string normalizedText) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedText)));

    public static string Create(string documentId, int chunkIndex, string contentHash) =>
        Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes($"{documentId}:{chunkIndex}:{contentHash}")))[..16];
}
