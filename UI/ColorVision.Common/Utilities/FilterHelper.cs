using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace ColorVision.Common.Utilities
{
    public static class FilterHelper
    {
        public static List<T> FilterByKeywords<T>(IEnumerable source, string keywords)
        {
            string[] terms = keywords.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return Filter(source.OfType<T>(), terms);
        }

        public static List<T> FilterByKeywords<T>(IEnumerable<T> source, string keywords)
        {
            string[] terms = keywords.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return Filter(source, terms);
        }

        private static List<T> Filter<T>(IEnumerable<T> source, string[] terms)
        {
            ArgumentNullException.ThrowIfNull(source);
            var matches = new List<T>();
            PropertyInfo[]? properties = null;
            foreach (T item in source)
            {
                if (terms.Length == 0 ||
                    MatchesAllTerms(item, terms, properties ??= typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance)))
                {
                    matches.Add(item);
                }
            }

            return matches;
        }

        private static bool MatchesAllTerms<T>(T item, string[] terms, PropertyInfo[] properties)
        {
            foreach (string term in terms)
            {
                bool matched = false;
                foreach (PropertyInfo property in properties)
                {
                    if (property.GetValue(item)?.ToString() is string value &&
                        value.Contains(term, StringComparison.OrdinalIgnoreCase))
                    {
                        matched = true;
                        break;
                    }
                }

                if (!matched)
                    return false;
            }

            return true;
        }
    }
}
