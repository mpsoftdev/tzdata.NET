using System;
using System.Collections.Generic;

namespace tzdata
{
    /// <summary>Builds a <see cref="TimeZoneInfo"/> with the rule history of a TZDB zone, from 2006 on.</summary>
    /// <remarks>
    /// History starts at 2006, roughly as far back as Windows has dated rules; earlier dates use the offset in effect then.
    /// BaseUtcOffset is the zone's latest standard offset. Earlier standard offsets are stored in the rules'
    /// BaseUtcOffsetDelta when the runtime supports it (see <see cref="CreateZone"/>); otherwise every other offset is
    /// expressed as a DaylightDelta, so UTC offsets are right but IsDaylightSavingTime is only meaningful for the current era.
    /// Rules are dated in standard time (UTC + base offset), which is how .NET selects them. Each offset change becomes
    /// a one-day adjustment rule (exact when the change goes to or from the rule's standard offset, approximated on that
    /// day otherwise), and the stretches between changes become constant rules.
    /// .NET 11 selects rules by calendar year instead, so there (see TzTimeZoneConverter.YearRules.cs) the history is
    /// expressed as one rule per year.
    /// </remarks>
    internal static partial class TzTimeZoneConverter
    {
        private struct Step
        {
            public DateTime Utc;

            /// <summary>The total UTC offset.</summary>
            public TimeSpan Offset;

            /// <summary>The standard part of <see cref="Offset"/>, the rest being daylight saving time.</summary>
            public TimeSpan Standard;
        }

        private sealed class Change
        {
            public DateTime Utc;

            /// <summary>The change in standard time (UTC + base offset), which is what .NET uses to pick a rule.</summary>
            public DateTime Date;
            public TimeSpan From;
            public TimeSpan FromStandard;
            public TimeSpan To;
            public TimeSpan ToStandard;

            /// <summary>How many changes are merged into this one (they are on the same standard-time day).</summary>
            public int Count = 1;

            /// <summary>With two merged changes, the time of the second one and the offset in effect between them.</summary>
            public DateTime SecondUtc;
            public TimeSpan Mid;
            public TimeSpan MidStandard;
        }

        /// <summary>
        /// An adjustment rule. It is kept in this form until the zone is created because the BaseUtcOffsetDelta cannot be
        /// given to the public API of every runtime (see <see cref="CreateZone"/>).
        /// </summary>
        private sealed class Rule
        {
            public DateTime Start;
            public DateTime End;
            public TimeSpan Delta;
            public TimeZoneInfo.TransitionTime DaylightStart;
            public TimeZoneInfo.TransitionTime DaylightEnd;

            /// <summary>The difference between the rule's standard offset and the zone's base offset.</summary>
            public TimeSpan BaseDelta;
        }

        /// <summary>The first year with reliable history. Earlier dates use the offset in effect at the start of this year.</summary>
        private const int FirstSupportedYear = 2006;

        private static readonly TimeSpan MaxOffset = TimeSpan.FromHours(14);
        private static readonly TimeSpan EndOfDay = new TimeSpan(0, 23, 59, 59, 999);

        public static TimeZoneInfo Convert(TzData data, string id, int throughYear)
        {
            string canonical = TzResolver.Canonical(data, id);

            if (!data.Zones.TryGetValue(canonical, out var zone))
                throw new ArgumentException("Unknown time zone: " + id, nameof(id));

            if (canonical == "Etc/UTC")
                return TimeZoneInfo.Utc;

            throughYear = Math.Min(throughYear, 9998);

            var allSteps = LimitHistory(BuildSteps(data, zone, throughYear));
            var last = zone.Lines[zone.Lines.Count - 1];
            var baseOffset = Clamp(RoundToMinutes(last.StandardOffset));

            // A change of the standard offset that leaves the total offset alone (daylight saving time becoming the new
            // standard time) is kept, for IsDaylightSavingTime.
            var steps = LimitToBase(allSteps, baseOffset, true);
            bool openEnded = true;

            if (last.RulesName != null && data.Rules.TryGetValue(last.RulesName, out var lastRules))
                openEnded = !lastRules.Exists(r => r.ToYear == int.MaxValue);

            // Rules that repeat forever end in one open-ended floating rule. Anything else is generated up to throughYear.
            if (UsesExactRules)
            {
                var exact = TryCreateExactWithTail(data, zone, id, steps, baseOffset, throughYear);

                if (exact != null)
                    return exact;
            }

            var withTail = TryCreateWithFloatingTail(data, zone, id, steps, baseOffset, throughYear);

            if (withTail != null)
                return withTail;

            if (UsesExactRules)
            {
                var exact = TryCreateExact(id, steps, baseOffset, throughYear, null, 0);

                if (exact != null)
                    return exact;
            }

            var rules = BuildHistory(steps, baseOffset, throughYear, openEnded);

            return CreateZone(id, baseOffset, rules);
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
                    AddStep(steps, start, line.StandardOffset + line.FixedSave, line.StandardOffset);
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

                    AddStep(steps, start, line.StandardOffset + save, line.StandardOffset);

                    foreach (var tr in inLine)
                        AddStep(steps, tr.Utc, line.StandardOffset + tr.Save, line.StandardOffset);
                }

                if (until.HasValue)
                    lineStart = until;
            }

            return steps;
        }

        /// <summary>
        /// Drops the history before <see cref="FirstSupportedYear"/>: everything earlier gets the offset in effect at that point.
        /// Windows only has dated rules from about 2006 on, so older history is not reliable anyway, and it is also what
        /// makes the date-line zones (Samoa, Tokelau, Kanton) representable for most of their pre-2011 past.
        /// </summary>
        /// <remarks>
        /// When daylight saving time is in effect at the cutoff and began shortly before it, that start is kept and the standard
        /// offset applies before it. When it has been in effect for a long time, it simply extends back.
        /// </remarks>
        private static List<Step> LimitHistory(List<Step> steps)
        {
            var cutoff = new DateTime(FirstSupportedYear, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            int index = 0;

            for (int i = 0; i < steps.Count && steps[i].Utc <= cutoff; i++)
                index = i;

            var current = steps[index];
            var result = new List<Step>(steps.Count - index + 1);
            bool seasonal = current.Offset != current.Standard && current.Utc >= cutoff.AddYears(-1);

            if (seasonal)
                result.Add(new Step { Utc = DateTime.MinValue, Offset = current.Standard, Standard = current.Standard });

            current.Utc = seasonal ? current.Utc : DateTime.MinValue;
            result.Add(current);

            for (int i = index + 1; i < steps.Count; i++)
                result.Add(steps[i]);

            return result;
        }

        /// <summary>
        /// Keeps every offset within what an adjustment rule can hold: a DaylightDelta from the base offset of at most 14 hours.
        /// Eras beyond that (for example Alaska before 1867, or Samoa before 2011) get the nearest offset that fits.
        /// </summary>
        /// <param name="steps">The offset steps.</param>
        /// <param name="baseOffset">The base UTC offset of the zone.</param>
        /// <param name="keepStandardChanges">Whether a step is kept when only its standard offset differs from the previous one.</param>
        /// <returns>The steps with out-of-range offsets limited, and steps that became identical merged.</returns>
        private static List<Step> LimitToBase(List<Step> steps, TimeSpan baseOffset, bool keepStandardChanges)
        {
            var min = baseOffset - MaxOffset;
            var max = baseOffset + MaxOffset;
            var result = new List<Step>(steps.Count);

            foreach (var step in steps)
            {
                var offset = Clamp(step.Offset);
                offset = offset < min ? min : offset > max ? max : offset;

                var standard = LimitStandard(step.Standard, offset, baseOffset);

                if (result.Count > 0 && result[result.Count - 1].Offset == offset &&
                    (!keepStandardChanges || result[result.Count - 1].Standard == standard))
                    continue;

                result.Add(new Step { Utc = step.Utc, Offset = offset, Standard = standard });
            }

            return result;
        }

        /// <summary>
        /// Keeps the standard offset of an era within what a rule can hold: at most 14 hours from the base offset (BaseUtcOffsetDelta)
        /// and at most 14 hours from the era's total offset (DaylightDelta). Runtimes without BaseUtcOffsetDelta express every era
        /// as a delta from the base offset, so there the standard offset is the base offset.
        /// </summary>
        private static TimeSpan LimitStandard(TimeSpan standard, TimeSpan offset, TimeSpan baseOffset)
        {
            if (!SupportsBaseDelta)
                return baseOffset;

            var min = Max(Max(baseOffset, offset), TimeSpan.Zero) - MaxOffset;
            var max = Min(Min(baseOffset, offset), TimeSpan.Zero) + MaxOffset;
#if !NET10_0_OR_GREATER
            // .NET Framework also requires the base offset plus the DaylightDelta (offset - standard) to be within 14 hours.
            min = Max(min, offset + baseOffset - MaxOffset);
            max = Min(max, offset + baseOffset + MaxOffset);
#endif
            standard = Clamp(standard);

            return standard < min ? min : standard > max ? max : standard;
        }

        private static TimeSpan Max(TimeSpan a, TimeSpan b)
        {
            return a > b ? a : b;
        }

        private static TimeSpan Min(TimeSpan a, TimeSpan b)
        {
            return a < b ? a : b;
        }

        /// <summary>
        /// Adds a time zone step for an offset, replacing or ignoring a step when necessary.
        /// </summary>
        /// <remarks>No step is added when the current offset matches the last step. When the last step
        /// has the same UTC timestamp, it is replaced with the specified offset.</remarks>
        /// <param name="steps">The list of time zone steps to update.</param>
        /// <param name="utc">The UTC timestamp associated with the step.</param>
        /// <param name="offset">The UTC offset associated with the step.</param>
        /// <param name="standard">The standard part of the offset.</param>
        private static void AddStep(List<Step> steps, DateTime utc, TimeSpan offset, TimeSpan standard)
        {
            // TimeZoneInfo only holds whole minutes within +-14 hours, which historical LMT offsets are not.
            offset = Clamp(RoundToMinutes(offset));
            standard = Clamp(RoundToMinutes(standard));

            if (steps.Count > 0)
            {
                var last = steps[steps.Count - 1];

                if (last.Offset == offset && last.Standard == standard)
                    return;

                if (last.Utc == utc)
                {
                    steps[steps.Count - 1] = new Step { Utc = utc, Offset = offset, Standard = standard };
                    return;
                }
            }

            steps.Add(new Step { Utc = utc, Offset = offset, Standard = standard });
        }

        /// <summary>
        /// Builds adjustment rules from UTC offset changes.
        /// </summary>
        /// <remarks>Changes occurring on the same date are merged, and offset changes are evaluated using
        /// standard-time dates.</remarks>
        /// <param name="steps">The chronological offset steps used to identify standard-time changes.</param>
        /// <param name="baseOffset">The base UTC offset for the time zone.</param>
        /// <param name="endDate">The last standard-time day to include in the adjustment rules.</param>
        /// <param name="openEnded">Whether the resulting rules extend beyond the specified final day.</param>
        /// <returns>A list of adjustment rules representing the offset changes and constant offset periods.</returns>
        private static List<Rule> BuildRules(List<Step> steps, TimeSpan baseOffset, DateTime endDate, bool openEnded)
        {
            var result = new List<Rule>();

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
                    var merged = changes[changes.Count - 1];

                    if (merged.Count == 1)
                    {
                        merged.SecondUtc = steps[i].Utc;
                        merged.Mid = merged.To;
                        merged.MidStandard = merged.ToStandard;
                    }

                    merged.Count++;
                    merged.To = steps[i].Offset;
                    merged.ToStandard = steps[i].Standard;
                    continue;
                }

                changes.Add(new Change
                {
                    Utc = steps[i].Utc,
                    Date = local.Date,
                    From = steps[i - 1].Offset,
                    FromStandard = steps[i - 1].Standard,
                    To = steps[i].Offset,
                    ToStandard = steps[i].Standard
                });
            }

            var spanStart = DateTime.MinValue.Date;
            var spanOffset = steps[0].Offset;
            var spanStandard = steps[0].Standard;

            foreach (var c in changes)
            {
                var dipDay = new List<Rule>();

                if (TryAddDipDay(dipDay, c, baseOffset))
                {
                    if (c.Date > spanStart)
                        AddConstant(result, spanStart, c.Date.AddDays(-1), spanOffset, spanStandard, baseOffset);

                    result.AddRange(dipDay);

                    spanStart = c.Date.AddDays(1);
                    spanOffset = c.To;
                    spanStandard = c.ToStandard;
                    continue;
                }

                if (c.From == c.To)
                {
                    if (c.FromStandard == c.ToStandard)
                        continue;

                    var flagDay = new List<Rule>();

                    if (c.Count == 1 && TryAddDaylightFlagDay(flagDay, c, baseOffset))
                    {
                        if (c.Date > spanStart)
                            AddConstant(result, spanStart, c.Date.AddDays(-1), spanOffset, spanStandard, baseOffset);

                        result.AddRange(flagDay);

                        spanStart = c.Date.AddDays(1);
                        spanStandard = c.ToStandard;
                        continue;
                    }

                    // Only the standard part changes, so the offset is right either way: the new standard offset (and with it
                    // IsDaylightSavingTime) starts with the standard-time day nearest to the change.
                    var eraStart = c.Utc + baseOffset - c.Date < TimeSpan.FromHours(12) ? c.Date : c.Date.AddDays(1);

                    if (eraStart > spanStart)
                        AddConstant(result, spanStart, eraStart.AddDays(-1), spanOffset, spanStandard, baseOffset);

                    spanStart = eraStart;
                    spanStandard = c.ToStandard;
                    continue;
                }

                if (c.Date > spanStart)
                    AddConstant(result, spanStart, c.Date.AddDays(-1), spanOffset, spanStandard, baseOffset);

                AddChangeDay(result, c, baseOffset);

                spanStart = c.Date.AddDays(1);
                spanOffset = c.To;
                spanStandard = c.ToStandard;
            }

            var finalEnd = openEnded ? DateTime.MaxValue.Date : endDate;

            if (spanStart <= finalEnd)
                AddConstant(result, spanStart, finalEnd, spanOffset, spanStandard, baseOffset);

            return result;
        }

        /// <summary>
        /// Adds a constant adjustment rule when the specified offset differs from the base offset.
        /// </summary>
        /// <param name="rules">The adjustment rules to update.</param>
        /// <param name="start">The start date and time of the adjustment.</param>
        /// <param name="end">The end date and time of the adjustment.</param>
        /// <param name="offset">The total offset applied during the adjustment period.</param>
        /// <param name="standard">The standard part of <paramref name="offset"/>.</param>
        /// <param name="baseOffset">The base offset used to calculate the adjustment.</param>
        private static void AddConstant(List<Rule> rules, DateTime start, DateTime end, TimeSpan offset, TimeSpan standard, TimeSpan baseOffset)
        {
            var baseDelta = standard - baseOffset;
            var delta = offset - standard;

            if (baseDelta == TimeSpan.Zero && delta == TimeSpan.Zero)
                return;

            // A positive delta needs the real end-of-year marker, otherwise the last delta of the year would fall outside the rule.
            // Without a delta (only a base offset delta) the marker must not be used: .NET would take it for daylight time that
            // runs to the end of the year and chain the next rule's start to it. Such a rule ends on Dec 31 at 00:00:00.001
            // instead: with a start at 00:00 and no delta, that is how .NET recognizes a rule without daylight saving time, so
            // IsDaylightSavingTime is false (any other end makes it a daylight window of zero size).
            rules.Add(CreateRule(
                start, end, delta,
                TimeZoneInfo.TransitionTime.CreateFixedDateRule(TimeOfDay(TimeSpan.Zero), 1, 1),
                delta > TimeSpan.Zero
                    ? YearEndMarker()
                    : TimeZoneInfo.TransitionTime.CreateFixedDateRule(TimeOfDay(delta == TimeSpan.Zero ? YearEndMarkerTime : LegacyYearEnd(delta)), 12, 31),
                baseDelta));
        }

        /// <summary>
        /// Creates an adjustment rule whose standard offset differs from the zone's base offset by <paramref name="baseDelta"/>.
        /// </summary>
        private static Rule CreateRule(DateTime start, DateTime end, TimeSpan delta,
            TimeZoneInfo.TransitionTime daylightStart, TimeZoneInfo.TransitionTime daylightEnd, TimeSpan baseDelta = default)
        {
            return new Rule { Start = start, End = end, Delta = delta, DaylightStart = daylightStart, DaylightEnd = daylightEnd, BaseDelta = baseDelta };
        }

        /// <summary>
        /// Adds an adjustment rule that represents the offset change for a single day.
        /// </summary>
        /// <param name="rules">The collection to which the adjustment rule is added.</param>
        /// <param name="c">The offset change to convert into an adjustment rule.</param>
        /// <param name="baseOffset">The standard base offset used to calculate the rule.</param>
        private static void AddChangeDay(List<Rule> rules, Change c, TimeSpan baseOffset)
        {
            if (c.From == c.To)
                return;

            // The rule is relative to a standard offset that is either the old offset (the new one then begins at the change time
            // as daylight time) or the new offset (daylight time then ends at the change time). Either way the offsets are exact,
            // and IsDaylightSavingTime is right where the rule's standard offset is the era's own. So the era standard of the
            // longer part of the day comes first: the old one when the change is late in the standard-time day, the new one
            // when it is early. When neither era's standard offset is the old or the new offset (a change between two daylight
            // offsets), the old or the new offset itself serves as the standard offset for that day, which rules can hold only
            // when the runtime supports BaseUtcOffsetDelta.
            bool late = c.Utc + baseOffset - c.Date >= TimeSpan.FromHours(12);
            var candidates = late
                ? new[] { c.FromStandard, c.ToStandard, c.To, c.From }
                : new[] { c.ToStandard, c.FromStandard, c.From, c.To };

            foreach (var standard in candidates)
            {
                bool eraStandard = standard == c.FromStandard || standard == c.ToStandard;

                if ((standard == c.From || standard == c.To) && (eraStandard || IsUsableStandard(standard, c, baseOffset)) &&
                    TryAddChangeDay(rules, c, standard, baseOffset))
                    return;
            }

            AddApproximateChangeDay(rules, c, c.ToStandard, baseOffset);
        }

        /// <summary>
        /// Adds the rule for a day where daylight saving time becomes standard time, or the reverse, without the clock changing
        /// (like Vancouver on 2026 Nov 1, which stays on UTC-7 but as standard time from then on).
        /// </summary>
        /// <remarks>
        /// The rule's standard offset is the offset itself, so its DaylightDelta is zero and the offset is the same all day.
        /// Its daylight window covers the part of the day that is daylight saving time: .NET reports daylight saving time
        /// inside a window even when its delta is zero, so IsDaylightSavingTime changes at the change time.
        /// </remarks>
        /// <returns>True when the rule was added; false when only one side is not daylight saving time or the rule cannot hold it.</returns>
        private static bool TryAddDaylightFlagDay(List<Rule> rules, Change c, TimeSpan baseOffset)
        {
            bool fromDaylight = c.From != c.FromStandard;
            bool toDaylight = c.To != c.ToStandard;

            if (fromDaylight == toDaylight)
                return false;

            var standard = c.From;

            if (LimitStandard(standard, standard, baseOffset) != standard)
                return false;

            var local = c.Utc + standard;

            if (local.Year != c.Date.Year)
                return false;

            TimeZoneInfo.TransitionTime start, end;

            if (fromDaylight)
            {
                // Daylight saving time from the start of the day to the change.
                if (local == new DateTime(local.Year, 1, 1))
                    return false;

                start = TimeZoneInfo.TransitionTime.CreateFixedDateRule(TimeOfDay(TimeSpan.Zero), 1, 1);
                end = TimeZoneInfo.TransitionTime.CreateFixedDateRule(TimeOfDay(local.TimeOfDay), local.Month, local.Day);
            }
            else
            {
                // Daylight saving time from the change to the end of the day.
                start = TimeZoneInfo.TransitionTime.CreateFixedDateRule(TimeOfDay(local.TimeOfDay), local.Month, local.Day);
                end = TimeZoneInfo.TransitionTime.CreateFixedDateRule(TimeOfDay(EndOfDay), 12, 31);
            }

            rules.Add(CreateRule(c.Date, c.Date, TimeSpan.Zero, start, end, standard - baseOffset));

            return true;
        }

        /// <summary>Whether a rule for the change day can be relative to <paramref name="standard"/>.</summary>
        private static bool IsUsableStandard(TimeSpan standard, Change c, TimeSpan baseOffset)
        {
            return LimitStandard(standard, c.From, baseOffset) == standard && LimitStandard(standard, c.To, baseOffset) == standard;
        }

        /// <summary>
        /// Adds the rule for a day with two changes that leave the offset as it was but go through another offset for a while
        /// (like Indiana on 2006 Apr 2: Eastern standard time, one hour of Central standard time, Central daylight time).
        /// </summary>
        /// <remarks>
        /// The rule is relative to the offset in between, as a daylight window that wraps around: daylight time before the
        /// first change and after the second one. The offsets are exact; IsDaylightSavingTime is true before the first change
        /// even when that was standard time.
        /// </remarks>
        /// <returns>True when the rule was added; false when the day is not like that or cannot be written that way.</returns>
        private static bool TryAddDipDay(List<Rule> rules, Change c, TimeSpan baseOffset)
        {
            if (c.Count != 2 || c.From != c.To || c.Mid != c.MidStandard)
                return false;

            var standard = c.Mid;
            var delta = c.From - standard;

            if (delta <= TimeSpan.Zero || !IsUsableStandard(standard, c, baseOffset))
                return false;

#if !NET10_0_OR_GREATER
            // .NET Framework requires the base offset plus the DaylightDelta to be within 14 hours, whatever the BaseUtcOffsetDelta.
            if (Clamp(baseOffset + delta) != baseOffset + delta)
                return false;
#endif

            // Daylight time ends at the first change (daylight wall time) and starts again at the second (standard time).
            var end = c.Utc + standard + delta;
            var start = c.SecondUtc + standard;

            if (end.Date != start.Date || end.Year != c.Date.Year || end > start)
                return false;

            // Both are the same wall time when the time in between is exactly one delta long, and a rule cannot have the
            // same start and end. The end is then written as a floating date (the nth <weekday> of the month) that falls on
            // the same day, since the rule only applies on that day.
            var endTransition = end == start
                ? TimeZoneInfo.TransitionTime.CreateFloatingDateRule(TimeOfDay(end.TimeOfDay), end.Month, (end.Day - 1) / 7 + 1, end.DayOfWeek)
                : TimeZoneInfo.TransitionTime.CreateFixedDateRule(TimeOfDay(end.TimeOfDay), end.Month, end.Day);

            rules.Add(CreateRule(
                c.Date, c.Date, delta,
                TimeZoneInfo.TransitionTime.CreateFixedDateRule(TimeOfDay(start.TimeOfDay), start.Month, start.Day),
                endTransition,
                standard - baseOffset));

            return true;
        }

        /// <summary>
        /// Adds a rule for a change day that a rule cannot express exactly: a change between two offsets that both differ from
        /// the standard offset (a rule holds only one other offset), or one that ends on another wall clock date.
        /// </summary>
        /// <remarks>
        /// The rule is exact for the longer part of the day. The shorter part gets whichever offset is closer to the real one:
        /// the offset of the longer part (the change then moves to a day boundary), or the standard offset (the change keeps its time).
        /// </remarks>
        private static void AddApproximateChangeDay(List<Rule> rules, Change c, TimeSpan standard, TimeSpan baseOffset)
        {
            // How far into the standard-time day (the one .NET picks the rule by) the change is.
            var before = c.Utc + baseOffset - c.Date;
            bool late = before >= TimeSpan.FromHours(12);

            var real = late ? c.To : c.From;
            var longer = late ? c.From : c.To;

            if (Abs(real - standard) < Abs(real - longer))
            {
                var keepTime = new Change
                {
                    Utc = c.Utc,
                    Date = c.Date,
                    From = late ? c.From : standard,
                    FromStandard = standard,
                    To = late ? standard : c.To,
                    ToStandard = standard
                };

                if (TryAddChangeDay(rules, keepTime, standard, baseOffset))
                    return;
            }

            AddConstant(rules, c.Date, c.Date, longer, late ? c.FromStandard : c.ToStandard, baseOffset);
        }

        private static TimeSpan Abs(TimeSpan t)
        {
            return t < TimeSpan.Zero ? -t : t;
        }

        private static bool TryAddChangeDay(List<Rule> rules, Change c, TimeSpan standard, TimeSpan baseOffset)
        {
            var from = c.From;
            var to = c.To;
            var baseDelta = standard - baseOffset;

            // The rule applies to one day of the base offset's standard time, but its transitions are in the rule's own standard time.
            var local = c.Utc + standard;
            var localDate = local.Date;

            // The rule applies to one standard-time day. Its daylight window runs from "start" (standard time)
            // to "end" (daylight wall time); the end of the year marks the end of the window.
            TimeSpan delta;
            DateTime startDate = localDate, endDate = localDate;
            TimeSpan startTime, endTime;
            bool floatingEnd = false;

            if (from == standard)
            {
                // Daylight begins at the change time and lasts to the end of the day.
                if (localDate.Year != c.Date.Year)
                    return false;

                delta = Clamp(to - standard);
                startTime = local.TimeOfDay;
                SetYearEnd(delta, c.Date.Year, out endDate, out endTime);
            }
            else if (to == standard)
            {
                // Daylight lasts from the start of the day to the change time, expressed in daylight wall time.
                delta = Clamp(from - standard);
                var wall = local + delta;
                var endOfDayWall = wall == localDate.AddDays(1);

                // A change at the next wall clock midnight is written as the end of this day. A later one is written on the
                // next wall clock date (like the Canadian 00:01 changes): .NET converts the end back to standard time, which
                // puts it inside this rule's day. A change on the previous wall clock date, or in the next year, cannot be written.
                if (localDate.Year != c.Date.Year || (!endOfDayWall && (wall.Date < localDate || wall.Year != c.Date.Year)))
                    return false;

                startDate = new DateTime(c.Date.Year, 1, 1);
                startTime = TimeSpan.Zero;
                endTime = endOfDayWall ? EndOfDay : wall.TimeOfDay;

                if (!endOfDayWall)
                    endDate = wall.Date;

                // A start equal to the end is not allowed. Keep the start at Jan 1 00:00, which .NET needs to chain
                // this rule to a constant rule ending the previous year, and write the end as a floating date
                // (first <weekday> of January) that falls on the same day, since the rule only applies on that day.
                floatingEnd = localDate == startDate && endTime == TimeSpan.Zero;
            }
            else
            {
                // A rule holds only one offset besides the standard offset.
                return false;
            }

#if !NET10_0_OR_GREATER
            // .NET Framework requires the base offset plus the DaylightDelta to be within 14 hours, whatever the BaseUtcOffsetDelta.
            if (Clamp(baseOffset + delta) != baseOffset + delta)
                return false;
#endif

            var endTransition = floatingEnd
                ? TimeZoneInfo.TransitionTime.CreateFloatingDateRule(TimeOfDay(endTime), 1, 1, localDate.DayOfWeek)
                : TimeZoneInfo.TransitionTime.CreateFixedDateRule(TimeOfDay(endTime), endDate.Month, endDate.Day);

            rules.Add(CreateRule(
                c.Date, c.Date, delta,
                TimeZoneInfo.TransitionTime.CreateFixedDateRule(TimeOfDay(startTime), startDate.Month, startDate.Day),
                endTransition,
                baseDelta));

            return true;
        }

        // A positive delta needs the end-of-year marker (Jan 1 at 00:00:00.xxx): .NET 10 and earlier convert a wall time end back
        // to standard time, so a Dec 31 end would cut off the last delta of the window.
        private static void SetYearEnd(TimeSpan delta, int year, out DateTime endDate, out TimeSpan endTime)
        {
            if (delta > TimeSpan.Zero)
            {
                endDate = new DateTime(year, 1, 1);
                endTime = YearEndMarkerTime;
            }
            else
            {
                endDate = new DateTime(year, 12, 31);
                endTime = LegacyYearEnd(delta);
            }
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
