using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CraftHost.Tests;

internal sealed record TelegramCall(string Method, string Token, string RawBody, JsonElement Body)
{
    public string? Text => TryGetString("text");
    public string? Caption => TryGetString("caption");
    public string? DocumentFileName => Body.ValueKind == JsonValueKind.Object && Body.TryGetProperty("document_file_name", out JsonElement f) ? f.GetString() : null;
    public string? ReplyMarkup => Body.ValueKind == JsonValueKind.Object && Body.TryGetProperty("reply_markup", out JsonElement m) ? m.GetRawText() : null;

    public long? ChatId
    {
        get
        {
            if (Body.ValueKind != JsonValueKind.Object || !Body.TryGetProperty("chat_id", out JsonElement c)) return null;
            if (c.ValueKind == JsonValueKind.Number && c.TryGetInt64(out long id)) return id;
            return null;
        }
    }

    public bool ReplyMarkupHasCallback(string callbackData)
    {
        foreach (JsonElement button in InlineButtons())
        {
            if (button.TryGetProperty("callback_data", out JsonElement data) && data.GetString() == callbackData) return true;
        }
        return false;
    }

    public bool ReplyMarkupHasCallbackPrefix(string prefix)
    {
        foreach (JsonElement button in InlineButtons())
        {
            if (button.TryGetProperty("callback_data", out JsonElement data) && (data.GetString() ?? "").StartsWith(prefix, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    public IReadOnlyList<string> CallbackData()
    {
        var list = new List<string>();
        foreach (JsonElement button in InlineButtons())
        {
            if (button.TryGetProperty("callback_data", out JsonElement data) && data.GetString() is { Length: > 0 } value) list.Add(value);
        }
        return list;
    }

    public bool ReplyMarkupHasButtonText(string textPart)
    {
        foreach (JsonElement button in InlineButtons())
        {
            if (button.TryGetProperty("text", out JsonElement text) && (text.GetString() ?? "").Contains(textPart, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    public bool ReplyMarkupHasReplyButton(string textPart)
    {
        foreach (string button in ReplyKeyboardButtons())
        {
            if (button.Contains(textPart, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    public bool IsPersistentReplyKeyboard
    {
        get
        {
            if (Body.ValueKind != JsonValueKind.Object || !Body.TryGetProperty("reply_markup", out JsonElement markup)) return false;
            return markup.TryGetProperty("keyboard", out JsonElement rows) && rows.ValueKind == JsonValueKind.Array &&
                   markup.TryGetProperty("is_persistent", out JsonElement persistent) && persistent.ValueKind == JsonValueKind.True;
        }
    }

    public bool RemovesReplyKeyboard
    {
        get
        {
            if (Body.ValueKind != JsonValueKind.Object || !Body.TryGetProperty("reply_markup", out JsonElement markup) || markup.ValueKind != JsonValueKind.Object) return false;
            return markup.TryGetProperty("remove_keyboard", out JsonElement remove) && remove.ValueKind == JsonValueKind.True;
        }
    }

    public int ReplyKeyboardButtonCount => ReplyKeyboardButtons().Count();

    private IEnumerable<string> ReplyKeyboardButtons()
    {
        if (Body.ValueKind != JsonValueKind.Object || !Body.TryGetProperty("reply_markup", out JsonElement markup)) yield break;
        if (!markup.TryGetProperty("keyboard", out JsonElement rows) || rows.ValueKind != JsonValueKind.Array) yield break;
        foreach (JsonElement row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Array) continue;
            foreach (JsonElement button in row.EnumerateArray())
            {
                if (button.ValueKind == JsonValueKind.String) yield return button.GetString() ?? "";
            }
        }
    }

    private IEnumerable<JsonElement> InlineButtons()
    {
        if (Body.ValueKind != JsonValueKind.Object || !Body.TryGetProperty("reply_markup", out JsonElement markup)) yield break;
        if (!markup.TryGetProperty("inline_keyboard", out JsonElement rows) || rows.ValueKind != JsonValueKind.Array) yield break;
        foreach (JsonElement row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Array) continue;
            foreach (JsonElement button in row.EnumerateArray()) yield return button;
        }
    }

    private string? TryGetString(string name)
    {
        if (Body.ValueKind != JsonValueKind.Object || !Body.TryGetProperty(name, out JsonElement value)) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }
}

/// <summary>Мини-эмулятор Telegram Bot API для интеграционного теста бота (без реального токена).</summary>
internal sealed class FakeTelegramApi : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentQueue<JsonElement> _updates = new();
    private readonly ConcurrentQueue<TelegramCall> _calls = new();
    private readonly string _expectedToken;
    private int _updateId = 100;
    private int _messageId = 5000;

    public string ApiBase { get; private set; } = "";
    public int Port { get; private set; }
    public IReadOnlyList<TelegramCall> Calls => _calls.ToArray();
    public string? LastUploadedDocumentPath { get; private set; }
    public byte[]? LastUploadedDocumentBytes { get; private set; }

    public FakeTelegramApi(string expectedToken)
    {
        _expectedToken = expectedToken;
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        _app = builder.Build();

        _app.MapPost("/bot{token}/{method}", async (string token, string method, HttpContext context) =>
        {
            if (context.Request.HasFormContentType)
            {
                IFormCollection form = await context.Request.ReadFormAsync(context.RequestAborted);
                long chatId = long.TryParse(form["chat_id"].ToString(), out long parsedChat) ? parsedChat : 0;
                IFormFile? document = form.Files.GetFile("document");
                string fileName = document?.FileName ?? "";
                if (document != null)
                {
                    // Сохраняем содержимое в памяти, чтобы тест мог проверить валидность ZIP.
                    using var ms = new MemoryStream();
                    await document.CopyToAsync(ms, context.RequestAborted);
                    string dump = Path.Combine(Path.GetTempPath(), "crafthost-test-last-doc-" + Guid.NewGuid().ToString("N") + ".zip");
                    await File.WriteAllBytesAsync(dump, ms.ToArray(), context.RequestAborted);
                    LastUploadedDocumentPath = dump;
                    LastUploadedDocumentBytes = ms.ToArray();
                }
                JsonElement formBody = JsonSerializer.SerializeToElement(new
                {
                    chat_id = chatId,
                    caption = form["caption"].ToString(),
                    document_file_name = fileName
                });
                _calls.Enqueue(new TelegramCall(method, token, "", formBody));
                return string.Equals(token, _expectedToken, StringComparison.Ordinal)
                    ? Results.Json(new { ok = true, result = new { message_id = Interlocked.Increment(ref _messageId), chat = new { id = chatId }, document = new { file_name = fileName } } })
                    : Results.Json(new { ok = false, error_code = 401, description = "Unauthorized" });
            }

            string raw = await new StreamReader(context.Request.Body, Encoding.UTF8).ReadToEndAsync();
            JsonElement body = default;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                using JsonDocument doc = JsonDocument.Parse(raw);
                body = doc.RootElement.Clone();
            }
            _calls.Enqueue(new TelegramCall(method, token, raw, body));

            if (!string.Equals(token, _expectedToken, StringComparison.Ordinal))
            {
                return Results.Json(new { ok = false, error_code = 401, description = "Unauthorized" });
            }

            switch (method)
            {
                case "getMe":
                    return Results.Json(new
                    {
                        ok = true,
                        result = new { id = 999L, is_bot = true, first_name = "CraftHost Test", username = "craft_test_bot" }
                    });
                case "getUpdates":
                {
                    var batch = new List<JsonElement>();
                    while (_updates.TryDequeue(out JsonElement update)) batch.Add(update);
                    if (batch.Count == 0)
                    {
                        try { await Task.Delay(250, context.RequestAborted); } catch (OperationCanceledException) { }
                    }
                    return Results.Json(new { ok = true, result = batch });
                }
                case "sendMessage":
                    return Results.Json(new
                    {
                        ok = true,
                        result = new { message_id = Interlocked.Increment(ref _messageId), chat = new { id = 1 }, text = "ok" }
                    });
                default:
                    return Results.Json(new { ok = true, result = true });
            }
        });
    }

    public async Task StartAsync()
    {
        await _app.StartAsync();
        IServer server = _app.Services.GetRequiredService<IServer>();
        string address = server.Features.Get<IServerAddressesFeature>()!.Addresses.First();
        Port = new Uri(address).Port;
        ApiBase = address.TrimEnd('/') + "/bot";
    }

    public void EnqueueMessage(long chatId, long fromId, string text, string? firstName = null, string? lastName = null, string? username = null)
    {
        int id = Interlocked.Increment(ref _updateId);
        var from = new Dictionary<string, object> { ["id"] = fromId };
        if (!string.IsNullOrWhiteSpace(firstName)) from["first_name"] = firstName;
        if (!string.IsNullOrWhiteSpace(lastName)) from["last_name"] = lastName;
        if (!string.IsNullOrWhiteSpace(username)) from["username"] = username;
        _updates.Enqueue(JsonSerializer.SerializeToElement(new
        {
            update_id = id,
            message = new
            {
                message_id = id,
                chat = new { id = chatId },
                from,
                text
            }
        }));
    }

    public void EnqueueCallback(long chatId, long fromId, string data, int messageId = 700)
    {
        int id = Interlocked.Increment(ref _updateId);
        _updates.Enqueue(JsonSerializer.SerializeToElement(new
        {
            update_id = id,
            callback_query = new
            {
                id = "cb" + id,
                from = new { id = fromId },
                data,
                message = new
                {
                    message_id = messageId,
                    chat = new { id = chatId }
                }
            }
        }));
    }

    public async ValueTask DisposeAsync()
    {
        try { if (LastUploadedDocumentPath != null && File.Exists(LastUploadedDocumentPath)) File.Delete(LastUploadedDocumentPath); } catch { }
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _app.StopAsync(cts.Token);
        }
        catch { }
        await _app.DisposeAsync();
    }
}
