// SPDX-License-Identifier: GPL-3.0-only
namespace EncoDeck.Platform.Updates;

/// <summary>
/// Where the app updates itself from: a GitHub repository's releases and, optionally, the one tag channel it accepts.
/// </summary>
/// <remarks>
/// Fork builds (zqhz-two/EncoDeck, EDIFIER Atom Max 2.0 support) take only "v&lt;version&gt;-atommax.&lt;n&gt;" releases
/// of the fork, so an upstream build (which lacks Atom Max support) is never offered or installed. Channel releases
/// are GitHub prereleases but count as stable here: they are the only builds this fork ships.
/// </remarks>
/// <param name="Repository">"owner/name" of the GitHub repository.</param>
/// <param name="TagChannel">The first pre-release identifier every accepted version carries ("atommax"); null accepts any tag.</param>
public sealed record UpdateChannel(string Repository, string? TagChannel)
{
    /// <summary>This fork's channel: zqhz-two/EncoDeck releases tagged v*-atommax.*.</summary>
    public static UpdateChannel Fork { get; } = new("zqhz-two/EncoDeck", "atommax");

    public Uri RepositoryUrl => new($"https://github.com/{Repository}");

    /// <summary>Component releases (lhdc-v…, a2dpwb-v…) may share this list; their tags never parse as app versions.</summary>
    public Uri ReleasesApi => new($"https://api.github.com/repos/{Repository}/releases?per_page=30");

    public Uri ReleasesPage => new($"https://github.com/{Repository}/releases");

    /// <summary>The version belongs to this channel ("1.19.0-atommax.2" for "atommax").</summary>
    public bool Accepts(SemanticVersion version) =>
        TagChannel is null || (version.Prerelease.Count > 0 && string.Equals(version.Prerelease[0], TagChannel, StringComparison.OrdinalIgnoreCase));

    /// <summary>The download is a release asset of this repository (an asset may link anywhere; only ours are taken).</summary>
    public bool Hosts(Uri download) =>
        download.Scheme == Uri.UriSchemeHttps && download.Host == "github.com"
        && download.AbsolutePath.StartsWith($"/{Repository}/releases/download/", StringComparison.OrdinalIgnoreCase);
}
