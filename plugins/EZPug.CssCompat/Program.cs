using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace EZPug.CssCompat;

/// <summary>
/// <code>
/// css-compat extract [--root DIR] [--api NAME] PATH...         the references, as JSON (what binary-refs.json records)
/// css-compat check --api API.dll [--refs FILE]... [--root DIR] [PATH...] [--json]
/// </code>
/// A PATH is an assembly or a directory walked for every <c>*.dll</c> under it. Exit 0: every
/// reference resolves (obsolete ones are warnings); 1: something does not; 2: usage, or a
/// file that cannot be read.
/// </summary>
internal static class Program
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static int Main(string[] args)
    {
        try
        {
            return Run(args, Console.Out);
        }
        catch (UsageException error)
        {
            Console.Error.WriteLine($"css-compat: {error.Message}");
            Console.Error.WriteLine("usage: css-compat extract [--root DIR] [--api NAME] PATH... | check --api API.dll [--refs FILE]... [--root DIR] [PATH...] [--json]");
            return 2;
        }
        catch (Exception error) when (error is IOException or BadImageFormatException or JsonException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"css-compat: {error.Message}");
            return 2;
        }
    }

    internal static int Run(string[] args, TextWriter output)
    {
        if (args.Length == 0) throw new UsageException("no command");
        var command = args[0];
        string? api = null;
        string? root = null;
        var apiName = ReferenceReader.DefaultApi;
        var json = false;
        var refs = new List<string>();
        var paths = new List<string>();
        for (var i = 1; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new UsageException($"{args[i]} needs a value");
            switch (args[i])
            {
                case "--api":
                    if (command == "extract") apiName = Next();
                    else api = Next();
                    break;
                case "--root":
                    root = Next();
                    break;
                case "--refs":
                    refs.Add(Next());
                    break;
                case "--json":
                    json = true;
                    break;
                default:
                    if (args[i].StartsWith("--", StringComparison.Ordinal)) throw new UsageException($"unknown flag {args[i]}");
                    paths.Add(args[i]);
                    break;
            }
        }

        switch (command)
        {
            case "extract":
            {
                if (paths.Count == 0) throw new UsageException("extract needs a path");
                var (read, skipped) = ReadAll(paths, root, apiName);
                output.WriteLine(JsonSerializer.Serialize(new { assemblies = read, skipped }, Json));
                return 0;
            }

            case "check":
            {
                if (api is null) throw new UsageException("check needs --api <CounterStrikeSharp.API.dll>");
                if (paths.Count == 0 && refs.Count == 0) throw new UsageException("check needs a path or --refs");
                using var surface = new ApiSurface(api);
                var (read, skipped) = ReadAll(paths, root, surface.Name);
                foreach (var file in refs) read.AddRange(ReadRecorded(file));
                var report = new CompatReport
                {
                    Api = surface.Name,
                    ApiVersion = surface.Version,
                    ApiInformationalVersion = surface.InformationalVersion,
                    Assemblies = [.. read.Select(r => Compat.Judge(r, surface))],
                    Skipped = skipped,
                };
                if (json) output.WriteLine(JsonSerializer.Serialize(ToJson(report), Json));
                else Print(report, output);
                return report.UnresolvedCount > 0 ? 1 : 0;
            }

            default:
                throw new UsageException($"unknown command {command}");
        }
    }

    /// <summary>The report with its totals spelled out, which a record's computed properties are not.</summary>
    private static object ToJson(CompatReport report) => new
    {
        state = report.State,
        api = report.Api,
        apiVersion = report.ApiVersion,
        apiInformationalVersion = report.ApiInformationalVersion,
        unresolved = report.UnresolvedCount,
        obsoleteReferences = report.ObsoleteReferences,
        obsoleteUses = report.ObsoleteUses,
        assemblies = report.Assemblies,
        skipped = report.Skipped,
    };

    internal static (List<AssemblyReferences> Read, List<Skipped> Skipped) ReadAll(IEnumerable<string> paths, string? root, string apiName)
    {
        var read = new List<AssemblyReferences>();
        var skipped = new List<Skipped>();
        foreach (var path in paths)
        {
            var baseDir = root ?? (Directory.Exists(path) ? path : Path.GetDirectoryName(Path.GetFullPath(path))!);
            IEnumerable<string> files = Directory.Exists(path)
                ? Directory.EnumerateFiles(path, "*.dll", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToList()
                : File.Exists(path) ? [path] : throw new FileNotFoundException($"{path} does not exist");
            foreach (var file in files)
            {
                var relative = Path.GetRelativePath(baseDir, file).Replace('\\', '/');
                if (string.Equals(Path.GetFileNameWithoutExtension(file), apiName, StringComparison.OrdinalIgnoreCase))
                {
                    // A plugin folder that ships its own copy of the API: the host's is the one that loads.
                    skipped.Add(new Skipped(relative, $"a copy of {apiName} itself"));
                    continue;
                }

                AssemblyReferences? references;
                try
                {
                    references = ReferenceReader.Read(file, relative, apiName);
                }
                catch (BadImageFormatException)
                {
                    references = null;
                }

                if (references is null)
                {
                    if (!Directory.Exists(path)) skipped.Add(new Skipped(relative, $"not a managed assembly that references {apiName}"));
                    continue;
                }

                read.Add(references);
            }
        }

        return (read, skipped);
    }

    /// <summary>
    /// The recorded references: <c>{ assemblies: [...] }</c> as <c>extract</c> writes, or
    /// <c>binary-refs.json</c>'s <c>{ plugins: [{ id, assemblies: [...] }] }</c>.
    /// </summary>
    internal static IEnumerable<AssemblyReferences> ReadRecorded(string file)
    {
        var node = JsonNode.Parse(File.ReadAllText(file)) ?? throw new JsonException($"{file} is empty");
        var lists = node["plugins"] is JsonArray plugins
            ? plugins.Select(p => p?["assemblies"])
            : [node["assemblies"]];
        foreach (var list in lists)
        {
            if (list is not JsonArray assemblies) throw new JsonException($"{file}: an entry carries no assemblies");
            foreach (var entry in assemblies)
                yield return entry.Deserialize<AssemblyReferences>(Json) ?? throw new JsonException($"{file}: an empty assembly entry");
        }
    }

    private static void Print(CompatReport report, TextWriter output)
    {
        output.WriteLine($"css-compat: {report.Api} {report.ApiVersion}{(report.ApiInformationalVersion is null ? "" : $" ({report.ApiInformationalVersion})")}");
        foreach (var assembly in report.Assemblies)
        {
            var uses = assembly.Obsolete.Sum(o => o.Uses);
            output.WriteLine(
                $"  {(assembly.Unresolved.Count > 0 ? "red  " : "ok   ")} {assembly.File} (built against {assembly.BuiltAgainst}): " +
                $"{assembly.References} references, {assembly.Unresolved.Count} unresolved, {assembly.Obsolete.Count} obsolete ({uses} uses)");
            foreach (var miss in assembly.Unresolved)
                output.WriteLine($"         unresolved {miss.Kind} {miss.Reference}: {miss.Why}{(miss.Uses > 0 ? $" ({miss.Uses} uses)" : "")}");
            foreach (var old in assembly.Obsolete)
                output.WriteLine($"         obsolete {old.Kind} {old.Reference} ×{old.Uses}: {old.Message}");
            foreach (var unverified in assembly.Unverified)
                output.WriteLine($"         not followed: {unverified}");
        }

        foreach (var skip in report.Skipped) output.WriteLine($"  skip  {skip.File}: {skip.Why}");
        output.WriteLine(
            $"css-compat: {report.State} — {report.UnresolvedCount} unresolved, {report.ObsoleteReferences} obsolete references ({report.ObsoleteUses} uses) across {report.Assemblies.Count} assemblies");
    }
}

internal sealed class UsageException(string message) : Exception(message);
