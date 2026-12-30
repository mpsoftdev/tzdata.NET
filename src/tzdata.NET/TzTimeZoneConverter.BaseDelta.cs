using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Runtime.Serialization;
using System.Text;

namespace tzdata
{
    // A rule's BaseUtcOffsetDelta keeps the standard offset of each era, which makes changes of the standard offset exact
    // and IsDaylightSavingTime meaningful throughout. .NET 10 and later take it through the public API. The other runtimes
    // (.NET Framework, and .NET Core through the .NET Standard build) have it too, but only read it from a serialized string,
    // so there the zone is created with TimeZoneInfo.FromSerializedString. A runtime that turns out not to apply it is
    // detected once, and then every era is expressed as a delta from the base offset instead.
    internal static partial class TzTimeZoneConverter
    {
#if NET10_0_OR_GREATER
        private static readonly bool SupportsBaseDelta = true;
#else
        private static readonly bool SupportsBaseDelta = ProbeBaseDelta();

        /// <summary>Checks that the runtime reads and applies the BaseUtcOffsetDelta of a serialized rule.</summary>
        private static bool ProbeBaseDelta()
        {
            try
            {
                // Base offset -2:00; in 2010 the standard offset is -1:00, with daylight time from Mar 28 to Oct 31.
                var tz = TimeZoneInfo.FromSerializedString(
                    "Probe;-120;Probe;Probe;Probe;[01:01:2010;12:31:2010;60;[1;00:00:00;3;28;];[1;01:00:00;10;31;];60;];");

                return tz.GetUtcOffset(new DateTime(2010, 2, 1, 12, 0, 0, DateTimeKind.Utc)) == TimeSpan.FromHours(-1)
                    && tz.GetUtcOffset(new DateTime(2010, 7, 1, 12, 0, 0, DateTimeKind.Utc)) == TimeSpan.Zero
                    && !tz.IsDaylightSavingTime(new DateTime(2010, 2, 1, 12, 0, 0, DateTimeKind.Utc));
            }
            catch (SerializationException)
            {
                return false;
            }
        }
#endif

        /// <summary>
        /// Creates the time zone from its rules.
        /// </summary>
        /// <exception cref="ArgumentException">The rules are not valid.</exception>
        /// <exception cref="InvalidTimeZoneException">The rules are not valid.</exception>
        private static TimeZoneInfo CreateZone(string id, TimeSpan baseOffset, List<Rule> rules)
        {
#if NET10_0_OR_GREATER
            var adjustmentRules = rules.ConvertAll(r => TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
                r.Start, r.End, r.Delta, r.DaylightStart, r.DaylightEnd, r.BaseDelta));

            return TimeZoneInfo.CreateCustomTimeZone(id, baseOffset, id, id, id, adjustmentRules.ToArray());
#else
            if (rules.TrueForAll(r => r.BaseDelta == TimeSpan.Zero))
            {
                var adjustmentRules = rules.ConvertAll(r => TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
                    r.Start, r.End, r.Delta, r.DaylightStart, r.DaylightEnd));

                return TimeZoneInfo.CreateCustomTimeZone(id, baseOffset, id, id, id, adjustmentRules.ToArray());
            }

            try
            {
                return TimeZoneInfo.FromSerializedString(SerializeRules(id, baseOffset, rules));
            }
            catch (SerializationException e) when (e.InnerException is ArgumentException || e.InnerException is InvalidTimeZoneException)
            {
                // Report invalid rules as CreateCustomTimeZone would.
                ExceptionDispatchInfo.Capture(e.InnerException).Throw();
                throw;
            }
#endif
        }

        /// <summary>
        /// Writes the rules as a serialized time zone string, with the BaseUtcOffsetDelta of each rule that has one.
        /// </summary>
        private static string SerializeRules(string id, TimeSpan baseOffset, List<Rule> rules)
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
                sb.Append(rule.Delta.TotalMinutes.ToString(culture)).Append(';');
                AppendTransition(sb, rule.DaylightStart);
                sb.Append(';');
                AppendTransition(sb, rule.DaylightEnd);
                sb.Append(';');

                if (rule.BaseDelta != TimeSpan.Zero)
                    sb.Append(rule.BaseDelta.TotalMinutes.ToString(culture)).Append(';');

                sb.Append(']');
            }

            return sb.Append(';').ToString();
        }
    }
}
