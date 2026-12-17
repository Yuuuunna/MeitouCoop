using Velopack;
using Velopack.Sources;

namespace Meitou.Launcher;

/// <summary>
/// Self-update through Velopack over <c>Yuuuunna/MeitouCoop</c> (<c>launcher-v*</c> tags), disabled whenever the launcher runs from a local source checkout.
/// </summary>
public sealed class LauncherUpdater(Releases releases, bool prereleases)
{
    /// <summary>
    /// Velopack's update manager over the launcher releases of <see cref="Releases.Repository"/>, on this runtime's channel.
    /// </summary>
    readonly UpdateManager _manager = new(new LauncherReleaseSource(releases, prereleases), new UpdateOptions { ExplicitChannel = Releases.Channel });

    /// <summary>
    /// The update found by the last check, downloaded and waiting to be applied; null when none.
    /// </summary>
    UpdateInfo? _pending;

    /// <summary>
    /// Whether the launcher was installed by its Setup or AppImage and is not running out of a local git/source checkout.
    /// </summary>
    public bool IsInstalled => _manager.IsInstalled && !LocalClientFinder.IsRunningFromCheckout();

    /// <summary>
    /// The newer launcher version on GitHub, or null (none, local checkout, or not installed).
    /// </summary>
    public async Task<string?> CheckAsync()
    {
        if (!IsInstalled) return null;
        _pending = await _manager.CheckForUpdatesAsync();
        return _pending?.TargetFullRelease.Version.ToString();
    }

    /// <summary>
    /// Downloads the update <see cref="CheckAsync"/> found, then restarts into it.
    /// </summary>
    public async Task UpdateAndRestartAsync(Action<int> progress, CancellationToken ct)
    {
        if (_pending is null || !IsInstalled) return;
        await _manager.DownloadUpdatesAsync(_pending, progress, ct);
        _manager.ApplyUpdatesAndRestart(_pending.TargetFullRelease);
    }

    /// <summary>
    /// Velopack's GitHub source, given only <c>Yuuuunna/MeitouCoop</c>'s <c>launcher-v*</c> releases from <see cref="Releases"/>' cached list.
    /// </summary>
    sealed class LauncherReleaseSource(Releases releases, bool prereleases)
        : GithubSource($"https://github.com/{Releases.Repository}", null, prereleases)
    {
        protected override async Task<GithubRelease[]> GetReleases(bool includePrereleases)
        {
            var (list, _) = await releases.FetchAsync();
            return [.. list
                .Where(r => r.Kind == ReleaseKind.Launcher && (includePrereleases || !r.Prerelease))
                .Select(ToGithubRelease)];
        }

        static GithubRelease ToGithubRelease(Release r) =>
            new GithubRelease
            {
                Name = r.Title,
                Prerelease = r.Prerelease,
                PublishedAt = r.Published.UtcDateTime,
                Assets = [.. r.Assets.Select(ToGithubAsset)],
            };

        static GithubReleaseAsset ToGithubAsset(ReleaseAsset a) =>
            new GithubReleaseAsset { Name = a.Name, BrowserDownloadUrl = a.Url, Url = a.Url, ContentType = "application/octet-stream" };
    }
}
