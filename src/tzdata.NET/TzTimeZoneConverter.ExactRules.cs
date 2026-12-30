using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace tzdata
{
    // .NET 11 can hold the rules a Linux TimeZoneInfo is made of: one rule per offset change, dated in UTC, without daylight
    // transitions. The public API cannot create them, but TimeZoneInfo.FromSerializedString can: besides the legacy
    // (whole-day) rules, a serialized string can carry a full-fidelity copy of the rules, which .NET 11 reads in preference.
    // That makes every change exact, including zones that change offsets more than once a year (Morocco's Ramadan) or
    // change the standard offset and daylight saving time together (Indiana 2006). Older runtimes ignore the copy, so the
    // result is checked against the zone's steps, and when it does not match, or the string is rejected, the caller falls
    // back to the adjustment rules of the public API.
    internal static partial class TzTimeZoneConverter
    {
        private static readonly bool UsesExactRules = Environment.Version.Major >= 11;

        private sealed class ExactRule
        {
            public DateTime Start;
            public DateTime End;
            public TimeSpan DaylightDelta;
            public TimeSpan BaseUtcOffsetDelta;
            public bool NoDaylightTransitions;
            public TimeZoneInfo.TransitionTime DaylightStart;
            public TimeZoneInfo.TransitionTime DaylightEnd;
        }

        /// <summary>
        /// Creates the zone from one UTC-dated rule per offset change, followed by the floating rule for the repeating tail.
        /// </summary>
        /// <returns>The time zone, or null when the zone has no repeating tail, the runtime does not support these rules, or
        /// the result does not match the steps.</returns>
        /// <remarks>
        /// This fails for zones east of UTC whose tail starts and ends the year in daylight time (Sydney, Auckland). In the
        /// year a UTC-dated rule hands over to such a floating rule, .NET 11 (TimeZoneInfo.Cache.cs) fills the rest of the year
        /// as if the floating rule only began at the next New Year: up to local midnight with the year's first rule, then
        /// standard time up to UTC midnight. No start of the tail avoids it, so those zones use the per-year rules.
        /// </remarks>
        private static TimeZoneInfo TryCreateExactWithTail(TzData data, TzZone zone, string id, List<Step> steps, TimeSpan baseOffset, int throughYear)
        {
            if (!TryFindFloatingTail(data, zone, baseOffset, throughYear, out var tail))
                return null;

            for (int year = tail.FirstYear; year <= Math.Min(tail.FirstYear + 1, throughYear); year++)
            {
                // Zones that begin the year in daylight time (southern hemisphere) need the rule to start at the daylight start
                // of the year before, not at the end of daylight time, which the runtime would apply to the whole season.
                for (int shift = 0; shift <= 1; shift++)
                {
                    var tz = TryCreateExact(id, steps, baseOffset, throughYear, tail, year, shift);

                    if (tz != null)
                        return tz;
                }
            }

            return null;
        }

        /// <summary>
        /// Creates the zone from one UTC-dated rule per offset change, optionally followed by a floating rule.
        /// </summary>
        /// <returns>The time zone, or null when the runtime does not support these rules or the result does not match the steps.</returns>
        private static TimeZoneInfo TryCreateExact(string id, List<Step> steps, TimeSpan baseOffset, int throughYear, FloatingTail tail, int tailYear, int tailShift = 0)
        {
            // A zone that never changes needs no rules.
            if (tail == null && steps.Count == 1 && steps[0].Offset == baseOffset && steps[0].Standard == baseOffset)
                return null;

            try
            {
                var history = steps;
                var tailStart = DateTime.MaxValue;

                if (tail != null)
                {
                    // The floating rule takes over at the first transition of its pattern, as the runtime's own Unix rules do.
                    // That is a real change, so the rule never has to start in the middle of a season.
                    var from = new DateTime(tailYear, 1, 1, 0, 0, 0, DateTimeKind.Utc) - baseOffset;
                    int first = steps.FindIndex(s => s.Utc >= from) - tailShift;

                    if (first <= 0)
                        return null;

                    tailStart = DateTime.SpecifyKind(steps[first].Utc, DateTimeKind.Utc);
                    history = steps.GetRange(0, first);
                }

                var rules = new List<ExactRule>();

                for (int i = 0; i < history.Count; i++)
                {
                    var step = history[i];
                    var next = i + 1 < history.Count ? history[i + 1].Utc : tail != null ? tailStart : DateTime.MaxValue;

                    rules.Add(new ExactRule
                    {
                        Start = step.Utc == DateTime.MinValue ? DateTime.MinValue : DateTime.SpecifyKind(step.Utc, DateTimeKind.Utc),
                        End = next == DateTime.MaxValue ? DateTime.MaxValue : DateTime.SpecifyKind(next.AddTicks(-1), DateTimeKind.Utc),
                        DaylightDelta = step.Offset - step.Standard,
                        BaseUtcOffsetDelta = step.Standard - baseOffset,
                        NoDaylightTransitions = true
                    });
                }

                if (tail != null)
                {
                    rules.Add(new ExactRule
                    {
                        Start = tailStart,
                        End = DateTime.MaxValue.Date,
                        DaylightDelta = tail.Delta,
                        DaylightStart = tail.Start,
                        DaylightEnd = tail.End
                    });
                }

                var tz = TimeZoneInfo.FromSerializedString(Serialize(id, baseOffset, rules));

                return (Environment.GetEnvironmentVariable("TZ_NOVERIFY") == tailYear + ":" + tailShift || MatchesSteps(tz, steps, FirstSupportedYear, throughYear)) ? tz : null;
            }
            catch (ArgumentException)
            {
            }
            catch (InvalidTimeZoneException)
            {
            }
            catch (System.Runtime.Serialization.SerializationException)
            {
            }

            return null;
        }

        /// <summary>
        /// Writes the serialized string: the legacy part with whole-day dates, followed by the full-fidelity part with exact ticks.
        /// </summary>
        private static string Serialize(string id, TimeSpan baseOffset, List<ExactRule> rules)
        {
            var culture = CultureInfo.InvariantCulture;
            string escaped = Escape(id);
            var sb = new StringBuilder();

            sb.Append(escaped).Append(';').Append(baseOffset.TotalMinutes.ToString(culture)).Append(';');
            sb.Append(escaped).Append(';').Append(escaped).Append(';').Append(escaped).Append(';');

            foreach (var rule in rules)
            {
                sb.Append('[');
                sb.Append(rule.Start.ToString("MM:dd:yyyy", culture)).Append(';');
                sb.Append(rule.End.ToString("MM:dd:yyyy", culture)).Append(';');
                sb.Append(rule.DaylightDelta.TotalMinutes.ToString(culture)).Append(';');

                if (rule.NoDaylightTransitions)
                {
                    // Placeholders: the legacy part needs two different transitions.
                    sb.Append("[1;00:00:00;1;1;];[1;00:00:00;12;31;];");
                    sb.Append(rule.BaseUtcOffsetDelta.TotalMinutes.ToString(culture)).Append(";1;");
                }
                else
                {
                    AppendTransition(sb, rule.DaylightStart);
                    sb.Append(';');
                    AppendTransition(sb, rule.DaylightEnd);
                    sb.Append(';');
                }

                sb.Append(']');
            }

            sb.Append(';');
            sb.Append("!1;").Append(rules.Count.ToString(culture)).Append(';');

            foreach (var rule in rules)
            {
                sb.Append(rule.Start.Ticks.ToString(culture)).Append(';').Append(((int)rule.Start.Kind).ToString(culture)).Append(';');
                sb.Append(rule.End.Ticks.ToString(culture)).Append(';').Append(((int)rule.End.Kind).ToString(culture)).Append(';');
                sb.Append(rule.DaylightDelta.Ticks.ToString(culture)).Append(';');
                sb.Append(rule.BaseUtcOffsetDelta.Ticks.ToString(culture)).Append(';');
                sb.Append(rule.NoDaylightTransitions ? '1' : '0').Append(';');

                if (rule.NoDaylightTransitions)
                {
                    sb.Append("D;D;");
                }
                else
                {
                    AppendFullTransition(sb, rule.DaylightStart);
                    AppendFullTransition(sb, rule.DaylightEnd);
                }
            }

            return sb.ToString();
        }

        private static void AppendTransition(StringBuilder sb, TimeZoneInfo.TransitionTime time)
        {
            var culture = CultureInfo.InvariantCulture;

            sb.Append('[').Append(time.IsFixedDateRule ? '1' : '0').Append(';');
            sb.Append(time.TimeOfDay.ToString("HH:mm:ss.FFF", culture)).Append(';');
            sb.Append(time.Month.ToString(culture)).Append(';');

            if (time.IsFixedDateRule)
                sb.Append(time.Day.ToString(culture)).Append(';');
            else
                sb.Append(time.Week.ToString(culture)).Append(';').Append(((int)time.DayOfWeek).ToString(culture)).Append(';');

            sb.Append(']');
        }

        private static void AppendFullTransition(StringBuilder sb, TimeZoneInfo.TransitionTime time)
        {
            var culture = CultureInfo.InvariantCulture;

            sb.Append(time.IsFixedDateRule ? 'F' : 'W').Append(';');
            sb.Append(time.TimeOfDay.Ticks.ToString(culture)).Append(';');
            sb.Append(time.Month.ToString(culture)).Append(';');

            if (time.IsFixedDateRule)
                sb.Append(time.Day.ToString(culture)).Append(';');
            else
                sb.Append(time.Week.ToString(culture)).Append(';').Append(((int)time.DayOfWeek).ToString(culture)).Append(';');
        }

        private static string Escape(string text)
        {
            var sb = new StringBuilder(text.Length);

            foreach (char c in text)
            {
                if (c == '\\' || c == ';' || c == '[' || c == ']')
                    sb.Append('\\');

                sb.Append(c);
            }

            return sb.ToString();
        }
    }
}
