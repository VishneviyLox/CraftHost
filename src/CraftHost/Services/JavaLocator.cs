using System.Diagnostics;
using System.Text.RegularExpressions;
using CraftHost.Models;

namespace CraftHost.Services;

/// <summary>Ищет установленные Java-рантаймы: PATH, JAVA_HOME, стандартные каталоги и runtime из .minecraft на всех фиксированных дисках.</summary>
public sealed partial class JavaLocator
{
    private readonly List<JavaInfo> _cache = new();
    private bool _scanned;
    private readonly SemaphoreSlim _scanLock = new(1, 1);

    [GeneratedRegex("version \"([^\"]+)\"")]
    private static partial Regex VersionRegex();

    public async Task<IReadOnlyList<JavaInfo>> DiscoverAsync(bool forceRefresh = false)
    {
        if (_scanned && !forceRefresh) return _cache.ToList();
        await _scanLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_scanned && !forceRefresh) return _cache.ToList();
            List<string> candidates = CollectCandidates();
            var found = new List<JavaInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string candidate in candidates)
            {
                string full;
                try { full = Path.GetFullPath(candidate); }
                catch { continue; }
                if (!seen.Add(full) || !File.Exists(full)) continue;

                JavaInfo? info = await ReadJavaInfoAsync(full).ConfigureAwait(false);
                if (info != null) found.Add(info);
            }

            _cache.Clear();
            _cache.AddRange(found
                .OrderByDescending(j => j.Major)
                .ThenByDescending(j => j.Version, StringComparer.OrdinalIgnoreCase));
            _scanned = true;
            return _cache.ToList();
        }
        finally
        {
            _scanLock.Release();
        }
    }

    public static JavaInfo? PickRecommended(IEnumerable<JavaInfo> javas, string? minecraftVersion)
    {
        List<JavaInfo> list = javas.ToList();
        if (list.Count == 0) return null;
        int target = RequiredJavaMajor(minecraftVersion);
        JavaInfo? exact = list.FirstOrDefault(j => j.Major == target);
        if (exact != null) return exact;
        JavaInfo? higher = list.Where(j => j.Major > target).OrderBy(j => j.Major).FirstOrDefault();
        return higher ?? list.OrderByDescending(j => j.Major).First();
    }

    public static int RequiredJavaMajor(string? minecraftVersion)
    {
        if (string.IsNullOrWhiteSpace(minecraftVersion)) return 21;
        string v = minecraftVersion.Trim();
        if (!v.StartsWith("1.", StringComparison.Ordinal)) return 21;

        string[] parts = v.Split('.', '-', ' ');
        if (parts.Length < 2 || !int.TryParse(parts[1], out int minor)) return 17;
        int patch = parts.Length > 2 && int.TryParse(parts[2], out int p) ? p : 0;

        return minor switch
        {
            >= 21 => 21,
            20 when patch >= 5 => 21,
            >= 18 => 17,
            17 => 17,
            _ => 8
        };
    }

    private static List<string> CollectCandidates()
    {
        var candidates = new List<string>();

        void AddJavaFromHome(string? home)
        {
            if (string.IsNullOrWhiteSpace(home)) return;
            try { candidates.Add(Path.Combine(home, "bin", "java.exe")); } catch { }
            try { candidates.Add(Path.Combine(home, "bin", "javaw.exe")); } catch { }
        }

        AddJavaFromHome(Environment.GetEnvironmentVariable("JAVA_HOME"));

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try { candidates.Add(Path.Combine(dir.Trim('"'), "java.exe")); } catch { }
            }
        }

        // Рантаймы из .minecraft в профиле пользователя и в AppData.
        foreach (string mcRoot in new[]
                 {
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".minecraft"),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft")
                 })
        {
            AddRuntimeCandidates(candidates, Path.Combine(mcRoot, "runtime"));
        }

        // .minecraft на всех фиксированных дисках (например, D:\.minecraft).
        try
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                AddRuntimeCandidates(candidates, Path.Combine(drive.RootDirectory.FullName, ".minecraft", "runtime"));
            }
        }
        catch
        {
            // ignore
        }

        // Стандартные каталоги JDK/JRE.
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string[] vendorRoots =
        {
            Path.Combine(programFiles, "Java"),
            Path.Combine(programFiles, "Eclipse Adoptium"),
            Path.Combine(programFiles, "Microsoft"),
            Path.Combine(programFiles, "BellSoft"),
            Path.Combine(programFiles, "Zulu"),
            Path.Combine(programFiles, "Amazon Corretto"),
            Path.Combine(programFiles, "AdoptOpenJDK"),
            Path.Combine(programFilesX86, "Java"),
            @"C:\Program Files\Common Files\Oracle\Java\javapath"
        };

        foreach (string root in vendorRoots)
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                if (File.Exists(Path.Combine(root, "java.exe")))
                {
                    candidates.Add(Path.Combine(root, "java.exe"));
                    continue;
                }
                foreach (string dir in Directory.EnumerateDirectories(root))
                {
                    AddJavaFromHome(dir);
                }
            }
            catch
            {
                // ignore
            }
        }

        return candidates;
    }

    private static void AddRuntimeCandidates(List<string> candidates, string runtimeDir)
    {
        try
        {
            if (!Directory.Exists(runtimeDir)) return;
            foreach (string java in Directory.EnumerateFiles(runtimeDir, "java.exe", SearchOption.AllDirectories))
            {
                // Отсекаем javaw.exe и слишком глубокие служебные каталоги.
                string[] segments = java.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (segments.Length <= 12) candidates.Add(java);
            }
        }
        catch
        {
            // ignore
        }
    }

    private static async Task<JavaInfo?> ReadJavaInfoAsync(string javaPath)
    {
        try
        {
            var psi = new ProcessStartInfo(javaPath)
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-version");

            using Process? process = Process.Start(psi);
            if (process == null) return null;
            Task<string> errTask = process.StandardError.ReadToEndAsync();
            Task<string> outTask = process.StandardOutput.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            try
            {
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return null;
            }

            string text = (await errTask.ConfigureAwait(false)) + "\n" + (await outTask.ConfigureAwait(false));
            Match match = VersionRegex().Match(text);
            if (!match.Success) return null;
            string version = match.Groups[1].Value;
            int major = ParseMajor(version);
            if (major <= 0) return null;
            return new JavaInfo(javaPath, major, version, $"Java {version} ({(major >= 9 ? major.ToString() : "8")}) — {javaPath}");
        }
        catch
        {
            return null;
        }
    }

    private static int ParseMajor(string version)
    {
        string[] parts = version.Split('.', '_', '-', '+');
        if (parts.Length == 0 || !int.TryParse(parts[0], out int first)) return 0;
        if (first == 1 && parts.Length > 1 && int.TryParse(parts[1], out int second)) return second;
        return first;
    }
}
