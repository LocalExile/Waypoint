using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LocalExile.Client.Waypoint;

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
    public const int MaxCredentialFileBytes = 64 * 1024;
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
        if (!File.Exists(_filePath) || !DualModPackageValidator.IsPhysicalPath(_filePath))
            return null;

        byte[]? buffer = null;
        byte[]? plaintext = null;
        try
        {
            buffer = new byte[MaxCredentialFileBytes + 1];
            int totalRead = 0;
            using (var fs = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                while (totalRead < buffer.Length)
                {
                    int n = fs.Read(buffer, totalRead, buffer.Length - totalRead);
                    if (n == 0)
                        break;
                    totalRead += n;
                }
            }

            if (totalRead == 0 || totalRead > MaxCredentialFileBytes)
                return null;

            byte[] raw = buffer[..totalRead];
            plaintext = OperatingSystem.IsWindows()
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
        finally
        {
            if (buffer is not null)
                CryptographicOperations.ZeroMemory(buffer);
            if (plaintext is not null)
                CryptographicOperations.ZeroMemory(plaintext);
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
        if (!DualModPackageValidator.IsPhysicalPath(dir) || !DualModPackageValidator.IsPhysicalPath(_filePath))
            throw new IOException($"Refusing to write Steam credentials to redirected path '{_filePath}'.");

        if (!OperatingSystem.IsWindows())
        {
#pragma warning disable CA1416 // Guarded by !OperatingSystem.IsWindows()
            Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
#pragma warning restore CA1416
        }
        else
        {
            Directory.CreateDirectory(dir);
        }
        if (!DualModPackageValidator.IsPhysicalPath(dir))
            throw new IOException($"Refusing to write Steam credentials to redirected directory '{dir}'.");

        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(credentials);
        string tmp = Path.Combine(dir, $".tmp-steam-auth-{Guid.NewGuid():N}");
        try
        {
            byte[] payload = OperatingSystem.IsWindows()
                ? DpapiProtect(plaintext)
                : plaintext;

            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };
            if (!OperatingSystem.IsWindows())
            {
#pragma warning disable CA1416 // Guarded by !OperatingSystem.IsWindows()
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
#pragma warning restore CA1416
            }

            using (var fs = new FileStream(tmp, options))
            {
                fs.Write(payload);
                fs.Flush(flushToDisk: true);
            }

            if (!DualModPackageValidator.IsPhysicalPath(_filePath))
                throw new IOException($"Refusing to overwrite redirected credential path '{_filePath}'.");

            File.Move(tmp, _filePath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public void Clear()
    {
        if (File.Exists(_filePath) && DualModPackageValidator.IsPhysicalPath(_filePath))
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
            {
                ZeroUnmanaged(dataOut.PbData, dataOut.CbData);
                LocalFree(dataOut.PbData);
            }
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
        {
            ZeroUnmanaged(blob.PbData, blob.CbData);
            Marshal.FreeHGlobal(blob.PbData);
        }
    }

    private static void ZeroUnmanaged(nint ptr, int length)
    {
        if (ptr == nint.Zero || length <= 0)
            return;

        byte[] zeros = new byte[Math.Min(length, 4096)];
        int offset = 0;
        while (offset < length)
        {
            int chunk = Math.Min(zeros.Length, length - offset);
            Marshal.Copy(zeros, 0, ptr + offset, chunk);
            offset += chunk;
        }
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
