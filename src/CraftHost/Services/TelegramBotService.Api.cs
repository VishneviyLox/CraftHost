using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CraftHost.Models;

namespace CraftHost.Services;

public sealed partial class TelegramBotService
{
    // ---------------------------------------------------------------------
    // Telegram Bot API
    // ---------------------------------------------------------------------

    /// <summary>
    /// Убирает старую постоянную клавиатуру под полем ввода (она могла остаться от прошлых версий бота).
    /// Служебное сообщение с remove_keyboard сразу удаляется, чтобы не засорять чат.
    /// </summary>
    private async Task RemoveReplyKeyboardAsync(string token, long chatId, CancellationToken ct)
    {
        try
        {
            JsonElement sent = await CallAsync(token, "sendMessage", new
            {
                chat_id = chatId,
                text = "⌨️",
                reply_markup = new { remove_keyboard = true }
            }, ct).ConfigureAwait(false);
            if (sent.ValueKind == JsonValueKind.Object && sent.TryGetProperty("message_id", out JsonElement mid) && mid.TryGetInt64(out long messageId))
            {
                try { await CallAsync(token, "deleteMessage", new { chat_id = chatId, message_id = messageId }, ct).ConfigureAwait(false); }
                catch { /* не критично, если Telegram не дал удалить */ }
            }
        }
        catch
        {
            // Скрытие старой клавиатуры — best effort, меню должно открыться в любом случае.
        }
    }

    private async Task SendMessageAsync(string token, long chatId, string text, object[][]? keyboard, CancellationToken ct)
    {
        var payload = new Dictionary<string, object?>
        {
            ["chat_id"] = chatId,
            ["text"] = TrimText(text, 4096),
            ["parse_mode"] = "HTML",
            ["link_preview_options"] = new { is_disabled = true }
        };
        if (keyboard != null) payload["reply_markup"] = new { inline_keyboard = keyboard };
        await CallAsync(token, "sendMessage", payload, ct).ConfigureAwait(false);
    }

    private async Task EditOrSendAsync(string token, long chatId, int messageId, string text, object[][]? keyboard, CancellationToken ct)
    {
        if (messageId > 0)
        {
            try
            {
                var payload = new Dictionary<string, object?>
                {
                    ["chat_id"] = chatId,
                    ["message_id"] = messageId,
                    ["text"] = TrimText(text, 4096),
                    ["parse_mode"] = "HTML",
                    ["link_preview_options"] = new { is_disabled = true }
                };
                if (keyboard != null) payload["reply_markup"] = new { inline_keyboard = keyboard };
                await CallAsync(token, "editMessageText", payload, ct).ConfigureAwait(false);
                return;
            }
            catch (TelegramApiException ex) when (ex.Message.Contains("message is not modified", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            catch (TelegramApiException)
            {
                // Сообщение слишком старое или удалено — отправим новое.
            }
        }
        await SendMessageAsync(token, chatId, text, keyboard, ct).ConfigureAwait(false);
    }

    private async Task AnswerCallbackAsync(string token, string callbackId, string text, CancellationToken ct)
    {
        try
        {
            await CallAsync(token, "answerCallbackQuery", new { callback_query_id = callbackId, text }, ct).ConfigureAwait(false);
        }
        catch
        {
            // Ответ на callback не критичен.
        }
    }

    private static HttpClient CreateHttpClient(TelegramSettings settings)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };

        if (settings.ProxyType != TelegramProxyType.None)
        {
            string host = (settings.ProxyHost ?? "").Trim();
            if (string.IsNullOrWhiteSpace(host) || settings.ProxyPort is < 1 or > 65535)
                throw new InvalidOperationException("Некорректный адрес или порт прокси. Укажите, например, 127.0.0.1 и 1080.");

            string scheme = settings.ProxyType == TelegramProxyType.Socks5 ? "socks5" : "http";
            var proxy = new WebProxy($"{scheme}://{host}:{settings.ProxyPort}");
            string user = (settings.ProxyUsername ?? "").Trim();
            string password = settings.ProxyPassword ?? "";
            if (user.Length > 0 || password.Length > 0)
                proxy.Credentials = new NetworkCredential(user, password);

            handler.Proxy = proxy;
            handler.UseProxy = true;
        }
        else
        {
            // Прямое подключение с автоматическим резервным IP для api.telegram.org:
            // на некоторых провайдерах основной IP Telegram заблокирован, а 149.154.167.220 доступен.
            handler.ConnectCallback = ConnectToTelegramAsync;
        }

        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(45) };
    }

    // Резервные IP-адреса дата-центров Telegram, обслуживающие api.telegram.org.
    // TLS-соединение всё равно проверяет сертификат api.telegram.org (SNI и Host не меняются).
    private static readonly string[] TelegramFallbackIps = ["149.154.167.220", "149.154.166.110"];

    private static async ValueTask<Stream> ConnectToTelegramAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        string host = context.DnsEndPoint.Host;
        int port = context.DnsEndPoint.Port;
        Exception? lastError = null;

        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            addresses = Array.Empty<IPAddress>();
            lastError = ex;
        }

        // Сначала пробуем обычный DNS с коротким таймаутом (на случай медленной блокировки).
        foreach (IPAddress address in addresses)
        {
            Socket? socket = await TryConnectAsync(address, port, TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            if (socket != null) return new NetworkStream(socket, ownsSocket: true);
            lastError = new SocketException((int)SocketError.TimedOut);
        }

        // Если основной адрес недоступен, пробуем известные IP Telegram с тем же SNI api.telegram.org.
        if (host.Equals("api.telegram.org", StringComparison.OrdinalIgnoreCase))
        {
            foreach (string fallbackIp in TelegramFallbackIps)
            {
                if (!IPAddress.TryParse(fallbackIp, out IPAddress? address)) continue;
                if (addresses.Contains(address)) continue;
                Socket? socket = await TryConnectAsync(address, port, TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
                if (socket != null) return new NetworkStream(socket, ownsSocket: true);
            }
        }

        throw new IOException($"Не удалось подключиться к {host}:{port}. Проверьте интернет или укажите SOCKS5/HTTP-прокси в настройках Telegram-бота.", lastError);
    }

    private static async Task<Socket?> TryConnectAsync(IPAddress address, int port, TimeSpan timeout, CancellationToken ct)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            await socket.ConnectAsync(new IPEndPoint(address, port), cts.Token).ConfigureAwait(false);
            return socket;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            socket.Dispose();
            return null;
        }
        catch
        {
            socket.Dispose();
            return null;
        }
    }

    private const long MaxTelegramDocumentBytes = 48L * 1024 * 1024;

    private async Task SendDocumentAsync(string token, long chatId, string filePath, string caption, CancellationToken ct)
    {
        var fileInfo = new FileInfo(filePath);
        if (!fileInfo.Exists) throw new InvalidOperationException("Файл архива не найден.");
        if (fileInfo.Length > MaxTelegramDocumentBytes)
            throw new InvalidOperationException($"Архив весит {fileInfo.Length / 1024.0 / 1024.0:0.#} МБ — больше лимита бота в 48 МБ. Выложите его в релиз GitHub и отправьте игрокам ссылку.");

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(chatId.ToString(System.Globalization.CultureInfo.InvariantCulture)), "chat_id");
        form.Add(new StringContent(caption), "caption");
        var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var content = new StreamContent(stream);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/zip");
        form.Add(content, "document", fileInfo.Name);
        await SendRequestAsync(new HttpRequestMessage(HttpMethod.Post, $"{_apiBase}{token}/sendDocument") { Content = form }, _http, ct).ConfigureAwait(false);
    }

    private async Task<JsonElement> CallAsync(string token, string method, object? payload, CancellationToken ct, HttpClient? http = null)
    {
        string json = payload == null ? "{}" : JsonSerializer.Serialize(payload);
        HttpClient client = http ?? _http;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_apiBase}{token}/{method}")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        return await SendRequestAsync(request, client, ct).ConfigureAwait(false);
    }

    private static async Task<JsonElement> SendRequestAsync(HttpRequestMessage request, HttpClient client, CancellationToken ct)
    {
        try
        {
            using (request)
            using (HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
            string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            JsonElement root;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(body);
                root = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                throw new InvalidOperationException("Telegram API вернул некорректный ответ.");
            }

            if (root.TryGetProperty("ok", out JsonElement ok) && ok.ValueKind == JsonValueKind.True)
            {
                return root.TryGetProperty("result", out JsonElement result) ? result : default;
            }

            int errorCode = root.TryGetProperty("error_code", out JsonElement codeEl) && codeEl.TryGetInt32(out int c) ? c : 0;
            string description = root.TryGetProperty("description", out JsonElement descEl) ? descEl.GetString() ?? "Неизвестная ошибка" : "Неизвестная ошибка";
            throw new TelegramApiException(description, errorCode);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new InvalidOperationException("Telegram API не ответил вовремя. Проверьте подключение к интернету.");
        }
        catch (HttpRequestException)
        {
            throw new InvalidOperationException("Нет связи с Telegram API. Проверьте подключение к интернету.");
        }
    }

    private void SetStatus(BotStatus status, string detail)
    {
        _status = status;
        _statusDetail = detail;
        try { StatusChanged?.Invoke(status, detail); } catch { }
    }

    private void Log(string message)
    {
        try { BotLog?.Invoke(message); } catch { }
    }

    private static TelegramSettings Clone(TelegramSettings s) => new()
    {
        Enabled = s.Enabled,
        BotToken = s.BotToken?.Trim() ?? "",
        AdminIds = s.AdminIds?.ToList() ?? new List<long>(),
        NotificationChatIds = s.NotificationChatIds?.ToList() ?? new List<long>(),
        NotifyStartStop = s.NotifyStartStop,
        NotifyPlayers = s.NotifyPlayers,
        NotifyCrash = s.NotifyCrash,
        NotifyBackups = s.NotifyBackups,
        NotifyResourceAlerts = s.NotifyResourceAlerts,
        NotifyAutoShutdown = s.NotifyAutoShutdown,
        MaintenanceEnabled = s.MaintenanceEnabled,
        MaintenanceStartedAt = s.MaintenanceStartedAt,
        MaintenanceUntil = s.MaintenanceUntil,
        MaintenanceMessage = s.MaintenanceMessage ?? "",
        CpuAlertThreshold = s.CpuAlertThreshold,
        RamAlertThreshold = s.RamAlertThreshold,
        AlertCooldownMinutes = s.AlertCooldownMinutes,
        ProxyType = s.ProxyType,
        ProxyHost = (s.ProxyHost ?? "127.0.0.1").Trim(),
        ProxyPort = s.ProxyPort,
        ProxyUsername = (s.ProxyUsername ?? "").Trim(),
        ProxyPassword = s.ProxyPassword ?? ""
    };

    private static int ParseLogCount(string arguments)
    {
        return int.TryParse(arguments.Trim(), out int count) ? Math.Clamp(count, 1, 40) : 15;
    }

    private static string Html(string? text) => WebUtility.HtmlEncode(CleanText(text ?? ""));

    /// <summary>Убирает управляющие символы и символы замены, которые могут выглядеть как артефакты в Telegram.</summary>
    private static string CleanText(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (c == '\n' || c == '\t') { sb.Append(c); continue; }
            if (c < 0x20 || c == 0x7F || c == '\uFFFD' || c == '\uFEFF') continue;
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static string TrimText(string text, int max)
    {
        if (text.Length <= max) return text;
        int cut = Math.Max(0, max - 1);
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut] + "…";
    }

    private static string Friendly(Exception ex, string token)
    {
        string message = ex is TelegramApiException ? $"Telegram: {ex.Message}" : ex.Message;
        if (!string.IsNullOrEmpty(token)) message = message.Replace(token, "***", StringComparison.Ordinal);
        return message;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        string[] units = ["Б", "КБ", "МБ", "ГБ", "ТБ"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{value:0} {units[unit]}" : $"{value:0.#} {units[unit]}";
    }

    private static string FormatSpeed(double bytesPerSecond)
    {
        return FormatBytes((long)Math.Max(0, bytesPerSecond)) + "/с";
    }

    private static string FormatUptime(TimeSpan uptime)
    {
        if (uptime.TotalSeconds < 1) return "меньше секунды";
        if (uptime.TotalMinutes < 1) return $"{(int)uptime.TotalSeconds} с";
        if (uptime.TotalHours < 1) return $"{(int)uptime.TotalMinutes} мин {uptime.Seconds} с";
        if (uptime.TotalDays < 1) return $"{(int)uptime.TotalHours} ч {uptime.Minutes} мин";
        return $"{(int)uptime.TotalDays} д {uptime.Hours} ч {uptime.Minutes} мин";
    }
}
