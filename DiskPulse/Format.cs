using System.Globalization;

namespace DiskPulse;

/// <summary>Человекочитаемые размеры и скорости — как в Pulse PC: моно-цифры, русские единицы.</summary>
public static class Format
{
    private static readonly string[] Units = { "Б", "КБ", "МБ", "ГБ", "ТБ", "ПБ" };

    public static string Bytes(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) value = 0;
        double n = Math.Abs(value);
        int unit = 0;
        while (n >= 1024.0 && unit < Units.Length - 1)
        {
            n /= 1024.0;
            unit++;
        }
        string number = n.ToString(unit == 0 ? "0" : "0.0", CultureInfo.CurrentCulture);
        return number + " " + Units[unit];
    }

    public static string Speed(double bytesPerSecond) => Bytes(bytesPerSecond) + "/с";

    public static string Duration(double seconds)
    {
        long s = (long)Math.Max(0, seconds);
        return $"{s / 3600}:{s % 3600 / 60:00}:{s % 60:00}";
    }

    public static string Count(long value) =>
        value.ToString("N0", CultureInfo.InvariantCulture).Replace(",", " ");

    public static string Clock(DateTime value) => value.ToString("HH:mm:ss");
}
