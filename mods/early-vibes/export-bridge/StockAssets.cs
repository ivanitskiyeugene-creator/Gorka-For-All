using System.Text;
using System.Text.RegularExpressions;
using JsonSerializer = System.Text.Json.JsonSerializer;
using CUE4Parse;
using CUE4Parse.Compression;
using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.MappingsProvider.Usmap;
using CUE4Parse.UE4.IO.Objects;
using CUE4Parse.UE4.Versions;
using CUE4Parse.Utils;
using Newtonsoft.Json;
using OodleDotNet;

namespace EarlyVibes;

internal interface IStockAssets : IDisposable
{
    IReadOnlyDictionary<string, byte[]> ReadRaw(AssetRequest request, long available);
    byte[] ReadProperties(AssetRequest request, long available);
    byte[] ReadSkyIndex() => throw new BridgeException("catalog-not-supported");
    byte[] ReadPouchIndex() => throw new BridgeException("catalog-not-supported");
    byte[] SearchAssets(AssetSearch search) => throw new BridgeException("asset-search-not-supported");
    void EnsureUnchanged();
}

internal sealed class StockAssets : IStockAssets
{
    private static readonly Regex Itr2Containers = new(
        @"\A(?:global|pakchunk[0-9]{1,4}(?:optional)?-Windows)(?:_s[0-9]+)?\.(?:utoc|ucas)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Itr1Containers = new(
        @"\Apakchunk[0-9]{1,4}-WindowsNoEditor\.pak\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SkyPaths = new(
        @"sky(?:sphere|box|dome|_sphere|_box|_dome)|(?:^|/)sky(?:/|_)|(?:^|[_/])radius(?:[/_.]|sphere|ring|sky|debr)|lightscenario|daynight|/weather/|/clouds?/",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex LightingMaps = new(@"light|sky|weather|env(?:ironment)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string BaseContainer(GameSource game) => game == GameSource.Itr1
        ? "pakchunk0-WindowsNoEditor.pak" : "pakchunk0-Windows.utoc";

    internal static bool IsStockContainer(GameSource game, string name) => game switch
    {
        GameSource.Itr1 => Itr1Containers.IsMatch(name),
        GameSource.Itr2 => Itr2Containers.IsMatch(name),
        _ => false
    };

    internal static string[] SelectStockIndexes(GameSource game, IEnumerable<string> names)
    {
        var extension = game switch
        {
            GameSource.Itr1 => ".pak",
            GameSource.Itr2 => ".utoc",
            _ => throw new BridgeException("ea-stock-index-selection-not-supported")
        };
        return names.Where(name => IsStockContainer(game, name) && name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static bool RequiresMountedVfs(GameSource game, string name) =>
        game != GameSource.Itr2 || !name.Equals("global.utoc", StringComparison.OrdinalIgnoreCase);

    private readonly DefaultFileProvider provider;
    private readonly BridgeConfig config;
    private readonly string buildId;
    private readonly (string Name, long Size, DateTime LastWriteTime)[] before;

    internal static void InitializeCodec(string? localLibrary)
    {
        if (OodleHelper.Instance is not null) return;
        // Avoid OodleHelper.Initialize(string): that overload may fetch a DLL.
        try
        {
            if (localLibrary is not null)
            {
                if (!File.Exists(localLibrary)) throw new BridgeException("oodle-library-missing");
                OodleHelper.Initialize(new Oodle(localLibrary));
            }
            else if (CUE4ParseNatives.IsFeatureAvailable("Oodle\0"u8))
            {
                OodleHelper.Initialize(new Oodle(CUE4ParseNatives.LibraryHandle));
            }
            else throw new BridgeException("oodle-library-missing");
        }
        catch (Exception ex) when (ex is BadImageFormatException or DllNotFoundException or EntryPointNotFoundException)
        {
            throw new BridgeException("oodle-library-unusable");
        }
    }

    public StockAssets(BridgeConfig cfg, string installedBuild)
    {
        config = cfg;
        buildId = installedBuild;
        var itr1 = cfg.Source == GameSource.Itr1;
        var ea = cfg.Source == GameSource.Itr2Ea;
        if (!ea && (!itr1 || cfg.OodleLibrary is not null)) InitializeCodec(cfg.OodleLibrary);
        Globals.FatalObjectSerializationErrors = true; // no successful Properties for an unreadable export
        before = Snapshot(cfg);
        provider = new DefaultFileProvider(cfg.PaksDirectory, SearchOption.TopDirectoryOnly,
            new VersionContainer(itr1 ? EGame.GAME_UE4_27 : EGame.GAME_IntotheRadius2), StringComparer.OrdinalIgnoreCase);
        try
        {
            // Explicit stock container list only; never scan loose assets, ~mods or patch/mod paks.
            var names = ea ? cfg.EaTocHashes!.Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray()
                : SelectStockIndexes(cfg.Source, before.Select(f => f.Name));
            if (!ea && cfg.Source == GameSource.Itr2 &&
                !names.Contains(BaseContainer(GameSource.Itr2), StringComparer.OrdinalIgnoreCase))
                throw new BridgeException("stock-containers-not-mounted");
            foreach (var leaf in names)
            {
                var path = Path.Combine(cfg.PaksDirectory, leaf);
                if (ea || File.Exists(path)) provider.RegisterVfs(path);
            }
            var mounted = provider.Mount();
            var mountedNames = provider.MountedVfs.Select(vfs => vfs.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // CUE4Parse reads global.utoc as global metadata, but it may not expose
            // it as a mounted file VFS when the TOC has no directory index.
            var hasGlobalToc = names.Contains("global.utoc", StringComparer.OrdinalIgnoreCase);
            if (!ea && !itr1 && hasGlobalToc && provider.GlobalData is null)
                throw new BridgeException("stock-global-data-not-loaded");
            var requiredMountedNames = names.Where(name => RequiresMountedVfs(cfg.Source, name)).ToArray();
            if (mounted == 0 || (itr1 && (mounted != names.Length ||
                    !mountedNames.Contains(BaseContainer(GameSource.Itr1)))) ||
                (!ea && !itr1 && requiredMountedNames.Any(name => !mountedNames.Contains(name))) ||
                (ea && cfg.EaTocHashes!.Keys.Any(name => !mountedNames.Contains(name))))
                throw new BridgeException("stock-containers-not-mounted");
            if (ea && (cfg.EaTocHashes!.Keys.Any(name =>
                !provider.MountedVfs.Any(vfs => vfs.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) ||
                !provider.Files.Values.Any(f => f.IsUePackage && f.Path.StartsWith("IntoTheRadius2/Content/ITR2/", StringComparison.OrdinalIgnoreCase))))
                throw new BridgeException("ea-stock-content-not-mounted");
            if (itr1)
            {
                if (!provider.Files.Values.Any(f => f.IsUePackage && f.Path.StartsWith(cfg.Source.ContentPrefix(), StringComparison.OrdinalIgnoreCase)))
                    throw new BridgeException("wrong-itr1-content-root");
                if (provider.Files.Values.Any(f => f.CompressionMethod == CompressionMethod.Oodle))
                    InitializeCodec(cfg.OodleLibrary);
            }
        }
        catch
        {
            provider.Dispose();
            throw;
        }
    }

    private GameFile Find(AssetRequest request, long available)
    {
        if (request.Game != config.Source || !Request.IsAssetPath(request.Path, request.Game) ||
            !provider.Files.TryGetValue(request.MountedPath, out var file) || file.IsHidden ||
            !string.Equals(file.Path, request.MountedPath, StringComparison.OrdinalIgnoreCase) ||
            file.IsUePackage != Request.IsPackagePath(request.Path))
            throw new BridgeException("stock-asset-not-found");
        if (file.Size <= 0 || file.Size > available) throw new BridgeException("export-size-limit");
        return file;
    }

    public IReadOnlyDictionary<string, byte[]> ReadRaw(AssetRequest request, long available)
    {
        var file = Find(request, available);
        if (!file.IsUePackage)
        {
            CheckReadBudget([file], available);
            if (config.Source == GameSource.Itr2Ea) InitializeCodec(config.OodleLibrary);
            var payload = provider.SaveAsset(file);
            if (payload.LongLength != file.Size) throw new BridgeException("unexpected-stock-payload");
            return new Dictionary<string, byte[]> { [file.Path] = payload };
        }
        var packages = new List<GameFile> { file };
        if (file is FIoStoreEntry entry && !entry.IsOptionalSegmentPackage &&
            provider.Files.TryGetOptionalSegmentPackage(entry.ChunkId.AsPackageId(), out var optional))
            packages.Add(optional);
        var all = new List<GameFile>();
        foreach (var pkg in packages)
        {
            all.Add(pkg);
            provider.Files.FindPayloads(pkg, out var uexp, out var ubulks, out var uptnls, cookedIndexLookup: true);
            if (uexp is not null) all.Add(uexp);
            all.AddRange(ubulks);
            all.AddRange(uptnls);
        }
        CheckReadBudget(all, available);
        if (config.Source == GameSource.Itr2Ea) InitializeCodec(config.OodleLibrary);
        var exports = provider.SavePackage(file);
        var allowed = all.ToDictionary(a => a.Path, a => a.Size, StringComparer.OrdinalIgnoreCase);
        if (!exports.Keys.Contains(file.Path, StringComparer.OrdinalIgnoreCase) || exports.Count != allowed.Count ||
            exports.Any(pair => !allowed.TryGetValue(pair.Key, out var size) || pair.Value.LongLength != size))
            throw new BridgeException("unexpected-stock-payload");
        return exports;
    }

    public byte[] ReadProperties(AssetRequest request, long available)
    {
        var file = Find(request, QueueRunner.MaxExportBytes);
        if (!file.IsUePackage) throw new BridgeException("properties-not-supported-for-file");
        if (config.Source == GameSource.Itr1)
        {
            // In a legacy pak the main header can be tiny while .uexp contains most of the package.
            provider.Files.FindPayloads(file, out var uexp, out var ubulks, out var uptnls);
            var source = new List<GameFile> { file };
            if (uexp is not null) source.Add(uexp);
            source.AddRange(ubulks);
            source.AddRange(uptnls);
            CheckReadBudget(source, QueueRunner.MaxExportBytes);
        }
        LoadMappings();
        var package = provider.LoadPackage(file);
        if (!package.IsFullyLoaded || package.ExportMapLength == 0) throw new BridgeException("properties-not-loaded");
        var text = JsonConvert.SerializeObject(package.GetExports(), Formatting.Indented);
        if (Encoding.UTF8.GetByteCount(text) > available) throw new BridgeException("export-size-limit");
        return Encoding.UTF8.GetBytes(text);
    }

    private void CheckReadBudget(List<GameFile> files, long available)
    {
        if (files.Any(f => f.Size < 0 || f.Size > available) || files.Sum(f => f.Size) > available)
            throw new BridgeException("export-size-limit");
        if (config.Source != GameSource.Itr2 && files.Any(f => f.IsEncrypted))
            throw new BridgeException("stock-package-encrypted");
    }

    internal void LoadMappings()
    {
        if (config.MappingsFile is null || !File.Exists(config.MappingsFile)) throw new BridgeException("mappings-missing");
        if (buildId != config.MappingsBuildId) throw new BridgeException("mappings-build-id-mismatch");
        provider.MappingsContainer ??= new FileUsmapTypeMappingsProvider(config.MappingsFile);
        if (provider.MappingsForGame is null) throw new BridgeException("mappings-not-loaded");
    }

    public byte[] ReadSkyIndex()
    {
        if (config.Source != GameSource.Itr1) throw new BridgeException("catalog-not-supported");
        return MakeSkyIndex(provider.Files.Values.Where(f => f.IsUePackage && !f.IsHidden && !f.IsEncrypted)
            .Select(f => (f.Path, f.Size)));
    }

    public byte[] ReadPouchIndex()
    {
        if (config.Source != GameSource.Itr2Ea) throw new BridgeException("catalog-not-supported");
        return EaSource.MakeIndex(provider.Files.Values.Where(f => f.IsUePackage && !f.IsHidden && !f.IsEncrypted)
            .Select(f => (f.Path, f.Size)));
    }

    public byte[] SearchAssets(AssetSearch search) => MakeAssetIndex(config.Source, search,
        provider.Files.Values.Where(f => !f.IsHidden && !f.IsEncrypted && Request.IsSupportedAssetExtension(f.Extension))
            .Select(f => (f.Path, f.Size)));

    internal static byte[] MakeAssetIndex(GameSource game, AssetSearch search,
        IEnumerable<(string Path, long Size)> files)
    {
        var terms = search.Query?.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
        var normalizedQuery = search.Query is null ? "" : new string(search.Query.Where(char.IsLetterOrDigit).ToArray());
        var hits = new List<(string Path, long Size, int Score, string Extension)>();
        foreach (var (mountedPath, size) in files)
        {
            if (size <= 0 || !Request.IsSupportedAssetExtension(mountedPath[(mountedPath.LastIndexOf('.') + 1)..])) continue;
            var path = ToVirtualAssetPath(game, mountedPath);
            if (path is null || !Request.IsAssetPath(path, game) ||
                (search.PathPrefix is not null && !path.StartsWith(search.PathPrefix, StringComparison.OrdinalIgnoreCase)) ||
                terms.Any(term => !path.Contains(term, StringComparison.OrdinalIgnoreCase))) continue;
            var name = path[(path.LastIndexOf('/') + 1)..];
            var normalizedName = new string(name.Where(char.IsLetterOrDigit).ToArray());
            var score = search.Query is null ? 0 :
                path.Equals(search.Query, StringComparison.OrdinalIgnoreCase) ? 0 :
                normalizedName.Equals(normalizedQuery, StringComparison.OrdinalIgnoreCase) ? 1 :
                normalizedName.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase) ? 2 :
                terms.All(term => name.Contains(term, StringComparison.OrdinalIgnoreCase)) ? 3 : 4;
            hits.Add((path, size, score, Request.Extension(path).ToLowerInvariant()));
        }

        var ordered = hits.OrderBy(hit => hit.Score)
            .ThenBy(hit => hit.Path, StringComparer.OrdinalIgnoreCase)
            .ThenBy(hit => hit.Path, StringComparer.Ordinal).ToArray();
        var total = ordered.Length;
        var page = ordered.Skip(search.Offset).Take(search.Limit).Select(hit => new
        {
            path = hit.Path,
            size = hit.Size,
            extension = hit.Extension,
            kind = Request.IsPackagePath(hit.Path) ? "unreal-package" : "content-file"
        }).ToArray();
        var hasMore = total > (long)search.Offset + search.Limit;
        var result = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            game = game.Key(),
            query = search.Query,
            pathPrefix = search.PathPrefix,
            offset = search.Offset,
            limit = search.Limit,
            totalMatches = total,
            hasMore,
            nextOffset = hasMore ? search.Offset + search.Limit : (int?)null,
            assets = page
        }, QueueRunner.JsonOptions);
        if (result.LongLength is 0 or > 256 * 1024) throw new BridgeException("asset-index-size-limit");
        return result;
    }

    private static string? ToVirtualAssetPath(GameSource game, string mountedPath)
    {
        var projectContent = game.ContentPrefix();
        if (mountedPath.StartsWith(projectContent, StringComparison.OrdinalIgnoreCase))
            return "/Game/" + mountedPath[projectContent.Length..];
        const string engineContent = "Engine/Content/";
        if (mountedPath.StartsWith(engineContent, StringComparison.OrdinalIgnoreCase))
            return "/Engine/" + mountedPath[engineContent.Length..];
        const string enginePluginPrefix = "Engine/Plugins/";
        if (mountedPath.StartsWith(enginePluginPrefix, StringComparison.OrdinalIgnoreCase) &&
            mountedPath.IndexOf("/Content/", enginePluginPrefix.Length, StringComparison.OrdinalIgnoreCase) >= enginePluginPrefix.Length)
            return "/Engine/Plugins/" + mountedPath[enginePluginPrefix.Length..];
        var pluginPrefix = game.Project() + "/Plugins/";
        if (mountedPath.StartsWith(pluginPrefix, StringComparison.OrdinalIgnoreCase) &&
            mountedPath.IndexOf("/Content/", pluginPrefix.Length, StringComparison.OrdinalIgnoreCase) >= pluginPrefix.Length)
            return "/Game/Plugins/" + mountedPath[pluginPrefix.Length..];
        return null;
    }

    internal static byte[] MakeSkyIndex(IEnumerable<(string Path, long Size)> files)
    {
        const int limit = 300;
        var prefix = GameSource.Itr1.ContentPrefix();
        var worlds = new List<(string Path, long Size)>();
        var sky = new List<(string Path, long Size)>();
        foreach (var (path, size) in files)
        {
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || size <= 0) continue;
            var package = "/Game/" + path[prefix.Length..];
            if (!Request.IsAssetPath(package, GameSource.Itr1)) continue;
            if (package.EndsWith(".umap", StringComparison.Ordinal)) worlds.Add((package, size));
            else if (SkyPaths.IsMatch(package)) sky.Add((package, size));
        }
        if (worlds.Count == 0 && sky.Count == 0) throw new BridgeException("no-itr1-sky-candidates");
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            game = "itr1",
            purpose = "Candidate paths in the stock pak index; no asset payloads or assignments read.",
            truncated = worlds.Count > limit || sky.Count > limit,
            worlds = worlds.OrderByDescending(x => LightingMaps.IsMatch(x.Path[(x.Path.LastIndexOf('/') + 1)..]))
                .ThenBy(x => x.Path, StringComparer.OrdinalIgnoreCase).Take(limit).Select(x => new { path = x.Path, size = x.Size }),
            skyAssets = sky.OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase).Take(limit)
                .Select(x => new { path = x.Path, size = x.Size })
        }, QueueRunner.JsonOptions);
    }

    private static (string Name, long Size, DateTime LastWriteTime)[] Snapshot(BridgeConfig config) =>
        new DirectoryInfo(config.PaksDirectory).EnumerateFiles("*", SearchOption.TopDirectoryOnly)
            .Where(f => config.Source == GameSource.Itr2Ea
                ? EaSource.IsPinnedMember(config, f.Name) : IsStockContainer(config.Source, f.Name))
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .Select(f =>
            {
                if (config.Source == GameSource.Itr2Ea ? EaSource.IsLink(f) : f.LinkTarget is not null)
                    throw new BridgeException("stock-container-must-not-be-link");
                return (f.Name, f.Length, f.LastWriteTimeUtc);
            }).ToArray();

    public void EnsureUnchanged()
    {
        if (!before.SequenceEqual(Snapshot(config)))
            throw new BridgeException(config.Source == GameSource.Itr2Ea ?
                "ea-source-changed-during-export" : "steam-containers-changed-during-export");
    }

    public void Dispose() => provider.Dispose();
}
