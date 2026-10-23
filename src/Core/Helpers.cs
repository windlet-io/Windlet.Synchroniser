using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Core;

/* This class is used for helpers used across sync services to remove duplcation 
*/
public static class Helpers
{
    private static readonly Regex RegionCodeRegex = new Regex(@"^[A-Z]{2}-[A-Z0-9]{1,3}$", RegexOptions.Compiled);

    public static bool IsOrganisationOverrideForDefault(string id, string? organisationId)
    {
        return id.Contains("default") && organisationId != null; 
    }

    public static ReadOnlyDictionary<string, string> ConvertMetadata(this JsonElement metadata)
    {
        IDictionary<string, string> convertedMetadata = new Dictionary<string, string>();
        foreach (var item in metadata.EnumerateObject())
        {
            var key = item.Name;
            if (key.Contains("$"))
            {
                key = key.Replace("$", "");
            }
            convertedMetadata[key] = item.Value.ToString();
        }
        return new ReadOnlyDictionary<string, string>(convertedMetadata);
    }

    public static ConcurrentDictionary<string, ConcurrentBag<T>> DeepCopy<T>(ConcurrentDictionary<string, ConcurrentBag<T>> original)
    {
        var copy = new ConcurrentDictionary<string, ConcurrentBag<T>>();

        foreach (var kvp in original)
        {
            // Create a new ConcurrentBag for each key with a deep copy of the items in the original bag
            var newBag = new ConcurrentBag<T>(kvp.Value);

            // Add the copied bag to the new dictionary
            copy[kvp.Key] = newBag;
        }

        return copy;
    }

    public static string ToCamelCase(this string input)
    {
        return char.ToLowerInvariant(input[0]) + input.Substring(1);
    }

    public static string ToKeyWordField(this string input)
    {
        return input.ToCamelCase() + ".keyword";
    }

    public static bool IsRegionCode(string code)
    {
        return RegionCodeRegex.IsMatch(code);
    }

    public static HashSet<(int Year, int Week)> GetIsoWeeksToLock(DateTime start, DateTime end)
    {
        HashSet<(int Year, int Week)> weeksToLock = [];

        int endWeek = ISOWeek.GetWeekOfYear(end);
        int endYear = ISOWeek.GetYear(end);

        weeksToLock.Add((ISOWeek.GetYear(start), ISOWeek.GetWeekOfYear(start)));

        for (DateTime date = start; date < end; date = date.AddDays(1))
        {
            int weekNum = ISOWeek.GetWeekOfYear(date);
            int yearNum = ISOWeek.GetYear(date);

            // Skip the ISO week of the end date, since that's the week when set timesheet submissions are back to "Required"
            if (weekNum == endWeek && yearNum == endYear)
                continue;

            weeksToLock.Add((yearNum, weekNum));
        }
        return weeksToLock;
    }

    public static bool IsInvalidCountryDetailsConstraintsId(string id) => id.Count(x => x.Equals(':')) != 2;
}