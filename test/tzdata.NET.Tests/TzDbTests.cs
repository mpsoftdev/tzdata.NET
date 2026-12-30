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

            var eras = LoadContent(
                "Zone Test/Eras2 1:00 - CET 2010 Jan 1\n" +
                "\t\t\t2:00 - EET\n");
            var erasTz = eras.ToTimeZoneInfo("Test/Eras2");
            AssertOffsetsMatch(eras, "Test/Eras2", erasTz, Utc(2009, 12, 31, 20), Utc(2010, 1, 1, 3), q);
        }

        [TestMethod]
        public void ToTimeZoneInfo_EraOffsetAcrossYearBoundaries_MatchesGetRule()
        {
            var q = TimeSpan.FromMinutes(30);
            var db = LoadContent(
                "Zone Test/Above 3:00 - AAA 2010 Jan 1\n" +
                "\t\t\t1:00 - BBB\n" +
                "Zone Test/Below 1:00 - AAA 2010 Jan 1\n" +
                "\t\t\t3:00 - BBB\n");

            foreach (var id in new[] { "Test/Above", "Test/Below" })
            {
                var tz = db.ToTimeZoneInfo(id, 2030);

                AssertOffsetsMatch(db, id, tz, Utc(2007, 12, 31, 12), Utc(2008, 1, 1, 12), q);
                AssertOffsetsMatch(db, id, tz, Utc(2008, 12, 31, 12), Utc(2009, 1, 1, 12), q);
                AssertOffsetsMatch(db, id, tz, Utc(2009, 12, 31, 12), Utc(2010, 1, 1, 12), q);
                AssertOffsetsMatch(db, id, tz, Utc(2010, 12, 31, 12), Utc(2011, 1, 1, 12), q);
            }
        }

        [TestMethod]
        public void ToTimeZoneInfo_BaseToHigherOffsetOnDec31_MatchesGetRule()
        {
            var q = TimeSpan.FromMinutes(30);
            var db = LoadContent(
                "Zone Test/LateDec 1:00 - AAA 2011 Dec 31 22:00\n" +
                "\t\t\t3:00 - BBB 2013 Jan 1\n" +
                "\t\t\t1:00 - CCC\n");

            var tz = db.ToTimeZoneInfo("Test/LateDec", 2030);

            AssertOffsetsMatch(db, "Test/LateDec", tz, Utc(2011, 12, 30), Utc(2012, 1, 2), q);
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

        private static bool UsesExactRules => Environment.Version.Major >= 11;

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

            // Where exact UTC-dated rules are used, the open rule starts at the first transition of 2007 instead.
            if (!UsesExactRules)
                Assert.AreEqual(new DateTime(2007, 1, 1), last.DateStart);
            else
                Assert.AreEqual(new DateTime(2007, 3, 11), last.DateStart.Date);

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

            Assert.IsTrue(UsesExactRules || LastRule(tz).DateEnd < DateTime.MaxValue.Date);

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

            Assert.IsTrue(UsesExactRules || LastRule(tz).DateEnd < DateTime.MaxValue.Date);

            AssertYearMatches(db, "Test/Nd", tz, 2024);
            AssertYearMatches(db, "Test/Nd", tz, 2030);
        }

        private static void AssertDaylightMatches(TzDb db, string id, TimeZoneInfo tz, DateTimeOffset from, DateTimeOffset to, TimeSpan step)
        {
            for (var t = from; t < to; t = t.Add(step))
            {
                var rule = db.GetRule(id, t);

                Assert.AreEqual(rule.TotalOffset, tz.GetUtcOffset(t), id + " at " + t.ToString("u"));
                Assert.AreEqual(rule.IsDaylightSaving, tz.IsDaylightSavingTime(t), id + " daylight at " + t.ToString("u"));
            }
        }

        [TestMethod]
        public void ToTimeZoneInfo_SouthernZoneEastOfUtc_MatchesGetRuleIncludingDaylightFlag()
        {
            // Like Australia/Sydney. On .NET 11 the exact UTC-dated rules cannot hand over to this tail (a runtime bug, see
            // TryCreateExactWithTail), so the zone uses the per-year rules; either way it must be exact.
            var db = LoadContent(
                "Rule AN 2001 2007 - Oct lastSun 2:00s 1:00 D\n" +
                "Rule AN 2001 2005 - Mar lastSun 2:00s 0 S\n" +
                "Rule AN 2006 only - Apr Sun>=1 2:00s 0 S\n" +
                "Rule AN 2007 only - Mar lastSun 2:00s 0 S\n" +
                "Rule AN 2008 max - Apr Sun>=1 2:00s 0 S\n" +
                "Rule AN 2008 max - Oct Sun>=1 2:00s 1:00 D\n" +
                "Zone Test/Syd 10:00 AN AE%sT\n");
            var tz = db.ToTimeZoneInfo("Test/Syd", 2030);
            var q = TimeSpan.FromMinutes(30);

            Assert.AreEqual(DateTime.MaxValue.Date, LastRule(tz).DateEnd);

            AssertDaylightMatches(db, "Test/Syd", tz, Utc(2006, 1, 1), Utc(2010, 1, 1), q);

            // New Year, where the runtime goes wrong in the year the exact rules would hand over to the tail.
            foreach (int year in new[] { 2011, 2031, 2045 })
                AssertDaylightMatches(db, "Test/Syd", tz, Utc(year - 1, 12, 31, 10), Utc(year, 1, 1, 2), q);

            AssertYearMatches(db, "Test/Syd", tz, 2045);
        }

        [TestMethod]
        public void ToTimeZoneInfo_ChangeBetweenTwoNonBaseOffsets_IsExactOutsideTheChangeHour()
        {
            // Like America/Scoresbysund before 2024: -1:00/+0:00 with a base offset of -2:00, changing at 01:00 UTC, which is
            // late in the standard-time day. Without BaseUtcOffsetDelta (.NET Framework) a day's rule holds only one offset
            // besides the base offset, so the hour after each change may be wrong, but not the rest of the day.
            var db = LoadContent(
                "Rule EU 1981 max - Mar lastSun 1:00u 1:00 S\n" +
                "Rule EU 1996 max - Oct lastSun 1:00u 0 -\n" +
                "Zone Test/Sco -1:00 EU -01/+00 2024 Mar 31\n" +
                "\t\t\t-2:00 EU -02/-01\n");
            var tz = db.ToTimeZoneInfo("Test/Sco", 2030);

            for (int year = 2010; year <= 2023; year++)
            {
                foreach (int month in new[] { 3, 10 })
                {
                    var change = db.GetRule("Test/Sco", Utc(year, month, 15)).ValidUntil.Value;

                    foreach (int hours in new[] { -22, -12, -2, 2, 12 })
                    {
                        var t = change.AddHours(hours);

                        Assert.AreEqual(db.GetRule("Test/Sco", t).TotalOffset, tz.GetUtcOffset(t), "Test/Sco at " + t.ToString("u"));
                    }
                }
            }

            // Runtimes with BaseUtcOffsetDelta are exact.
            if (Environment.Version.Major >= 5)
                AssertYearMatches(db, "Test/Sco", tz, 2015);
        }

        [TestMethod]
        public void ToTimeZoneInfo_DateLineSwitchWithDaylightTime_ConvertsAndMatchesAfterwards()
        {
            // Like Pacific/Apia: -11:00 with daylight time until it skipped 2011 Dec 30, then +13:00 with daylight time.
            // Before the switch the offsets are beyond what a rule can hold (14 hours from the base offset), but the
            // conversion must not fail (.NET Framework limits the base offset plus the DaylightDelta to 14 hours) and must
            // be exact afterwards.
            var db = LoadContent(
                "Rule WS 2010 only - Sep lastSun 0:00 1 -\n" +
                "Rule WS 2011 only - Apr Sat>=1 4:00 0 -\n" +
                "Rule WS 2011 only - Sep lastSat 3:00 1 -\n" +
                "Rule WS 2012 2021 - Apr Sun>=1 4:00 0 -\n" +
                "Rule WS 2012 2020 - Sep lastSun 3:00 1 -\n" +
                "Zone Test/Apia -11:00 WS -11/-10 2011 Dec 29 24:00\n" +
                "\t\t\t13:00 WS +13/+14\n");
            var tz = db.ToTimeZoneInfo("Test/Apia", 2030);

            Assert.AreEqual(TimeSpan.FromHours(13), tz.BaseUtcOffset);

            foreach (int year in new[] { 2012, 2015, 2021, 2022 })
                AssertYearMatches(db, "Test/Apia", tz, year);
        }

        [TestMethod]
        public void ToTimeZoneInfo_TwoChangesOnOneDay_KeepsTheOffsetInBetween()
        {
            // Like the Indiana zones on 2006 Apr 2: Eastern standard time until 02:00 EST, then one hour of Central standard
            // time, then Central daylight time, so the day ends at the offset it started with.
            var db = LoadContent(
                "Rule US 1987 2006 - Apr Sun>=1 2:00 1:00 D\n" +
                "Rule US 1987 2006 - Oct lastSun 2:00 0 S\n" +
                "Rule US 2007 max - Mar Sun>=8 2:00 1:00 D\n" +
                "Rule US 2007 max - Nov Sun>=1 2:00 0 S\n" +
                "Zone Test/Knox -5:00 - EST 2006 Apr 2 2:00\n" +
                "\t\t\t-6:00 US C%sT\n");
            var tz = db.ToTimeZoneInfo("Test/Knox", 2030);

            AssertOffsetsMatch(db, "Test/Knox", tz, Utc(2006, 4, 1, 12), Utc(2006, 4, 3), TimeSpan.FromMinutes(15));
            AssertYearMatches(db, "Test/Knox", tz, 2006);
        }

        [TestMethod]
        public void ToTimeZoneInfo_ChangeBetweenTwoDaylightOffsets_MatchesGetRule()
        {
            // Like America/Argentina/San_Luis on 2008 Jan 21: from -02 (-03 with daylight time) to -03 (-04 with daylight
            // time), neither of which is a standard offset.
            var db = LoadContent(
                "Zone Test/SL -3:00 - -03 2007 Dec 30 0:00\n" +
                "\t\t\t-3:00 1:00 -02 2008 Jan 21\n" +
                "\t\t\t-4:00 1:00 -03 2008 Mar 9\n" +
                "\t\t\t-4:00 - -04\n");
            var tz = db.ToTimeZoneInfo("Test/SL", 2030);

            AssertOffsetsMatch(db, "Test/SL", tz, Utc(2008, 1, 19), Utc(2008, 1, 23), TimeSpan.FromMinutes(15));
            AssertYearMatches(db, "Test/SL", tz, 2008);

            // Daylight time on both sides. One rule per day holds one standard offset, so the hour after the change (late in
            // the standard-time day) may be flagged as standard time, but not the rest of the day.
            foreach (int hours in new[] { -22, -12, -2, 2, 12 })
            {
                var t = Utc(2008, 1, 21, 2).AddHours(hours);

                Assert.IsTrue(tz.IsDaylightSavingTime(t), "Test/SL daylight at " + t.ToString("u"));
            }
        }

        [TestMethod]
        public void ToTimeZoneInfo_DaylightTimeBecomingStandardTime_FlagChangesAtTheChange()
        {
            // Like America/Vancouver: Pacific daylight time becomes permanent standard time (UTC-7) on 2026 Nov 1 at 02:00,
            // without the clock changing.
            var db = LoadContent(
                "Rule Can 2007 max - Mar Sun>=8 2:00 1:00 D\n" +
                "Rule Can 2007 max - Nov Sun>=1 2:00 0 S\n" +
                "Zone Test/Van -8:00 Can P%sT 2026 Nov 1 2:00\n" +
                "\t\t\t-7:00 - MST\n");
            var tz = db.ToTimeZoneInfo("Test/Van", 2030);

            for (var t = Utc(2026, 10, 31, 12); t < Utc(2026, 11, 2, 12); t = t.AddMinutes(15))
            {
                var rule = db.GetRule("Test/Van", t);

                Assert.AreEqual(rule.TotalOffset, tz.GetUtcOffset(t), "Test/Van at " + t.ToString("u"));
                Assert.AreEqual(rule.IsDaylightSaving, tz.IsDaylightSavingTime(t), "Test/Van daylight at " + t.ToString("u"));
            }
        }

        [TestMethod]
        public void ToTimeZoneInfo_DaylightEndingAfterWallMidnight_MatchesGetRule()
        {
            // Like America/Goose_Bay until 2011: daylight time ends at 00:01 wall time, which is 23:01 standard time the
            // day before, so the end of daylight time is on the next wall clock date.
            var db = LoadContent(
                "Rule StJ 2007 2010 - Mar Sun>=8 0:01 1:00 D\n" +
                "Rule StJ 2007 2010 - Nov Sun>=1 0:01 0 S\n" +
                "Rule Can 2011 max - Mar Sun>=8 2:00 1:00 D\n" +
                "Rule Can 2011 max - Nov Sun>=1 2:00 0 S\n" +
                "Zone Test/Goose -4:00 StJ A%sT 2011 Jan 1\n" +
                "\t\t\t-4:00 Can A%sT\n");
            var tz = db.ToTimeZoneInfo("Test/Goose", 2030);

            foreach (int year in new[] { 2008, 2010, 2012 })
                AssertYearMatches(db, "Test/Goose", tz, year);
        }

        [TestMethod]
        public void ToTimeZoneInfo_SouthernZoneWithStandardChange_MatchesGetRule()
        {
            // Like Pacific/Norfolk: +11:30 until October 2015, +11:00 after, daylight saving time from 2019.
            // The offsets are exact; IsDaylightSavingTime is not in 2015 on .NET 11 (a known limitation).
            var db = LoadContent(
                "Rule AN 2008 max - Apr Sun>=1 2:00s 0 S\n" +
                "Rule AN 2008 max - Oct Sun>=1 2:00s 1:00 D\n" +
                "Zone Test/Nor 11:30 - +1130 2015 Oct 4 2:00s\n" +
                "\t\t\t11:00 - +11 2019 Jul\n" +
                "\t\t\t11:00 AN +11/+12\n");
            var tz = db.ToTimeZoneInfo("Test/Nor", 2030);

            foreach (int year in new[] { 2014, 2015, 2016, 2019, 2020, 2031 })
                AssertYearMatches(db, "Test/Nor", tz, year);
        }

        [TestMethod]
        public void ToTimeZoneInfo_ZoneEras_KeepsHistoricalOffsets()
        {
            var db = TestData.LoadSample();
            var tz = db.ToTimeZoneInfo("Test/Eras");

            Assert.AreEqual(TimeSpan.FromHours(2), tz.BaseUtcOffset);
            Assert.AreEqual(TimeSpan.FromHours(2), tz.GetUtcOffset(Utc(2024, 6, 1)));

            var eras = LoadContent(
                "Zone Test/Eras2 1:00 - CET 2010 Jan 1\n" +
                "\t\t\t2:00 - EET\n");
            var erasTz = eras.ToTimeZoneInfo("Test/Eras2");

            Assert.AreEqual(TimeSpan.FromHours(1), erasTz.GetUtcOffset(Utc(2009, 12, 31, 22, 59)));
            Assert.AreEqual(TimeSpan.FromHours(2), erasTz.GetUtcOffset(Utc(2009, 12, 31, 23)));
        }

        [TestMethod]
        public void ToTimeZoneInfo_BeforeFirstSupportedYear_UsesOffsetOfThatYear()
        {
            var db = TestData.LoadSample();

            // Test/Eras was on +1:00 until 2000 and is on +2:00 at the start of 2006.
            var tz = db.ToTimeZoneInfo("Test/Eras");

            Assert.AreEqual(TimeSpan.FromHours(2), tz.GetUtcOffset(Utc(1999, 12, 31, 22, 59)));
            Assert.AreEqual(TimeSpan.FromHours(2), tz.GetUtcOffset(Utc(1950, 6, 1)));
            Assert.AreEqual(TimeSpan.FromHours(2), tz.GetUtcOffset(Utc(1, 1, 2)));
        }

        [TestMethod]
        public void ToTimeZoneInfo_BeforeFirstSupportedYear_SeasonalDstInEffectKeepsItsStart()
        {
            // Daylight time began in October 2005 and is on at the start of 2006: earlier dates are standard time.
            var db = LoadContent(
                "Rule AN 2000 max - Apr Sun>=1 2:00s 0 S\n" +
                "Rule AN 2000 max - Oct lastSun 2:00s 1:00 D\n" +
                "Zone Test/AN 10:00 AN AE%sT\n");
            var tz = db.ToTimeZoneInfo("Test/AN", 2030);

            Assert.AreEqual(TimeSpan.FromHours(10), tz.GetUtcOffset(Utc(2001, 12, 15)));
            Assert.AreEqual(TimeSpan.FromHours(10), tz.GetUtcOffset(Utc(2005, 9, 1)));
            Assert.AreEqual(TimeSpan.FromHours(11), tz.GetUtcOffset(Utc(2005, 12, 15)));
            AssertOffsetsMatch(db, "Test/AN", tz, Utc(2006, 1, 1), Utc(2012, 1, 1), TimeSpan.FromHours(6));
        }

        [TestMethod]
        public void GetRule_LineEndingExactlyAtDstEnd_HasNoExtraStandardHour()
        {
            // Like the Canadian "temporary hack": a daylight line ends on the very wall time DST would end.
            var db = LoadContent(
                "Rule Can 2025 max - Mar Sun>=8 2:00 1:00 D\n" +
                "Rule Can 2025 max - Nov Sun>=1 2:00 0 S\n" +
                "Zone Test/Hack -8:00 Can P%sT 2026 Nov 1 2:00\n" +
                "\t\t\t-7:00 - MST\n");

            Assert.AreEqual(Utc(2026, 11, 1, 9), db.GetRule("Test/Hack", Utc(2026, 10, 1)).ValidUntil);
            Assert.AreEqual(TimeSpan.FromHours(-7), db.GetRule("Test/Hack", Utc(2026, 11, 1, 9, 30)).TotalOffset);
            Assert.AreEqual(TimeSpan.FromHours(-7), db.GetRule("Test/Hack", Utc(2026, 12, 1)).TotalOffset);
        }

        [TestMethod]
        public void ToTimeZoneInfo_SeveralChangesInOneYear_MatchesGetRule()
        {
            if (!UsesExactRules)
                Assert.Inconclusive("Needs the exact UTC-dated rules, which require .NET 11.");

            // Like Morocco in 2012: daylight time is suspended for Ramadan and then resumes.
            var db = LoadContent(
                "Rule Mor 2012 only - Mar lastSun 2:00 1:00 -\n" +
                "Rule Mor 2012 only - Jul 20 3:00 0 -\n" +
                "Rule Mor 2012 only - Aug 20 2:00 1:00 -\n" +
                "Rule Mor 2012 only - Sep 30 3:00 0 -\n" +
                "Zone Test/Mor 0:00 Mor +00/+01\n");
            var tz = db.ToTimeZoneInfo("Test/Mor", 2030);

            AssertYearMatches(db, "Test/Mor", tz, 2012);
            AssertYearMatches(db, "Test/Mor", tz, 2013);
            Assert.AreEqual(TimeSpan.Zero, tz.GetUtcOffset(Utc(2012, 8, 1)));
            Assert.AreEqual(TimeSpan.FromHours(1), tz.GetUtcOffset(Utc(2012, 9, 1)));
        }

        [TestMethod]
        public void ToTimeZoneInfo_LineEndingAtDstEnd_ConvertsAndKeepsDaylightFlagRight()
        {
            if (!UsesExactRules)
                Assert.Inconclusive("Needs the exact UTC-dated rules, which require .NET 11.");

            var db = LoadContent(
                "Rule Can 2025 max - Mar Sun>=8 2:00 1:00 D\n" +
                "Rule Can 2025 max - Nov Sun>=1 2:00 0 S\n" +
                "Zone Test/Hack -8:00 Can P%sT 2026 Nov 1 2:00\n" +
                "\t\t\t-7:00 - MST\n");
            var tz = db.ToTimeZoneInfo("Test/Hack", 2030);

            AssertOffsetsMatch(db, "Test/Hack", tz, Utc(2026, 1, 1), Utc(2028, 1, 1), TimeSpan.FromMinutes(30));

            Assert.IsTrue(tz.IsDaylightSavingTime(Utc(2026, 11, 1, 8)));
            Assert.IsFalse(tz.IsDaylightSavingTime(Utc(2026, 11, 1, 9, 30)));
            Assert.IsFalse(tz.IsDaylightSavingTime(Utc(2027, 7, 1)));
            Assert.AreEqual(TimeSpan.FromHours(-7), tz.GetUtcOffset(Utc(2027, 1, 1)));
        }

        [TestMethod]
        public void ToTimeZoneInfo_EtcUtc_ReturnsTimeZoneInfoUtc()
        {
            var tz = TestData.LoadSample().ToTimeZoneInfo("Etc/UTC");

            Assert.AreSame(TimeZoneInfo.Utc, tz);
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
