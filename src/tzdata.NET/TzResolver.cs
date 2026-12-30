using System;
using System.Globalization;
using System.Linq;

namespace tzdata
{
    internal static class TzResolver
    {
        private struct State
        {
            public TimeSpan Save;
            public string Letter;
            public string RuleName;
            public DateTime? Start;
            public DateTime? Next;
        }

        /// <summary>
        /// Returns the canonical zone identifier for the specified identifier.
        /// </summary>
        /// <remarks>Resolution follows links up to ten times and stops when the identifier identifies an
        /// existing zone.</remarks>
        /// <param name="data">The time zone data containing links and zones.</param>
        /// <param name="id">The zone identifier or link identifier to resolve.</param>
        /// <returns>The canonical zone identifier, or the identifier reached after the resolution limit.</returns>
        public static string Canonical(TzData data, string id)
        {
            int guard = 0;

            while (data.Links.TryGetValue(id, out var target) && !data.Zones.ContainsKey(id) && guard++ < 10)
                id = target;

            return id;
        }

        /// <summary>
        /// Resolves time-zone data for a zone identifier and UTC date and time.
        /// </summary>
        /// <param name="data">The time-zone data used to resolve the identifier and rules.</param>
        /// <param name="id">The time-zone identifier.</param>
        /// <param name="utc">The UTC date and time to resolve.</param>
        /// <returns>The resolved time-zone rule information.</returns>
        /// <exception cref="ArgumentException">Thrown when <paramref name="id"/> is not a known time zone.</exception>
        /// <exception cref="InvalidOperationException">Thrown when no applicable zone line is found.</exception>
        public static TzRuleInfo Resolve(TzData data, string id, DateTime utc)
        {
            string canonical = Canonical(data, id);

            if (!data.Zones.TryGetValue(canonical, out var zone))
                throw new ArgumentException("Unknown time zone: " + id, nameof(id));

            DateTime? lineStart = null;

            foreach (var line in zone.Lines)
            {
                DateTime? until = line.UntilLocal.HasValue ? UntilUtc(data, line) : null;

                if (until.HasValue && utc >= until.Value)
                {
                    lineStart = until;
                    continue;
                }

                var st = StateAt(data, line, utc);
                DateTime? from = Max(lineStart, st.Start);
                DateTime? end = Min(until, st.Next);
                var total = line.StandardOffset + st.Save;

                return new TzRuleInfo
                {
                    ZoneId = id,
                    CanonicalId = canonical,
                    StandardOffset = line.StandardOffset,
                    SaveOffset = st.Save,
                    Abbreviation = FormatAbbreviation(line.Format, st.Save != TimeSpan.Zero, st.Letter, total),
                    Format = line.Format,
                    RuleName = st.RuleName,
                    Letter = st.Letter,
                    ValidFrom = from.HasValue ? new DateTimeOffset(DateTime.SpecifyKind(from.Value, DateTimeKind.Utc)) : null,
                    ValidUntil = end.HasValue ? new DateTimeOffset(DateTime.SpecifyKind(end.Value, DateTimeKind.Utc)) : null
                };
            }
            throw new InvalidOperationException("No zone line applies for " + id);
        }

        private static DateTime? Max(DateTime? a, DateTime? b)
        {
            if (!a.HasValue) 
                return b;

            if (!b.HasValue) 
                return a;

            return a.Value > b.Value ? a : b;
        }

        private static DateTime? Min(DateTime? a, DateTime? b)
        {
            if (!a.HasValue) 
                return b;
            if (!b.HasValue) 
                return a;

            return a.Value < b.Value ? a : b;
        }

        /// <summary>
        /// Converts the zone line's local until value to UTC.
        /// </summary>
        /// <param name="data">The TZ data used to resolve the applicable zone state.</param>
        /// <param name="line">The TZ zone line whose until value is converted.</param>
        /// <returns>The UTC DateTime represented by the zone line's until value.</returns>
        internal static DateTime UntilUtc(TzData data, TzZoneLine line)
        {
            var local = line.UntilLocal.Value;

            if (line.UntilType == 'u') 
                return local;

            var std = local - line.StandardOffset;

            if (line.UntilType == 's') 
                return std;

            // A wall-clock until belongs to the state in effect just before it, so a line that ends
            // exactly at a DST end does not borrow the state from after that transition.
            var save = StateAt(data, line, std.AddDays(-1)).Save;
            var utc = std - save;

            for (int i = 0; i < 3; i++)
            {
                var before = StateAt(data, line, utc.AddTicks(-1)).Save;
                if (before == save)
                    return utc;

                save = before;
                utc = std - save;
            }

            return std - StateAt(data, line, std).Save;
        }

        /// <summary>
        /// Determines the timezone state applicable at the specified UTC time.
        /// </summary>
        /// <remarks>Returns the zone line's fixed save and an empty letter designation when no matching
        /// rules are available.</remarks>
        /// <param name="data">The timezone data containing the available rules.</param>
        /// <param name="line">The timezone zone line that identifies the applicable rules and fixed offset.</param>
        /// <param name="t">The UTC time for which to determine the timezone state.</param>
        /// <returns>The timezone state, including its offset adjustment, letter designation, start time, and next transition.</returns>
        private static State StateAt(TzData data, TzZoneLine line, DateTime t)
        {
            if (line.RulesName == null || !data.Rules.TryGetValue(line.RulesName, out var rules))
                return new State { Save = line.FixedSave, Letter = "" };

            int endYear = Math.Min(t.Year + 2, 9998);

            var initial = rules.Where(r => r.Save == TimeSpan.Zero).OrderBy(r => r.FromYear).FirstOrDefault();
            var state = new State { Save = TimeSpan.Zero, Letter = initial?.Letter ?? "", RuleName = line.RulesName };

            foreach (var transition in TzTransitions.FromRules(rules, line.StandardOffset, endYear))
            {
                if (transition.Utc <= t)
                {
                    state.Save = transition.Save;
                    state.Letter = transition.Letter;
                    state.Start = transition.Utc;
                }
                else
                {
                    state.Next = transition.Utc;
                    break;
                }
            }

            return state;
        }

        /// <summary>
        /// Formats a timezone abbreviation from a format pattern.
        /// </summary>
        /// <remarks>Splits slash-separated patterns based on daylight saving time, replaces <c>%s</c>
        /// with the supplied letter, and replaces <c>%z</c> with a signed UTC offset.</remarks>
        /// <param name="format">The format pattern to process.</param>
        /// <param name="dst">Whether daylight saving time is active.</param>
        /// <param name="letter">The substitution letter for the <c>%s</c> pattern.</param>
        /// <param name="total">The UTC offset used for the <c>%z</c> pattern.</param>
        /// <returns>The formatted timezone abbreviation.</returns>
        private static string FormatAbbreviation(string format, bool dst, string letter, TimeSpan total)
        {
            int slash = format.IndexOf('/');

            if (slash >= 0) 
                return dst ? format.Substring(slash + 1) : format.Substring(0, slash);

            if (format.Contains("%s")) 
                return format.Replace("%s", letter ?? "");

            if (format.Contains("%z"))
            {
                var sign = total < TimeSpan.Zero ? "-" : "+";
                var a = total.Duration();
                string s = sign + a.Hours.ToString("00", CultureInfo.InvariantCulture);

                if (a.Minutes != 0 || a.Seconds != 0) 
                    s += a.Minutes.ToString("00", CultureInfo.InvariantCulture);

                if (a.Seconds != 0) 
                    s += a.Seconds.ToString("00", CultureInfo.InvariantCulture);

                return format.Replace("%z", s);
            }

            return format;
        }
    }
}
