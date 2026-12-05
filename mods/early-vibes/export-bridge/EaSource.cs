using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EarlyVibes;

// A copied EA folder is not managed by the live Steam manifest. Enroll the
// local stock indices once, then pin each request to that set of indices and
// the sizes of the matching UCAS partitions. This is not a full UCAS hash.
internal static class EaSource
{
    internal const string ReportedVersion = "0.11.0";
    internal const string Catalog = "pouch-scale";
    internal const string BaseToc = "pakchunk0-Windows.utoc";
    // The reported 0.11.0 copy uses a project-named IoStore base.
    internal const string ProjectToc = "IntoTheRadius2-Windows.utoc";
    private static readonly string[] BaseTocs = [BaseToc, ProjectToc];
    private const string OptionalToc = "pakchunk0optional-Windows.utoc";
    private const int MaxDepth = 6;
    private const int MaxDirectories = 512;
    private static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase)
    {
        "Mods", "~mods", "Saved", "Binaries", "Engine", "Plugins", "Config", "Intermediate", "DerivedDataCache"
    };
    private static readonly Regex Scale = new(
        @"weigh(?:er|ter|ing)|weight[_-]?(?:tracker|readout|meter|counter|display|screen|vest|pouch)|(?:^|[_/])(?:scales?|massmeter|weight)(?:[_./]|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Pouch = new(@"pouch|(?:drop|dump|loot|sample)[_-]?(?:bag|sack)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal sealed record Layout(string PaksDirectory, Dictionary<string, string> EaTocHashes);

    // Local setup only. Discover real directories inside the user's explicit
    // copy, not another Steam library or a junction. Do not mount any reader
    // until exactly one complete stock base has been selected and pinned.
    internal static Layout Discover(string root, string livePaks)
    {
        var copy = CopyRoot(root);
        if (!Path.IsPathFullyQualified(livePaks) || !Directory.Exists(livePaks) ||
            QueueRunner.Within(livePaks, copy.FullName) || QueueRunner.Within(copy.FullName, livePaks))
            throw LayoutError("the old folder is not separate from the current bridge source.");

        var pending = new Queue<(DirectoryInfo Dir, int Depth)>();
        pending.Enqueue((copy, 0));
        var visited = 0;
        var candidates = new List<FileInfo>();
        var examples = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var unpaired = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var linkedBranchesSkipped = false;
        while (pending.Count != 0)
        {
            var (dir, depth) = pending.Dequeue();
            if (++visited > MaxDirectories) throw LayoutError("search limit reached inside ITR2 Old; send the location of its Paks folder.");
            if (IsLink(dir)) { linkedBranchesSkipped = true; continue; }
            var isPaks = Same(dir.Name, "Paks");
            var files = isPaks ? dir.EnumerateFiles() : dir.EnumerateFiles("pakchunk0*")
                .Concat(dir.EnumerateFiles("IntoTheRadius2-Windows.*"));
            foreach (var file in files)
            {
                if (!IsArchive(file.Name) || IsLink(file)) continue;
                if (examples.Count < 8) examples.Add(Relative(file.FullName));
                if (!BaseTocs.Any(name => Same(file.Name, name))) continue;
                var cas = new FileInfo(Path.ChangeExtension(file.FullName, ".ucas"));
                if (cas.Exists && !IsLink(cas) && cas.Length > 0) candidates.Add(file);
                else if (unpaired.Count < 4) unpaired.Add(Relative(file.FullName));
                if (candidates.Count > 1)
                    throw LayoutError("more than one stock PC archive pair: " + string.Join("; ", candidates.Select(f => Relative(f.FullName))));
            }
            if (depth >= MaxDepth || isPaks) continue;
            foreach (var child in dir.EnumerateDirectories().Where(d => !Skip.Contains(d.Name)))
            {
                if (visited + pending.Count >= MaxDirectories)
                    throw LayoutError("search limit reached inside ITR2 Old; send the location of its Paks folder.");
                pending.Enqueue((child, depth + 1));
            }
        }
        if (candidates.Count == 0)
        {
            if (unpaired.Count > 0)
                throw LayoutError("no matching .ucas beside: " + string.Join("; ", unpaired));
            var found = examples.Count > 0 ? " Found: " + string.Join("; ", examples) : " No archive files found.";
            if (linkedBranchesSkipped) found += " Linked folders skipped.";
            throw LayoutError("no complete supported PC .utoc/.ucas pair inside ITR2 Old." + found);
        }

        var primary = candidates[0];
        AssertRealTree(primary.Directory!);
        var baseName = BaseTocs.Single(name => Same(primary.Name, name));
        var hashes = DirectoryTocs(primary.Directory!, baseName)
            .ToDictionary(f => f.Name, f => ReadPin(f).Hash, StringComparer.OrdinalIgnoreCase);
        foreach (var name in BaseTocs)
        {
            var liveBase = new FileInfo(Path.Combine(livePaks, name));
            if (liveBase.Exists && ReadTocHash(liveBase) == hashes[baseName])
                throw LayoutError("the stock index is identical to the current ITR2 installation. It was not enrolled as EA.");
        }
        return new Layout(primary.DirectoryName!, hashes);

        string Relative(string path)
        {
            var rel = Path.GetRelativePath(copy.FullName, path);
            return new string(rel.Take(180).Select(c => char.IsControl(c) ? '?' : c).ToArray());
        }
    }

    internal static void Validate(BridgeConfig config, DirectoryInfo paks)
    {
        var copy = CopyRoot(config.EaRoot);
        var relative = Path.GetRelativePath(copy.FullName, paks.FullName);
        if (!QueueRunner.Within(paks.FullName, copy.FullName) ||
            relative.Count(c => c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar) >= MaxDepth ||
            relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]).Any(Skip.Contains) ||
            !Same(new DirectoryInfo(config.QueueDirectory).Name, "itr2-ea"))
            throw new BridgeException("wrong-itr2-ea-copy-or-queue");
        AssertRealTree(paks);
        if (config.AppManifest is not null || config.MappingsFile is not null || config.MappingsBuildId is not null ||
            config.EaTocHashes is not { } hashes || hashes.Count is < 1 or > 2 ||
            hashes.Keys.Count(IsBaseToc) != 1 || hashes.Any(kv =>
                (!IsBaseToc(kv.Key) && (kv.Key != OptionalToc || !hashes.ContainsKey(BaseToc))) ||
                !Request.IsFingerprint(kv.Value)))
            throw new BridgeException("ea-requires-local-toc-pins-not-steam-manifest-or-mappings");
    }

    internal static string Fingerprint(BridgeConfig config)
    {
        var paks = new DirectoryInfo(config.PaksDirectory);
        Validate(config, paks);
        var hashes = config.EaTocHashes!;
        var t = DirectoryTocs(paks, hashes.Keys.Single(IsBaseToc));
        if (t.Length != hashes.Count || t.Any(f => !hashes.ContainsKey(f.Name)))
            throw new BridgeException("ea-toc-pin-mismatch");
        var rows = new StringBuilder("itr2-ea-stock-v2\n");
        foreach (var toc in t)
        {
            var (hash, sizes) = ReadPin(toc);
            if (hash != hashes[toc.Name]) throw new BridgeException("ea-toc-pin-mismatch");
            rows.Append(toc.Name.ToLowerInvariant()).Append(' ').Append(hash).Append('\n');
            foreach (var size in sizes) rows.Append(FormattableString.Invariant($"{size}\n"));
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(rows.ToString())));
    }

    internal static bool IsPinnedMember(BridgeConfig config, string name) => config.EaTocHashes!.Keys.Any(toc =>
    {
        if (Same(toc, name)) return true;
        if (!name.EndsWith(".ucas", StringComparison.OrdinalIgnoreCase)) return false;
        var stem = toc[..^5];
        var partition = name[..^5];
        if (Same(partition, stem)) return true;
        return partition.StartsWith(stem + "_s", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(partition.AsSpan(stem.Length + 2), out var i) && i is > 0 and < 32 &&
            Same(partition, FormattableString.Invariant($"{stem}_s{i}"));
    });

    private static bool IsBaseToc(string name) => name is BaseToc or ProjectToc;

    private static FileInfo[] DirectoryTocs(DirectoryInfo paks, string baseName)
    {
        // global.utoc (script types) is not needed for name catalogs or raw
        // package extraction. An absent global is not evidence of a bad base.
        var primary = new FileInfo(Path.Combine(paks.FullName, baseName));
        if (!primary.Exists) throw new BridgeException("ea-toc-pin-mismatch");
        if (baseName != BaseToc) return [primary]; // never mix in a chunked layout's optional index
        var optional = new FileInfo(Path.Combine(paks.FullName, OptionalToc));
        return optional.Exists ? [primary, optional] : [primary];
    }

    private static (string Hash, long[] Sizes) ReadPin(FileInfo toc)
    {
        AssertToc(toc);
        using var stream = toc.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> header = stackalloc byte[144];
        stream.ReadExactly(header);
        if (!header[..16].SequenceEqual("-==--==--==--==-"u8) || header[16] is < 5 or > 8 ||
            BinaryPrimitives.ReadUInt32LittleEndian(header[20..]) != 144 || (header[80] & 2) != 0 ||
            (IsBaseToc(toc.Name) && (header[80] & 8) == 0))
            throw new BridgeException($"unsupported-ea-stock-toc: {toc.Name} (version {header[16]}, flags 0x{header[80]:X2})");
        var partitions = BinaryPrimitives.ReadUInt32LittleEndian(header[52..]);
        if (partitions is < 1 or > 32) throw new BridgeException("unsupported-ea-ucas-partitions");
        var sizes = new long[partitions];
        for (var i = 0; i < partitions; i++)
        {
            var leaf = toc.Name[..^5] + (i == 0 ? "" : FormattableString.Invariant($"_s{i}")) + ".ucas";
            var cas = new FileInfo(Path.Combine(toc.DirectoryName!, leaf));
            if (!cas.Exists || IsLink(cas) || cas.Length <= 0)
                throw new BridgeException($"ea-stock-ucas-missing-or-linked: {leaf}");
            sizes[i] = cas.Length;
        }
        stream.Position = 0;
        return (Convert.ToHexStringLower(SHA256.HashData(stream)), sizes);
    }

    private static string ReadTocHash(FileInfo file)
    {
        AssertToc(file);
        using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static void AssertToc(FileInfo file)
    {
        if (IsLink(file) || file.Length is < 144 or > (64 * 1024 * 1024))
            throw new BridgeException("ea-toc-pin-mismatch");
    }

    private static DirectoryInfo CopyRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw LayoutError("a local ITR2 Old folder is required.");
        var dir = new DirectoryInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
        if (!Same(dir.Name, "ITR2 Old") || !dir.Exists)
            throw LayoutError("the specified ITR2 Old folder was not found.");
        AssertRealTree(dir);
        return dir;
    }

    private static void AssertRealTree(DirectoryInfo dir)
    {
        for (DirectoryInfo? d = dir; d is not null; d = d.Parent)
            if (IsLink(d)) throw new BridgeException("ea-copy-must-not-be-linked");
    }

    internal static bool IsLink(FileSystemInfo f) => (f.Attributes & FileAttributes.ReparsePoint) != 0;
    private static bool IsArchive(string name) => Path.GetExtension(name).ToLowerInvariant() is ".utoc" or ".ucas" or ".pak";
    private static BridgeException LayoutError(string detail) => new("EA-LAYOUT: " + detail);

    internal static byte[] MakeIndex(IEnumerable<(string Path, long Size)> files)
    {
        const int limit = 240;
        var prefix = GameSource.Itr2Ea.ContentPrefix();
        var matches = files.Where(f => f.Size > 0 && f.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(f => (Path: "/Game/" + f.Path[prefix.Length..], f.Size))
            .Where(f => Request.IsAssetPath(f.Path, GameSource.Itr2Ea) && f.Path.EndsWith(".uasset", StringComparison.Ordinal))
            .Select(f => new { path = f.Path, size = f.Size, weightName = Scale.IsMatch(Path.GetFileName(f.Path)) })
            .Where(f => f.weightName || Pouch.IsMatch(f.path))
            .OrderByDescending(f => f.weightName).ThenBy(f => f.path, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.path, StringComparer.Ordinal).DistinctBy(f => f.path, StringComparer.OrdinalIgnoreCase)
            .Take(limit + 1).ToArray();
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1, game = "itr2-ea", reportedVersion = ReportedVersion,
            purpose = "Pouch/scale candidates by package name; not runtime bindings or asset contents.",
            truncated = matches.Length > limit, candidates = matches.Take(limit)
        }, QueueRunner.JsonOptions);
    }

    private static bool Same(string? left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
