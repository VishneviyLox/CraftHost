using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using CraftHost.Services;

namespace CraftHost.Tests;

public static class VanillaMapTests
{
    public static async Task RunAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "crafthost-map-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string serverDir = Path.Combine(root, "serverA");
            string levelName = "custom_world";
            string regionDir = Path.Combine(serverDir, levelName, "region");
            Directory.CreateDirectory(regionDir);

            WriteSyntheticRegion(Path.Combine(regionDir, "r.0.0.mca"), 0, 0);
            WriteSyntheticRegion(Path.Combine(regionDir, "r.1.0.mca"), 1, 0);

            const string uuid = "01234567-89ab-cdef-0123-456789abcdef";
            string playerDir = Path.Combine(serverDir, levelName, "playerdata");
            Directory.CreateDirectory(playerDir);
            var playerNbt = new NbtCompound();
            playerNbt.Set("Pos", new NbtList(NbtTagType.Double, new NbtTag[]
            {
                new NbtDouble(120.5), new NbtDouble(70.0), new NbtDouble(-45.25)
            }));
            NbtFile.Save(Path.Combine(playerDir, uuid + ".dat"), playerNbt);

            var service = new VanillaMapService();
            var dims = service.GetDimensions(serverDir, levelName);
            Assert(dims[0].ToString() == "Основной мир", "ToString измерения должен быть русским заголовком для ComboBox.");
            Assert(dims.Count >= 1 && dims[0].Id == "minecraft:overworld" && dims[0].RegionCount == 2,
                "GetDimensions должен вернуть overworld с 2 регионами.");

            VanillaMapRenderResult result = await service.RenderDimensionAsync(serverDir, levelName, "minecraft:overworld");
            Assert(File.Exists(result.ImagePath), "PNG карты должен существовать.");
            Assert(new FileInfo(result.ImagePath).Length > 200, "PNG карты должен быть больше 200 байт.");
            Assert(result.WidthPixels > 0 && result.HeightPixels > 0, "Размеры PNG должны быть положительными.");
            Assert(Math.Abs(result.OriginBlockX - 0) < 0.001, "OriginBlockX должен быть 0.");
            Assert(result.RenderedRegions == 2, "RenderedRegions должен быть 2, получено " + result.RenderedRegions);
            Assert(result.ExploredChunks >= 2, "ExploredChunks должен быть >= 2.");
            Assert(result.Players.Count == 1 && Math.Abs(result.Players[0].BlockX - 120.5) < 0.001,
                "Должен быть прочитан маркер игрока из playerdata.");

            // Повторный вызов должен попасть в кэш и вернуть ту же картинку.
            VanillaMapRenderResult cached = await service.RenderDimensionAsync(serverDir, levelName, "minecraft:overworld");
            Assert(cached.ImagePath == result.ImagePath && cached.RenderedRegions == 2, "Кэш должен переиспользовать PNG.");

            // Строгая изоляция: другой сервер без region-файлов получает плейсхолдер.
            string emptyServer = Path.Combine(root, "serverB");
            Directory.CreateDirectory(Path.Combine(emptyServer, levelName, "region"));
            VanillaMapRenderResult empty = await service.RenderDimensionAsync(emptyServer, levelName, "minecraft:overworld");
            Assert(empty.RenderedRegions == 0, "Пустой сервер должен иметь RenderedRegions == 0.");
            Assert(File.Exists(empty.ImagePath) && new FileInfo(empty.ImagePath).Length > 200,
                "Плейсхолдер должен сохраняться как валидный PNG.");
            Assert(empty.ImagePath.StartsWith(emptyServer, StringComparison.OrdinalIgnoreCase),
                "Кэш пустого сервера должен лежать внутри его собственной папки.");

            // Постепенная прогрузка по отдельным регионам: каждый регион кэшируется в свой PNG и не перерисовывается повторно.
            var tiles = service.GetRegionTiles(serverDir, levelName, "minecraft:overworld");
            Assert(tiles.Count == 2, "GetRegionTiles должен вернуть 2 региона.");
            var firstTile = await service.RenderRegionTileAsync(tiles[0]);
            Assert(!firstTile.FromCache && File.Exists(firstTile.ImagePath) && new FileInfo(firstTile.ImagePath).Length > 200,
                "Первый тайл должен быть отрисован в валидный PNG.");
            var secondTile = await service.RenderRegionTileAsync(tiles[0]);
            Assert(secondTile.FromCache && secondTile.ImagePath == firstTile.ImagePath,
                "Повторный запрос того же неизменённого региона должен вернуться из кэша (FromCache == true).");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void WriteSyntheticRegion(string path, int rx, int rz)
    {
        var sector = new List<byte>();
        var locations = new byte[4096];
        int nextSector = 2;

        for (int local = 0; local < 2; local++)
        {
            int cx = rx * 32 + local;
            int cz = rz * 32;
            var root = new NbtCompound();
            root.Set("xPos", new NbtInt(cx));
            root.Set("zPos", new NbtInt(cz));

            var palette = new NbtList(NbtTagType.Compound);
            var grass = new NbtCompound();
            grass.Set("Name", new NbtString("minecraft:grass_block"));
            var air = new NbtCompound();
            air.Set("Name", new NbtString("minecraft:air"));
            palette.Items.Add(grass);
            palette.Items.Add(air);

            var blockStates = new NbtCompound();
            blockStates.Set("palette", palette);
            blockStates.Set("data", new NbtLongArray(new long[64]));

            var section = new NbtCompound();
            section.Set("Y", new NbtByte(4));
            section.Set("block_states", blockStates);

            var sections = new NbtList(NbtTagType.Compound);
            sections.Items.Add(section);
            root.Set("sections", sections);

            byte[] uncompressed;
            using (var ms = new MemoryStream())
            {
                NbtFile.Write(ms, root, "");
                uncompressed = ms.ToArray();
            }

            byte[] compressed;
            using (var ms = new MemoryStream())
            {
                using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                    zlib.Write(uncompressed, 0, uncompressed.Length);
                compressed = ms.ToArray();
            }

            int payloadLength = compressed.Length + 1;
            int recordLength = 4 + payloadLength;
            int sectorsNeeded = (recordLength + 4095) / 4096;
            int pos = nextSector * 4096;
            locations[local * 4] = (byte)((nextSector >> 16) & 0xFF);
            locations[local * 4 + 1] = (byte)((nextSector >> 8) & 0xFF);
            locations[local * 4 + 2] = (byte)(nextSector & 0xFF);
            locations[local * 4 + 3] = (byte)sectorsNeeded;

            byte[] record = new byte[sectorsNeeded * 4096];
            BinaryPrimitives.WriteInt32BigEndian(record.AsSpan(0, 4), payloadLength);
            record[4] = 2;
            Array.Copy(compressed, 0, record, 5, compressed.Length);
            sector.AddRange(record);
            nextSector += sectorsNeeded;
            _ = pos;
        }

        using FileStream fs = File.Create(path);
        fs.Write(locations, 0, locations.Length);
        fs.Write(new byte[4096], 0, 4096); // timestamps
        byte[] body = sector.ToArray();
        fs.Write(body, 0, body.Length);
    }
}
