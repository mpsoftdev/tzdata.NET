using System;
using System.Collections.Generic;

namespace tzdata
{
    /// <summary>A moment where a rule of a rule set takes effect.</summary>
    internal struct TzRuleTransition
    {
        public DateTime Utc;
        public TimeSpan Save;
        public string Letter;
    }

    internal static class TzTransitions
    {
        /// <summary>
        /// Enumerates, in chronological order, the transitions of a rule set applied to a standard offset,
        /// up to and including <paramref name="lastYear"/>. The save before the first transition is zero.
        /// </summary>
        public static IEnumerable<TzRuleTransition> FromRules(IReadOnlyList<TzRule> rules, TimeSpan standardOffset, int lastYear)
        {
            var occurrences = new List<KeyValuePair<DateTime, TzRule>>();

            foreach (var r in rules)
            {
                int to = Math.Min(r.ToYear, lastYear);

                for (int y = Math.Max(r.FromYear, 1); y <= to; y++)
                    occurrences.Add(new KeyValuePair<DateTime, TzRule>(r.Day.Resolve(y, r.Month).Add(r.AtTime), r));
            }

            occurrences.Sort((a, b) => a.Key.CompareTo(b.Key));

            var save = TimeSpan.Zero;

            foreach (var o in occurrences)
            {
                var r = o.Value;

                // A wall clock time depends on the save in effect just before the transition.
                DateTime utc = r.AtType == TzRule.AT_TYPE_UTC ? o.Key
                    : r.AtType == TzRule.AT_TYPE_STANDARD_TIME ? o.Key - standardOffset
                    : o.Key - standardOffset - save;

                save = r.Save;

                yield return new TzRuleTransition { Utc = utc, Save = r.Save, Letter = r.Letter };
            }
        }
    }
}
