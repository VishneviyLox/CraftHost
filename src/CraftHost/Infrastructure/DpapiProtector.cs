using System.Runtime.InteropServices;
using System.Text;

namespace CraftHost.Infrastructure;

/// <summary>Шифрование секретов (токена Telegram-бота) средствами Windows DPAPI для текущего пользователя.</summary>
public static class DpapiProtector
{
    private const string Prefix = "dpapi:";
    private const int CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn,
        string? description,
        ref DataBlob entropy,
        IntPtr reserved,
        IntPtr prompt,
        int flags,
        out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn,
        IntPtr description,
        ref DataBlob entropy,
        IntPtr reserved,
        IntPtr prompt,
        int flags,
        out DataBlob dataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr handle);

    public static string Protect(string plainText)
    {
        if (string.IsNullOrEmpty(plainText)) return "";
        byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);
        byte[] entropyBytes = Encoding.UTF8.GetBytes("CraftHost.Telegram.v1");
        IntPtr plainPtr = IntPtr.Zero;
        IntPtr entropyPtr = IntPtr.Zero;
        IntPtr outPtr = IntPtr.Zero;
        try
        {
            plainPtr = Marshal.AllocHGlobal(plainBytes.Length);
            Marshal.Copy(plainBytes, 0, plainPtr, plainBytes.Length);
            entropyPtr = Marshal.AllocHGlobal(entropyBytes.Length);
            Marshal.Copy(entropyBytes, 0, entropyPtr, entropyBytes.Length);

            var input = new DataBlob { Size = plainBytes.Length, Data = plainPtr };
            var entropy = new DataBlob { Size = entropyBytes.Length, Data = entropyPtr };
            if (!CryptProtectData(ref input, "CraftHost", ref entropy, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out DataBlob output))
            {
                throw new InvalidOperationException("Не удалось зашифровать токен средствами Windows DPAPI.");
            }

            outPtr = output.Data;
            byte[] cipher = new byte[output.Size];
            Marshal.Copy(output.Data, cipher, 0, cipher.Length);
            return Prefix + Convert.ToBase64String(cipher);
        }
        finally
        {
            if (plainPtr != IntPtr.Zero) Marshal.FreeHGlobal(plainPtr);
            if (entropyPtr != IntPtr.Zero) Marshal.FreeHGlobal(entropyPtr);
            if (outPtr != IntPtr.Zero) LocalFree(outPtr);
            Array.Clear(plainBytes);
        }
    }

    public static string Unprotect(string protectedText)
    {
        if (string.IsNullOrWhiteSpace(protectedText)) return "";
        if (!protectedText.StartsWith(Prefix, StringComparison.Ordinal)) return "";

        byte[] cipher;
        try
        {
            cipher = Convert.FromBase64String(protectedText[Prefix.Length..]);
        }
        catch (FormatException)
        {
            return "";
        }

        byte[] entropyBytes = Encoding.UTF8.GetBytes("CraftHost.Telegram.v1");
        IntPtr cipherPtr = IntPtr.Zero;
        IntPtr entropyPtr = IntPtr.Zero;
        IntPtr outPtr = IntPtr.Zero;
        try
        {
            cipherPtr = Marshal.AllocHGlobal(cipher.Length);
            Marshal.Copy(cipher, 0, cipherPtr, cipher.Length);
            entropyPtr = Marshal.AllocHGlobal(entropyBytes.Length);
            Marshal.Copy(entropyBytes, 0, entropyPtr, entropyBytes.Length);

            var input = new DataBlob { Size = cipher.Length, Data = cipherPtr };
            var entropy = new DataBlob { Size = entropyBytes.Length, Data = entropyPtr };
            if (!CryptUnprotectData(ref input, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out DataBlob output))
            {
                return "";
            }

            outPtr = output.Data;
            byte[] plain = new byte[output.Size];
            Marshal.Copy(output.Data, plain, 0, plain.Length);
            return Encoding.UTF8.GetString(plain);
        }
        finally
        {
            if (cipherPtr != IntPtr.Zero) Marshal.FreeHGlobal(cipherPtr);
            if (entropyPtr != IntPtr.Zero) Marshal.FreeHGlobal(entropyPtr);
            if (outPtr != IntPtr.Zero) LocalFree(outPtr);
        }
    }
}
