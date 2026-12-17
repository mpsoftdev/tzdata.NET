using System;
using System.Collections.Generic;

namespace tzdata
{
    // .NET 11 builds its transition cache one calendar year at a time and only looks at the first adjustment rule of a
    // year (DateStart/DateEnd are read as years, not days), so the one-day rules of BuildRules do not work there.
    // This builder emits one rule per calendar year instead, which a recurring rule can describe when the year has at
    // most one daylight window, or two when the year starts and ends in daylight.
    internal static partial class TzTimeZoneConverter
    {
        private static readonly bool UsesYearRules = Environment.Version.Major >= 11;

        /// <summary>
        /// Builds adjustment rules for each year represented by the specified time zone steps.
        /// </summary>
        /// <param name="steps">The time zone offset steps used to construct the adjustment rules.</param>
        /// <param name="baseOffset">The base UTC offset of the time zone.</param>
        /// <param name="throughYear">The final year for which adjustment rules are generated.</param>
        /// <param name="openEnded">Whether the generated rules remain valid through the maximum supported date.</param>
        /// <returns>A list of adjustment rules covering the requested year range.</returns>
        private static List<TimeZoneInfo.AdjustmentRule> BuildYearRules(List<Step> steps, TimeSpan baseOffset, int throughYear, bool openEnded)
        {
            var result = new List<TimeZoneInfo.AdjustmentRule>();
            var finalEnd = openEnded ? DateTime.MaxValue.Date : new DateTime(throughYear, 12, 31);
            var first = DateTime.MinValue.Date;

            if (steps.Count == 1)
            {
                AddConstantRange(result, first, finalEnd, steps[0].Offset, baseOffset);
                return result;
            }

            // The years before the first change are one constant stretch. A multi-year constant rule is not exact at the
            // year boundaries when its delta is positive, which only affects those early years.
            int firstYear = Math.Max(1, Shift(steps[1].Utc, baseOffset).Year - 1);
            int lastYear = Math.Min(throughYear, 9998);

            if (firstYear > 1)
                AddConstantRange(result, first, new DateTime(Math.Min(firstYear - 1, lastYear), 12, 31), steps[0].Offset, baseOffset);

            for (int year = firstYear; year <= lastYear; year++)
                AddYearRule(result, steps, baseOffset, year);

            if (openEnded && lastYear < 9999)
                AddConstantRange(result, new DateTime(lastYear + 1, 1, 1), finalEnd, steps[steps.Count - 1].Offset, baseOffset);

            return result;
        }

        /// <summary>
        /// Adds the adjustment rules for one calendar year.
        /// </summary>
        /// <param name="rules">The adjustment rules to which the year's rules are added.</param>
        /// <param name="steps">The time zone offset steps covering the year.</param>
        /// <param name="baseOffset">The base UTC offset of the time zone.</param>
        /// <param name="year">The calendar year for the adjustment rules.</param>
        private static void AddYearRule(List<TimeZoneInfo.AdjustmentRule> rules, List<Step> steps, TimeSpan baseOffset, int year)
        {
            var jan1 = new DateTime(year, 1, 1);
            var nextJan1 = jan1.AddYears(1);

            // The year runs from local midnight to local midnight, so its UTC bounds depend on the offset in effect there.
            var begin = Shift(jan1, -OffsetAt(steps, Shift(jan1, -baseOffset)));
            var end = Shift(nextJan1, -OffsetAt(steps, Shift(nextJan1, -baseOffset)));

            var offsets = new List<TimeSpan> { OffsetAt(steps, begin) };
            var times = new List<DateTime>();

            for (int i = UpperBound(steps, begin); i < steps.Count && steps[i].Utc < end; i++)
            {
                var offset = Clamp(steps[i].Offset);

                if (offset == offsets[offsets.Count - 1])
                    continue;

                offsets.Add(offset);
                times.Add(steps[i].Utc);
            }

            if (offsets.Count == 1)
            {
                AddYearConstant(rules, year, offsets[0], baseOffset);
                return;
            }

            if (!TryAddWindows(rules, year, offsets, times, baseOffset))
                AddYearConstant(rules, year, DominantOffset(offsets, times, begin, end), baseOffset);
        }

        /// <summary>
        /// Describes the year as base/daylight alternations with a single daylight delta. Local start times are in
        /// standard time (UTC + base) and local end times in daylight wall time (UTC + base + delta), as in the rules .NET reads.
        /// </summary>
        /// <param name="rules">The adjustment rules to which the year's rules are added.</param>
        /// <param name="year">The calendar year for the adjustment rules.</param>
        /// <param name="offsets">The list of offsets covering the year.</param>
        /// <param name="times">The list of times corresponding to the offsets.</param>
        /// <param name="baseOffset">The base UTC offset of the time zone.</param>
        /// <returns>True if the rules were successfully added; otherwise, false.</returns>
        private static bool TryAddWindows(List<TimeZoneInfo.AdjustmentRule> rules, int year, List<TimeSpan> offsets, List<DateTime> times, TimeSpan baseOffset)
        {
            if (offsets.Count > 3)
                return false;

            TimeSpan? daylight = null;

            foreach (var offset in offsets)
            {
                if (offset == baseOffset)
                    continue;

                if (daylight.HasValue && daylight.Value != offset)
                    return false;

                daylight = offset;
            }

            if (!daylight.HasValue)
                return false;

            var delta = daylight.Value - baseOffset;
            bool startsInDaylight = offsets[0] != baseOffset;

            // Every change must alternate between base and daylight.
            for (int i = 1; i < offsets.Count; i++)
            {
                if ((offsets[i] != baseOffset) == (offsets[i - 1] != baseOffset))
                    return false;
            }

            DateTime start, end;
            bool endsInDaylight = false;
            var jan1 = new DateTime(year, 1, 1);
            var dec31 = new DateTime(year, 12, 31);

            if (offsets.Count == 2 && startsInDaylight)
            {
                start = jan1;
                end = Shift(times[0], baseOffset + delta);
            }
            else if (offsets.Count == 2)
            {
                start = Shift(times[0], baseOffset);
                end = dec31.Add(EndOfDay);
                endsInDaylight = true;
            }
            else if (startsInDaylight)
            {
                end = Shift(times[0], baseOffset + delta);
                start = Shift(times[1], baseOffset);

                if (end.Year != year || start.Year != year || end >= start)
                    return false;
            }
            else
            {
                start = Shift(times[0], baseOffset);
                end = Shift(times[1], baseOffset + delta);

                if (start >= end)
                    return false;
            }

            if (start.Year != year || end.Year != year || (offsets.Count == 2 && start >= end))
                return false;

            rules.Add(TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
                jan1, dec31, delta,
                TimeZoneInfo.TransitionTime.CreateFixedDateRule(TimeOfDay(start.TimeOfDay), start.Month, start.Day),
                endsInDaylight
                    ? YearEndMarker()
                    : TimeZoneInfo.TransitionTime.CreateFixedDateRule(TimeOfDay(end.TimeOfDay), end.Month, end.Day)));

            return true;
        }

        /// <summary>
        /// A year that cannot be described keeps the offset that is in effect the longest.
        /// </summary>
        /// <param name="offsets">The list of offsets covering the year.</param>
        /// <param name="times">The list of times corresponding to the offsets.</param>
        /// <param name="begin">The start of the year.</param>
        /// <param name="end">The end of the year.</param>
        /// <returns>The dominant offset for the year.</returns>
        private static TimeSpan DominantOffset(List<TimeSpan> offsets, List<DateTime> times, DateTime begin, DateTime end)
        {
            var best = offsets[0];
            long bestTicks = -1;

            for (int i = 0; i < offsets.Count; i++)
            {
                var from = i == 0 ? begin : times[i - 1];
                var to = i == offsets.Count - 1 ? end : times[i];
                long ticks = to.Ticks - from.Ticks;

                if (ticks > bestTicks)
                {
                    best = offsets[i];
                    bestTicks = ticks;
                }
            }

            return best;
        }

        /// <summary>
        /// Adds a constant adjustment rule spanning the entire specified year.
        /// </summary>
        /// <param name="rules">The adjustment rules to which the constant range is added.</param>
        /// <param name="year">The year for the constant adjustment range.</param>
        /// <param name="offset">The adjustment offset applied throughout the year.</param>
        /// <param name="baseOffset">The base UTC offset used to calculate the adjustment.</param>
        private static void AddYearConstant(List<TimeZoneInfo.AdjustmentRule> rules, int year, TimeSpan offset, TimeSpan baseOffset)
        {
            AddConstantRange(rules, new DateTime(year, 1, 1), new DateTime(year, 12, 31), offset, baseOffset);
        }

        /// <summary>
        /// Adds a constant adjustment rule for a valid date range.
        /// </summary>
        /// <param name="rules">The adjustment rules to which the rule is added.</param>
        /// <param name="start">The start date of the adjustment period.</param>
        /// <param name="end">The end date of the adjustment period.</param>
        /// <param name="offset">The offset to apply during the adjustment period.</param>
        /// <param name="baseOffset">The base offset used to calculate the adjustment.</param>
        private static void AddConstantRange(List<TimeZoneInfo.AdjustmentRule> rules, DateTime start, DateTime end, TimeSpan offset, TimeSpan baseOffset)
        {
            if (start > end)
                return;

            var delta = Clamp(offset) - baseOffset;

            if (delta == TimeSpan.Zero)
                return;

            rules.Add(TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
                start, end, delta,
                TimeZoneInfo.TransitionTime.CreateFixedDateRule(TimeOfDay(TimeSpan.Zero), 1, 1),
                YearEndMarker()));
        }

        /// <summary>
        /// Gets the UTC offset applicable at the specified UTC time.
        /// </summary>
        /// <param name="steps">The ordered UTC transition steps.</param>
        /// <param name="utc">The UTC time at which to determine the offset.</param>
        /// <returns>The clamped UTC offset for the applicable transition step.</returns>
        private static TimeSpan OffsetAt(List<Step> steps, DateTime utc)
        {
            int lo = 0, hi = steps.Count - 1;

            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;

                if (steps[mid].Utc <= utc)
                    lo = mid;
                else
                    hi = mid - 1;
            }

            return Clamp(steps[lo].Offset);
        }
        
        /// <summary>
        /// Finds the index of the first step with a UTC time greater than the specified time.
        /// </summary>
        /// <param name="steps">The list of steps to search.</param>
        /// <param name="utc">The UTC time to compare.</param>
        /// <returns>The index of the first step with a UTC time greater than the specified time.</returns>
        private static int UpperBound(List<Step> steps, DateTime utc)
        {
            int lo = 0, hi = steps.Count;

            while (lo < hi)
            {
                int mid = (lo + hi) / 2;

                if (steps[mid].Utc <= utc)
                    lo = mid + 1;
                else
                    hi = mid;
            }

            return lo;
        }

        /// <summary>
        /// Shifts a date and time by the specified time interval.
        /// </summary>
        /// <remarks>When the shifted result exceeds the supported <see cref="DateTime"/> range, it is
        /// clamped to the nearest valid value.</remarks>
        /// <param name="t">The date and time to shift.</param>
        /// <param name="by">The interval to add to the date and time.</param>
        /// <returns>A date and time clamped to the range from <see cref="DateTime.MinValue"/> through <see
        /// cref="DateTime.MaxValue"/>.</returns>
        private static DateTime Shift(DateTime t, TimeSpan by)
        {
            long ticks = t.Ticks + by.Ticks;

            return new DateTime(Math.Max(0, Math.Min(DateTime.MaxValue.Ticks, ticks)));
        }
    }
}
