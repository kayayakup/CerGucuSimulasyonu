using System;
using System.Globalization;
using System.Windows.Data;

namespace CerGucuSimulasyonu.Models
{
    public static class FlexibleNumberParser
    {
        /// <summary>
        /// Parses a numeric string accepting either '.' or ',' as the decimal separator
        /// without misinterpreting single decimal inputs as thousands grouping.
        /// </summary>
        public static bool TryParse(string? text, out double value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            string trimmed = text.Trim();
            int commaCount = 0;
            int dotCount = 0;
            foreach (char ch in trimmed)
            {
                if (ch == ',') commaCount++;
                else if (ch == '.') dotCount++;
            }

            string normalized = trimmed;
            if (commaCount == 1 && dotCount == 0)
            {
                normalized = trimmed.Replace(',', '.');
            }
            else if (dotCount == 1 && commaCount == 0)
            {
                normalized = trimmed;
            }
            else if (commaCount > 0 && dotCount > 0)
            {
                int lastComma = trimmed.LastIndexOf(',');
                int lastDot = trimmed.LastIndexOf('.');
                if (lastComma > lastDot)
                {
                    normalized = trimmed.Replace(".", "").Replace(',', '.');
                }
                else
                {
                    normalized = trimmed.Replace(",", "");
                }
            }

            return double.TryParse(
                normalized,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out value) && double.IsFinite(value);
        }
    }

    public sealed class FlexibleDoubleConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is double d)
            {
                return d.ToString("0.####", CultureInfo.CurrentCulture);
            }

            return value?.ToString() ?? string.Empty;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is not string text)
            {
                return Binding.DoNothing;
            }

            string trimmed = text.Trim();
            if (trimmed.Length == 0 ||
                trimmed == "-" ||
                trimmed.EndsWith('.') ||
                trimmed.EndsWith(','))
            {
                return Binding.DoNothing;
            }

            return FlexibleNumberParser.TryParse(trimmed, out double result)
                ? result
                : Binding.DoNothing;
        }
    }
}
