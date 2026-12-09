using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Vfox.Models;

namespace ChonkyBird.WinRack.Core.Vfox.ProjectExport;

/// <summary>
/// Generates or incrementally merges project-local <c>.vfox.toml</c> manifests via <c>Tomlyn</c> CST,
/// inverting user-selected short aliases into exact installed Semantic Versions before writing.
/// </summary>
public interface IVfoxTomlGenerator
{
    /// <summary>
    /// Generates or updates <c>.vfox.toml</c> inside <paramref name="projectDirectory"/> with exact
    /// semantic versions for the requested <paramref name="selections"/>.
    /// </summary>
    /// <param name="projectDirectory">Existing local drive-rooted project directory.</param>
    /// <param name="selections">Ordered non-empty SDK version/alias selections (unique per SDK name).</param>
    /// <param name="writeMode">Controls <c>Tomlyn</c> CST comment-preserving merge vs clean overwrite.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Summary of written exact versions and generated TOML text, or a structured error.</returns>
    ValueTask<WinRackResult<VfoxTomlGenerationResult>> GenerateAsync(
        string projectDirectory,
        IReadOnlyList<VfoxTomlSelection> selections,
        VfoxTomlWriteMode writeMode = VfoxTomlWriteMode.IncrementalMerge,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Renders a fresh <c>.vfox.toml</c> preview strictly in-memory without acquiring domain locks or
    /// writing files to disk, inverting user-selected short aliases into exact installed Semantic Versions.
    /// </summary>
    /// <param name="selections">Ordered non-empty SDK version/alias selections (unique per SDK name).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Summary of resolved exact versions and generated TOML preview text, or a structured error.</returns>
    ValueTask<WinRackResult<VfoxTomlGenerationResult>> RenderPreviewAsync(
        IReadOnlyList<VfoxTomlSelection> selections,
        CancellationToken cancellationToken = default);
}
