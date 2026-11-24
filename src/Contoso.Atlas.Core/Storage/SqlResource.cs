namespace Contoso.Atlas.Core.Storage;

/// <summary>Reads a .sql file embedded in Contoso.Atlas.Core under its repository-relative path inside the project.</summary>
public static class SqlResource
{
    /// <param name="path">For example "Storage/PostgreSql/schema.sql".</param>
    public static string Read(string path)
    {
        using var stream = typeof(SqlResource).Assembly.GetManifestResourceStream(path)
            ?? throw new InvalidOperationException($"The embedded SQL resource '{path}' is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
