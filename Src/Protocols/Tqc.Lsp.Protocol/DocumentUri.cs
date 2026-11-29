namespace Tqc.Lsp.Protocol;

/// <summary>Conversion between the `file:` URIs of the protocol and the paths of the file system.</summary>
public static class DocumentUri
{
    public static string ToPath(string uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.IsFile ? parsed.LocalPath : uri;

    public static string FromPath(string path) => new Uri(Path.GetFullPath(path)).AbsoluteUri;
}
