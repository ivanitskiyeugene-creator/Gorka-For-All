using System.Text.Json;
using System.Text.RegularExpressions;
using CUE4Parse.FileProvider.Objects;

namespace EarlyVibes;

internal enum GameSource { Itr2, Itr1, Itr2Ea }

internal static class GameSources
{
    internal static GameSource Parse(string? value) => value switch
    {
        "itr2" => GameSource.Itr2,
        "itr1" => GameSource.Itr1,
        "itr2-ea" => GameSource.Itr2Ea,
        _ => throw new FormatException("Unknown game source.")
    };
    internal static string Key(this GameSource game) => game switch
    {
        GameSource.Itr1 => "itr1", GameSource.Itr2Ea => "itr2-ea", _ => "itr2"
    };
    internal static string AppId(this GameSource game) => game switch
    {
        GameSource.Itr1 => "1012790", GameSource.Itr2 => "2307350",
        _ => throw new BridgeException("ea-is-not-a-steam-manifest-source")
    };
    internal static string Project(this GameSource game) => game == GameSource.Itr1 ? "IntoTheRadius" : "IntoTheRadius2";
    internal static string ContentPrefix(this GameSource game) => game.Project() + "/Content/";
}

internal sealed record AssetSearch(string? Query, string? PathPrefix, int Offset, int Limit);

internal sealed record AssetRequest(string Path, string Export, GameSource Game = GameSource.Itr2)
{
    public string MountedPath
    {
        get
        {
            var rootEnd = Path.IndexOf('/', 1);
            var root = Path[1..rootEnd];
            var remainder = Path[(rootEnd + 1)..];
            if (root.Equals("Game", StringComparison.OrdinalIgnoreCase))
            {
                if (remainder.StartsWith("Plugins/", StringComparison.OrdinalIgnoreCase) ||
                    remainder.StartsWith("Content/", StringComparison.OrdinalIgnoreCase) ||
                    remainder.StartsWith("Config/", StringComparison.OrdinalIgnoreCase))
                    return Game.Project() + "/" + remainder;
                return Game.ContentPrefix() + remainder;
            }
            if (root.Equals("Engine", StringComparison.OrdinalIgnoreCase))
            {
                if (remainder.StartsWith("Plugins/", StringComparison.OrdinalIgnoreCase) ||
                    remainder.StartsWith("Content/", StringComparison.OrdinalIgnoreCase) ||
                    remainder.StartsWith("Config/", StringComparison.OrdinalIgnoreCase))
                    return "Engine/" + remainder;
                return "Engine/Content/" + remainder;
            }
            if (root.Equals(Game.Project(), StringComparison.OrdinalIgnoreCase))
                return Game.Project() + "/" + remainder;
            return Game.Project() + "/Plugins/" + root + "/Content/" + remainder;
        }
    }

    public bool Raw => Export is "raw" or "both";
    public bool Properties => Export is "properties" or "both";
}

internal sealed record Request(string Id, string? BuildId, AssetRequest[] Assets, GameSource Game,
    string? Catalog = null, string? SourceFingerprint = null, AssetSearch? Search = null)
{
    internal bool SkyIndex => Catalog == "sky";
    public const int MaxRequestBytes = 8192;
    public const int DefaultSearchLimit = 100;
    public const int MaxSearchLimit = 500;
    public const int MaxSearchOffset = 1_000_000;
    private static readonly Regex IdPattern = new(@"\A[a-z][a-z0-9-]{2,63}\z", RegexOptions.CultureInvariant);
    private static readonly Regex AssetPattern = new(
        @"\A/[A-Za-z0-9_-]+/(?:[^/\\:*?""<>|\x00-\x1f]+/){0,50}[^/\\:*?""<>|\x00-\x1f]+\.[A-Za-z0-9]{1,16}\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex ExtensionPattern = new(@"\A[A-Za-z0-9]{1,16}\z", RegexOptions.CultureInvariant);
    private static readonly Regex PathSegmentPattern = new(@"\A[^/\\:*?""<>|\x00-\x1f]+\z", RegexOptions.CultureInvariant);
    private static readonly Regex WindowsDevice = new(@"\A(?:con|prn|aux|nul|com[0-9]|lpt[0-9])\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly HashSet<string> BlockedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "pak", "utoc", "ucas", "exe", "dll", "sys", "so", "dylib", "pdb", "o",
        "bat", "cmd", "ps1", "uexp", "ubulk", "uptnl", "uhd"
    };

    internal static bool IsId(string id) => IdPattern.IsMatch(id) && !WindowsDevice.IsMatch(id);
    internal static bool IsBuildId(string id) => Regex.IsMatch(id, @"\A[1-9][0-9]{0,19}\z");
    internal static bool IsFingerprint(string? value) => value is not null && Regex.IsMatch(value, @"\A[0-9a-f]{64}\z");
    internal static string Extension(string path) => path[(path.LastIndexOf('.') + 1)..];
    internal static bool IsPackagePath(string path) => GameFile.UePackageExtensionsSet.Contains(Extension(path));
    internal static bool IsSupportedAssetExtension(string extension) => ExtensionPattern.IsMatch(extension) &&
        !BlockedExtensions.Contains(extension) && (!GameFile.UePackagePayloadExtensionsSet.Contains(extension) ||
            extension.Equals("tfc", StringComparison.OrdinalIgnoreCase));

    private static bool SafeSegments(string path)
    {
        var segments = path[1..].Split('/');
        return segments.Length >= 2 && segments.All(segment => segment.Length > 0 && PathSegmentPattern.IsMatch(segment) &&
            segment is not ("." or "..") && !WindowsDevice.IsMatch(segment.Split('.')[0]));
    }

    private static bool IsModsPathExcluded(GameSource game, string path) =>
        (game is GameSource.Itr1 or GameSource.Itr2Ea) &&
        path.StartsWith("/Game/Mods/", StringComparison.OrdinalIgnoreCase);

    internal static bool IsAssetPath(string path, GameSource game)
    {
        if (path.Length > 512 || !AssetPattern.IsMatch(path) || !SafeSegments(path) ||
            !IsSupportedAssetExtension(Extension(path))) return false;
        return !IsModsPathExcluded(game, path);
    }

    private static string? NormalizeSearchPrefix(string value, GameSource game)
    {
        if (value.Length is 0 or > 240 || value.Any(char.IsControl) || !value.StartsWith('/')) return null;
        var path = value.TrimEnd('/');
        if (path.Length == 0) return null;
        var segments = path[1..].Split('/');
        if (segments.Any(segment => segment.Length == 0 || !PathSegmentPattern.IsMatch(segment) ||
                segment is "." or ".." || WindowsDevice.IsMatch(segment.Split('.')[0]))) return null;
        if (segments.Length == 0 || segments[0].Length > 64) return null;
        if (segments[0].Equals("Game", StringComparison.OrdinalIgnoreCase) &&
            (game is GameSource.Itr1 or GameSource.Itr2Ea) &&
            segments.Length > 1 && segments[1].Equals("Mods", StringComparison.OrdinalIgnoreCase)) return null;
        if ((segments[0].Equals("Game", StringComparison.OrdinalIgnoreCase) ||
             segments[0].Equals("Engine", StringComparison.OrdinalIgnoreCase)) &&
            segments.Length > 1 && segments[1].Equals("Content", StringComparison.OrdinalIgnoreCase))
            path = "/" + segments[0] + (segments.Length > 2 ? "/" + string.Join("/", segments.Skip(2)) : "");
        return path + "/";
    }

    private static void Keys(JsonElement obj, string[] required, params string[] optional)
    {
        if (obj.ValueKind != JsonValueKind.Object) throw new FormatException("Expected an object.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in obj.EnumerateObject())
            if ((!required.Contains(property.Name) && !optional.Contains(property.Name)) || !seen.Add(property.Name))
                throw new FormatException("Unexpected or duplicate field.");
        if (!required.All(seen.Contains)) throw new FormatException("Missing field.");
    }

    private static string? ReadString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind != JsonValueKind.String) throw new FormatException("Expected a string.");
        return value.GetString();
    }

    private static int ReadInt(JsonElement obj, string name, int fallback)
    {
        if (!obj.TryGetProperty(name, out var value)) return fallback;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number))
            throw new FormatException("Expected an integer.");
        return number;
    }

    public static Request Parse(string filename, ReadOnlyMemory<byte> data)
    {
        if (data.Length is 0 or > MaxRequestBytes) throw new FormatException("Invalid request size.");
        if (data.Span.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) data = data[3..];
        using var document = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 8 });
        var root = document.RootElement;
        Keys(root, ["version", "id"], "assets", "buildId", "game", "catalog", "sourceFingerprint", "search");
        if (!root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt32(out var versionNumber) || versionNumber != 1)
            throw new FormatException("Invalid request identity.");
        var id = ReadString(root, "id");
        if (id is null || !IsId(id) || filename != id + ".json") throw new FormatException("Invalid request identity.");
        var build = ReadString(root, "buildId");
        if (root.TryGetProperty("buildId", out _) && (build is null || !IsBuildId(build)))
            throw new FormatException("Invalid build ID.");
        var game = root.TryGetProperty("game", out _) ? GameSources.Parse(ReadString(root, "game")) : GameSource.Itr2;
        var ea = game == GameSource.Itr2Ea;
        var hasFingerprint = root.TryGetProperty("sourceFingerprint", out _);
        var fingerprint = ReadString(root, "sourceFingerprint");
        if ((hasFingerprint && (!ea || !IsFingerprint(fingerprint))) || (ea && build is not null))
            throw new FormatException("Use the EA source fingerprint, not a Steam build ID.");

        var hasAssets = root.TryGetProperty("assets", out var items);
        var hasCatalog = root.TryGetProperty("catalog", out _);
        var hasSearch = root.TryGetProperty("search", out var searchElement);
        if (hasSearch)
        {
            if (hasAssets || hasCatalog || (ea && fingerprint is null)) throw new FormatException("Invalid search request.");
            Keys(searchElement, [], "query", "pathPrefix", "offset", "limit");
            var query = ReadString(searchElement, "query")?.Trim();
            if (query is { } text && (text.Length is < 1 or > 120 || text.Any(char.IsControl)))
                throw new FormatException("Invalid search query.");
            var prefixInput = ReadString(searchElement, "pathPrefix");
            var prefix = prefixInput is null ? null : NormalizeSearchPrefix(prefixInput, game);
            if (prefixInput is not null && prefix is null) throw new FormatException("Invalid search path prefix.");
            if (query is null && prefix is null) throw new FormatException("Search needs a query or path prefix.");
            var offset = ReadInt(searchElement, "offset", 0);
            var limit = ReadInt(searchElement, "limit", DefaultSearchLimit);
            if (offset is < 0 or > MaxSearchOffset || limit is < 1 or > MaxSearchLimit)
                throw new FormatException("Search page is outside the allowed range.");
            return new Request(id, build, [], game, SourceFingerprint: fingerprint,
                Search: new AssetSearch(query, prefix, offset, limit));
        }

        if (hasCatalog)
        {
            if (hasAssets) throw new FormatException("Invalid catalog request.");
            var name = ReadString(root, "catalog");
            if (!((game == GameSource.Itr1 && name == "sky") || (ea && name == EaSource.Catalog)))
                throw new FormatException("Invalid catalog request.");
            return new Request(id, build, [], game, name, fingerprint);
        }
        if (ea && fingerprint is null) throw new FormatException("EA Raw requires a source fingerprint.");
        if (!hasAssets || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() is < 1 or > 8)
            throw new FormatException("Expected 1 to 8 exact assets.");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var requests = new List<AssetRequest>();
        foreach (var item in items.EnumerateArray())
        {
            Keys(item, ["path", "export"]);
            var path = ReadString(item, "path");
            var export = ReadString(item, "export");
            var isPackage = path is not null && IsPackagePath(path);
            var isMap = path is not null && Extension(path).Equals("umap", StringComparison.OrdinalIgnoreCase);
            if (path is null || !IsAssetPath(path, game) || !paths.Add(path) ||
                export is not ("raw" or "properties" or "both") || (ea && export != "raw") ||
                (!isPackage && export != "raw") || (isMap && export != "properties"))
                throw new FormatException("Invalid asset path or export type.");
            requests.Add(new AssetRequest(path, export, game));
        }
        return new Request(id, build, requests.ToArray(), game, SourceFingerprint: fingerprint);
    }
}
