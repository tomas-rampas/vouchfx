using System.Text.Json;
using System.Text.RegularExpressions;
using Vouchfx.Engine.Abstractions.Reproducibility;
using Vouchfx.Engine.Orchestration.Environments;

namespace Vouchfx.Engine.Orchestration;

/// <summary>One container to look up.</summary>
/// <param name="ContainerId">The full container id; an id of any other form is not looked up.</param>
/// <param name="DeclaredReference">
/// The image reference the topology declared, or <see langword="null"/> to use the one the
/// container was configured with.
/// </param>
internal sealed record ImageDigestSource(string ContainerId, string? DeclaredReference = null);

/// <summary>
/// Finds the registry digest of each container's image, for the reproducibility envelope.
/// </summary>
/// <remarks>
/// <para>
/// The lookup is best effort and bounded: a missing CLI, a failed command, unreadable output or an
/// expired budget leaves an image without a digest and never fails the topology start. Only the
/// caller's own cancellation propagates.
/// </para>
/// <para>
/// After a failure, an image with a declared reference stays listed, without a digest unless the
/// reference carries its own. A container whose reference was to come from the failed inspection is
/// left out, and a failed container listing gives an empty list.
/// </para>
/// <para>
/// The commands select single fields. A container's whole inspection document holds its environment
/// variables, and so its credentials.
/// </para>
/// </remarks>
internal sealed partial class ImageDigestResolver
{
    // One JSON array per inspected object, one object per line, in argument order.
    private const string ContainerTemplate = "[{{json .Config.Image}},{{json .Image}}]";
    private const string ImageTemplate = "[{{json .Id}},{{json .RepoDigests}}]";
    internal static readonly TimeSpan DefaultBudget = TimeSpan.FromSeconds(10);

    private readonly IComposeProcess _process;
    private readonly string _directory;
    private readonly IReadOnlyDictionary<string, string> _environment;
    private readonly TimeSpan _budget;

    internal ImageDigestResolver(IComposeProcess process, string directory,
        IReadOnlyDictionary<string, string> environment, TimeSpan? budget = null)
    {
        _process = process;
        _directory = directory;
        _environment = environment;
        _budget = budget ?? DefaultBudget;
    }

    internal Task<IReadOnlyList<ContainerImageDigest>> ResolveAsync(
        IReadOnlyCollection<ImageDigestSource> containers, CancellationToken cancellationToken)
        => ResolveAsync(_ => Task.FromResult(containers), cancellationToken);

    /// <param name="listContainers">
    /// Lists the containers. It runs inside the budget, and its failure is contained like any other.
    /// </param>
    /// <param name="cancellationToken">The caller's token.</param>
    internal async Task<IReadOnlyList<ContainerImageDigest>> ResolveAsync(
        Func<CancellationToken, Task<IReadOnlyCollection<ImageDigestSource>>> listContainers,
        CancellationToken cancellationToken)
    {
        var images = new List<Entry>();
        using (var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            budget.CancelAfter(_budget);
            try
            {
                images.AddRange((await listContainers(budget.Token).ConfigureAwait(false)).Select(Entry.For));
                await InspectContainersAsync(images, budget.Token).ConfigureAwait(false);
                await InspectImagesAsync(images, budget.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Best effort: keep what is known. Checked on the token rather than the exception
                // type, because the CLI adapter can replace a cancellation with its own failure.
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        return images
            .Where(image => image.Reference is not null)
            .Select(image => new ContainerImageDigest(image.Reference!, image.Digest))
            .Distinct()
            .OrderBy(image => image.Reference, StringComparer.Ordinal)
            .ThenBy(image => image.Digest, StringComparer.Ordinal)
            .ToArray();
    }

    private async Task InspectContainersAsync(List<Entry> images, CancellationToken ct)
    {
        var pending = images.Where(image => !image.IsPinned && ContainerId().IsMatch(image.ContainerId)).ToArray();
        var rows = await InspectAsync("container", ContainerTemplate,
            pending.Select(image => image.ContainerId).ToArray(), ct).ConfigureAwait(false);
        for (var index = 0; index < pending.Length; index++)
        {
            pending[index].SetReference(pending[index].Reference ?? rows[index][0].GetString());
            pending[index].ImageId = rows[index][1].GetString();
        }
    }

    private async Task InspectImagesAsync(List<Entry> images, CancellationToken ct)
    {
        var pending = images
            .Where(image => !image.IsPinned && image.ImageId is { } id && Sha256Digest().IsMatch(id))
            .ToArray();
        var rows = await InspectAsync("image", ImageTemplate,
            pending.Select(image => image.ImageId!).Distinct(StringComparer.Ordinal).ToArray(), ct).ConfigureAwait(false);
        foreach (var row in rows)
        {
            var id = row[0].GetString();
            var digests = row[1].ValueKind == JsonValueKind.Null
                ? Array.Empty<string?>()
                : row[1].EnumerateArray().Select(digest => digest.GetString()).ToArray();
            foreach (var image in pending.Where(image => image.ImageId == id))
            {
                image.Digest = FindDigest(image.Reference, digests);
            }
        }
    }

    private async Task<JsonElement[]> InspectAsync(string kind, string template, string[] ids, CancellationToken ct)
    {
        if (ids.Length == 0) return Array.Empty<JsonElement>();

        var command = new[] { kind, "inspect", "--format", template }.Concat(ids).ToArray();
        var result = await _process.RunAsync(command, _directory, _environment, ct).ConfigureAwait(false);
        if (result.ExitCode != 0) throw new InvalidOperationException("Image inspection failed.");

        var rows = result.Output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line))
            .ToArray();
        if (rows.Length != ids.Length
            || rows.Any(row => row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != 2))
        {
            throw new InvalidOperationException("Image inspection output was malformed.");
        }

        return rows;
    }

    /// <summary>
    /// The digest recorded for the reference's own repository. Another repository's digest, or the
    /// local image id, would name something the author did not ask for.
    /// </summary>
    private static string? FindDigest(string? reference, IEnumerable<string?> repositoryDigests)
        => TryParse(reference) is not { } wanted
            ? null
            : repositoryDigests
                .Select(TryParse)
                .Where(found => found is { } candidate
                    && FamiliarName(candidate.Repository) == FamiliarName(wanted.Repository))
                .Select(found => Accepted(found!.Value.Digest))
                .Where(digest => digest is not null)
                .Order(StringComparer.Ordinal)
                .FirstOrDefault();

    // Docker Hub's official images have several spellings, such as postgres, library/postgres and
    // docker.io/library/postgres.
    private static string FamiliarName(string repository)
        => WithoutPrefix(WithoutPrefix(repository, "docker.io/"), "library/");

    private static string WithoutPrefix(string value, string prefix)
        => value.StartsWith(prefix, StringComparison.Ordinal) ? value[prefix.Length..] : value;

    private static ImageReference? TryParse(string? reference)
    {
        try { return reference is null ? null : ImageReferenceParser.Parse(reference); }
        catch (ArgumentException) { return null; }
    }

    private static string? Accepted(string? digest)
        => digest is not null && Sha256Digest().IsMatch(digest) ? digest : null;

    [GeneratedRegex(@"\A[a-f0-9]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ContainerId();

    [GeneratedRegex(@"\Asha256:[a-f0-9]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Digest();

    private sealed class Entry
    {
        internal required string ContainerId { get; init; }
        internal string? Reference { get; private set; }
        internal string? ImageId { get; set; }
        internal string? Digest { get; set; }

        /// <summary>Whether the reference names its own digest, so there is nothing to look up.</summary>
        internal bool IsPinned { get; private set; }

        internal static Entry For(ImageDigestSource source)
        {
            var entry = new Entry { ContainerId = source.ContainerId };
            entry.SetReference(source.DeclaredReference);
            return entry;
        }

        internal void SetReference(string? reference)
        {
            Reference = string.IsNullOrWhiteSpace(reference) ? null : reference;
            var digest = TryParse(Reference)?.Digest;
            IsPinned = digest is not null;
            Digest = Accepted(digest);
        }
    }
}
