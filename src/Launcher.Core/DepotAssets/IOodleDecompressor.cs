using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using LocalExile.Client.Waypoint;

namespace Launcher.Core.DepotAssets;

/// <summary>Decompresses a single Oodle-compressed PoE bundle chunk.</summary>
public interface IOodleDecompressor : IDisposable
{
    byte[] Decompress(ReadOnlySpan<byte> compressed, int uncompressedSize, CancellationToken ct = default);
}

/// <summary>
/// Windows-only native Oodle decompressor that dynamically loads the highest-versioned
/// <c>oo2core_*_win64.dll</c> shipped in the player's own Path of Exile client folder.
/// </summary>
public sealed partial class NativeOodleDecompressor : IOodleDecompressor
{
    public const int MaxUncompressedBytes = 64 * 1024 * 1024;

    [GeneratedRegex(@"\Aoo2core_(\d+)_win64\.dll\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OodleDllRegex();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint OodleLzDecompressDelegate(
        byte[] srcBuf,
        nint srcLen,
        byte[] dstBuf,
        nint dstLen,
        int fuzzSafe,
        int checkCrc,
        int verbosity,
        nint decBufBase,
        nint decBufSize,
        nint fpCallback,
        nint callbackUserData,
        nint decoderMemory,
        nint decoderMemorySize,
        int threadPhase);

    private readonly Lock _gate = new();
    private nint _libraryHandle;
    private readonly OodleLzDecompressDelegate _decompress;
    private volatile bool _disposed;

    public string DllPath { get; }

    private NativeOodleDecompressor(string dllPath, nint libraryHandle, OodleLzDecompressDelegate decompress)
    {
        DllPath = dllPath;
        _libraryHandle = libraryHandle;
        _decompress = decompress;
    }

    public static string? DiscoverHighestOodleDll(string? clientDir)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(clientDir) || !Directory.Exists(clientDir))
            return null;
        if (!DualModPackageValidator.IsPhysicalPath(clientDir))
            return null;

        string? bestPath = null;
        int bestVersion = -1;
        foreach (string file in Directory.EnumerateFiles(clientDir, "oo2core_*_win64.dll", SearchOption.TopDirectoryOnly))
        {
            if (!DualModPackageValidator.IsPhysicalPath(file))
                continue;

            string name = Path.GetFileName(file);
            var match = OodleDllRegex().Match(name);
            if (!match.Success || !int.TryParse(match.Groups[1].Value, out int ver))
                continue;

            if (ver > bestVersion)
            {
                bestVersion = ver;
                bestPath = file;
            }
        }

        return bestPath;
    }

    public static bool TryCreate(string? clientDir, out NativeOodleDecompressor? decompressor)
    {
        decompressor = null;
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(clientDir))
            return false;
        if (!DualModPackageValidator.IsPhysicalPath(clientDir))
            return false;

        string? dllPath = DiscoverHighestOodleDll(clientDir);
        if (dllPath is null || !DualModPackageValidator.IsPhysicalPath(dllPath))
            return false;

        if (!NativeLibrary.TryLoad(dllPath, typeof(NativeOodleDecompressor).Assembly, DllImportSearchPath.SafeDirectories, out nint handle))
            return false;

        if (!NativeLibrary.TryGetExport(handle, "OodleLZ_Decompress", out nint export))
        {
            NativeLibrary.Free(handle);
            return false;
        }

        var fn = Marshal.GetDelegateForFunctionPointer<OodleLzDecompressDelegate>(export);
        decompressor = new NativeOodleDecompressor(dllPath, handle, fn);
        return true;
    }

    public byte[] Decompress(ReadOnlySpan<byte> compressed, int uncompressedSize, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (uncompressedSize < 0 || uncompressedSize > MaxUncompressedBytes)
            throw new InvalidDataException($"Invalid Oodle uncompressed size {uncompressedSize}.");
        if (uncompressedSize == 0)
            return [];

        byte[] src = compressed.ToArray();
        byte[] dst = new byte[uncompressedSize];
        nint written;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
            written = _decompress(
                src,
                src.Length,
                dst,
                dst.Length,
                fuzzSafe: 1,
                checkCrc: 0,
                verbosity: 0,
                decBufBase: nint.Zero,
                decBufSize: nint.Zero,
                fpCallback: nint.Zero,
                callbackUserData: nint.Zero,
                decoderMemory: nint.Zero,
                decoderMemorySize: nint.Zero,
                threadPhase: 0);
        }

        if (written != uncompressedSize)
            throw new InvalidDataException($"OodleLZ_Decompress failed: returned {written}, expected {uncompressedSize}.");

        return dst;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            if (_libraryHandle != nint.Zero)
            {
                NativeLibrary.Free(_libraryHandle);
                _libraryHandle = nint.Zero;
            }
        }
    }
}

/// <summary>
/// Out-of-process Oodle decompressor spawning <c>node</c> on <c>&lt;localExileRoot&gt;/Tools/ooz/ooz_worker.mjs</c>
/// over the 8-byte little-endian binary stdio protocol (<c>u32 rawSize | u32 compLen | bytes</c>).
/// </summary>
public sealed class NodeOodleDecompressor : IOodleDecompressor
{
    public const int MaxOutputBytes = 64 * 1024 * 1024;
    private const int MaxErrorMessageBytes = 4096;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    private readonly string _workerScript;
    private readonly string _nodeExecutable;
    private readonly TimeSpan _timeout;
    private readonly Lock _gate = new();
    private Process? _process;
    private Stream? _toWorker;
    private Stream? _fromWorker;
    private volatile bool _disposed;

    public NodeOodleDecompressor(string workerScript, string nodeExecutable = "node", TimeSpan? timeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerScript);
        TimeSpan resolvedTimeout = timeout ?? DefaultTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(resolvedTimeout, TimeSpan.Zero, nameof(timeout));

        string fullWorker = Path.GetFullPath(workerScript);
        if (!File.Exists(fullWorker))
            throw new FileNotFoundException($"Oodle worker script not found: '{workerScript}'.", workerScript);
        if (!DualModPackageValidator.IsPhysicalPath(fullWorker))
            throw new IOException($"Refusing to run Oodle worker script from redirected path '{fullWorker}'.");

        _workerScript = fullWorker;
        _nodeExecutable = ResolveNodeExecutable(string.IsNullOrWhiteSpace(nodeExecutable) ? "node" : nodeExecutable);
        _timeout = resolvedTimeout;
    }

    public static string? DiscoverWorkerScript(string? localExileRoot)
    {
        if (string.IsNullOrWhiteSpace(localExileRoot) || !DualModPackageValidator.IsPhysicalPath(localExileRoot))
            return null;

        string candidate = Path.Combine(localExileRoot, "Tools", "ooz", "ooz_worker.mjs");
        return File.Exists(candidate) && DualModPackageValidator.IsPhysicalPath(candidate) ? candidate : null;
    }

    internal static string ResolveNodeExecutable(string nodeExecutable, string? pathEnvOverride = null)
    {
        if (Path.IsPathFullyQualified(nodeExecutable))
        {
            string full = Path.GetFullPath(nodeExecutable);
            if (!File.Exists(full))
                throw new FileNotFoundException($"Node executable not found: '{nodeExecutable}'.", nodeExecutable);
            return full;
        }

        if (!string.IsNullOrEmpty(Path.GetPathRoot(nodeExecutable))
            || nodeExecutable.Contains(Path.DirectorySeparatorChar)
            || nodeExecutable.Contains(Path.AltDirectorySeparatorChar)
            || nodeExecutable.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Node executable '{nodeExecutable}' must be a bare executable name or a fully qualified path.",
                nameof(nodeExecutable));
        }

        string? pathEnv = pathEnvOverride ?? Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            bool preferExe = OperatingSystem.IsWindows() && !Path.HasExtension(nodeExecutable);
            string? fallback = null;

            foreach (string rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string dir = OperatingSystem.IsWindows() ? rawDir.Trim().Trim('"') : rawDir.Trim();
                if (string.IsNullOrWhiteSpace(dir) || !Path.IsPathFullyQualified(dir) || !Directory.Exists(dir))
                    continue;

                if (preferExe)
                {
                    string exeCandidate = Path.Combine(dir, nodeExecutable + ".exe");
                    if (File.Exists(exeCandidate))
                        return Path.GetFullPath(exeCandidate);

                    if (fallback is null)
                    {
                        string bareCandidate = Path.Combine(dir, nodeExecutable);
                        if (File.Exists(bareCandidate))
                            fallback = Path.GetFullPath(bareCandidate);
                    }
                }
                else
                {
                    string candidate = Path.Combine(dir, nodeExecutable);
                    if (File.Exists(candidate))
                        return Path.GetFullPath(candidate);
                }
            }

            if (fallback is not null)
                return fallback;
        }

        throw new FileNotFoundException($"Could not locate '{nodeExecutable}' executable on PATH.", nodeExecutable);
    }

    public byte[] Decompress(ReadOnlySpan<byte> compressed, int uncompressedSize, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();
        if (uncompressedSize < 0 || uncompressedSize > MaxOutputBytes)
            throw new InvalidDataException($"Invalid Oodle uncompressed size {uncompressedSize}.");
        if (uncompressedSize == 0)
            return [];

        byte[] compressedCopy = compressed.ToArray();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
            EnsureStarted();

            Stream toWorker = _toWorker!;
            Stream fromWorker = _fromWorker!;
            var task = Task.Run(() => RoundTrip(toWorker, fromWorker, compressedCopy, uncompressedSize));

            bool completed;
            try
            {
                int timeoutMs = (int)Math.Clamp(Math.Ceiling(_timeout.TotalMilliseconds), 1, int.MaxValue);
                completed = task.Wait(timeoutMs, ct);
            }
            catch (OperationCanceledException)
            {
                KillProcess();
                _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                throw;
            }

            if (!completed)
            {
                KillProcess();
                _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                throw new TimeoutException($"Oodle node worker timed out after {_timeout.TotalSeconds:0.#}s.");
            }

            try
            {
                return task.GetAwaiter().GetResult();
            }
            catch
            {
                KillProcess();
                throw;
            }
        }
    }

    internal static byte[] RoundTrip(Stream toWorker, Stream fromWorker, byte[] compressed, int uncompressedSize)
    {
        byte[] reqHeader = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(reqHeader.AsSpan(0, 4), (uint)uncompressedSize);
        BinaryPrimitives.WriteUInt32LittleEndian(reqHeader.AsSpan(4, 4), (uint)compressed.Length);

        toWorker.Write(reqHeader, 0, reqHeader.Length);
        toWorker.Write(compressed, 0, compressed.Length);
        toWorker.Flush();

        byte[] respHeader = new byte[8];
        ReadExactly(fromWorker, respHeader);
        uint status = BinaryPrimitives.ReadUInt32LittleEndian(respHeader.AsSpan(0, 4));
        uint rawOutLen = BinaryPrimitives.ReadUInt32LittleEndian(respHeader.AsSpan(4, 4));
        if (status != 0)
        {
            int errLen = (int)Math.Min(rawOutLen, (uint)MaxErrorMessageBytes);
            byte[] errBuf = new byte[errLen];
            if (errLen > 0)
                ReadExactly(fromWorker, errBuf);
            throw new InvalidDataException($"ooz_worker error: {Encoding.UTF8.GetString(errBuf)}");
        }

        if (rawOutLen > MaxOutputBytes || rawOutLen > (uint)uncompressedSize)
            throw new InvalidDataException($"ooz_worker returned oversized payload ({rawOutLen} bytes, expected {uncompressedSize}).");
        if (rawOutLen != (uint)uncompressedSize)
            throw new InvalidDataException($"ooz_worker returned {rawOutLen} bytes, expected {uncompressedSize}.");

        byte[] payload = new byte[uncompressedSize];
        ReadExactly(fromWorker, payload);
        return payload;
    }

    private void EnsureStarted()
    {
        if (_process is not null && !_process.HasExited)
            return;

        KillProcess();
        var psi = new ProcessStartInfo
        {
            FileName = _nodeExecutable,
            WorkingDirectory = Path.GetDirectoryName(_workerScript)!,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(_workerScript);

        _process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start Node.js ooz_worker process.");
        _toWorker = _process.StandardInput.BaseStream;
        _fromWorker = _process.StandardOutput.BaseStream;
        // Drain stderr asynchronously so the child cannot deadlock on a full pipe.
        _process.BeginErrorReadLine();
    }

    private static void ReadExactly(Stream stream, byte[] buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = stream.Read(buffer, offset, buffer.Length - offset);
            if (n == 0)
                throw new EndOfStreamException("ooz_worker closed stdout unexpectedly.");
            offset += n;
        }
    }

    private void KillProcess()
    {
        if (_process is null)
            return;

        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(1000);
            }
        }
        catch { }

        try { _toWorker?.Dispose(); } catch { }
        try { _fromWorker?.Dispose(); } catch { }
        try { _process.Dispose(); } catch { }
        _process = null;
        _toWorker = null;
        _fromWorker = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            KillProcess();
        }
    }
}

/// <summary>Creates the best available <see cref="IOodleDecompressor"/> for the current platform and checkout.</summary>
public static class OodleDecompressorFactory
{
    public static IOodleDecompressor Create(string? clientDir, string? localExileRoot)
    {
        if (OperatingSystem.IsWindows() && NativeOodleDecompressor.TryCreate(clientDir, out var native) && native is not null)
            return native;

        string? worker = NodeOodleDecompressor.DiscoverWorkerScript(localExileRoot);
        if (worker is not null)
            return new NodeOodleDecompressor(worker);

        throw new InvalidOperationException(
            "No Oodle decompressor is available. On Windows, ensure the Path of Exile Client directory contains oo2core_*_win64.dll, " +
            "or ensure Node.js and LocalExile Tools/ooz/ooz_worker.mjs are installed.");
    }
}
