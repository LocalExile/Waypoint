using QRCoder;

namespace Launcher.Core.DepotAssets;

/// <summary>Encodes a Steam QR auth challenge URL into a 2D boolean module matrix for WPF and Avalonia rendering.</summary>
public static class SteamQrEncoder
{
    public static bool[][] Encode(string challengeUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(challengeUrl);
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(challengeUrl, QRCodeGenerator.ECCLevel.L);
        var matrix = data.ModuleMatrix;
        int size = matrix.Count;
        var rows = new bool[size][];
        for (int y = 0; y < size; y++)
        {
            var bitRow = matrix[y];
            var row = new bool[bitRow.Length];
            for (int x = 0; x < bitRow.Length; x++)
                row[x] = bitRow[x];
            rows[y] = row;
        }
        return rows;
    }
}
