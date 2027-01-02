using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace CraftHost.Services;

/// <summary>Добавляет входящие правила брандмауэра Windows для порта сервера, voice chat (UDP) и java.exe.</summary>
public sealed class FirewallService
{
    public const string PortRuleName = "CraftHost Minecraft Server";
    public const string JavaRuleName = "CraftHost Minecraft Server Java";
    public const string VoiceRuleName = "CraftHost Voice Chat";

    private static bool RuleExists(string name)
    {
        try
        {
            var psi = new ProcessStartInfo("netsh.exe", $"advfirewall firewall show rule name=\"{name}\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using Process? process = Process.Start(psi);
            if (process == null) return false;
            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            if (!process.WaitForExit(5000))
            {
                try { process.Kill(); } catch { }
                return false;
            }
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public bool IsRulePresent() => RuleExists(PortRuleName);

    public bool IsVoiceRulePresent(int? voicePort) => voicePort == null || RuleExists(VoiceRuleName);

    /// <summary>Порт UDP из config/voicechat/voicechat-server.properties; null, если конфиг не найден или voice chat отключён.</summary>
    public int? GetVoiceChatUdpPort(string? serverDirectory)
    {
        if (string.IsNullOrWhiteSpace(serverDirectory)) return null;
        string path = Path.Combine(serverDirectory, "config", "voicechat", "voicechat-server.properties");
        if (!File.Exists(path)) return null;
        try
        {
            foreach (string raw in File.ReadLines(path))
            {
                string line = raw.Trim();
                if (line.StartsWith('#') || !line.StartsWith("port", StringComparison.OrdinalIgnoreCase)) continue;
                int eq = line.IndexOf('=');
                if (eq < 0) continue;
                if (int.TryParse(line[(eq + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int port) && port is >= 1 and <= 65535)
                    return port;
            }
        }
        catch
        {
            // ignore
        }
        return null;
    }

    /// <summary>Создаёт недостающие правила. Windows покажет запрос UAC; при отказе выбрасывается InvalidOperationException.</summary>
    public async Task<bool> EnsureRuleAsync(int port, string? javaPath, int? voicePort = null, CancellationToken cancellationToken = default)
    {
        port = Math.Clamp(port, 1, 65535);
        string portRuleName = $"{PortRuleName} TCP {port}";
        bool needPort = !RuleExists(portRuleName);
        bool needVoice = voicePort is >= 1 and <= 65535 && !RuleExists(VoiceRuleName);
        bool needJava = !string.IsNullOrWhiteSpace(javaPath) && File.Exists(javaPath) && !RuleExists(JavaRuleName);
        if (!needPort && !needVoice && !needJava) return true;

        string scriptPath = Path.Combine(Path.GetTempPath(), $"crafthost-firewall-{Guid.NewGuid():N}.ps1");
        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        if (needPort)
        {
            sb.AppendLine($"New-NetFirewallRule -DisplayName '{portRuleName}' -Description 'CraftHost: inbound Minecraft server port (TCP)' -Direction Inbound -Action Allow -Protocol TCP -LocalPort {port} -Profile Any | Out-Null");
        }
        if (needVoice)
        {
            sb.AppendLine($"New-NetFirewallRule -DisplayName '{VoiceRuleName}' -Description 'CraftHost: Simple Voice Chat (UDP)' -Direction Inbound -Action Allow -Protocol UDP -LocalPort {voicePort} -Profile Any | Out-Null");
        }
        if (needJava)
        {
            string escaped = javaPath!.Replace("'", "''");
            sb.AppendLine($"New-NetFirewallRule -DisplayName '{JavaRuleName}' -Description 'CraftHost: Java runtime used by Minecraft server' -Direction Inbound -Action Allow -Program '{escaped}' -Profile Any | Out-Null");
        }

        try
        {
            await File.WriteAllTextAsync(scriptPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), cancellationToken).ConfigureAwait(false);
            var psi = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\""
            };

            Process? process;
            try
            {
                process = Process.Start(psi);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                throw new InvalidOperationException("Запрос прав администратора отменён. Без разрешения Windows брандмауэр будет блокировать подключения друзей и voice chat. Нажмите кнопку ещё раз и подтвердите запрос UAC.", ex);
            }

            if (process == null) throw new InvalidOperationException("Не удалось запустить помощник настройки брандмауэра.");
            using (process)
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                if (process.ExitCode != 0)
                    throw new InvalidOperationException($"Не удалось добавить правила брандмауэра (код {process.ExitCode}). Запустите scripts\\allow-firewall.ps1 от имени администратора.");
            }

            return RuleExists(portRuleName) && (voicePort == null || RuleExists(VoiceRuleName));
        }
        finally
        {
            try { if (File.Exists(scriptPath)) File.Delete(scriptPath); } catch { }
        }
    }
}
