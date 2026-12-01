using System.Globalization;

namespace Scaler.Core.Cloud;

public static class DatabaseRules
{
    /// <summary>Classifies a database from the service tier and pool Azure reports.</summary>
    public static DatabaseModel ModelOf(string? serviceTier, bool inElasticPool)
    {
        if (inElasticPool)
        {
            return DatabaseModel.ElasticPool;
        }

        return serviceTier?.ToUpperInvariant() switch
        {
            "BASIC" or "STANDARD" or "PREMIUM" => DatabaseModel.Dtu,
            "GENERALPURPOSE" or "HYPERSCALE" or "BUSINESSCRITICAL" => DatabaseModel.VCore,
            _ => DatabaseModel.Other,
        };
    }

    /// <summary>Sizes as the Azure portal shows them: 1 GB is 1024 MB.</summary>
    public static string FormatSize(long bytes)
    {
        const long Megabyte = 1024 * 1024;
        const long Gigabyte = 1024 * Megabyte;

        return bytes >= Gigabyte
            ? string.Create(CultureInfo.InvariantCulture, $"{(double)bytes / Gigabyte:0.##} GB")
            : string.Create(CultureInfo.InvariantCulture, $"{(double)bytes / Megabyte:0.##} MB");
    }
}
