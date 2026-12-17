using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace tzdata.Tests
{
    [TestClass]
    public class TzDbTests
    {
        private static DateTimeOffset Utc(int y, int m, int d, int h = 0, int min = 0)
        {
            return new DateTimeOffset(y, m, d, h, min, 0, TimeSpan.Zero);
        }

        private static TzDbOptions Options(string dir, StubHandler handler, TimeSpan? interval = null)
        {
            return new TzDbOptions
            {
                CacheDirectory = dir,
                Files = TestData.SampleFiles,
                HttpClient = handler.CreateClient(),
                CheckInterval = interval ?? TimeSpan.FromDays(1)
            };
        }

        // ---- FromDirectory / data access ----

        [TestMethod]
        public void FromDirectory_LoadsDataAndVersion()
        {
            var db = TestData.LoadSample();

            Assert.AreEqual("2025a", db.Version);
            Assert.AreEqual(7, db.Data.Zones.Count);
            Assert.AreEqual(7, db.CanonicalIds.Count());
        }

        [TestMethod]
        public void FromDirectory_MissingVersionFile_VersionIsNull()
        {
            string dir = TempDir.Create();
            File.WriteAllText(Path.Combine(dir, "northamerica"), TestData.Sample);

            Assert.IsNull(TzDb.FromDirectory(dir, TestData.SampleFiles).Version);
        }

        [TestMethod]
        public void FromDirectory_MissingFile_Throws()
        {
            string dir = TempDir.Create();

            Assert.ThrowsExactly<FileNotFoundException>(() => TzDb.FromDirectory(dir, TestData.SampleFiles));
        }

        [TestMethod]
        public void FromDirectory_BackzoneIgnoredByDefault()
        {
            var db = LoadWithBackzone(includeBackzone: false);

            Assert.IsFalse(db.Data.Zones.ContainsKey("Test/Alias"));
            Assert.AreEqual("America/New_York", db.GetCanonicalId("Test/Alias"));
        }

        [TestMethod]
        public void FromDirectory_BackzoneReplacesLinks_WhenIncluded()
        {
            var db = LoadWithBackzone(includeBackzone: true);

            Assert.IsTrue(db.Data.Zones.ContainsKey("Test/Alias"));
            Assert.AreEqual("Test/Alias", db.GetCanonicalId("Test/Alias"));
            Assert.AreEqual(TimeSpan.FromHours(-4), db.GetRule("Test/Alias", Utc(2024, 1, 1)).StandardOffset);
            CollectionAssert.DoesNotContain(db.GetAliases("America/New_York").ToList(), "Test/Alias");
        }

        private static TzDb LoadWithBackzone(bool includeBackzone)
        {
            string dir = TempDir.Create();
            File.WriteAllText(Path.Combine(dir, "northamerica"), TestData.Sample + "\nLink America/New_York Test/Alias\n");
            File.WriteAllText(Path.Combine(dir, "backzone"), "Zone Test/Alias -4:00 - XXT\n");
            return TzDb.FromDirectory(dir, new[] { "northamerica", "backzone" }, includeBackzone);
        }

        // ---- IsKnown / canonical / aliases ----

        [TestMethod]
        public void IsKnown_ZonesAndLinks()
        {
            var db = TestData.LoadSample();

            Assert.IsTrue(db.IsKnown("America/New_York"));
            Assert.IsTrue(db.IsKnown("US/Eastern"));
            Assert.IsTrue(db.IsKnown("us/eastern"));
            Assert.IsFalse(db.IsKnown("Nowhere/Land"));
        }

        [TestMethod]
        public void GetCanonicalId_ResolvesAliasAndChains()
        {
            var db = TestData.LoadSample();

            Assert.AreEqual("America/New_York", db.GetCanonicalId("US/Eastern"));
            Assert.AreEqual("America/New_York", db.GetCanonicalId("US/Eastern2"));
            Assert.AreEqual("America/New_York", db.GetCanonicalId("us/eastern"));
        }

        [TestMethod]
        public void GetCanonicalId_CanonicalReturnsItself()
        {
            Assert.AreEqual("Etc/UTC", TestData.LoadSample().GetCanonicalId("Etc/UTC"));
        }

        [TestMethod]
        public void GetCanonicalId_Unknown_Throws()
        {
            Assert.ThrowsExactly<ArgumentException>(() => TestData.LoadSample().GetCanonicalId("Nowhere/Land"));
        }

        [TestMethod]
        public void GetAliases_ReturnsSortedAliasesIncludingChained()
        {
            var aliases = TestData.LoadSample().GetAliases("America/New_York");

            CollectionAssert.AreEqual(new[] { "US/Eastern", "US/Eastern2" }, aliases.ToList());
        }

        [TestMethod]
        public void GetAliases_AcceptsAliasAsInput()
        {
            var aliases = TestData.LoadSample().GetAliases("US/Eastern");

            CollectionAssert.AreEqual(new[] { "US/Eastern", "US/Eastern2" }, aliases.ToList());
        }

        [TestMethod]
        public void GetAliases_NoAliases_ReturnsEmpty()
        {
            Assert.AreEqual(0, TestData.LoadSample().GetAliases("Etc/UTC").Count);
        }

        [TestMethod]
        public void GetAliases_Unknown_Throws()
        {
            Assert.ThrowsExactly<ArgumentException>(() => TestData.LoadSample().GetAliases("Nowhere/Land"));
        }

        // ---- GetRule ----

        [TestMethod]
        public void GetRule_Summer_IsDaylightSaving()
        {
            var rule = TestData.LoadSample().GetRule("America/New_York", Utc(2024, 7, 1, 12));

            Assert.AreEqual("America/New_York", rule.ZoneId);
            Assert.AreEqual("America/New_York", rule.CanonicalId);
            Assert.AreEqual(TimeSpan.FromHours(-5), rule.StandardOffset);
            Assert.AreEqual(TimeSpan.FromHours(1), rule.SaveOffset);
            Assert.AreEqual(TimeSpan.FromHours(-4), rule.TotalOffset);
            Assert.IsTrue(rule.IsDaylightSaving);
            Assert.AreEqual("EDT", rule.Abbreviation);
            Assert.AreEqual("E%sT", rule.Format);
            Assert.AreEqual("US", rule.RuleName);
            Assert.AreEqual("D", rule.Letter);
            Assert.AreEqual(Utc(2024, 3, 10, 7), rule.ValidFrom);
            Assert.AreEqual(Utc(2024, 11, 3, 6), rule.ValidUntil);
        }

        [TestMethod]
        public void GetRule_Winter_IsStandardTime()
        {
            var rule = TestData.LoadSample().GetRule("America/New_York", Utc(2024, 1, 15, 12));

            Assert.AreEqual(TimeSpan.Zero, rule.SaveOffset);
            Assert.AreEqual(TimeSpan.FromHours(-5), rule.TotalOffset);
            Assert.IsFalse(rule.IsDaylightSaving);
            Assert.AreEqual("EST", rule.Abbreviation);
            Assert.AreEqual(Utc(2023, 11, 5, 6), rule.ValidFrom);
            Assert.AreEqual(Utc(2024, 3, 10, 7), rule.ValidUntil);
        }

        [TestMethod]
        public void GetRule_TransitionBoundaries()
        {
            var db = TestData.LoadSample();

            Assert.AreEqual("EST", db.GetRule("America/New_York", Utc(2024, 3, 10, 6, 59)).Abbreviation);
            Assert.AreEqual("EDT", db.GetRule("America/New_York", Utc(2024, 3, 10, 7)).Abbreviation);
            Assert.AreEqual("EDT", db.GetRule("America/New_York", Utc(2024, 11, 3, 5, 59)).Abbreviation);
            Assert.AreEqual("EST", db.GetRule("America/New_York", Utc(2024, 11, 3, 6)).Abbreviation);
        }

        [TestMethod]
        public void GetRule_Alias_ResolvesToCanonical()
        {
            var rule = TestData.LoadSample().GetRule("US/Eastern", Utc(2024, 7, 1));

            Assert.AreEqual("US/Eastern", rule.ZoneId);
            Assert.AreEqual("America/New_York", rule.CanonicalId);
            Assert.AreEqual("EDT", rule.Abbreviation);
        }

        [TestMethod]
        public void GetRule_AcceptsOffsetInstants()
        {
            var instant = new DateTimeOffset(2024, 7, 1, 8, 0, 0, TimeSpan.FromHours(-4));

            Assert.AreEqual("EDT", TestData.LoadSample().GetRule("America/New_York", instant).Abbreviation);
        }

        [TestMethod]
        public void GetRule_FixedZone_IsUnbounded()
        {
            var rule = TestData.LoadSample().GetRule("Etc/UTC", Utc(2024, 1, 1));

            Assert.AreEqual("UTC", rule.Abbreviation);
            Assert.AreEqual(TimeSpan.Zero, rule.TotalOffset);
            Assert.IsNull(rule.RuleName);
            Assert.IsNull(rule.ValidFrom);
            Assert.IsNull(rule.ValidUntil);
        }

        [TestMethod]
        public void GetRule_MultipleEras_PickCorrectEra()
        {
            var db = TestData.LoadSample();

            var before = db.GetRule("Test/Eras", Utc(1999, 6, 1));
            Assert.AreEqual("CET", before.Abbreviation);
            Assert.AreEqual(TimeSpan.FromHours(1), before.StandardOffset);
            Assert.IsNull(before.ValidFrom);
            Assert.AreEqual(Utc(1999, 12, 31, 23), before.ValidUntil);

            var after = db.GetRule("Test/Eras", Utc(2001, 6, 1));
            Assert.AreEqual("EET", after.Abbreviation);
            Assert.AreEqual(TimeSpan.FromHours(2), after.StandardOffset);
            Assert.AreEqual(Utc(1999, 12, 31, 23), after.ValidFrom);
            Assert.IsNull(after.ValidUntil);
        }

        [TestMethod]
        public void GetRule_UntilInUtc()
        {
            var rule = TestData.LoadSample().GetRule("Test/UntilU", Utc(1999, 1, 1));

            Assert.AreEqual(Utc(2000, 1, 1, 2), rule.ValidUntil);
        }

        [TestMethod]
        public void GetRule_SlashFormat_UsesStandardPart()
        {
            Assert.AreEqual("GMT", TestData.LoadSample().GetRule("Test/Slash", Utc(2024, 1, 1)).Abbreviation);
        }

        [TestMethod]
        public void GetRule_NumericFormat_UsesOffset()
        {
            Assert.AreEqual("-0330", TestData.LoadSample().GetRule("Test/Offset", Utc(2024, 1, 1)).Abbreviation);
        }

        [TestMethod]
        public void GetRule_FixedSave_IsDaylightSaving()
        {
            var rule = TestData.LoadSample().GetRule("Test/FixedDst", Utc(2024, 1, 1));

            Assert.IsTrue(rule.IsDaylightSaving);
            Assert.AreEqual(TimeSpan.FromHours(2), rule.TotalOffset);
            Assert.AreEqual("XST", rule.Abbreviation);
        }

        [TestMethod]
        public void GetRule_Unknown_Throws()
        {
            Assert.ThrowsExactly<ArgumentException>(() => TestData.LoadSample().GetRule("Nowhere/Land", Utc(2024, 1, 1)));
        }

        [TestMethod]
        public void GetRule_AtTimeInUtc()
        {
            var db = LoadContent(
                "Rule EU 1981 max - Mar lastSun 1:00u 1:00 S\n" +
                "Rule EU 1996 max - Oct lastSun 1:00u 0 -\n" +
                "Zone Test/EU 1:00 EU CE%sT\n");

            var rule = db.GetRule("Test/EU", Utc(2024, 7, 1));

            Assert.AreEqual("CEST", rule.Abbreviation);
            Assert.AreEqual(Utc(2024, 3, 31, 1), rule.ValidFrom);
            Assert.AreEqual(Utc(2024, 10, 27, 1), rule.ValidUntil);
        }

        [TestMethod]
        public void GetRule_AtTimeInStandardTime()
        {
            var db = LoadContent(
                "Rule AN 2008 max - Apr Sun>=1 2:00s 0 S\n" +
                "Rule AN 2008 max - Oct Sun>=1 2:00s 1:00 D\n" +
                "Zone Test/AN 10:00 AN AE%sT\n");

            var rule = db.GetRule("Test/AN", Utc(2024, 7, 1));

            Assert.AreEqual("AEST", rule.Abbreviation);
            Assert.AreEqual(Utc(2024, 4, 6, 16), rule.ValidFrom);
            Assert.AreEqual(Utc(2024, 10, 5, 16), rule.ValidUntil);
        }

        private static TzDb LoadContent(string content)
        {
            string dir = TempDir.Create();
            try
            {
                File.WriteAllText(Path.Combine(dir, "northamerica"), content);
                return TzDb.FromDirectory(dir, TestData.SampleFiles);
            }
            finally
            {
                TempDir.Delete(dir);
            }
        }

        // ---- ToTimeZoneInfo ----

        private static void AssertOffsetsMatch(TzDb db, string id, TimeZoneInfo tz, DateTimeOffset from, DateTimeOffset to, TimeSpan step)
        {
            for (var t = from; t < to; t = t.Add(step))
                Assert.AreEqual(db.GetRule(id, t).TotalOffset, tz.GetUtcOffset(t), id + " at " + t.ToString("u"));
        }

        [TestMethod]
        public void ToTimeZoneInfo_MatchesGetRule_AroundTransitions()
        {
            var db = TestData.LoadSample();
            var tz = db.ToTimeZoneInfo("America/New_York", 2030);

            Assert.AreEqual(TimeSpan.FromHours(-5), tz.BaseUtcOffset);

            var instants = new[]
            {
                Utc(2024, 3, 10, 6, 59), Utc(2024, 3, 10, 7), Utc(2024, 11, 3, 5, 59), Utc(2024, 11, 3, 6),
                Utc(2007, 3, 11, 6, 59), Utc(2007, 3, 11, 7), Utc(2007, 11, 4, 5, 59), Utc(2007, 11, 4, 6),
                Utc(2024, 7, 1), Utc(2024, 1, 15), Utc(1980, 7, 1), Utc(2029, 7, 1)
            };

            foreach (var t in instants)
                Assert.AreEqual(db.GetRule("America/New_York", t).TotalOffset, tz.GetUtcOffset(t), t.ToString("u"));
        }

        [TestMethod]
        public void ToTimeZoneInfo_MatchesGetRule_OverSeveralYears()
        {
            var db = TestData.LoadSample();
            var tz = db.ToTimeZoneInfo("America/New_York", 2030);

            AssertOffsetsMatch(db, "America/New_York", tz, Utc(2005, 1, 1), Utc(2012, 1, 1), TimeSpan.FromHours(6));
        }

        [TestMethod]
        public void ToTimeZoneInfo_SouthernHemisphere_MatchesGetRule()
        {
            var db = LoadContent(
                "Rule AN 2008 max - Apr Sun>=1 2:00s 0 S\n" +
                "Rule AN 2008 max - Oct Sun>=1 2:00s 1:00 D\n" +
                "Zone Test/AN 10:00 AN AE%sT\n");
            var tz = db.ToTimeZoneInfo("Test/AN", 2030);

            AssertOffsetsMatch(db, "Test/AN", tz, Utc(2007, 1, 1), Utc(2012, 1, 1), TimeSpan.FromHours(6));
        }

        [TestMethod]
        public void ToTimeZoneInfo_FineSweepAroundChangeDays_MatchesGetRule()
        {
            var q = TimeSpan.FromMinutes(15);
            var db = TestData.LoadSample();
            var nyTz = db.ToTimeZoneInfo("America/New_York", 2030);
            AssertOffsetsMatch(db, "America/New_York", nyTz, Utc(2024, 3, 9), Utc(2024, 3, 12), q);
            AssertOffsetsMatch(db, "America/New_York", nyTz, Utc(2024, 11, 2), Utc(2024, 11, 5), q);

            var an = LoadContent(
                "Rule AN 2008 max - Apr Sun>=1 2:00s 0 S\n" +
                "Rule AN 2008 max - Oct Sun>=1 2:00s 1:00 D\n" +
                "Zone Test/AN 10:00 AN AE%sT\n");
            var anTz = an.ToTimeZoneInfo("Test/AN", 2030);
            AssertOffsetsMatch(an, "Test/AN", anTz, Utc(2024, 4, 5), Utc(2024, 4, 8), q);
            AssertOffsetsMatch(an, "Test/AN", anTz, Utc(2024, 10, 4), Utc(2024, 10, 7), q);

            var erasTz = db.ToTimeZoneInfo("Test/Eras");
            AssertOffsetsMatch(db, "Test/Eras", erasTz, Utc(1999, 12, 31, 20), Utc(2000, 1, 1, 3), q);
        }

        [TestMethod]
        public void ToTimeZoneInfo_EraOffsetAcrossYearBoundaries_MatchesGetRule()
        {
            var q = TimeSpan.FromMinutes(30);
            var db = LoadContent(
                "Zone Test/Above 3:00 - AAA 2003 Jan 1\n" +
                "\t\t\t1:00 - BBB\n" +
                "Zone Test/Below 1:00 - AAA 2003 Jan 1\n" +
                "\t\t\t3:00 - BBB\n");

            // .NET 10 and earlier leave a gap at each year boundary inside a multi-year rule with a positive delta.
            // Only the per-year rules used on .NET 11 and later are exact there.
            var perYearRules = Environment.Version.Major >= 11;

            foreach (var id in new[] { "Test/Above", "Test/Below" })
            {
                if (id == "Test/Above" && !perYearRules)
                    continue;

                var tz = db.ToTimeZoneInfo(id, 2030);

                AssertOffsetsMatch(db, id, tz, Utc(2000, 12, 31, 12), Utc(2001, 1, 1, 12), q);
                AssertOffsetsMatch(db, id, tz, Utc(2001, 12, 31, 12), Utc(2002, 1, 1, 12), q);
                AssertOffsetsMatch(db, id, tz, Utc(2002, 12, 31, 12), Utc(2003, 1, 1, 12), q);
                AssertOffsetsMatch(db, id, tz, Utc(2003, 12, 31, 12), Utc(2004, 1, 1, 12), q);
            }
        }

        // ---- ToTimeZoneInfo: ongoing rules end in an open-ended floating rule ----

        private static void AssertYearMatches(TzDb db, string id, TimeZoneInfo tz, int year)
        {
            for (int month = 1; month <= 12; month++)
            {
                var from = Utc(year, month, 1);

                AssertOffsetsMatch(db, id, tz, from, from.AddMonths(1), TimeSpan.FromMinutes(30));
            }
        }

        private static TimeZoneInfo.AdjustmentRule LastRule(TimeZoneInfo tz)
        {
            var rules = tz.GetAdjustmentRules();

            return rules[rules.Length - 1];
        }

        [TestMethod]
        public void ToTimeZoneInfo_OngoingRules_EndWithOpenFloatingRule()
        {
            var db = TestData.LoadSample();
            var tz = db.ToTimeZoneInfo("America/New_York", 2030);
            var last = LastRule(tz);

            Assert.AreEqual(new DateTime(2007, 1, 1), last.DateStart);
            Assert.AreEqual(DateTime.MaxValue.Date, last.DateEnd);
            Assert.AreEqual(TimeSpan.FromHours(1), last.DaylightDelta);

            var start = last.DaylightTransitionStart;
            var end = last.DaylightTransitionEnd;

            Assert.IsFalse(start.IsFixedDateRule);
            Assert.AreEqual(3, start.Month);
            Assert.AreEqual(2, start.Week);
            Assert.AreEqual(DayOfWeek.Sunday, start.DayOfWeek);
            Assert.AreEqual(TimeSpan.FromHours(2), start.TimeOfDay.TimeOfDay);

            Assert.IsFalse(end.IsFixedDateRule);
            Assert.AreEqual(11, end.Month);
            Assert.AreEqual(1, end.Week);
            Assert.AreEqual(DayOfWeek.Sunday, end.DayOfWeek);
            Assert.AreEqual(TimeSpan.FromHours(2), end.TimeOfDay.TimeOfDay);

            // Well past throughYear (2030).
            foreach (var year in new[] { 2031, 2100, 2500 })
                AssertYearMatches(db, "America/New_York", tz, year);
        }

        [TestMethod]
        public void ToTimeZoneInfo_OngoingRulesInUtc_AreConvertedToLocalTimes()
        {
            var db = LoadContent(
                "Rule EU 1981 max - Mar lastSun 1:00u 1:00 S\n" +
                "Rule EU 1996 max - Oct lastSun 1:00u 0 -\n" +
                "Zone Test/EU 1:00 EU CE%sT\n");
            var tz = db.ToTimeZoneInfo("Test/EU", 2030);
            var last = LastRule(tz);

            Assert.AreEqual(DateTime.MaxValue.Date, last.DateEnd);

            // 01:00 UTC is 02:00 in standard time and 03:00 in daylight time (UTC+2).
            Assert.AreEqual(5, last.DaylightTransitionStart.Week);
            Assert.AreEqual(TimeSpan.FromHours(2), last.DaylightTransitionStart.TimeOfDay.TimeOfDay);
            Assert.AreEqual(5, last.DaylightTransitionEnd.Week);
            Assert.AreEqual(TimeSpan.FromHours(3), last.DaylightTransitionEnd.TimeOfDay.TimeOfDay);

            AssertYearMatches(db, "Test/EU", tz, 2031);
            AssertYearMatches(db, "Test/EU", tz, 2100);
        }

        [TestMethod]
        public void ToTimeZoneInfo_OngoingRules_SouthernHemisphere_AreOpenEnded()
        {
            var db = LoadContent(
                "Rule AN 2008 max - Apr Sun>=1 2:00s 0 S\n" +
                "Rule AN 2008 max - Oct Sun>=1 2:00s 1:00 D\n" +
                "Zone Test/AN 10:00 AN AE%sT\n");
            var tz = db.ToTimeZoneInfo("Test/AN", 2030);

            Assert.AreEqual(DateTime.MaxValue.Date, LastRule(tz).DateEnd);

            AssertYearMatches(db, "Test/AN", tz, 2031);
            AssertYearMatches(db, "Test/AN", tz, 2100);
        }

        [TestMethod]
        public void ToTimeZoneInfo_OngoingRules_NegativeSave_AreOpenEnded()
        {
            // Ireland: the standard offset is the summer one and winter is a negative save.
            var db = LoadContent(
                "Rule Eire 1981 max - Mar lastSun 1:00u 0 -\n" +
                "Rule Eire 1996 max - Oct lastSun 1:00u -1:00 -\n" +
                "Zone Test/Dub 1:00 Eire IST/GMT\n");
            var tz = db.ToTimeZoneInfo("Test/Dub", 2030);
            var last = LastRule(tz);

            Assert.AreEqual(DateTime.MaxValue.Date, last.DateEnd);
            Assert.AreEqual(TimeSpan.FromHours(-1), last.DaylightDelta);

            AssertYearMatches(db, "Test/Dub", tz, 2031);
            AssertYearMatches(db, "Test/Dub", tz, 2100);
        }

        [TestMethod]
        public void ToTimeZoneInfo_OngoingRulesNotExpressibleAsWeeks_KeepPerYearRules()
        {
            // "Sun>=2" is not the first, second, ... Sunday of the month.
            var db = LoadContent(
                "Rule Odd 2000 max - Mar Sun>=2 2:00 1:00 S\n" +
                "Rule Odd 2000 max - Oct Sun>=1 2:00 0 -\n" +
                "Zone Test/Odd 1:00 Odd CE%sT\n");
            var tz = db.ToTimeZoneInfo("Test/Odd", 2030);

            Assert.IsTrue(LastRule(tz).DateEnd < DateTime.MaxValue.Date);

            AssertYearMatches(db, "Test/Odd", tz, 2024);
            AssertYearMatches(db, "Test/Odd", tz, 2030);
        }

        [TestMethod]
        public void ToTimeZoneInfo_OngoingRulesCrossingMidnight_KeepPerYearRules()
        {
            // 23:00 UTC is the next day in standard time (UTC+3), which a week-of-month rule cannot express.
            var db = LoadContent(
                "Rule Nd 2000 max - Mar Sun>=8 23:00u 1:00 S\n" +
                "Rule Nd 2000 max - Oct Sun>=1 2:00 0 -\n" +
                "Zone Test/Nd 3:00 Nd XX%sT\n");
            var tz = db.ToTimeZoneInfo("Test/Nd", 2030);

            Assert.IsTrue(LastRule(tz).DateEnd < DateTime.MaxValue.Date);

            AssertYearMatches(db, "Test/Nd", tz, 2024);
            AssertYearMatches(db, "Test/Nd", tz, 2030);
        }

        [TestMethod]
        public void ToTimeZoneInfo_ZoneEras_KeepsHistoricalOffsets()
        {
            var db = TestData.LoadSample();
            var tz = db.ToTimeZoneInfo("Test/Eras");

            Assert.AreEqual(TimeSpan.FromHours(2), tz.BaseUtcOffset);
            Assert.AreEqual(TimeSpan.FromHours(1), tz.GetUtcOffset(Utc(1999, 12, 31, 22, 59)));
            Assert.AreEqual(TimeSpan.FromHours(2), tz.GetUtcOffset(Utc(1999, 12, 31, 23)));
            Assert.AreEqual(TimeSpan.FromHours(2), tz.GetUtcOffset(Utc(2024, 6, 1)));
        }

        [TestMethod]
        public void ToTimeZoneInfo_FixedZone_HasNoRules()
        {
            var tz = TestData.LoadSample().ToTimeZoneInfo("Etc/UTC");

            Assert.AreEqual(TimeSpan.Zero, tz.BaseUtcOffset);
            Assert.AreEqual(0, tz.GetAdjustmentRules().Length);
        }

        [TestMethod]
        public void ToTimeZoneInfo_FixedSave_NeverEnds()
        {
            var tz = TestData.LoadSample().ToTimeZoneInfo("Test/FixedDst");

            Assert.AreEqual(TimeSpan.FromHours(2), tz.GetUtcOffset(Utc(2024, 1, 1)));
            Assert.AreEqual(TimeSpan.FromHours(2), tz.GetUtcOffset(Utc(2200, 1, 1)));
        }

        [TestMethod]
        public void ToTimeZoneInfo_Alias_UsesAliasId()
        {
            var tz = TestData.LoadSample().ToTimeZoneInfo("US/Eastern", 2030);

            Assert.AreEqual("US/Eastern", tz.Id);
        }

        [TestMethod]
        public void ToTimeZoneInfo_Unknown_Throws()
        {
            Assert.ThrowsExactly<ArgumentException>(() => TestData.LoadSample().ToTimeZoneInfo("Nowhere/Land"));
        }

        // ---- LoadAsync / versioning ----

        [TestMethod]
        public async Task LoadAsync_EmptyCache_Downloads()
        {
            string dir = TempDir.Create();
            try
            {
                var handler = StubHandler.Repo("2025b", TestData.Sample);

                var db = await TzDb.LoadAsync(Options(dir, handler));

                Assert.AreEqual("2025b", db.Version);
                Assert.AreEqual("2025b", TzDownloader.ReadLocalVersion(dir));
                Assert.IsTrue(File.Exists(Path.Combine(dir, "northamerica")));
                Assert.IsTrue(db.IsKnown("America/New_York"));
            }
            finally
            {
                TempDir.Delete(dir);
            }
        }

        [TestMethod]
        public async Task LoadAsync_FreshCache_DoesNotUseNetwork()
        {
            string dir = TempDir.Create();
            try
            {
                await TzDb.LoadAsync(Options(dir, StubHandler.Repo("2025b", TestData.Sample)));
                var handler = StubHandler.Repo("2025c", TestData.Sample);

                var db = await TzDb.LoadAsync(Options(dir, handler, TimeSpan.FromDays(30)));

                Assert.AreEqual(0, handler.Calls);
                Assert.AreEqual("2025b", db.Version);
            }
            finally
            {
                TempDir.Delete(dir);
            }
        }

        [TestMethod]
        public async Task LoadAsync_ForceDownload_DownloadsAgain()
        {
            string dir = TempDir.Create();
            try
            {
                await TzDb.LoadAsync(Options(dir, StubHandler.Repo("2025b", TestData.Sample)));
                var handler = StubHandler.Repo("2025b", TestData.Sample);

                await TzDb.LoadAsync(Options(dir, handler, TimeSpan.FromDays(30)), forceDownload: true);

                Assert.IsTrue(handler.Urls.Any(u => u.EndsWith("/2025b/northamerica", StringComparison.Ordinal)));
            }
            finally
            {
                TempDir.Delete(dir);
            }
        }

        [TestMethod]
        public async Task LoadAsync_StaleCacheWithNewerVersion_Updates()
        {
            string dir = TempDir.Create();
            try
            {
                await TzDb.LoadAsync(Options(dir, StubHandler.Repo("2025b", TestData.Sample)));
                File.SetLastWriteTimeUtc(Path.Combine(dir, TzDownloader.VersionFileName), DateTime.UtcNow.AddDays(-10));

                var db = await TzDb.LoadAsync(Options(dir, StubHandler.Repo("2025c", TestData.Sample)));

                Assert.AreEqual("2025c", db.Version);
            }
            finally
            {
                TempDir.Delete(dir);
            }
        }

        [TestMethod]
        public async Task LoadAsync_StaleCacheSameVersion_OnlyChecksVersion()
        {
            string dir = TempDir.Create();
            try
            {
                await TzDb.LoadAsync(Options(dir, StubHandler.Repo("2025b", TestData.Sample)));
                string versionFile = Path.Combine(dir, TzDownloader.VersionFileName);
                File.SetLastWriteTimeUtc(versionFile, DateTime.UtcNow.AddDays(-10));
                var handler = StubHandler.Repo("2025b", TestData.Sample);

                var db = await TzDb.LoadAsync(Options(dir, handler));

                Assert.AreEqual(1, handler.Calls);
                Assert.AreEqual("2025b", db.Version);
                Assert.IsTrue(File.GetLastWriteTimeUtc(versionFile) > DateTime.UtcNow.AddDays(-1));
            }
            finally
            {
                TempDir.Delete(dir);
            }
        }

        [TestMethod]
        public async Task LoadAsync_StaleCacheOffline_UsesCachedData()
        {
            string dir = TempDir.Create();
            try
            {
                await TzDb.LoadAsync(Options(dir, StubHandler.Repo("2025b", TestData.Sample)));
                File.SetLastWriteTimeUtc(Path.Combine(dir, TzDownloader.VersionFileName), DateTime.UtcNow.AddDays(-10));

                var db = await TzDb.LoadAsync(Options(dir, StubHandler.Offline()));

                Assert.AreEqual("2025b", db.Version);
                Assert.IsTrue(db.IsKnown("America/New_York"));
            }
            finally
            {
                TempDir.Delete(dir);
            }
        }

        [TestMethod]
        public async Task LoadAsync_EmptyCacheOffline_Throws()
        {
            string dir = TempDir.Create();
            try
            {
                await Assert.ThrowsExactlyAsync<System.Net.Http.HttpRequestException>(
                    () => TzDb.LoadAsync(Options(dir, StubHandler.Offline())));
            }
            finally
            {
                TempDir.Delete(dir);
            }
        }

        [TestMethod]
        public async Task LoadAsync_IncompleteCache_Downloads()
        {
            string dir = TempDir.Create();
            try
            {
                File.WriteAllText(Path.Combine(dir, TzDownloader.VersionFileName), "2024a");
                var handler = StubHandler.Repo("2025b", TestData.Sample);

                var db = await TzDb.LoadAsync(Options(dir, handler));

                Assert.AreEqual("2025b", db.Version);
            }
            finally
            {
                TempDir.Delete(dir);
            }
        }

        [TestMethod]
        public async Task LoadAsync_Cancelled_Throws()
        {
            string dir = TempDir.Create();
            try
            {
                using (var cts = new System.Threading.CancellationTokenSource())
                {
                    cts.Cancel();
                    var handler = new StubHandler(r => StubHandler.Text(""));
                    var options = Options(dir, handler);

                    await Assert.ThrowsAsync<OperationCanceledException>(() => TzDb.LoadAsync(options, false, cts.Token));
                }
            }
            finally
            {
                TempDir.Delete(dir);
            }
        }

        [TestMethod]
        public async Task GetLatestVersionAsync_And_IsUpToDateAsync()
        {
            string dir = TempDir.Create();
            try
            {
                var db = await TzDb.LoadAsync(Options(dir, StubHandler.Repo("2025b", TestData.Sample)));

                // Same client is reused by the loaded instance; it always answers with 2025b.
                Assert.AreEqual("2025b", await db.GetLatestVersionAsync());
                Assert.IsTrue(await db.IsUpToDateAsync());
            }
            finally
            {
                TempDir.Delete(dir);
            }
        }

        [TestMethod]
        public void TzDbOptions_Defaults()
        {
            var o = new TzDbOptions();

            Assert.IsNull(o.CacheDirectory);
            Assert.IsNull(o.Files);
            Assert.IsFalse(o.IncludeBackzone);
            Assert.IsNull(o.HttpClient);
            Assert.AreEqual(TimeSpan.FromDays(1), o.CheckInterval);
        }
    }
}
