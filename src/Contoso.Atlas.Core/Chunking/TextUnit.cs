namespace Contoso.Atlas.Core.Chunking;

public sealed record TextUnit(
    string Id,                          // 16 hex chars, Section 6.4
    string DocumentId,                  // DOC-…, exactly one document
    int ChunkIndex,                     // position within the document
    string Text,                        // normalized; what the model reads
    string ContentHash,                 // SHA-256 of Text, lowercase hex
    int TokenCount,                     // tiktoken count of Text
    int OverlapTokens,                  // tokens carried from the previous unit
    IReadOnlyList<string> SectionPaths, // heading paths, "Heading > Subheading"
    int? FirstPage,                     // PDF only
    int? LastPage,
    string AclGroup,                    // inherited from the document
    string ChunkerVersion);
