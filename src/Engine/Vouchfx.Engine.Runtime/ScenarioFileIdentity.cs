// Vouchfx.Engine.Runtime — ScenarioFileIdentity (§14).
//
// The one value that carries a suite file's identity from the caller that read it to the
// `scenario-started` line. It can be created only through Create, which owns both wire rules
// (a relative path, a hash of the raw bytes), so no caller can put a rooted host path on the wire.

using System.Security.Cryptography;

namespace Vouchfx.Engine.Runtime;

/// <summary>
/// The identity of the suite file a scenario came from, as recorded in the <c>file</c> and
/// <c>contentHash</c> fields of its <c>scenario-started</c> event.
/// </summary>
public sealed record ScenarioFileIdentity
{
    private ScenarioFileIdentity(string file, string contentHash)
    {
        File = file;
        ContentHash = contentHash;
    }

    /// <summary>
    /// The file's path relative to the root the run was given, with <c>/</c> separators, or the
    /// file name alone when the file is not under that root.
    /// </summary>
    public string File { get; }

    /// <summary><c>sha256:</c> followed by the lower-case hexadecimal SHA-256 of the file's bytes.</summary>
    public string ContentHash { get; }

    /// <summary>Creates the identity of one suite file.</summary>
    /// <param name="rootDirectory">
    /// The directory the run was given; for a run over a single file, that file's own directory.
    /// </param>
    /// <param name="absoluteFilePath">The absolute path of the suite file.</param>
    /// <param name="content">
    /// The file's raw bytes. Not its decoded text: decoding drops a byte order mark, and the hash
    /// would then differ from the one <c>sha256sum</c> prints for the file.
    /// </param>
    /// <returns>The file's identity.</returns>
    public static ScenarioFileIdentity Create(
        string rootDirectory, string absoluteFilePath, ReadOnlySpan<byte> content)
    {
        ArgumentException.ThrowIfNullOrEmpty(rootDirectory);
        ArgumentException.ThrowIfNullOrEmpty(absoluteFilePath);

        return new ScenarioFileIdentity(
            ToRecordedPath(Path.GetRelativePath(rootDirectory, absoluteFilePath)),
            "sha256:" + Convert.ToHexStringLower(SHA256.HashData(content)));
    }

    /// <summary>
    /// Turns the result of <see cref="Path.GetRelativePath(string, string)"/> into the recorded
    /// path: <c>/</c> separators, and the file name alone when the result leaves the root.
    /// </summary>
    /// <remarks>
    /// <see cref="Path.GetRelativePath(string, string)"/> returns its second argument unchanged when
    /// the two paths are on different Windows drives. The rooted forms are matched on the text, not
    /// with <see cref="Path.IsPathRooted(string)"/>, whose answer for <c>D:\x</c> depends on the
    /// operating system that runs it.
    /// </remarks>
    internal static string ToRecordedPath(string relativePath)
    {
        var path = relativePath.Replace('\\', '/');

        var leavesRoot = path.StartsWith('/')
            || (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':')
            || path == ".."
            || path.StartsWith("../", StringComparison.Ordinal);

        return leavesRoot ? path[(path.LastIndexOf('/') + 1)..] : path;
    }
}
