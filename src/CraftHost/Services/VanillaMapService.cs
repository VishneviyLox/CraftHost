using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CraftHost.Services;

public sealed record MapDimensionInfo(string Id, string Title, string RegionDirectory, int RegionCount)
{
    public override string ToString() => Title;
}

public sealed record MapPlayerMarker(string Name, double BlockX, double BlockZ);

public sealed record VanillaMapRenderResult(
    string ImagePath,
    int WidthPixels,
    int HeightPixels,
    double OriginBlockX,
    double OriginBlockZ,
    double BlocksPerPixel,
    int RenderedRegions,
    int ExploredChunks,
    string DimensionTitle)
{
    public IReadOnlyList<MapPlayerMarker> Players { get; set; } = new List<MapPlayerMarker>();
    public int TotalRegionFiles { get; set; }
}

public sealed record MapRegionTileInfo(string SourceFile, int Rx, int Rz, string CachePngPath, bool IsCached);

public sealed record MapRegionTileResult(MapRegionTileInfo Tile, string ImagePath, int ExploredChunks, bool FromCache);

public sealed class VanillaMapService
{
    private static readonly ConcurrentDictionary<string, Color> BlockColorCache = new(StringComparer.Ordinal);
    private const int RegionPixels = 512;
    private const int MaxCanvasPixels = 4096;

    public IReadOnlyList<MapDimensionInfo> GetDimensions(string serverDirectory, string levelName)
    {
        string levelDir = Path.Combine(serverDirectory, levelName);
        var result = new List<MapDimensionInfo>();

        string overworldDir = Path.Combine(levelDir, "region");
        result.Add(new MapDimensionInfo("minecraft:overworld", "Основной мир", overworldDir, CountRegions(overworldDir)));

        AddCandidate(result, "minecraft:the_nether", "Нижний мир", new[]
        {
            Path.Combine(levelDir, "DIM-1", "region"),
            Path.Combine(levelDir, "dimensions", "minecraft", "the_nether", "region")
        });
        AddCandidate(result, "minecraft:the_end", "Край", new[]
        {
            Path.Combine(levelDir, "DIM1", "region"),
            Path.Combine(levelDir, "dimensions", "minecraft", "the_end", "region")
        });

        string dimensionsRoot = Path.Combine(levelDir, "dimensions");
        if (Directory.Exists(dimensionsRoot))
        {
            foreach (string nsDir in Directory.EnumerateDirectories(dimensionsRoot).OrderBy(p => p, StringComparer.Ordinal))
            {
                string ns = Path.GetFileName(nsDir);
                foreach (string nameDir in Directory.EnumerateDirectories(nsDir).OrderBy(p => p, StringComparer.Ordinal))
                {
                    string name = Path.GetFileName(nameDir);
                    string id = ns + ":" + name;
                    if (result.Any(d => d.Id == id)) continue;
                    string regionDir = Path.Combine(nameDir, "region");
                    if (Directory.Exists(regionDir))
                        result.Add(new MapDimensionInfo(id, "Измерение " + name.Replace('_', ' '), regionDir, CountRegions(regionDir)));
                }
            }
        }
        return result;
    }

    private static void AddCandidate(List<MapDimensionInfo> list, string id, string title, string[] candidates)
    {
        string chosen = candidates.FirstOrDefault(Directory.Exists) ?? candidates[0];
        if (Directory.Exists(chosen) || list.Any(d => d.Id == id) == false)
        {
            // Нижний мир и Край показываем, только если папка region существует.
            if (Directory.Exists(chosen))
                list.Add(new MapDimensionInfo(id, title, chosen, CountRegions(chosen)));
        }
    }

    private static int CountRegions(string dir) =>
        Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "r.*.*.mca").Count() : 0;

    public async Task<VanillaMapRenderResult> RenderDimensionAsync(
        string serverDirectory,
        string levelName,
        string dimensionId,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        IReadOnlyList<MapDimensionInfo> dims = GetDimensions(serverDirectory, levelName);
        MapDimensionInfo? info = dims.FirstOrDefault(d => d.Id == dimensionId);
        string regionDir = info?.RegionDirectory ?? ResolveRegionDirectory(serverDirectory, levelName, dimensionId);
        string title = info?.Title ?? (dimensionId == "minecraft:overworld" ? "Основной мир" : "Измерение мира");

        string safeId = Sanitize(dimensionId);
        string cacheDir = Path.Combine(serverDirectory, ".crafthost", "map-cache", safeId);
        Directory.CreateDirectory(cacheDir);
        string imagePath = Path.Combine(cacheDir, "overview.png");
        string stampPath = imagePath + ".stamp";

        var regionFiles = Directory.Exists(regionDir)
            ? Directory.EnumerateFiles(regionDir, "r.*.*.mca")
                .Select(f => (Path: f, Coords: TryParseRegionCoords(f)))
                .Where(x => x.Coords.HasValue)
                .Select(x => (x.Path, Rx: x.Coords!.Value.rx, Rz: x.Coords.Value.rz))
                .OrderBy(x => x.Rx).ThenBy(x => x.Rz)
                .ToList()
            : new List<(string Path, int Rx, int Rz)>();

        int totalRegionFiles = regionFiles.Count;
        IReadOnlyList<MapPlayerMarker> players = LoadPlayers(serverDirectory, levelName);
        // Фокусная область: до 49 ближайших регионов вокруг спавна/игроков.
        regionFiles = SelectFocusedRegions(regionFiles, players, Path.Combine(serverDirectory, levelName));
        string stamp = "focus-v3|" + BuildStamp(regionFiles.Select(r => r.Path));

        if (File.Exists(imagePath) && File.Exists(stampPath))
        {
            try
            {
                string cached = await File.ReadAllTextAsync(stampPath, ct).ConfigureAwait(false);
                if (cached.StartsWith(stamp + "\n", StringComparison.Ordinal) &&
                    TryParseMeta(cached.Substring(stamp.Length + 1), out int cw, out int ch, out double cox, out double coz, out double cbpp, out int crr, out int cec))
                {
                    return new VanillaMapRenderResult(imagePath, cw, ch, cox, coz, cbpp, crr, cec, title) { Players = players };
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested) { }
        }

        VanillaMapRenderResult result = await Task.Run(() =>
            BuildMapBitmapSync(regionFiles, totalRegionFiles, title, imagePath, players, progress, ct), ct).ConfigureAwait(false);

        string meta = string.Join("|", result.WidthPixels, result.HeightPixels,
            result.OriginBlockX.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            result.OriginBlockZ.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            result.BlocksPerPixel.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            result.RenderedRegions, result.ExploredChunks);
        try { await File.WriteAllTextAsync(stampPath, stamp + "\n" + meta, ct).ConfigureAwait(false); } catch { }
        return result;
    }

    public IReadOnlyList<MapPlayerMarker> GetPlayerMarkers(string serverDirectory, string levelName) =>
        LoadPlayers(serverDirectory, levelName);

    /// <summary>Возвращает регионы измерения, отсортированные от центра (спавн/игроки) к краям, для постепенной прогрузки.</summary>
    public IReadOnlyList<MapRegionTileInfo> GetRegionTiles(string serverDirectory, string levelName, string dimensionId)
    {
        IReadOnlyList<MapDimensionInfo> dims = GetDimensions(serverDirectory, levelName);
        MapDimensionInfo? info = dims.FirstOrDefault(d => d.Id == dimensionId);
        string regionDir = info?.RegionDirectory ?? ResolveRegionDirectory(serverDirectory, levelName, dimensionId);
        string levelDir = Path.Combine(serverDirectory, levelName);
        var files = Directory.Exists(regionDir)
            ? Directory.EnumerateFiles(regionDir, "r.*.*.mca")
                .Select(f => (Path: f, Coords: TryParseRegionCoords(f)))
                .Where(x => x.Coords.HasValue)
                .Select(x => (Path: x.Path, Rx: x.Coords!.Value.rx, Rz: x.Coords.Value.rz))
                .ToList()
            : new List<(string Path, int Rx, int Rz)>();

        IReadOnlyList<MapPlayerMarker> players = LoadPlayers(serverDirectory, levelName);
        (double fx, double fz) = GetFocusPoint(levelDir, players, files);
        var ordered = files
            .OrderBy(x => Math.Max(Math.Abs((x.Rx + 0.5) * RegionPixels - fx), Math.Abs((x.Rz + 0.5) * RegionPixels - fz)))
            .ThenByDescending(x => { try { return File.GetLastWriteTimeUtc(x.Path).Ticks; } catch { return 0L; } })
            .ToList();

        string cacheDir = Path.Combine(serverDirectory, ".crafthost", "map-cache", "tiles-" + Sanitize(dimensionId));
        var result = new List<MapRegionTileInfo>(ordered.Count);
        foreach (var f in ordered)
        {
            long ticks = 0;
            try { ticks = File.GetLastWriteTimeUtc(f.Path).Ticks; } catch { }
            string png = Path.Combine(cacheDir, $"r.{f.Rx}.{f.Rz}.{ticks}.png");
            result.Add(new MapRegionTileInfo(f.Path, f.Rx, f.Rz, png, File.Exists(png)));
        }
        return result;
    }

    /// <summary>Отрисовывает один регион 512×512 в PNG-кэш; уже готовый неизменённый регион возвращается сразу.</summary>
    public Task<MapRegionTileResult> RenderRegionTileAsync(MapRegionTileInfo tile, CancellationToken ct = default)
    {
        if (File.Exists(tile.CachePngPath))
            return Task.FromResult(new MapRegionTileResult(tile, tile.CachePngPath, -1, true));
        string dir = Path.GetDirectoryName(tile.CachePngPath)!;
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            Directory.CreateDirectory(dir);
            using Bitmap bmp = RenderRegion(tile.SourceFile, tile.Rx, tile.Rz, out int chunks);
            ct.ThrowIfCancellationRequested();
            SavePngAtomic(bmp, tile.CachePngPath);
            try
            {
                foreach (string old in Directory.EnumerateFiles(dir, $"r.{tile.Rx}.{tile.Rz}.*.png"))
                    if (!string.Equals(old, tile.CachePngPath, StringComparison.OrdinalIgnoreCase))
                        try { File.Delete(old); } catch { }
            }
            catch { }
            return new MapRegionTileResult(tile, tile.CachePngPath, chunks, false);
        }, ct);
    }

    private static (double X, double Z) GetFocusPoint(string levelDir, IReadOnlyList<MapPlayerMarker> players, List<(string Path, int Rx, int Rz)> all)
    {
        double focusX = 0, focusZ = 0;
        try
        {
            string levelFile = Path.Combine(levelDir, "level.dat");
            if (File.Exists(levelFile))
            {
                var root = NbtFile.Load(levelFile);
                NbtCompound? data = root.GetCompound("Data") ?? root;
                focusX = data.GetInt("SpawnX", 0);
                focusZ = data.GetInt("SpawnZ", 0);
            }
        }
        catch { focusX = 0; focusZ = 0; }
        if ((Math.Abs(focusX) < 0.01 && Math.Abs(focusZ) < 0.01) && players.Count > 0)
        {
            focusX = players[0].BlockX; focusZ = players[0].BlockZ;
        }
        else if (Math.Abs(focusX) < 0.01 && Math.Abs(focusZ) < 0.01 && all.Count > 0)
        {
            string newest = all.OrderByDescending(x => { try { return File.GetLastWriteTimeUtc(x.Path).Ticks; } catch { return 0L; } }).First().Path;
            var c = TryParseRegionCoords(newest) ?? (0, 0);
            focusX = (c.rx + 0.5) * RegionPixels; focusZ = (c.rz + 0.5) * RegionPixels;
        }
        return (focusX, focusZ);
    }

    private static List<(string Path, int Rx, int Rz)> SelectFocusedRegions(List<(string Path, int Rx, int Rz)> all, IReadOnlyList<MapPlayerMarker> players, string levelDir)
    {
        const int maxRegions = 49;
        if (all.Count <= maxRegions) return all.OrderBy(x => x.Rx).ThenBy(x => x.Rz).ToList();
        double focusX, focusZ;
        try
        {
            string levelFile = Path.Combine(levelDir, "level.dat");
            NbtCompound? data = File.Exists(levelFile) ? (NbtFile.Load(levelFile) as NbtCompound)?.GetCompound("Data") ?? NbtFile.Load(levelFile) as NbtCompound : null;
            focusX = data?.GetInt("SpawnX", 0) ?? 0;
            focusZ = data?.GetInt("SpawnZ", 0) ?? 0;
        }
        catch { focusX = 0; focusZ = 0; }
        if ((Math.Abs(focusX) < 0.01 && Math.Abs(focusZ) < 0.01) && players.Count > 0)
        {
            focusX = players[0].BlockX; focusZ = players[0].BlockZ;
        }
        else if (Math.Abs(focusX) < 0.01 && Math.Abs(focusZ) < 0.01)
        {
            string newest = all.OrderByDescending(x => { try { return File.GetLastWriteTimeUtc(x.Path).Ticks; } catch { return 0L; } }).First().Path;
            var c = TryParseRegionCoords(newest) ?? (0, 0);
            focusX = (c.rx + 0.5) * 512; focusZ = (c.rz + 0.5) * 512;
        }
        double CenterX(int rx) => (rx + 0.5) * 512;
        double CenterZ(int rz) => (rz + 0.5) * 512;
        return all.OrderBy(x => Math.Max(Math.Abs(CenterX(x.Rx) - focusX), Math.Abs(CenterZ(x.Rz) - focusZ)))
                  .ThenByDescending(x => { try { return File.GetLastWriteTimeUtc(x.Path).Ticks; } catch { return 0L; } })
                  .Take(maxRegions).OrderBy(x => x.Rx).ThenBy(x => x.Rz).ToList();
    }

    private static VanillaMapRenderResult BuildMapBitmapSync(List<(string Path, int Rx, int Rz)> regionFiles, int totalRegions,
        string title, string imagePath, IReadOnlyList<MapPlayerMarker> players, IProgress<string>? progress, CancellationToken ct)
    {
        VanillaMapRenderResult result;
        if (regionFiles.Count == 0)
        {
            using Bitmap placeholder = DrawPlaceholder();
            SavePngAtomic(placeholder, imagePath);
            result = new VanillaMapRenderResult(imagePath, placeholder.Width, placeholder.Height, 0, 0, 1, 0, 0, title)
            { Players = players, TotalRegionFiles = totalRegions };
        }
        else
        {
            int minRx = regionFiles.Min(r => r.Rx), maxRx = regionFiles.Max(r => r.Rx);
            int minRz = regionFiles.Min(r => r.Rz), maxRz = regionFiles.Max(r => r.Rz);
            int spanW = (maxRx - minRx + 1) * RegionPixels, spanH = (maxRz - minRz + 1) * RegionPixels;
            double bpp = Math.Max(1, Math.Ceiling(Math.Max(spanW, spanH) / (double)MaxCanvasPixels));
            int outW = Math.Min(MaxCanvasPixels, (int)Math.Ceiling(spanW / bpp)), outH = Math.Min(MaxCanvasPixels, (int)Math.Ceiling(spanH / bpp));
            int exploredChunks = 0;
            using var canvas = new Bitmap(outW, outH, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(canvas))
            {
                g.Clear(Color.FromArgb(22, 28, 38));
                int done = 0;
                foreach (var rf in regionFiles)
                {
                    ct.ThrowIfCancellationRequested();
                    done++;
                    if (done % 5 == 0 || done == regionFiles.Count) progress?.Report($"Обновляю карту: {done} из {regionFiles.Count} участков…");
                    using Bitmap regionBmp = RenderRegion(rf.Path, rf.Rx, rf.Rz, out int chunkCount);
                    exploredChunks += chunkCount;
                    float dx = (float)((rf.Rx - minRx) * RegionPixels / bpp), dy = (float)((rf.Rz - minRz) * RegionPixels / bpp);
                    float dw = (float)(RegionPixels / bpp) + 0.5f, dh = (float)(RegionPixels / bpp) + 0.5f;
                    g.DrawImage(regionBmp, new RectangleF(dx, dy, dw, dh));
                }
            }
            SavePngAtomic(canvas, imagePath);
            result = new VanillaMapRenderResult(imagePath, outW, outH, minRx * RegionPixels, minRz * RegionPixels, bpp, regionFiles.Count, exploredChunks, title)
            { Players = players, TotalRegionFiles = totalRegions };
        }
        return result;
    }

    private static string ResolveRegionDirectory(string serverDir, string levelName, string dimensionId)
    {
        string levelDir = Path.Combine(serverDir, levelName);
        if (dimensionId == "minecraft:overworld" || dimensionId == "overworld") return Path.Combine(levelDir, "region");
        if (dimensionId == "minecraft:the_nether")
        {
            string a = Path.Combine(levelDir, "DIM-1", "region");
            if (Directory.Exists(a)) return a;
        }
        if (dimensionId == "minecraft:the_end")
        {
            string a = Path.Combine(levelDir, "DIM1", "region");
            if (Directory.Exists(a)) return a;
        }
        string[] parts = dimensionId.Split(':');
        if (parts.Length == 2)
            return Path.Combine(levelDir, "dimensions", Sanitize(parts[0]), Sanitize(parts[1]), "region");
        return Path.Combine(levelDir, "region");
    }

    private static (int rx, int rz)? TryParseRegionCoords(string path)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        string[] parts = name.Split('.');
        if (parts.Length == 3 && int.TryParse(parts[1], out int rx) && int.TryParse(parts[2], out int rz))
            return (rx, rz);
        return null;
    }

    private static string BuildStamp(IEnumerable<string> files)
    {
        var sb = new StringBuilder();
        foreach (string f in files)
        {
            var fi = new FileInfo(f);
            sb.Append(fi.Name).Append(':').Append(fi.Length).Append(':').Append(fi.LastWriteTimeUtc.Ticks).Append(';');
        }
        return sb.ToString();
    }

    private static bool TryParseMeta(string s, out int w, out int h, out double ox, out double oz, out double bpp, out int rr, out int ec)
    {
        w = h = rr = ec = 0; ox = oz = 0; bpp = 1;
        string[] p = s.Trim().Split('|');
        if (p.Length != 7) return false;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        return int.TryParse(p[0], out w) && int.TryParse(p[1], out h) &&
               double.TryParse(p[2], System.Globalization.NumberStyles.Float, inv, out ox) &&
               double.TryParse(p[3], System.Globalization.NumberStyles.Float, inv, out oz) &&
               double.TryParse(p[4], System.Globalization.NumberStyles.Float, inv, out bpp) &&
               int.TryParse(p[5], out rr) && int.TryParse(p[6], out ec);
    }

    private static Bitmap RenderRegion(string path, int rx, int rz, out int exploredChunks)
    {
        exploredChunks = 0;
        var pixels = new int[RegionPixels * RegionPixels];
        int bg = Color.FromArgb(255, 20, 26, 34).ToArgb();
        Array.Fill(pixels, bg);
        byte[] locations = new byte[4096];
        byte[] fileData;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            if (fs.Length < 8192) return BuildBitmapFromPixels(pixels);
            fs.ReadExactly(locations, 0, 4096);
            fileData = new byte[(int)Math.Min(fs.Length, 64L * 1024 * 1024)];
            fs.Position = 0;
            fs.ReadExactly(fileData, 0, fileData.Length);
        }
        for (int index = 0; index < 1024; index++)
        {
            int sectorOffset = (locations[index * 4] << 16) | (locations[index * 4 + 1] << 8) | locations[index * 4 + 2];
            int sectorCount = locations[index * 4 + 3];
            if (sectorOffset == 0 || sectorCount == 0) continue;
            long byteOffset = (long)sectorOffset * 4096;
            if (byteOffset + 5 > fileData.Length) continue;
            try
            {
                int length = BinaryPrimitives.ReadInt32BigEndian(fileData.AsSpan((int)byteOffset, 4));
                byte compression = fileData[byteOffset + 4];
                if (length <= 1 || byteOffset + 4 + length > fileData.Length || length > sectorCount * 4096 + 1024) continue;
                if (compression == 127) continue;
                NbtCompound? root = ReadChunkNbt(fileData, (int)byteOffset + 5, length - 1, compression);
                if (root == null) continue;
                int chunkX = root.GetInt("xPos", rx * 32 + (index % 32));
                int chunkZ = root.GetInt("zPos", rz * 32 + (index / 32));
                var colors = ExtractColumnColors(root, out int filled);
                if (filled == 0) continue;
                exploredChunks++;
                int baseX = (((chunkX - rx * 32) % 32) + 32) % 32 * 16;
                int baseZ = (((chunkZ - rz * 32) % 32) + 32) % 32 * 16;
                for (int z = 0; z < 16; z++)
                    for (int x = 0; x < 16; x++)
                        pixels[(baseZ + z) * RegionPixels + baseX + x] = colors[z * 16 + x].ToArgb();
            }
            catch { }
        }
        return BuildBitmapFromPixels(pixels);
    }

    private static Bitmap BuildBitmapFromPixels(int[] pixels)
    {
        var bmp = new Bitmap(RegionPixels, RegionPixels, PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, RegionPixels, RegionPixels), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try { System.Runtime.InteropServices.Marshal.Copy(pixels, 0, data.Scan0, pixels.Length); }
        finally { bmp.UnlockBits(data); }
        return bmp;
    }

    private static NbtCompound? ReadChunkNbt(byte[] data, int offset, int count, byte compression)
    {
        using var ms = new MemoryStream(data, offset, count, false);
        Stream stream = compression switch
        {
            2 => new ZLibStream(ms, CompressionMode.Decompress),
            1 => new GZipStream(ms, CompressionMode.Decompress),
            3 => ms,
            _ => throw new InvalidDataException("Unknown compression")
        };
        using (stream)
        {
            if (compression == 3) return NbtFile.Read(ms);
            return NbtFile.Read(stream);
        }
    }

    private static Color[] ExtractColumnColors(NbtCompound root, out int filled)
    {
        var result = new Color[256];
        for (int i = 0; i < result.Length; i++) result[i] = Color.FromArgb(18, 20, 26);
        filled = 0;

        NbtCompound level = root.GetCompound("Level") ?? root;
        NbtList? sections = root.GetList("sections") ?? level.GetList("sections") ?? level.GetList("Sections");
        var secList = new List<(int Y, NbtCompound Sec)>();
        if (sections != null)
            foreach (NbtTag t in sections.Items)
                if (t is NbtCompound c)
                {
                    int y = c.Get("Y") is NbtByte b ? b.Value : c.GetInt("Y", -64);
                    secList.Add((y, c));
                }
        secList.Sort((a, b) => b.Y.CompareTo(a.Y));

        var solidColor = new Color[256];
        var hasSolid = new bool[256];
        var chosenY = new int[256];
        var liquidColor = new Color[256];
        var hasLiquid = new bool[256];
        var liquidY = new int[256];

        foreach ((int secY, NbtCompound sec) in secList)
        {
            bool allColumnsDone = true;
            for (int c = 0; c < 256; c++) if (!hasSolid[c]) { allColumnsDone = false; break; }
            if (allColumnsDone) break;

            NbtCompound? bs = sec.GetCompound("block_states");
            NbtList? palette = bs?.GetList("palette");
            if (palette == null || palette.Items.Count == 0) continue;
            var kinds = new byte[palette.Items.Count];
            var palColors = new Color[palette.Items.Count];
            for (int i = 0; i < kinds.Length; i++)
            {
                string n = (palette.Items[i] as NbtCompound)?.GetString("Name", "minecraft:air") ?? "minecraft:air";
                if (IsAir(n)) kinds[i] = 0;
                else if (IsLiquid(n)) { kinds[i] = 1; palColors[i] = BlockColorCache.GetOrAdd(n, BlockColor); }
                else { kinds[i] = 2; palColors[i] = BlockColorCache.GetOrAdd(n, BlockColor); }
            }
            long[]? data = (bs?.Get("data") as NbtLongArray)?.Value;
            // Сплошная секция из блока №0 (чаще всего воздух или вода) не требует цикла по 4096 ячеек.
            if (data == null || data.Length == 0 || data.All(v => v == 0))
            {
                if (kinds.Length > 0 && kinds[0] == 0) continue;
                if (kinds.Length > 0 && kinds[0] == 2)
                {
                    for (int col = 0; col < 256; col++)
                        if (!hasSolid[col]) { solidColor[col] = palColors[0]; chosenY[col] = secY * 16 + 15; hasSolid[col] = true; }
                }
                continue;
            }
            int bits = Math.Max(4, (int)Math.Ceiling(Math.Log2(Math.Max(1, kinds.Length))));
            int perLong = Math.Max(1, 64 / bits);
            long mask = (1L << bits) - 1;

            for (int ly = 15; ly >= 0; ly--)
            {
                for (int z = 0; z < 16; z++)
                    for (int x = 0; x < 16; x++)
                    {
                        int col = z * 16 + x;
                        if (hasSolid[col]) continue;
                        int idx = (ly * 16 + z) * 16 + x;
                        int p = 0;
                        if (data != null && data.Length > 0)
                        {
                            int longIdx = idx / perLong;
                            if (longIdx < data.Length)
                                p = (int)((data[longIdx] >> ((idx % perLong) * bits)) & mask);
                        }
                        if (p < 0 || p >= kinds.Length) p = 0;
                        byte kind = kinds[p];
                        if (kind == 0) continue;
                        int wy = secY * 16 + ly;
                        if (kind == 1)
                        {
                            if (!hasLiquid[col]) { liquidColor[col] = palColors[p]; liquidY[col] = wy; hasLiquid[col] = true; }
                        }
                        else
                        {
                            solidColor[col] = palColors[p];
                            chosenY[col] = wy;
                            hasSolid[col] = true;
                        }
                    }
            }
        }

        for (int col = 0; col < 256; col++)
        {
            if (hasSolid[col])
            {
                result[col] = Shade(solidColor[col], chosenY[col]);
                filled++;
            }
            else if (hasLiquid[col])
            {
                result[col] = Shade(liquidColor[col], liquidY[col]);
                filled++;
            }
        }

        if (filled == 0)
        {
            byte[]? legacy = (level.Get("Blocks") as NbtByteArray)?.Value;
            if (legacy != null && legacy.Length >= 32768)
            {
                int height = legacy.Length / 256;
                for (int z = 0; z < 16; z++)
                    for (int x = 0; x < 16; x++)
                    {
                        int col = z * 16 + x;
                        for (int y = height - 1; y >= 0; y--)
                        {
                            byte id = legacy[(y * 16 + z) * 16 + x];
                            if (id == 0) continue;
                            result[col] = Shade(LegacyColor(id), y);
                            filled++;
                            break;
                        }
                    }
            }
        }
        return result;
    }

    private static bool IsAir(string name) =>
        name.EndsWith(":air", StringComparison.Ordinal) || name == "air" ||
        name.Contains("cave_air", StringComparison.Ordinal) || name.Contains("void_air", StringComparison.Ordinal);

    private static bool IsLiquid(string name) =>
        name.Contains("water", StringComparison.Ordinal) || name.Contains("lava", StringComparison.Ordinal);

    private static Color Shade(Color c, int y)
    {
        double f = Math.Clamp(0.78 + (y - 64) * 0.0025, 0.6, 1.3);
        return Color.FromArgb((int)Math.Clamp(c.R * f, 0, 255), (int)Math.Clamp(c.G * f, 0, 255), (int)Math.Clamp(c.B * f, 0, 255));
    }

    private static Color LegacyColor(byte id) => id switch
    {
        1 => Color.FromArgb(125, 125, 125),
        2 => Color.FromArgb(95, 159, 53),
        3 => Color.FromArgb(134, 96, 67),
        8 or 9 => Color.FromArgb(46, 92, 210),
        10 or 11 => Color.FromArgb(232, 96, 24),
        12 => Color.FromArgb(219, 211, 160),
        13 => Color.FromArgb(136, 132, 130),
        17 => Color.FromArgb(109, 85, 50),
        18 => Color.FromArgb(58, 128, 36),
        24 => Color.FromArgb(216, 203, 155),
        35 => Color.FromArgb(222, 222, 222),
        79 => Color.FromArgb(145, 183, 253),
        80 => Color.FromArgb(245, 250, 250),
        87 => Color.FromArgb(112, 40, 40),
        121 => Color.FromArgb(218, 224, 162),
        _ => Color.FromArgb(130, 130, 135)
    };

    private static Color BlockColor(string fullName)
    {
        string name = fullName.Contains(':') ? fullName.Substring(fullName.IndexOf(':') + 1) : fullName;
        if (name.Contains("grass_block")) return Color.FromArgb(95, 159, 53);
        if (name.Contains("mycelium")) return Color.FromArgb(111, 99, 105);
        if (name.Contains("podzol")) return Color.FromArgb(121, 85, 38);
        if (name.Contains("water")) return Color.FromArgb(46, 92, 210);
        if (name.Contains("lava") || name.Contains("magma")) return Color.FromArgb(232, 96, 24);
        if (name.Contains("deepslate")) return Color.FromArgb(80, 80, 84);
        if (name.Contains("bedrock")) return Color.FromArgb(55, 55, 55);
        if (name.Contains("stone")) return Color.FromArgb(125, 125, 125);
        if (name.Contains("cobble")) return Color.FromArgb(110, 110, 110);
        if (name.Contains("gravel")) return Color.FromArgb(136, 132, 130);
        if (name.Contains("sandstone")) return Color.FromArgb(216, 203, 155);
        if (name.Contains("red_sand")) return Color.FromArgb(196, 116, 55);
        if (name.Contains("sand")) return Color.FromArgb(219, 211, 160);
        if (name.Contains("snow")) return Color.FromArgb(245, 250, 250);
        if (name.Contains("packed_ice") || name.Contains("blue_ice")) return Color.FromArgb(110, 160, 240);
        if (name.Contains("ice")) return Color.FromArgb(145, 183, 253);
        if (name.Contains("dirt") || name.Contains("mud") || name.Contains("coarse")) return Color.FromArgb(134, 96, 67);
        if (name.Contains("obsidian")) return Color.FromArgb(32, 20, 48);
        if (name.Contains("bed")) return Color.FromArgb(160, 40, 40);
        if (name.Contains("netherrack") || name.Contains("nether_brick") || name.Contains("crimson_nylium")) return Color.FromArgb(112, 40, 40);
        if (name.Contains("soul_sand") || name.Contains("soul_soil")) return Color.FromArgb(84, 62, 50);
        if (name.Contains("basalt") || name.Contains("blackstone")) return Color.FromArgb(70, 64, 66);
        if (name.Contains("warped_nylium")) return Color.FromArgb(42, 138, 116);
        if (name.Contains("end_stone")) return Color.FromArgb(218, 224, 162);
        if (name.Contains("purpur")) return Color.FromArgb(169, 125, 169);
        if (name.Contains("terracotta")) return Color.FromArgb(152, 95, 64);
        if (name.Contains("wool") || name.Contains("carpet")) return Color.FromArgb(222, 222, 222);
        if (name.Contains("concrete")) return Color.FromArgb(160, 165, 170);
        if (name.Contains("leaves") || name.Contains("leaves")) return Color.FromArgb(58, 128, 36);
        if (name.Contains("_log") || name.Contains("_wood") || name.Contains("planks")) return Color.FromArgb(162, 130, 78);
        if (name.Contains("cactus")) return Color.FromArgb(66, 134, 44);
        if (name.Contains("ore")) return Color.FromArgb(112, 118, 124);

        uint hash = 2166136261u;
        foreach (char c in fullName) hash = (hash ^ c) * 16777619u;
        return Color.FromArgb(90 + (int)(hash % 120), 90 + (int)((hash >> 8) % 120), 90 + (int)((hash >> 16) % 120));
    }

    private static Bitmap DrawPlaceholder()
    {
        var bmp = new Bitmap(RegionPixels, RegionPixels, PixelFormat.Format24bppRgb);
        using Graphics g = Graphics.FromImage(bmp);
        g.Clear(Color.FromArgb(24, 27, 34));
        using var pen = new Pen(Color.FromArgb(42, 48, 58));
        for (int i = 0; i <= RegionPixels; i += 32)
        {
            g.DrawLine(pen, i, 0, i, RegionPixels);
            g.DrawLine(pen, 0, i, RegionPixels, i);
        }
        Font font = CreateFont(11f);
        using (font)
        using (var brush = new SolidBrush(Color.FromArgb(215, 220, 228)))
        using (var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            g.DrawString("Нет сохранённых чанков в этом измерении", font, brush, new RectangleF(16, 200, 480, 112), fmt);
        return bmp;
    }

    private static Font CreateFont(float size)
    {
        try { return new Font("Segoe UI", size); }
        catch { return new Font(FontFamily.GenericSansSerif, size); }
    }

    private static void SavePngAtomic(Bitmap bmp, string path)
    {
        string tmp = path + ".tmp";
        bmp.Save(tmp, ImageFormat.Png);
        File.Move(tmp, path, overwrite: true);
    }

    private IReadOnlyList<MapPlayerMarker> LoadPlayers(string serverDirectory, string levelName)
    {
        var list = new List<MapPlayerMarker>();
        string playerDir = Path.Combine(serverDirectory, levelName, "playerdata");
        if (!Directory.Exists(playerDir)) return list;
        foreach (string file in Directory.EnumerateFiles(playerDir, "*.dat"))
        {
            try
            {
                NbtCompound nbt = NbtFile.Load(file);
                NbtList? pos = nbt.GetList("Pos");
                if (pos == null || pos.Items.Count < 3 || pos.Items[0] is not NbtDouble dx || pos.Items[2] is not NbtDouble dz) continue;
                string uuid = Path.GetFileNameWithoutExtension(file);
                list.Add(new MapPlayerMarker(MapPlayerDisplayName(uuid, serverDirectory), dx.Value, dz.Value));
            }
            catch { }
        }
        return list;
    }

    public static string MapPlayerDisplayName(string uuidOrFile, string serverDirectory)
    {
        string uuid = uuidOrFile;
        try
        {
            string cachePath = Path.Combine(serverDirectory, "usercache.json");
            if (File.Exists(cachePath))
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(cachePath));
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    foreach (JsonElement el in doc.RootElement.EnumerateArray())
                        if (el.TryGetProperty("uuid", out JsonElement u) &&
                            string.Equals(u.GetString(), uuid, StringComparison.OrdinalIgnoreCase) &&
                            el.TryGetProperty("name", out JsonElement n))
                            return n.GetString() ?? uuidOrFile;
            }
        }
        catch { }
        return uuidOrFile;
    }

    private static string Sanitize(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(value.Length);
        foreach (char c in value) sb.Append(Array.IndexOf(invalid, c) >= 0 || c == ':' || c == '/' || c == '\\' ? '_' : c);
        return sb.Length == 0 ? "unknown" : sb.ToString();
    }
}
