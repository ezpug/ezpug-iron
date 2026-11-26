using Xunit;
using Xunit.Abstractions;

namespace EZPug.CssCompat.Tests;

/// <summary>
/// **Every vendored binary links against the pinned API, offline** (decision 39 as amended
/// 2026-11-26). The binaries themselves are downloaded only by the image build, so what is
/// judged here is their recorded references (<c>plugins/vendor/binary-refs.json</c>, written
/// by <c>pnpm css:compat --refresh</c> from the sha-pinned artifacts; <c>check-pins</c> holds
/// each entry to the Dockerfile's sha and <c>vendored.json</c>'s commit), against the
/// <c>CounterStrikeSharp.API.dll</c> restore put beside this assembly, which is the pin in
/// <c>Directory.Build.props</c>. When a follow moves the pin, <c>pnpm verify</c> runs this
/// against the new API before anything is built or pushed: a removal is red here, by name.
/// Obsolete references are printed, never failed.
/// </summary>
public sealed class PinnedTests(ITestOutputHelper output)
{
    [Fact]
    public void EveryVendoredBinaryLinksAgainstThePinnedCounterStrikeSharp()
    {
        var apiPath = Path.Combine(AppContext.BaseDirectory, "CounterStrikeSharp.API.dll");
        Assert.True(File.Exists(apiPath), $"expected the restored assembly at {apiPath}");
        var record = Repo.Path("plugins", "vendor", "binary-refs.json");
        using var api = new ApiSurface(apiPath);

        var recorded = Program.ReadRecorded(record).ToList();
        Assert.NotEmpty(recorded);
        var verdicts = recorded.Select(r => Compat.Judge(r, api)).ToList();

        foreach (var verdict in verdicts)
        {
            output.WriteLine(
                $"{verdict.File} (built against {verdict.BuiltAgainst}) on {api.Name} {api.Version}: {verdict.References} references, " +
                $"{verdict.Unresolved.Count} unresolved, {verdict.Obsolete.Count} obsolete ({verdict.Obsolete.Sum(o => o.Uses)} uses)");
            foreach (var old in verdict.Obsolete) output.WriteLine($"  obsolete {old.Reference} ×{old.Uses}: {old.Message}");
        }

        var unresolved = verdicts.SelectMany(v => v.Unresolved.Select(u => $"{v.File}: {u.Kind} {u.Reference}: {u.Why}")).ToList();
        Assert.True(
            unresolved.Count == 0,
            $"a vendored binary no longer links against {api.Name} {api.Version} (a server would fail to load it):\n  " +
            string.Join("\n  ", unresolved));
    }
}
