using System.Globalization;

namespace Scaler.Wpf.ViewModels;

/// <summary>How values are written on screen, in English.</summary>
public static class Format
{
    public const string Unknown = "Unknown";

    /// <summary>In the offset the value carries; convert first for the PC's time.</summary>
    public static string Time(DateTimeOffset? time) =>
        time?.ToString("ddd d MMM HH:mm", CultureInfo.InvariantCulture) ?? "None";

    /// <summary>A day with its year, as the date is where it is written (UTC for Azure).</summary>
    public static string Date(DateTimeOffset date) => date.ToString("d MMM yyyy", CultureInfo.InvariantCulture);

    public static string Clock(TimeSpan? time) =>
        time?.ToString(@"hh\:mm", CultureInfo.InvariantCulture) ?? Unknown;

    public static string Number(double value) => value.ToString("0.#", CultureInfo.InvariantCulture);

    /// <summary>Null means it could not be read; empty means there is none.</summary>
    public static string Text(string? value) => value switch
    {
        null => Unknown,
        "" => "None",
        _ => value,
    };

    public static string Ftp(string? state) => state switch
    {
        "FtpsOnly" => "FTPS only",
        "AllAllowed" => "FTP and FTPS",
        _ => Text(state),
    };

    public static string Whole(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? Unknown;

    public static string OnOff(bool? value) => value switch
    {
        true => "On",
        false => "Off",
        null => Unknown,
    };

    public static string YesNo(bool? value) => value switch
    {
        true => "Yes",
        false => "No",
        null => Unknown,
    };

    public static string Count(int count, string one) => count == 1 ? $"1 {one}" : $"{count} {one}s";
}
