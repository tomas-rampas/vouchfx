using Vouchfx.Engine.Abstractions;

namespace Vouchfx.Engine.Authoring;

/// <summary>
/// The engine-reserved <c>Vars</c> key prefixes that an author must not use for a variable or
/// capture name, taken from the <see cref="VarKeys"/> constants.
/// </summary>
/// <remarks>
/// Vouchfx.Engine.Compilation compiles this file too, because it does not reference this project.
/// </remarks>
internal static class ReservedVariablePrefixes
{
    private static readonly string[] s_all =
    {
        VarKeys.ServicesPrefix,
        VarKeys.ConnectionsPrefix,
        VarKeys.OutcomePrefix,
        VarKeys.CaptureStatusPrefix,
        VarKeys.AttemptsPrefix,
    };

    /// <summary>The reserved prefix <paramref name="name"/> starts with, or <see langword="null"/>.</summary>
    internal static string? Find(string name) =>
        Array.Find(s_all, prefix => name.StartsWith(prefix, StringComparison.Ordinal));
}
