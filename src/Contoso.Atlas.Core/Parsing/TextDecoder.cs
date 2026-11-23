using System.Text;

namespace Contoso.Atlas.Core.Parsing;

public static class TextDecoder
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];
    private static readonly Encoding Windows1252;

    static TextDecoder()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);   // once, before GetEncoding(1252)
        Windows1252 = Encoding.GetEncoding(1252);
    }

    public static async Task<(string Text, IReadOnlyList<ParseWarning> Warnings)> DecodeAsync(
        Stream source, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        await source.CopyToAsync(buffer, cancellationToken);
        var bytes = buffer.ToArray();
        var start = bytes.AsSpan().StartsWith(Utf8Bom) ? Utf8Bom.Length : 0;

        try
        {
            return (StrictUtf8.GetString(bytes, start, bytes.Length - start), []);
        }
        catch (DecoderFallbackException)
        {
            return (Windows1252.GetString(bytes),
                [new ParseWarning("encoding.fallback-1252", "Invalid UTF-8; decoded as Windows-1252")]);
        }
    }
}
