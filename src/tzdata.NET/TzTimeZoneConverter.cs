using System;
using System.Collections.Generic;

namespace tzdata
{
    /// <summary>Builds a <see cref="TimeZoneInfo"/> with the full rule history of a TZDB zone.</summary>
    /// <remarks>
    /// BaseUtcOffset is the zone's latest standard offset. Every other offset in history is expressed as a
    /// DaylightDelta, so UTC offsets are exact but IsDaylightSavingTime is only meaningful for the current era.
    /// Rules are dated in standard time (UTC + base offset), which is how .NET selects them. Each offset change becomes
    /// a one-day adjustment rule (exact when the change goes to or from the base offset, snapped to the start of that
    /// standard-time day otherwise), and the stretches between changes become constant rules.
    /// .NET 11 selects rules by calendar year instead, so there (see TzTimeZoneConverter.YearRules.cs) the history is
    /// expressed as one rule per year.
    /// </remarks>
    internal static partial class TzTimeZoneConverter
    {
        private struct Step
        {
            public DateTime Utc;
            public TimeSpan Offset;
        }

        private sealed class Change
        {
            /// <summary>The change in standard time (UTC + base offset), which is what .NET uses to pick a rule.</summary>
            public DateTime Local;
            public DateTime Date;
            public TimeSpan Time;
            public TimeSpan From;
            public TimeSpan To;
        }

        private static readonly TimeSpan MaxOffset = TimeSpan.FromHours(14);
        private static readonly TimeSpan EndOfDay = new TimeSpan(0, 23, 59, 59, 999);

        public static TimeZoneInfo Convert(TzData data, string id, int throughYear)
        {
            string canonical = TzResolver.Canonical(data, id);

            if (!data.Zones.TryGetValue(canonical, out var zone))
                throw new ArgumentException("Unknown time zone: " + id, nameof(id));

            throughYear = Math.Min(throughYear, 9998);

            var steps = BuildSteps(data, zone, throughYear);
            var last = zone.Lines[zone.Lines.Count - 1];
            var baseOffset = Clamp(RoundToMinutes(last.StandardOffset));

            bool openEnded = true;

            if (last.RulesName != null && data.Rules.TryGetValue(last.RulesName, out var lastRules))
                openEnded = !lastRules.Exists(r => r.ToYear == int.MaxValue);

            // Rules that repeat forever end in one open-ended floating rule. Anything else is generated up to throughYear.
            var withTail = TryCreateWithFloatingTail(data, zone, id, steps, baseOffset, throughYear);

            if (withTail != null)
                return withTail;

            var rules = BuildHistory(steps, baseOffset, throughYear, openEnded);

            return TimeZoneInfo.CreateCustomTimeZone(id, baseOffset, id, id, id, rules.ToArray());
        }

        /// <summary>The total UTC offset of the zone over time, as a step function starting at the beginning of time.</summary>
        private static List<Step> BuildSteps(TzData data, TzZone zone, int throughYear)
        {
            var steps = new List<Step>();
            DateTime? lineStart = null;

            foreach (var line in zone.Lines)
            {
                DateTime? until = line.UntilLocal.HasValue ? TzResolver.UntilUtc(data, line) : null;
                DateTime start = lineStart ?? DateTime.MinValue;

                if (line.RulesName == null || !data.Rules.TryGetValue(line.RulesName, out var rules))
                {
                    AddStep(steps, start, line.StandardOffset + line.FixedSave);
                }
                else
                {
                    var save = TimeSpan.Zero;
                    var inLine = new List<TzRuleTransition>();

                    foreach (var tr in TzTransitions.FromRules(rules, line.StandardOffset, throughYear))
                    {
                        if (tr.Utc <= start)
                        {
                            save = tr.Save;
                            continue;
                        }

                        if (until.HasValue && tr.Utc >= until.Value)
                            break;

                        inLine.Add(tr);
                    }

                    AddStep(steps, start, line.StandardOffset + save);

                    foreach (var tr in inLine)
                        AddStep(steps, tr.Utc, line.StandardOffset + tr.Save);
                }

                if (until.HasValue)
                    lineStart = until;
            }

            return steps;
        }

        /// <summary>
        /// Adds a time zone step for an offset, replacing or ignoring a step when necessary.
        /// </summary>
        /// <remarks>No step is added when the current offset matches the last step. When the last step
        /// has the same UTC timestamp, it is replaced with the specified offset.</remarks>
        /// <param name="steps">The list of time zone steps to update.</param>
        /// <param name="utc">The UTC timestamp associated with the step.</param>
        /// <param name="offset">The UTC offset associated with the step.</param>
        private static void AddStep(List<Step> steps, DateTime utc, TimeSpan offset)
        {
            if (steps.Count > 0)
            {
                var last = steps[steps.Count - 1];

                if (last.Offset == offset)
                    return;

                if (last.Utc == utc)
                {
                    steps[steps.Count - 1] = new Step { Utc = utc, Offset = offset };
                    return;
                }
            }

            steps.Add(new Step { Utc = utc, Offset = offset });
        }

        /// <summary>
        /// Builds adjustment rules from UTC offset changes.
        /// </summary>
        /// <remarks>Changes occurring on the same date are merged, and offset changes are evaluated using
        /// standard-time dates.</remarks>
        /// <param name="steps">The chronological offset steps used to identify standard-time changes.</param>
        /// <param name="baseOffset">The base UTC offset for the time zone.</param>
        /// <param name="throughYear">The final year to include in the adjustment rules.</param>
        /// <param name="openEnded">Whether the resulting rules extend beyond the specified final year.</param>
        /// <returns>A list of adjustment rules representing the offset changes and constant offset periods.</returns>
        private static List<TimeZoneInfo.AdjustmentRule> BuildRules(List<Step> steps, TimeSpan baseOffset, int throughYear, bool openEnded)
        {
            var result = new List<TimeZoneInfo.AdjustmentRule>();
            var endDate = new DateTime(throughYear, 12, 31);

            // Offset changes as standard-time dates and times (UTC + base offset): .NET selects an adjustment rule
            // by the standard-time date, not by the wall clock date. Changes on the same day are merged.
            var changes = new List<Change>();

            for (int i = 1; i < steps.Count; i++)
            {
                var local = steps[i].Utc + baseOffset;

                if (local.Date > endDate)
                    break;

                if (changes.Count > 0 && changes[changes.Count - 1].Date == local.Date)
                {
                    changes[changes.Count - 1].To = steps[i].Offset;
                    continue;
                }

                changes.Add(new Change 
                { 
                    Local = local, 
                    Date = local.Date, 
                    Time = local.TimeOfDay, 
                    From = steps[i - 1].Offset, 
                    To = steps[i].Offset 
                });
            }

            var spanStart = DateTime.MinValue.Date;
            var spanOffset = steps[0].Offset;

            foreach (var c in changes)
            {
                if (c.From == c.To)
                    continue;

                if (c.Date > spanStart)
                    AddConstant(result, spanStart, c.Date.AddDays(-1), spanOffset, baseOffset);

                AddChangeDay(result, c, baseOffset);

                spanStart = c.Date.AddDays(1);
                spanOffset = c.To;
            }

            var finalEnd = openEnded ? DateTime.MaxValue.Date : endDate;

            if (spanStart <= finalEnd)
                AddConstant(result, spanStart, finalEnd, spanOffset, baseOffset);

            return result;
        }

        /// <summary>
        /// Adds a constant adjustment rule when the specified offset differs from the base offset.
        /// </summary>
        /// <param name="rules">The adjustment rules to update.</param>
        /// <param name="start">The start date and time of the adjustment.</param>
        /// <param name="end">The end date and time of the adjustment.</param>
        /// <param name="offset">The offset applied during the adjustment period.</param>
        /// <param name="baseOffset">The base offset used to calculate the adjustment.</param>
        private static void AddConstant(List<TimeZoneInfo.AdjustmentRule> rules, DateTime start, DateTime end, TimeSpan offset, TimeSpan baseOffset)
        {
            var delta = Clamp(offset) - baseOffset;

            if (delta == TimeSpan.Zero)
                return;

            rules.Add(TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
                start, end, delta,
                TimeZoneInfo.TransitionTime.CreateFixedDateRule(TimeOfDay(TimeSpan.Zero), 1, 1),
                TimeZoneInfo.TransitionTime.CreateFixedDateRule(TimeOfDay(LegacyYearEnd(delta)), 12, 31)));
        }

        /// <summary>
        /// Adds an adjustment rule that represents the offset change for a single day.
        /// </summary>
        /// <param name="rules">The collection to which the adjustment rule is added.</param>
        /// <param name="c">The offset change to convert into an adjustment rule.</param>
        /// <param name="baseOffset">The standard base offset used to calculate the rule.</param>
        private static void AddChangeDay(List<TimeZoneInfo.AdjustmentRule> rules, Change c, TimeSpan baseOffset)
        {
            var from = Clamp(c.From);
            var to = Clamp(c.To);

            if (from == to)
                return;

            // The rule applies to one standard-time day. Its daylight window runs from "start" (standard time)
            // to "end" (daylight wall time); the end of the year marks the end of the window.
            TimeSpan delta;
            DateTime startDate = c.Date, endDate = c.Date;
            TimeSpan startTime, endTime;
            bool floatingEnd = false;

            if (from == baseOffset)
            {
                // Daylight begins at the change time and lasts to the end of the day.
                delta = to - baseOffset;
                startTime = c.Time;
                endDate = new DateTime(c.Date.Year, 12, 31);
                endTime = LegacyYearEnd(delta);
            }
            else if (to == baseOffset)
            {
                // Daylight lasts from the start of the day to the change time, expressed in daylight wall time.
                delta = from - baseOffset;
                var wall = c.Local + delta;

                // The change is on another wall clock date: not expressible, the day keeps the base offset.
                if (wall.Date != c.Date)
                    return;

                startDate = new DateTime(c.Date.Year, 1, 1);
                startTime = TimeSpan.Zero;
                endTime = wall.TimeOfDay;

                // A start equal to the end is not allowed. Keep the start at Jan 1 00:00, which .NET needs to chain
                // this rule to a constant rule ending the previous year, and write the end as a floating date
                // (first <weekday> of January) that falls on the same day, since the rule only applies on that day.
                floatingEnd = c.Date == startDate && endTime == TimeSpan.Zero;
            }
            else
            {
                // Neither side is the base offset: one rule cannot express both, so the new offset starts at midnight.
                delta = to - baseOffset;
                startDate = new DateTime(c.Date.Year, 1, 1);
                startTime = TimeSpan.Zero;
                endDate = new DateTime(c.Date.Year, 12, 31);
                endTime = LegacyYearEnd(delta);
            }

            var endTransition = floatingEnd
                ? TimeZoneInfo.TransitionTime.CreateFloatingDateRule(TimeOfDay(endTime), 1, 1, c.Date.DayOfWeek)
                : TimeZoneInfo.TransitionTime.CreateFixedDateRule(TimeOfDay(endTime), endDate.Month, endDate.Day);

            rules.Add(TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
                c.Date, c.Date, delta,
                TimeZoneInfo.TransitionTime.CreateFixedDateRule(TimeOfDay(startTime), startDate.Month, startDate.Day),
                endTransition));
        }

        // .NET 10 and earlier ignore a Dec 31 end of day for a negative delta unless the end is shifted back by that delta.
        private static TimeSpan LegacyYearEnd(TimeSpan delta)
        {
            return delta < TimeSpan.Zero ? EndOfDay + delta : EndOfDay;
        }

        // A daylight end on Jan 1 at 00:00:00.xxx is how .NET 11 marks a year that ends in daylight (it must differ from the
        // Jan 1 00:00 start marker).
        private static readonly TimeSpan YearEndMarkerTime = TimeSpan.FromMilliseconds(1);

        private static TimeZoneInfo.TransitionTime YearEndMarker()
        {
            return TimeZoneInfo.TransitionTime.CreateFixedDateRule(TimeOfDay(YearEndMarkerTime), 1, 1);
        }

        private static DateTime TimeOfDay(TimeSpan t)
        {
            return new DateTime(1, 1, 1).Add(t);
        }

        private static TimeSpan Clamp(TimeSpan t)
        {
            return t > MaxOffset ? MaxOffset : t < -MaxOffset ? -MaxOffset : t;
        }

        private static TimeSpan RoundToMinutes(TimeSpan t)
        {
            long minutes = (long)Math.Round(t.Ticks / (double)TimeSpan.TicksPerMinute, MidpointRounding.AwayFromZero);

            return TimeSpan.FromTicks(minutes * TimeSpan.TicksPerMinute);
        }
    }
}
