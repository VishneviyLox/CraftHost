using System.IO.Compression;
using System.Text;
using CraftHost.Services;

namespace CraftHost.Tests;

/// <summary>
/// Автономная офлайн-проверка изоляции каталога и иконок предметов между сборками серверов.
/// Не регистрируется в Program.cs, запускается напрямую (ItemIsolationTests.RunAsync()).
/// </summary>
public static class ItemIsolationTests
{
    public static async Task RunAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "CraftHostTests", "ItemIso_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var paths = new AppPaths(Path.Combine(tempRoot, "appdata"), Path.Combine(tempRoot, "docs"));
            paths.EnsureCreated();
            var settings = new SettingsService(paths);
            settings.Load();

            string dirA = Path.Combine(tempRoot, "serverA");
            string dirB = Path.Combine(tempRoot, "serverB");
            Directory.CreateDirectory(Path.Combine(dirA, "mods"));
            Directory.CreateDirectory(Path.Combine(dirB, "mods"));

            byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAFgwJ/lK3Q6wAAAABJRU5ErkJggg==");
            CreateModJar(Path.Combine(dirA, "mods", "modA.jar"), "alpha_pack", "sword", "Меч Альфа", png);
            CreateModJar(Path.Combine(dirB, "mods", "modB.jar"), "beta_pack", "block", "Блок Бета", png);
            // Выключенный мод (.jar.disabled) не должен попадать в строгий каталог сервера.
            CreateModJar(Path.Combine(dirA, "mods", "disabled.jar.disabled"), "disabled_pack", "hidden", "Скрытый", png);

            settings.Settings.Server.ServerDirectory = dirA;
            settings.Settings.Server.LevelName = "custom_world";
            settings.Settings.Server.MinecraftVersion = "1.21.1";

            var catalog = new ItemCatalogService(settings);

            await catalog.EnsureBuiltForAsync(dirA, "custom_world", "1.21.1");
            Assert(catalog.GetName("alpha_pack:sword") == "Меч Альфа", "A contains alpha item with lang name");
            Assert(catalog.GetName("beta_pack:block") == "", "A must not contain beta items");
            Assert(!catalog.Search("beta_pack", 100).Any(), "A search must not return beta items");
            Assert(catalog.GetName("disabled_pack:hidden") == "", ".jar.disabled mods are excluded");

            // Фоновый прогрев каталога B НЕ должен подменить активный каталог A.
            catalog.EnsureBuiltFor(dirB, "world", "1.20.1");
            Assert(catalog.GetName("alpha_pack:sword") == "Меч Альфа" && catalog.GetName("beta_pack:block") == "", "background warm of B must not hijack active A");

            // Переключение активного сервера на B -> parameterless-чтение отдаёт строго B.
            settings.Settings.Server.ServerDirectory = dirB;
            settings.Settings.Server.LevelName = "world";
            settings.Settings.Server.MinecraftVersion = "1.20.1";
            catalog.EnsureBuiltFor(dirB, "world", "1.20.1");
            Assert(catalog.GetName("beta_pack:block") == "Блок Бета", "B contains beta item via O(1) dictionary lookup");
            Assert(catalog.GetDescription("beta_pack:block") != null, "GetDescription works on pinned snapshot");
            Assert(catalog.GetName("alpha_pack:sword") == "", "B must not contain alpha items");

            settings.Settings.Server.ServerDirectory = dirA;
            settings.Settings.Server.LevelName = "custom_world";
            settings.Settings.Server.MinecraftVersion = "1.21.1";
            catalog.EnsureBuiltFor(dirA, "custom_world", "1.21.1");
            Assert(catalog.GetName("alpha_pack:sword") == "Меч Альфа" && catalog.GetName("beta_pack:block") == "", "warm A→B→A switch restores A snapshot only");

            // Добавление нового jar в ту же папку меняет отпечаток и подхватывается без Invalidate/перезапуска.
            CreateModJar(Path.Combine(dirA, "mods", "modA_extra.jar"), "alpha_pack", "extra_sword", "Дополнительный меч", png);
            catalog.EnsureBuiltFor(dirA, "custom_world", "1.21.1");
            Assert(catalog.GetName("alpha_pack:extra_sword") == "Дополнительный меч", "new mod jar in same dir invalidates by fingerprint");
            Assert(catalog.GetName("beta_pack:block") == "", "updated A still isolated from B");

            // Кастомная папка мира (level-name != world) при сканировании playerdata.
            string playerdataDir = Path.Combine(dirA, "custom_world", "playerdata");
            Directory.CreateDirectory(playerdataDir);
            var root = new NbtCompound();
            var invItem = new NbtCompound();
            invItem.Set("id", new NbtString("invonly:artifact"));
            root.Set("Inventory", new NbtList(NbtTagType.Compound, new NbtTag[] { invItem }));
            NbtFile.Save(Path.Combine(playerdataDir, "player1.dat"), root);
            catalog.Invalidate(dirA);
            await catalog.EnsureBuiltForAsync(dirA, "custom_world", "1.21.1");
            Assert(catalog.Search("invonly:artifact").Any(), "playerdata scanned from supplied levelName folder");

            // Параметрическая сборка каталога не переключается молча при GetName на активный профиль, а явная инвалидация сбрасывает кэш.
            catalog.Invalidate(dirA);
            await catalog.EnsureBuiltForAsync(dirA, "custom_world", "1.21.1");
            Assert(catalog.GetName("alpha_pack:sword") == "Меч Альфа", "catalog works after Invalidate(dir)");

            // Иконки: индекс A не должен отдаваться после переключения Settings.Server.ServerDirectory на B.
            var icons = new ItemIconService(settings);
            await icons.EnsureIndexForAsync(dirA);
            Assert(icons.GetIcon("alpha_pack:sword") != null, "icon index A returns A's icon for active dir A");

            settings.Settings.Server.ServerDirectory = dirB;
            Assert(icons.GetIcon("alpha_pack:sword") == null, "GetIcon must not return A's icon after switching to B before B index built");
            Assert(icons.GetIconFor("alpha_pack:sword", dirA) != null, "GetIconFor returns cached icon of directory A");
            Assert(icons.GetIconFor("alpha_pack:sword", dirB) == null, "GetIconFor never serves A's icon for directory B");

            await icons.EnsureIndexAsync(includeClientAssets: false);
            Assert(icons.GetIcon("beta_pack:block") != null, "icon index B returns B's icon");
            Assert(icons.GetIcon("alpha_pack:sword") == null, "icon index B must not contain A's icon");

            icons.Invalidate(dirA);
            Assert(icons.GetIconFor("alpha_pack:sword", dirA) == null, "Invalidate(dirA) removes A's icon index");
            Assert(icons.GetIcon("beta_pack:block") != null, "Invalidate(dirA) keeps unrelated active index B");
        }
        finally
        {
            for (int i = 0; i < 5; i++)
            {
                try
                {
                    if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
                    break;
                }
                catch
                {
                    await Task.Delay(150);
                }
            }
        }
    }

    private static void CreateModJar(string path, string ns, string itemPath, string ruName, byte[] png)
    {
        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        void AddText(string name, string text)
        {
            ZipArchiveEntry e = zip.CreateEntry(name);
            using Stream s = e.Open();
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            s.Write(bytes, 0, bytes.Length);
        }
        AddText($"assets/{ns}/models/item/{itemPath}.json", "{}");
        AddText($"assets/{ns}/lang/ru_ru.json", $"{{\"item.{ns}.{itemPath}\":\"{ruName}\"}}");
        ZipArchiveEntry pngEntry = zip.CreateEntry($"assets/{ns}/textures/item/{itemPath}.png");
        using Stream pngStream = pngEntry.Open();
        pngStream.Write(png, 0, png.Length);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception("ItemIsolation assertion failed: " + message);
    }
}
