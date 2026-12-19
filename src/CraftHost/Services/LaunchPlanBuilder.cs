using System.Text;
using CraftHost.Infrastructure;
using CraftHost.Models;

namespace CraftHost.Services;

public sealed record LaunchPlan(string FileName, IReadOnlyList<string> Arguments, bool IsMinecraft, bool UsesForgeArguments = false);

/// <summary>
/// Формирует команду запуска для любого ядра: Vanilla/Paper/Purpur/Fabric/Quilt — через -jar,
/// Forge/NeoForge — через win_args.txt и user_jvm_args.txt (а также fallback на JAR),
/// свой JAR и произвольный скрипт.
/// </summary>
public sealed class LaunchPlanBuilder
{
    /// <summary>Возвращает текст проблемы или null, если конфигурация готова к запуску.</summary>
    public string? Validate(ServerSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.ServerDirectory))
            return "Не указана папка сервера. Откройте «Настройки» и выберите папку.";

        string dir;
        try { dir = Path.GetFullPath(settings.ServerDirectory); }
        catch { return "Некорректный путь к папке сервера."; }

        if (!Directory.Exists(dir))
            return "Папка сервера ещё не создана. Скачайте ядро во вкладке «Настройки» или укажите существующую папку.";

        if (settings.CoreType == ServerCoreType.Script)
        {
            string script = ResolvePath(dir, settings.JarPath);
            if (!File.Exists(script))
                return $"Скрипт запуска не найден: {script}";
            return null;
        }

        if (string.IsNullOrWhiteSpace(settings.JavaPath) || !File.Exists(settings.JavaPath))
            return "Java не найдена. Во вкладке «Настройки» нажмите «Найти Java» или укажите java.exe вручную.";

        if (settings.CoreType is ServerCoreType.Forge or ServerCoreType.NeoForge && FindForgeArgsFile(dir, settings.CoreType) != null)
        {
            return null;
        }

        string jar = ResolvePath(dir, settings.JarPath);
        if (!File.Exists(jar))
        {
            return settings.CoreType is ServerCoreType.Forge or ServerCoreType.NeoForge
                ? "Не найдены файлы Forge/NeoForge (win_args.txt или JAR). Установите сервер официальным установщиком и укажите папку сервера."
                : $"Файл ядра не найден: {jar}. Скачайте ядро во вкладке «Настройки» или укажите правильный JAR.";
        }

        return null;
    }

    public LaunchPlan Build(ServerSettings settings, bool eulaAccepted)
    {
        string? error = Validate(settings);
        if (error != null) throw new InvalidOperationException(error);

        string dir = Path.GetFullPath(settings.ServerDirectory);
        if (settings.CoreType == ServerCoreType.Script)
        {
            return BuildScriptPlan(settings, dir);
        }

        if (settings.CoreType.IsMinecraftJarCore())
        {
            string eulaPath = Path.Combine(dir, "eula.txt");
            bool alreadyAccepted = File.Exists(eulaPath) &&
                                   File.ReadAllText(eulaPath).Contains("eula=true", StringComparison.OrdinalIgnoreCase);
            if (!eulaAccepted && !alreadyAccepted)
            {
                throw new EulaRequiredException();
            }
            if (!alreadyAccepted)
            {
                File.WriteAllText(eulaPath, "# Создано CraftHost после подтверждения пользователем" + Environment.NewLine + "eula=true" + Environment.NewLine);
            }
        }

        if (settings.CoreType is ServerCoreType.Forge or ServerCoreType.NeoForge)
        {
            string? argsFile = FindForgeArgsFile(dir, settings.CoreType);
            if (argsFile != null)
            {
                WriteUserJvmArgs(dir, settings);
                var forgeArgs = new List<string>
                {
                    "@user_jvm_args.txt",
                    "@" + Path.GetRelativePath(dir, argsFile)
                };
                forgeArgs.AddRange(CommandLineTokenizer.Split(settings.ProgramArguments));
                return new LaunchPlan(settings.JavaPath, forgeArgs, IsMinecraft: true, UsesForgeArguments: true);
            }
        }

        var args = new List<string>
        {
            $"-Xms{Math.Max(128, settings.MinMemoryMb)}M",
            $"-Xmx{Math.Max(256, settings.MaxMemoryMb)}M",
            "-Dfile.encoding=UTF-8",
            "-Dsun.stdout.encoding=UTF-8",
            "-Dsun.stderr.encoding=UTF-8"
        };
        args.AddRange(CommandLineTokenizer.Split(settings.JvmArguments));

        string jar = ResolvePath(dir, settings.JarPath);
        args.Add("-jar");
        args.Add(jar);
        args.AddRange(CommandLineTokenizer.Split(settings.ProgramArguments));
        return new LaunchPlan(settings.JavaPath, args, IsMinecraft: settings.CoreType.IsMinecraftJarCore());
    }

    private static LaunchPlan BuildScriptPlan(ServerSettings settings, string dir)
    {
        string script = ResolvePath(dir, settings.JarPath);
        string ext = Path.GetExtension(script).ToLowerInvariant();
        List<string> extra = CommandLineTokenizer.Split(settings.ProgramArguments).ToList();

        switch (ext)
        {
            case ".ps1":
            {
                string powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                if (!File.Exists(powershell)) powershell = "powershell.exe";
                var args = new List<string> { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script };
                args.AddRange(extra);
                return new LaunchPlan(powershell, args, IsMinecraft: false);
            }
            case ".bat":
            case ".cmd":
            {
                string cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                var args = new List<string> { "/d", "/c", script };
                args.AddRange(extra);
                return new LaunchPlan(cmd, args, IsMinecraft: false);
            }
            case ".jar":
            {
                string java = settings.JavaPath;
                if (string.IsNullOrWhiteSpace(java) || !File.Exists(java))
                    throw new InvalidOperationException("Для запуска JAR-скрипта необходимо указать Java.");
                var args = new List<string>
                {
                    $"-Xms{Math.Max(128, settings.MinMemoryMb)}M",
                    $"-Xmx{Math.Max(256, settings.MaxMemoryMb)}M",
                    "-Dfile.encoding=UTF-8",
                    "-Dsun.stdout.encoding=UTF-8",
                    "-Dsun.stderr.encoding=UTF-8"
                };
                args.AddRange(CommandLineTokenizer.Split(settings.JvmArguments));
                args.Add("-jar");
                args.Add(script);
                args.AddRange(extra);
                return new LaunchPlan(java, args, IsMinecraft: false);
            }
            case ".sh":
            {
                var args = new List<string> { script };
                args.AddRange(extra);
                return new LaunchPlan("bash", args, IsMinecraft: false);
            }
            default:
            {
                var args = new List<string>();
                args.AddRange(extra);
                return new LaunchPlan(script, args, IsMinecraft: false);
            }
        }
    }

    private static void WriteUserJvmArgs(string dir, ServerSettings settings)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Создано CraftHost — параметры памяти и JVM");
        sb.AppendLine($"-Xms{Math.Max(128, settings.MinMemoryMb)}M");
        sb.AppendLine($"-Xmx{Math.Max(256, settings.MaxMemoryMb)}M");
        sb.AppendLine("-Dfile.encoding=UTF-8");
        sb.AppendLine("-Dsun.stdout.encoding=UTF-8");
        sb.AppendLine("-Dsun.stderr.encoding=UTF-8");
        foreach (string token in CommandLineTokenizer.Split(settings.JvmArguments))
        {
            sb.AppendLine(token);
        }
        File.WriteAllText(Path.Combine(dir, "user_jvm_args.txt"), sb.ToString(), new UTF8Encoding(false));
    }

    /// <summary>Ищет win_args.txt современного Forge/NeoForge в папке libraries.</summary>
    public static string? FindForgeArgsFile(string serverDirectory, ServerCoreType type)
    {
        string libraries = Path.Combine(serverDirectory, "libraries");
        if (!Directory.Exists(libraries)) return null;
        string vendor = type == ServerCoreType.NeoForge ? "neoforged" : "minecraftforge";
        string alt = type == ServerCoreType.NeoForge ? "neoforge" : "forge";

        try
        {
            return Directory.EnumerateFiles(libraries, "win_args.txt", SearchOption.AllDirectories)
                .Where(p => p.Replace('\\', '/').Contains("/" + vendor + "/", StringComparison.OrdinalIgnoreCase) ||
                            p.Replace('\\', '/').Contains("/" + alt + "/", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private static string ResolvePath(string serverDirectory, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return serverDirectory;
        return Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(serverDirectory, path));
    }
}
