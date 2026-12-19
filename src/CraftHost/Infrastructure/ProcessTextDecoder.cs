using System.Runtime.InteropServices;
using System.Text;

namespace CraftHost.Infrastructure;

/// <summary>
/// Декодирует строки вывода серверного процесса: сначала строгий UTF-8, при ошибке — CP866/CP1251
/// (консоль Windows и старые Java-рантаймы). Это убирает «кракозябры» в русском тексте.
/// </summary>
public static class ProcessTextDecoder
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int MultiByteToWideChar(uint codePage, uint flags, byte[] multiByteStr, int cbMultiByte, [Out] char[]? wideCharStr, int cchWideChar);

    public static string Decode(byte[] buffer, int offset, int count)
    {
        if (count <= 0) return "";
        if (count >= 3 && buffer[offset] == 0xEF && buffer[offset + 1] == 0xBB && buffer[offset + 2] == 0xBF)
        {
            offset += 3;
            count -= 3;
        }
        if (count > 0 && buffer[offset + count - 1] == 0x0D) count--;
        if (count <= 0) return "";

        try
        {
            return StrictUtf8.GetString(buffer, offset, count);
        }
        catch (DecoderFallbackException)
        {
            // Не UTF-8: пробуем кодовые страницы Windows.
        }

        string cp866 = DecodeCodePage(buffer, offset, count, 866);
        string cp1251 = DecodeCodePage(buffer, offset, count, 1251);
        return Score(cp1251) > Score(cp866) ? cp1251 : cp866;
    }

    private static string DecodeCodePage(byte[] buffer, int offset, int count, uint codePage)
    {
        try
        {
            byte[] slice = new byte[count];
            Buffer.BlockCopy(buffer, offset, slice, 0, count);
            int length = MultiByteToWideChar(codePage, 0, slice, slice.Length, null, 0);
            if (length <= 0) return Encoding.Latin1.GetString(slice);
            char[] chars = new char[length];
            MultiByteToWideChar(codePage, 0, slice, slice.Length, chars, chars.Length);
            return new string(chars);
        }
        catch
        {
            return Encoding.Latin1.GetString(buffer, offset, count);
        }
    }

    private static int Score(string text)
    {
        int score = 0;
        foreach (char c in text)
        {
            if (c is >= 'А' and <= 'я' or 'Ё' or 'ё') score += 3;
            else if (c is >= '\u2500' and <= '\u259F') score -= 8; // псевдографика CP866 — признак неверной кодировки
            else if (c == '\uFFFD' || (c < 32 && c != '\t')) score -= 6;
            else if (char.IsLetterOrDigit(c) || c == ' ' || char.IsPunctuation(c)) score += 1;
        }
        return score;
    }
}
