using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Launcher.Core.DepotAssets;

/// <summary>Saved Steam account name and refresh token for targeted depot chunk downloads.</summary>
public sealed record SteamChunkCredentials(
    [property: JsonPropertyName("accountName")] string AccountName,
    [property: JsonPropertyName("refreshToken")] string RefreshToken)
{
    public override string ToString() => $"SteamChunkCredentials {{ AccountName = {AccountName}, RefreshToken = [REDACTED] }}";
}

/// <summary>
/// Persists <see cref="SteamChunkCredentials"/> at <c>&lt;DataLocation&gt;/steam-chunk-auth.dat</c>.
/// Encrypted with Windows DPAPI (<c>CurrentUser</c>) on Windows, and user-only <c>0600</c> permissions on Linux/macOS.
/// </summary>
public sealed class SteamChunkAuthStore
{
    public const string FileName = "steam-chunk-auth.dat";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Waypoint.SteamChunkAuth.v1");

    private readonly string _filePath;

    public SteamChunkAuthStore(string? filePath = null)
    {
        _filePath = Path.GetFullPath(filePath ?? Path.Combine(DataLocation.Current.Data, FileName));
    }

    public string FilePath => _filePath;

    public bool HasSavedCredentials => Load() is not null;

    public SteamChunkCredentials? Load()
    {
        if (!File.Exists(_filePath))
            return null;

        try
        {
            byte[] raw = File.ReadAllBytes(_filePath);
            if (raw.Length == 0)
                return null;

            byte[] plaintext = OperatingSystem.IsWindows()
                ? DpapiUnprotect(raw)
                : raw;

            var creds = JsonSerializer.Deserialize<SteamChunkCredentials>(plaintext);
            if (creds is null || string.IsNullOrWhiteSpace(creds.AccountName) || string.IsNullOrWhiteSpace(creds.RefreshToken))
                return null;

            return creds;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    public void Save(SteamChunkCredentials credentials)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        if (string.IsNullOrWhiteSpace(credentials.AccountName))
            throw new ArgumentException("AccountName cannot be empty.", nameof(credentials));
        if (string.IsNullOrWhiteSpace(credentials.RefreshToken))
            throw new ArgumentException("RefreshToken cannot be empty.", nameof(credentials));

        string dir = Path.GetDirectoryName(_filePath)!;
        Directory.CreateDirectory(dir);

        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(credentials);
        byte[] payload = OperatingSystem.IsWindows()
            ? DpapiProtect(plaintext)
            : plaintext;

        string tmp = Path.Combine(dir, $".tmp-steam-auth-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllBytes(tmp, payload);
            if (!OperatingSystem.IsWindows())
            {
#pragma warning disable CA1416 // Guarded by !OperatingSystem.IsWindows()
                File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
#pragma warning restore CA1416
            }
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    public void Clear()
    {
        if (File.Exists(_filePath))
            File.Delete(_filePath);
    }

    private static byte[] DpapiProtect(byte[] plaintext)
    {
        var dataIn = default(DataBlob);
        var entropy = default(DataBlob);
        var dataOut = default(DataBlob);
        try
        {
            dataIn = AllocBlob(plaintext);
            entropy = AllocBlob(Entropy);
            const uint cryptProtectUiForbidden = 0x1;
            if (!CryptProtectData(ref dataIn, null, ref entropy, nint.Zero, nint.Zero, cryptProtectUiForbidden, out dataOut))
                throw new InvalidOperationException($"DPAPI CryptProtectData failed (Win32 error {Marshal.GetLastWin32Error()}).");

            byte[] result = new byte[dataOut.CbData];
            Marshal.Copy(dataOut.PbData, result, 0, result.Length);
            return result;
        }
        finally
        {
            FreeManagedBlob(dataIn);
            FreeManagedBlob(entropy);
            if (dataOut.PbData != nint.Zero)
                LocalFree(dataOut.PbData);
        }
    }

    private static byte[] DpapiUnprotect(byte[] ciphertext)
    {
        var dataIn = default(DataBlob);
        var entropy = default(DataBlob);
        var dataOut = default(DataBlob);
        try
        {
            dataIn = AllocBlob(ciphertext);
            entropy = AllocBlob(Entropy);
            const uint cryptProtectUiForbidden = 0x1;
            if (!CryptUnprotectData(ref dataIn, nint.Zero, ref entropy, nint.Zero, nint.Zero, cryptProtectUiForbidden, out dataOut))
                throw new InvalidOperationException($"DPAPI CryptUnprotectData failed (Win32 error {Marshal.GetLastWin32Error()}).");

            byte[] result = new byte[dataOut.CbData];
            Marshal.Copy(dataOut.PbData, result, 0, result.Length);
            return result;
        }
        finally
        {
            FreeManagedBlob(dataIn);
            FreeManagedBlob(entropy);
            if (dataOut.PbData != nint.Zero)
                LocalFree(dataOut.PbData);
        }
    }

    private static DataBlob AllocBlob(byte[] bytes)
    {
        nint ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return new DataBlob { CbData = bytes.Length, PbData = ptr };
    }

    private static void FreeManagedBlob(DataBlob blob)
    {
        if (blob.PbData != nint.Zero)
            Marshal.FreeHGlobal(blob.PbData);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int CbData;
        public nint PbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        ref DataBlob pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        nint ppszDataDescr,
        ref DataBlob pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint LocalFree(nint hMem);
}
