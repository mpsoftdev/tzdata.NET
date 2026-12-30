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
        private static List<Rule> BuildYearRules(List<Step> steps, TimeSpan baseOffset, int throughYear, bool openEnded)
        {
            var result = new List<Rule>();
            var finalEnd = openEnded ? DateTime.MaxValue.Date : new DateTime(throughYear, 12, 31);
            var first = DateTime.MinValue.Date;

            if (steps.Count == 1)
            {
                AddConstantRange(result, first, finalEnd, steps[0].Offset, steps[0].Standard, baseOffset);
                return result;
            }

            // The years before the first change are one constant stretch. A multi-year constant rule is not exact at the
            // year boundaries when its delta is positive, which only affects those early years.
            int firstYear = Math.Max(1, Shift(steps[1].Utc, baseOffset).Year - 1);
            int lastYear = Math.Min(throughYear, 9998);

            if (firstYear > 1)
                AddConstantRange(result, first, new DateTime(Math.Min(firstYear - 1, lastYear), 12, 31), steps[0].Offset, steps[0].Standard, baseOffset);

            for (int year = firstYear; year <= lastYear; year++)
                AddYearRule(result, steps, baseOffset, year);

            if (openEnded && lastYear < 9999)
                AddConstantRange(result, new DateTime(lastYear + 1, 1, 1), finalEnd, steps[steps.Count - 1].Offset, steps[steps.Count - 1].Standard, baseOffset);

            return result;
        }

        /// <summary>
        /// Adds the adjustment rules for one calendar year.
        /// </summary>
        /// <param name="rules">The adjustment rules to which the year's rules are added.</param>
        /// <param name="steps">The time zone offset steps covering the year.</param>
        /// <param name="baseOffset">The base UTC offset of the time zone.</param>
        /// <param name="year">The calendar year for the adjustment rules.</param>
        private static void AddYearRule(List<Rule> rules, List<Step> steps, TimeSpan baseOffset, int year)
        {
            var jan1 = new DateTime(year, 1, 1);
            var nextJan1 = jan1.AddYears(1);

            // .NET 11 looks up the transitions of a UTC instant by its UTC calendar year, so a change belongs to the year of its UTC time.
            var begin = jan1;
            var end = nextJan1;

            var first = IndexAt(steps, begin);
            var offsets = new List<TimeSpan> { steps[first].Offset };
            var standards = new List<TimeSpan> { steps[first].Standard };
            var times = new List<DateTime>();

            for (int i = first + 1; i < steps.Count && steps[i].Utc < end; i++)
            {
                var offset = Clamp(steps[i].Offset);

                if (offset == offsets[offsets.Count - 1])
                    continue;

                offsets.Add(offset);
                standards.Add(steps[i].Standard);
                times.Add(steps[i].Utc);
            }

            if (offsets.Count == 1)
            {
                AddYearConstant(rules, year, offsets[0], standards[0], baseOffset);
                return;
            }

            // The standard offset is only a rule property when it is the same throughout the year; otherwise (or when that
            // does not work out) the year is described relative to the zone's base offset.
            bool uniform = standards.TrueForAll(s => s == standards[0]);

            if (uniform && TryAddWindows(rules, year, offsets, standards[0], times, baseOffset))
                return;

            if ((!uniform || standards[0] != baseOffset) && TryAddWindows(rules, year, offsets, baseOffset, times, baseOffset))
                return;

            int dominant = DominantIndex(offsets, times, begin, end);
            AddYearConstant(rules, year, offsets[dominant], standards[dominant], baseOffset);
        }

        /// <summary>
        /// Describes the year as standard/daylight alternations with a single daylight delta. Local start times are in
        /// standard time (UTC + standard) and local end times in daylight wall time (UTC + standard + delta), as in the rules .NET reads.
        /// </summary>
        /// <param name="rules">The adjustment rules to which the year's rules are added.</param>
        /// <param name="year">The calendar year for the adjustment rules.</param>
        /// <param name="offsets">The list of offsets covering the year.</param>
        /// <param name="standard">The standard offset the year is described relative to.</param>
        /// <param name="times">The list of times corresponding to the offsets.</param>
        /// <param name="baseOffset">The base UTC offset of the time zone.</param>
        /// <returns>True if the rules were successfully added; otherwise, false.</returns>
        private static bool TryAddWindows(List<Rule> rules, int year, List<TimeSpan> offsets, TimeSpan standard, List<DateTime> times, TimeSpan baseOffset)
        {
            if (offsets.Count > 3)
                return false;

            TimeSpan? daylight = null;

            foreach (var offset in offsets)
            {
                if (offset == standard)
                    continue;

                if (daylight.HasValue && daylight.Value != offset)
                    return false;

                daylight = offset;
            }

            if (!daylight.HasValue)
                return false;

            var delta = daylight.Value - standard;
            bool startsInDaylight = offsets[0] != standard;

            // Every change must alternate between standard and daylight.
            for (int i = 1; i < offsets.Count; i++)
            {
                if ((offsets[i] != standard) == (offsets[i - 1] != standard))
                    return false;
            }

            DateTime start, end;
            bool endsInDaylight = false;
            var jan1 = new DateTime(year, 1, 1);
            var dec31 = new DateTime(year, 12, 31);

            if (offsets.Count == 2 && startsInDaylight)
            {
                start = jan1;
                end = Shift(times[0], standard + delta);

                // Daylight ends at the next local midnight: the end of this year's last day is the closest end that stays in the year.
                if (end == dec31.AddDays(1))
                    end = dec31.Add(EndOfDay);
            }
            else if (offsets.Count == 2)
            {
                start = Shift(times[0], standard);
                end = dec31.Add(EndOfDay);
                endsInDaylight = true;
            }
            else if (startsInDaylight)
            {
                end = Shift(times[0], standard + delta);
                start = Shift(times[1], standard);

                if (end.Year != year || start.Year != year || end >= start)
                    return false;
            }
            else
            {
                start = Shift(times[0], standard);
                end = Shift(times[1], standard + delta);

                if (start >= end)
                    return false;
            }

            if (start.Year != year || end.Year != year || (offsets.Count == 2 && start >= end))
                return false;

            rules.Add(CreateRule(
                jan1, dec31, delta,
                TimeZoneInfo.TransitionTime.CreateFixedDateRule(TimeOfDay(start.TimeOfDay), start.Month, start.Day),
                endsInDaylight
                    ? YearEndMarker()
                    : TimeZoneInfo.TransitionTime.CreateFixedDateRule(TimeOfDay(end.TimeOfDay), end.Month, end.Day),
                standard - baseOffset));

            return true;
        }

        /// <summary>
        /// A year that cannot be described keeps the offset that is in effect the longest.
        /// </summary>
        /// <param name="offsets">The list of offsets covering the year.</param>
        /// <param name="times">The list of times corresponding to the offsets.</param>
        /// <param name="begin">The start of the year.</param>
        /// <param name="end">The end of the year.</param>
        /// <returns>The index of the dominant offset for the year.</returns>
        private static int DominantIndex(List<TimeSpan> offsets, List<DateTime> times, DateTime begin, DateTime end)
        {
            int best = 0;
            long bestTicks = -1;

            for (int i = 0; i < offsets.Count; i++)
            {
                var from = i == 0 ? begin : times[i - 1];
                var to = i == offsets.Count - 1 ? end : times[i];
                long ticks = to.Ticks - from.Ticks;

                if (ticks > bestTicks)
                {
                    best = i;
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
        /// <param name="offset">The total offset applied throughout the year.</param>
        /// <param name="standard">The standard part of <paramref name="offset"/>.</param>
        /// <param name="baseOffset">The base UTC offset used to calculate the adjustment.</param>
        private static void AddYearConstant(List<Rule> rules, int year, TimeSpan offset, TimeSpan standard, TimeSpan baseOffset)
        {
            AddConstantRange(rules, new DateTime(year, 1, 1), new DateTime(year, 12, 31), offset, standard, baseOffset);
        }

        /// <summary>
        /// Adds a constant adjustment rule for a valid date range.
        /// </summary>
        /// <param name="rules">The adjustment rules to which the rule is added.</param>
        /// <param name="start">The start date of the adjustment period.</param>
        /// <param name="end">The end date of the adjustment period.</param>
        /// <param name="offset">The total offset to apply during the adjustment period.</param>
        /// <param name="standard">The standard part of <paramref name="offset"/>.</param>
        /// <param name="baseOffset">The base offset used to calculate the adjustment.</param>
        private static void AddConstantRange(List<Rule> rules, DateTime start, DateTime end, TimeSpan offset, TimeSpan standard, TimeSpan baseOffset)
        {
            if (start > end)
                return;

            var baseDelta = standard - baseOffset;
            var delta = offset - standard;

            if (baseDelta == TimeSpan.Zero && delta == TimeSpan.Zero)
                return;

            rules.Add(CreateRule(
                start, end, delta,
                TimeZoneInfo.TransitionTime.CreateFixedDateRule(TimeOfDay(TimeSpan.Zero), 1, 1),
                YearEndMarker(),
                baseDelta));
        }

        /// <summary>
        /// Gets the UTC offset applicable at the specified UTC time.
        /// </summary>
        /// <param name="steps">The ordered UTC transition steps.</param>
        /// <param name="utc">The UTC time at which to determine the offset.</param>
        /// <returns>The clamped UTC offset for the applicable transition step.</returns>
        private static TimeSpan OffsetAt(List<Step> steps, DateTime utc)
        {
            return Clamp(steps[IndexAt(steps, utc)].Offset);
        }

        /// <summary>
        /// Gets the index of the step that is in effect at the specified UTC time.
        /// </summary>
        private static int IndexAt(List<Step> steps, DateTime utc)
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
