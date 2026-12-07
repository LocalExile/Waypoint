using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Launcher.Core;

/// <summary>
/// Headless CLI entrypoint invoked by <c>RuntimeBridge.ps1</c> / <c>AccountBridge.ps1</c> via
/// <c>--waypoint-helper &lt;command&gt;</c> so SQLite save backups, empty DB creation and account
/// listing/mutations execute natively in .NET without requiring Python.
/// </summary>
public static class SqliteHelperCli
{
    public const string Flag = "--waypoint-helper";

    /// <summary>
    /// If <paramref name="args"/> starts with <see cref="Flag"/>, runs the helper command and
    /// returns the process exit code; otherwise returns <see langword="null"/> so the caller
    /// continues normal GUI startup.
    /// </summary>
    public static int? TryRun(string[] args)
    {
        if (args.Length < 2 || !string.Equals(args[0], Flag, StringComparison.Ordinal))
            return null;

        Console.InputEncoding = new UTF8Encoding(false);
        Console.OutputEncoding = new UTF8Encoding(false);

        int code = args[1] switch
        {
            "account-data" => RunAccountData(args.AsSpan(2)),
            "save-backup" => RunSaveBackup(args.AsSpan(2)),
            "empty-db" => RunEmptyDb(args.AsSpan(2)),
            _ => Fail($"Unknown helper command: {args[1]}"),
        };
        Console.Out.Flush();
        Console.Error.Flush();
        return code;
    }

    static int RunAccountData(ReadOnlySpan<string> args)
    {
        try
        {
            if (args.Length is not (2 or 3))
                throw new AccountStoreException("Expected database and checkout paths, and a split layout's auth database.");
            string? line = Console.In.ReadLine()?.TrimStart('\uFEFF');
            if (string.IsNullOrWhiteSpace(line) || line.Length > 1024 * 1024)
                throw new AccountStoreException("Invalid account request.");
            var request = JsonSerializer.Deserialize<AccountDataRequest>(line, SettingsStore.JsonOptions)
                ?? throw new AccountStoreException("Invalid account request.");
            var catalog = AccountStore.Run(args[0], args[1], request, args.Length == 3 ? args[2] : null);
            Console.WriteLine(JsonSerializer.Serialize(new { Ok = true, Catalog = catalog }));
            return 0;
        }
        catch (Exception e) when (e is AccountStoreException or IOException or UnauthorizedAccessException or JsonException or ArgumentException or SqliteException)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { Ok = false, Message = e.Message }));
            return 1;
        }
    }

    static int RunSaveBackup(ReadOnlySpan<string> args)
    {
        try
        {
            if (args.Length is not (2 or 4))
                throw new ArgumentException("Expected a source and a destination, and optionally a second pair.");
            var pairs = new List<(string, string)>(args.Length / 2);
            for (int i = 0; i < args.Length; i += 2)
                pairs.Add((args[i], args[i + 1]));
            SqliteSaveBackup.Backup(pairs);
            return 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or SqliteException)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }

    static int RunEmptyDb(ReadOnlySpan<string> args)
    {
        try
        {
            if (args.Length != 1)
                throw new ArgumentException("Expected a database path.");
            SqliteSaveBackup.CreateEmpty(args[0]);
            return 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or SqliteException)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }

    static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }
}
