using System;
using System.Globalization;

namespace TwitchLeecher.Core.Languages
{
    public static class DateText
    {
        // for dates with a month name: it belongs to the app's language, not the system's
        public static string Format(DateTime date, string pattern) =>
            date.ToString(pattern, Strings.Culture ?? CultureInfo.CurrentCulture);
    }
}
